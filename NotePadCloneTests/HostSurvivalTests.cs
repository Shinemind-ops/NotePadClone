using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using NotePadClone.DocumentModel;
using NotePadClone.Services;

namespace NotePadCloneTests;

/// <summary>
/// Unit tests for host-survival fallbacks.
///
/// Background: typing froze for a few seconds and, when the window was clicked during the freeze,
/// the whole window disappeared and every unsaved character was lost. This pins down three things:
/// - three-layer fallback: UI thread / non-UI thread / unobserved tasks must all have a handler;
///   anything non-fatal is always marked handled and the process keeps running - a render or binding
///   exception must never kill the whole window;
/// - the only permitted exit (when the editor data itself is unrecoverable) must still force a draft
///   flush first (save the text before dying);
/// - the logging mechanism itself must never throw: an unwritable log (read-only directory, locked
///   path, full disk) stays silent and the core functionality is unaffected.
/// </summary>
[TestFixture]
[Apartment(ApartmentState.STA)]
public class HostSurvivalTests
{
    private string _dir = null!;
    private string _originalLogPath = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "host_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _originalLogPath = ErrorLog.Path;
        ErrorLog.Path = Path.Combine(_dir, "errors.log");
    }

    [TearDown]
    public void TearDown()
    {
        ErrorLog.Path = _originalLogPath;
        try
        {
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, true);
        }
        catch
        {
            // A failed temp-directory cleanup does not affect the test result.
        }
    }

    // ===================== ErrorLog: the logging outlet =====================

    [Test]
    public void LogException_WritesErrorLog_NoThrow()
    {
        var boom = new InvalidOperationException("Host survival test");

        Assert.DoesNotThrow(() => ErrorLog.Append(boom));

        Assert.That(File.Exists(ErrorLog.Path), Is.True);
        var text = File.ReadAllText(ErrorLog.Path);
        Assert.That(text, Does.Contain("Host survival test"));
        Assert.That(text, Does.Contain("InvalidOperationException"));
        Assert.That(ErrorLog.LastWriteSucceeded, Is.True);
    }

    [Test]
    public void LoggingMechanismFailure_StaysSilent_MainFlowUnaffected()
    {
        // Point at a path below a regular file: Directory.CreateDirectory will always fail.
        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "I am a file, not a directory");
        ErrorLog.Path = Path.Combine(blocker, "errors.log");

        Assert.DoesNotThrow(() => ErrorLog.Append(new Exception("cannot write the log")), "the logging mechanism must not create another error while logging an error");
        Assert.That(ErrorLog.LastWriteSucceeded, Is.False);
        Assert.DoesNotThrow(() => ErrorLog.Report(new Exception("cannot write the log and must still report")));
    }

    [Test]
    public void Report_AlsoRaisesOnceBeyondLogging_ReportingFailureMustNotAffectMainFlow()
    {
        var reported = new List<Exception>();
        var receiverThrows = false;
        void Handler(Exception ex)
        {
            reported.Add(ex);
            if (receiverThrows)
                throw new InvalidOperationException("receiver threw");
        }

        ErrorLog.Reported += Handler;
        try
        {
            var boom = new InvalidOperationException("non-fatal");
            ErrorLog.Report(boom);

            Assert.That(reported, Has.Count.EqualTo(1), "the report mechanism must raise one notification (the App shows a non-fatal prompt on receipt)");
            Assert.That(reported[0], Is.SameAs(boom));
            Assert.That(File.ReadAllText(ErrorLog.Path), Does.Contain("non-fatal"));

            // The report receiver throws on its own: it must not propagate back to the Report caller, and the log is still written.
            receiverThrows = true;
            Assert.DoesNotThrow(() => ErrorLog.Report(new Exception("must survive anyway")));
            Assert.That(reported, Has.Count.EqualTo(2));
            Assert.That(File.ReadAllText(ErrorLog.Path), Does.Contain("must survive anyway"));
        }
        finally
        {
            ErrorLog.Reported -= Handler;
        }
    }

    [Test]
    public void ExceptionClassification_OnlyUnrecoverableEditorDataMayExit()
    {
        Assert.That(ErrorLog.IsUnrecoverable(new InvalidOperationException()), Is.False, "render / binding exceptions degrade and keep running");
        Assert.That(ErrorLog.IsUnrecoverable(new OutOfMemoryException()), Is.True);
        Assert.That(ErrorLog.IsUnrecoverable(new AccessViolationException()), Is.True);
    }

    // ===================== exit must save the text first =====================

    [Test]
    public void ProcessDying_ForcesFlushOfAllLiveWindowDrafts_TextSavedBeforeDeath()
    {
        var autosaveDir = Path.Combine(_dir, "autosave");
        var store = new DraftStore(autosaveDir);
        var doc = new Document { Content = "the last sentence typed before the crash" };
        var svc = new DraftAutosaveService(store, () => new IDocument[] { doc });

        try
        {
            Assert.That(svc.HasPendingDraft(doc), Is.True);

            // The step App.OnAppDomainUnhandledException runs (the process dies right after, no second chance)
            Assert.DoesNotThrow(DraftAutosaveService.FlushAllNow);

            var file = Path.Combine(autosaveDir, DraftStore.GetKey(doc) + ".draft");
            Assert.That(File.Exists(file), Is.True, "even the fatal-exception path must leave the draft behind");
            Assert.That(store.Enumerate().Single().Content, Is.EqualTo("the last sentence typed before the crash"));
            Assert.That(svc.HasPendingDraft(doc), Is.False, "after the flush = already persisted");
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Test]
    public void PerServiceFlush_OneFailureMustNotAffectOtherWindowDrafts()
    {
        var deadStore = new DraftStore(BrokenDirectory());
        var liveStore = new DraftStore(Path.Combine(_dir, "autosave2"));

        var deadSvc = new DraftAutosaveService(deadStore, () => Array.Empty<IDocument>());
        var doc = new Document { Content = "the work in the second window" };
        var liveSvc = new DraftAutosaveService(liveStore, () => new IDocument[] { doc });

        try
        {
            deadSvc.FlushNow(new[] { new Document { Content = "unwritable window" } }); // make it remember an unwritable target

            Assert.DoesNotThrow(DraftAutosaveService.FlushAllNow);
            Assert.That(File.Exists(Path.Combine(_dir, "autosave2", DraftStore.GetKey(doc) + ".draft")), Is.True,
                "one window's flush failing must not affect another window's draft");
        }
        finally
        {
            deadSvc.Dispose();
            liveSvc.Dispose();
        }
    }

    // ===================== three-layer fallback: source-level static guard =====================

    /// <summary>
    /// App.xaml.cs must register all three fallback layers, and the non-fatal paths must set
    /// e.Handled = true (= keep running). This is the red line behind the window disappearing on the
    /// next click - if any layer is missing, a single exception can kill the whole process.
    /// </summary>
    [Test]
    public void AppSource_AllThreeFallbackLayersPresent_NonFatalAlwaysKeepsRunning()
    {
        var path = Path.Combine(RepoRoot(), "NotePadClone", "App.xaml.cs");
        Assert.That(File.Exists(path), Is.True, $"could not find {path}");
        var source = File.ReadAllText(path);

        Assert.That(source, Does.Contain("DispatcherUnhandledException +="), "the UI-thread fallback is missing");
        Assert.That(source, Does.Contain("AppDomain.CurrentDomain.UnhandledException +="), "the non-UI-thread fallback is missing");
        Assert.That(source, Does.Contain("TaskScheduler.UnobservedTaskException +="), "the unobserved-task fallback is missing");
        Assert.That(source, Does.Contain("e.Handled = true"), "non-fatal exceptions must be marked handled (keep running); never let the default kill the process");
        Assert.That(source, Does.Contain("e.SetObserved()"), "background task exceptions must be SetObserved; never leave them for the GC to detonate the process");
        Assert.That(source, Does.Contain("FlushAllNow()"), "the fatal path (the only permitted exit) must force a draft flush before exiting");
    }

    private string BrokenDirectory()
    {
        var blocker = Path.Combine(_dir, "blocker2");
        File.WriteAllText(blocker, "file");
        return Path.Combine(blocker, "autosave");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "NotePadClone.sln")))
            dir = dir.Parent;

        Assert.That(dir, Is.Not.Null, "could not find NotePadClone.sln - the source-level guard needs the source tree");
        return dir!.FullName;
    }
}