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

            // 三層兜底——原本淨係得 UI 線程嗰層，所以一條非 UI 線程嘅異常（或一條
            // fire-and-forget 任務嘅異常）就可以靜靜雞殺死成個進程，用戶見到嘅就係「再點一下，窗口成個消失」。
            // ・① UI 線程：DispatcherUnhandledException
            // ・② 非 UI 線程：AppDomain.CurrentDomain.UnhandledException（最後防線，攔唔到終止，
            //      所以喺度強制 flush 一次所有髒文檔草稿，最壞情況都唔會蝕字）
            // ・③ 無人 await 嘅任務：TaskScheduler.UnobservedTaskException（SetObserved＝繼續活）
            AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            // 渲染降級要彈「非致命」提示——由 ErrorLog 上報，喺度收一次（唔喺 Document 內部彈框，
            // 免得打字期間連環彈模態框）。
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
            services.AddSingleton<DraftStore>();      // 草稿自動拯救（autosave 目錄）
            services.AddTransient<MainWindowVm>();
            services.AddTransient<MainWindow>();
        }

        /// <summary>
        /// 第一層：UI 線程兜底。
        /// 記錄 → 判斷可唔可以救 → 唔可救（編輯區數據本身）就 flush 草稿之後放行（e.Handled 保持 false），
        /// 其餘一律「標記已處理繼續活」——絕對唔准因為一個渲染／綁定異常就殺死成個窗口。
        /// </summary>
        private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            ErrorLog.Append(e.Exception);

            if (ErrorLog.IsUnrecoverable(e.Exception))
            {
                // 唯一准退出嘅情況：連編輯區數據都已經救唔返（記憶體爆／存取違規）。
                // 退出前強制寫一次所有髒文檔嘅 draft——呢個時候嘅字，一分都不能少。
                FlushDraftsSafely();
                return; // e.Handled 保持 false ＝ 進程結束，但草稿已經落盤
            }

            // 非致命：降級處理、繼續活（渲染類異常嘅降級由 Document 自己嘅 catch 先一步處理，
            // 行到呢度嘅係其他 UI 異常）。
            ShowNonFatalError(e.Exception);
            e.Handled = true;
        }

        /// <summary>
        /// 第二層：非 UI 線程兜底。呢層攔唔到終止（進程一定會收皮），
        /// 所以唯一目標係「死之前把字救返嚟」——強制 flush 一次所有髒文檔草稿。
        /// </summary>
        private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception exception)
                ErrorLog.Append(exception);
            FlushDraftsSafely();
        }

        /// <summary>
        /// 第三層：冇人 await 嘅任務異常。
        /// 以前呢啲異常會喺 GC 之後觸發 TaskScheduler.UnobservedTaskException 而殺進程；
        /// 而家記錄、SetObserved 繼續活（窗口唔會因為一條背景任務出事而蒸發）。
        /// </summary>
        private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            ErrorLog.Append(e.Exception);
            e.SetObserved();
        }

        /// <summary>渲染降級嘅非致命提示（ErrorLog.Report 上報）。</summary>
        private static void OnNonFatalErrorReported(Exception exception) => ShowNonFatalError(exception);

        private static void ShowNonFatalError(Exception exception)
        {
            try
            {
                MessageBox.Show(
                    $"發生未處理的錯誤，程式不會關閉：\n\n{exception.Message}\n\n錯誤記錄已寫入：\n{ErrorLogPath}",
                    "記事本",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
                // If the dialog fails (extreme case), absolutely no re-throw.
            }
        }

        /// <summary>強制寫一次所有活躍窗口嘅髒文檔草稿（唔准拋——呢個時候冇人接得住）。</summary>
        private static void FlushDraftsSafely()
        {
            try
            {
                DraftAutosaveService.FlushAllNow();
            }
            catch
            {
                // 連 flush 都爆：冇嘢可以做，靜默。
            }
        }
    }
}
