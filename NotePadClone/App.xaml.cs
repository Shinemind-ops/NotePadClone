using System.CodeDom;
using System.Configuration;
using System.Data;
using System.IO;
using System.Windows;
using System.Windows.Threading;

using Microsoft.Extensions.DependencyInjection;
using NotePadClone.Services;
using NotePadClone.ViewModels;

namespace NotePadClone
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        private IServiceProvider? _serviceProvider;

        /// <summary>Error log for unhandled exceptions (%LOCALAPPDATA%\NotePadClone\errors.log).</summary>
        private static string ErrorLogPath => ErrorLog.Path;

        protected override void OnStartup(StartupEventArgs e)
        {
            // v1.2 crash fix: app-wide safety net. An unhandled exception killing the process means all
            // the user's unsaved changes are lost — the single most unacceptable failure mode for this app.
            // Any unhandled exception reaching the UI thread is logged + surfaced in a dialog, then e.Handled = true keeps the process alive.
            DispatcherUnhandledException += OnDispatcherUnhandledException;

            // Three-layer safety net: previously only the UI-thread layer existed, so an exception on a
            // non-UI thread (or one from a fire-and-forget task) could silently kill the whole process,
            // and all the user saw was "one more click and the window vanishes".
            //   1. UI thread: DispatcherUnhandledException
            //   2. Non-UI thread: AppDomain.CurrentDomain.UnhandledException (last line of defence; cannot
            //      stop termination, so force-flush every dirty document draft here — worst case nothing is lost)
            //   3. Unawaited tasks: TaskScheduler.UnobservedTaskException (SetObserved = keep running)
            AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            // Rendering degradation must surface a "non-fatal" notice — reported via ErrorLog and handled
            // once here (not a dialog inside Document, which would chain modal popups while typing).
            ErrorLog.Reported += OnNonFatalErrorReported;

            var serviceCollection = new ServiceCollection();
            ConfigureServices(serviceCollection);
            _serviceProvider = serviceCollection.BuildServiceProvider();

            var mainWindow = _serviceProvider.GetService<MainWindow>() ?? throw new InvalidOperationException("Could not resolve MainWindow.");
            mainWindow.Show();

            // Supports "Open with > NotePadClone mod" from Explorer and files passed on the command line.
            // Explorer passes the full path of the clicked file in args; previously OnStartup ignored
            // e.Args and dropped everything, which is why it always opened "Untitled". Take the first arg that is an existing file path,
            // and after Loaded open it via the ViewModel's existing open-file flow (including already-open tab switching logic).
            string? startupFile = e.Args
                .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a)
                    && !a.StartsWith('-')
                    && !a.StartsWith('/')
                    && File.Exists(a));
            if (startupFile is not null)
            {
                // Note: MainWindowVm is registered as Transient, so GetService would create a new instance with no window attached
                // (the file would open into the void). Must use the window's own DataContext — that is the
                // VM actually being displayed. ContentRendered fires once and unsubscribes itself.
                EventHandler handler = null!;
                handler = (_, _) =>
                {
                    mainWindow.ContentRendered -= handler;
                    try
                    {
                        if (mainWindow.DataContext is MainWindowVm vm)
                            vm.OpenFileFromPathOnStartup(startupFile);
                    }
                    catch
                    {
                        // If the file can't be opened, still don't crash the process (v1.2 safety-net spirit); the user can open it manually.
                    }
                };
                mainWindow.ContentRendered += handler;
            }
        }

        private static void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<IWindowService, WindowService>();
            services.AddSingleton<IDocumentService, DocumentService>();
            services.AddSingleton<SettingsService>(); // v1.2.1: settings persistence (remember the file-list root directory)
            services.AddSingleton<DraftStore>();      // draft auto-rescue (autosave directory)
            services.AddTransient<MainWindowVm>();
            services.AddTransient<MainWindow>();
        }

        /// <summary>
        /// Layer 1: UI-thread safety net.
        /// Log -> decide whether recovery is possible -> if unrecoverable (the editor data itself), flush
        /// drafts and let the process exit (e.Handled stays false); everything else is marked handled and
        /// keeps running — a single rendering/binding exception must never kill the whole window.
        /// </summary>
        private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            ErrorLog.Append(e.Exception);

            if (ErrorLog.IsUnrecoverable(e.Exception))
            {
                // The only case allowed to exit: even the editor data cannot be rescued (out of memory / access violation).
                // Force-write every dirty document's draft before exiting — not a single character may be lost here.
                FlushDraftsSafely();
                return; // e.Handled stays false = process terminates, but the drafts are already on disk
            }

            // Non-fatal: degrade and keep running (rendering exceptions are already handled a step earlier by
            // Document's own catch; anything reaching here is some other UI exception).
            ShowNonFatalError(e.Exception);
            e.Handled = true;
        }

        /// <summary>
        /// Layer 2: non-UI-thread safety net. This layer cannot stop termination (the process is
        /// definitely gone), so its only goal is to save the text before dying — force-flush every dirty document draft.
        /// </summary>
        private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception exception)
                ErrorLog.Append(exception);
            FlushDraftsSafely();
        }

        /// <summary>
        /// Layer 3: exceptions from tasks nobody awaits. These used to fire
        /// TaskScheduler.UnobservedTaskException after GC and kill the process; now they are logged and
        /// SetObserved keeps the app running (a background task failure must not make the window evaporate).
        /// </summary>
        private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            ErrorLog.Append(e.Exception);
            e.SetObserved();
        }

        /// <summary>Non-fatal notice for rendering degradation (reported via ErrorLog.Report).</summary>
        private static void OnNonFatalErrorReported(Exception exception) => ShowNonFatalError(exception);

        private static void ShowNonFatalError(Exception exception)
        {
            try
            {
                MessageBox.Show(
                    $"An unhandled error occurred. The app will keep running:\n\n{exception.Message}\n\nThe error log has been written to:\n{ErrorLogPath}",
                    "NotePad (Mod)",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
                // If the dialog fails (extreme case), absolutely no re-throw.
            }
        }

        /// <summary>Force-write every active window's dirty document drafts (must not throw — nobody can catch it at this point).</summary>
        private static void FlushDraftsSafely()
        {
            try
            {
                DraftAutosaveService.FlushAllNow();
            }
            catch
            {
                // Even the flush blew up: nothing more to do, stay silent.
            }
        }
    }
}
