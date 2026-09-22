using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using NotePadClone.DocumentModel;
using NotePadClone.Services;
using NotePadClone.ViewModels;

namespace NotePadCloneTests;

/// <summary>
/// Unit tests for draft autosave.
///
/// Contracts to pin down:
/// - Writes are throttled to once per second (unchanged content is not rewritten again); unnamed new files must be preserved too.
/// - A successful save (MarkSaved) deletes the matching draft immediately, including the orphan draft left behind before Save As.
/// - Startup scan: if a draft exists the user is asked, and it is restored as an unsaved document whose title carries "•";
///   declining means cleanup. Leftovers already identical to disk must not nag the user (they are cleaned up silently).
/// - Every disk write happens off the UI thread (typing must never block); write failures are silent (never thrown).
/// - The full restart-after-crash flow (a killed process gets no chance to finalize) is simulated here by opening
///   a new window on the same autosave directory.
/// </summary>
[TestFixture]
[Apartment(ApartmentState.STA)]
public class DraftAutosaveTests
{
    private string _dir = null!;
    private string _autosaveDir = null!;
    private DraftStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "draft_autosave_" + Guid.NewGuid().ToString("N"));
        _autosaveDir = Path.Combine(_dir, "autosave");
        Directory.CreateDirectory(_dir);
        _store = new DraftStore(_autosaveDir);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, true);
        }
        catch
        {
            // A cleanup failure does not affect the result.
        }
    }

    private string DraftFile(string key) => Path.Combine(_autosaveDir, key + ".draft");

    /// <summary>A document already saved to disk (IsDirty=false) - the baseline for a clean document.</summary>
    private static Document NamedDoc(string path, string content = "")
    {
        var doc = new Document { Content = content };
        doc.Metadata.FilePath = path;
        doc.MarkSaved();
        return doc;
    }

    // ===================== DraftStore: on-disk format =====================

    [Test]
    public void DraftRoundTrip_ContentIsCharacterExact_WithNewlinesQuotesBackslashes()
    {
        const string key = "round-trip";
        var content = "first line\r\nsecond line \"quotes\" \\backslash\\ {braces}\n\ttab[nested[nested]]\nend 😀";

        _store.Write(key, @"C:\somewhere\file.md", content, new DateTime(2026, 9, 21, 12, 0, 0, DateTimeKind.Utc));

        var entries = _store.Enumerate();
        Assert.That(entries, Has.Count.EqualTo(1));
        Assert.That(entries[0].Content, Is.EqualTo(content), "content must be character-for-character identical (crash recovery demands an exact match)");
        Assert.That(entries[0].OriginalPath, Is.EqualTo(@"C:\somewhere\file.md"));
        Assert.That(entries[0].LastModifiedUtc, Is.EqualTo(new DateTime(2026, 9, 21, 12, 0, 0, DateTimeKind.Utc)));
    }

    [Test]
    public void UnnamedUsesTabIdentity_NamedUsesPath_BothKeysStayStable()
    {
        var unnamed = new Document { Content = "x" };
        var named = NamedDoc(Path.Combine(_dir, "a.md"), "x");

        var unnamedKey = DraftStore.GetKey(unnamed);
        Assert.That(unnamedKey, Does.StartWith("tab-"), "an unnamed new file uses its tab identity as the key");
        Assert.That(DraftStore.GetKey(unnamed), Is.EqualTo(unnamedKey), "the key for the same tab must stay stable");

        var other = new Document { Content = "y" };
        Assert.That(DraftStore.GetKey(other), Is.Not.EqualTo(unnamedKey), "different tabs must not collide on a key");

        var namedKey = DraftStore.GetKey(named);
        Assert.That(namedKey, Is.EqualTo(DraftStore.GetKey(named)), "a document with a path uses that path as its key");
        Assert.That(namedKey, Is.Not.EqualTo(DraftStore.GetKey(NamedDoc(Path.Combine(_dir, "b.md")))));
        // The same path in different casing (Windows) = the same draft
        Assert.That(DraftStore.GetKey(NamedDoc(Path.Combine(_dir, "a.md").ToUpperInvariant())), Is.EqualTo(namedKey));
    }

    [Test]
    public void CorruptDraftAndTmp_DoNotBlockEnumeration_AreCleanedUpAlongTheWay()
    {
        _store.Write("good", null, "ok", DateTime.UtcNow);
        File.WriteAllText(DraftFile("broken"), "{ not valid JSON");
        File.WriteAllText(Path.Combine(_autosaveDir, "half-written.tmp"), "half written");

        var entries = _store.Enumerate();

        Assert.That(entries.Select(e => e.Key), Is.EqualTo(new[] { "good" }));
        Assert.That(File.Exists(Path.Combine(_autosaveDir, "half-written.tmp")), Is.False, "leftover .tmp files must be cleaned up");
    }

    // ===================== Throttled writes =====================

    [Test]
    public void OnlyDirtyDocumentsAreWritten_CleanDocumentsProduceNoDraft()
    {
        var svc = new DraftAutosaveService(_store, () => Array.Empty<IDocument>());
        try
        {
            var cleanPath = Path.Combine(_dir, "clean.md");
            var dirtyPath = Path.Combine(_dir, "dirty.md");
            File.WriteAllText(cleanPath, "saved content");
            File.WriteAllText(dirtyPath, "saved content");

            var clean = new Document(cleanPath, "saved content"); // matches disk = clean
            var dirty = new Document(dirtyPath, "saved content");
            dirty.Content = "edited content"; // after typing = dirty

            Assert.That(clean.IsDirty, Is.False, "precondition: this document must really be clean");
            Assert.That(dirty.IsDirty, Is.True, "precondition: this document must really be dirty");

            svc.FlushNow(new[] { clean, dirty });

            Assert.That(File.Exists(DraftFile(DraftStore.GetKey(dirty))), Is.True, "a dirty document must have a draft");
            Assert.That(File.Exists(DraftFile(DraftStore.GetKey(clean))), Is.False, "a clean document must not have a draft");
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Test]
    public void UnnamedNewFileIsPreserved_IdenticalContentIsNotRewritten()
    {
        var svc = new DraftAutosaveService(_store, () => Array.Empty<IDocument>());
        try
        {
            var doc = new Document { Content = "unsaved work in progress" };
            var key = DraftStore.GetKey(doc);

            svc.FlushNow(new[] { doc });
            var file = DraftFile(key);
            Assert.That(File.Exists(file), Is.True, "content of an unnamed new file must be preserved too");
            var firstWrite = File.GetLastWriteTimeUtc(file);

            svc.FlushNow(new[] { doc });
            Assert.That(File.GetLastWriteTimeUtc(file), Is.EqualTo(firstWrite), "unchanged content = throttled skip, must not rewrite to disk");
            Assert.That(svc.HasPendingDraft(doc), Is.False, "already on disk = nothing pending");

            doc.Content += " and more";
            Assert.That(svc.HasPendingDraft(doc), Is.True, "after a change = something pending");
            svc.FlushNow(new[] { doc });
            Assert.That(_store.Enumerate().Single().Content, Is.EqualTo("unsaved work in progress and more"));
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Test]
    public void AllWritesHappenOffTheUiThread_ZeroSynchronousIoWhileTyping()
    {
        var svc = new DraftAutosaveService(_store, () => Array.Empty<IDocument>());
        try
        {
            var writeThreads = new List<int>();
            svc.WriteThreadObserver = writeThreads.Add;
            var uiThread = Environment.CurrentManagedThreadId;

            var doc = new Document { Content = "typing" };
            svc.FlushNow(new[] { doc }); // first pass: the synchronous path (best-effort path) - the thread is not checked here

            doc.Content += " and more";
            writeThreads.Clear();
            svc.FlushAsync(new[] { doc }).GetAwaiter().GetResult();

            Assert.That(writeThreads, Is.Not.Empty, "an async flush should really have written");
            Assert.That(writeThreads, Has.All.Not.EqualTo(uiThread), "disk writes must never happen on the UI thread");
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Test]
    public void WriteFailureIsSilentAndDoesNotThrow_NextTickRetries()
    {
        // Point at a path beneath a "file": Directory.CreateDirectory is guaranteed to fail.
        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "I am a file, not a directory");
        var brokenStore = new DraftStore(Path.Combine(blocker, "autosave"));
        var svc = new DraftAutosaveService(brokenStore, () => Array.Empty<IDocument>());

        try
        {
            var doc = new Document { Content = "the editor buffer must survive a failed write" };

            Assert.DoesNotThrow(() => svc.FlushNow(new[] { doc }), "a failed write must stay silent");
            Assert.DoesNotThrow(() => svc.FlushAsync(new[] { doc }).GetAwaiter().GetResult());
            Assert.That(svc.HasPendingDraft(doc), Is.True, "failure = still pending (retried on the next tick)");
            Assert.That(doc.Content, Is.EqualTo("the editor buffer must survive a failed write"));
        }
        finally
        {
            svc.Dispose();
        }
    }

    // ===================== Successful save -> draft deleted =====================

    [Test]
    public void WindowLevel_SuccessfulSave_DraftDisappearsRightAfterMarkSaved()
    {
        var vm = NewVm();
        try
        {
            var doc = vm.SelectedDocument;
            doc.Content = "unsaved text";
            vm.FlushDirtyDraftsAsync().GetAwaiter().GetResult();
            Assert.That(File.Exists(DraftFile(DraftStore.GetKey(doc))), Is.True);

            doc.MarkSaved(); // the step taken after _documentService.Save() succeeds

            Assert.That(File.Exists(DraftFile(DraftStore.GetKey(doc))), Is.False, "a successful save = the draft must be deleted immediately");
        }
        finally
        {
            vm.DisposeAutosave();
        }
    }

    [Test]
    public void AfterSaveAsOfUnnamed_BothOldTabDraftAndNewPathDraftAreCleared()
    {
        var vm = NewVm();
        try
        {
            var doc = vm.SelectedDocument;
            doc.Content = "unnamed content";
            vm.FlushDirtyDraftsAsync().GetAwaiter().GetResult();
            var tabKey = DraftStore.GetKey(doc);
            Assert.That(File.Exists(DraftFile(tabKey)), Is.True);

            var target = Path.Combine(_dir, "saved.md");
            doc.Metadata.FilePath = target; // first step of Save As (the path has changed)
            doc.MarkSaved();

            Assert.That(File.Exists(DraftFile(tabKey)), Is.False, "the orphan draft under the old tab key must be cleaned up");
            Assert.That(File.Exists(DraftFile(DraftStore.GetKey(doc))), Is.False, "the new path key must not have leftovers either");
        }
        finally
        {
            vm.DisposeAutosave();
        }
    }

    // ===================== Startup scan / restore =====================

    [Test]
    public void RestartAfterCrash_UserAccepts_RestoresAsUnsavedDocument_TitleHasBullet_ContentExact()
    {
        // 1) First window: typing -> the draft lands on disk -> "crash" (no finalization at all)
        var crashed = NewVm();
        var typed = "text typed before the crash\nsecond line[nested]";
        try
        {
            crashed.SelectedDocument.Content = typed;
            crashed.FlushDirtyDraftsAsync().GetAwaiter().GetResult();
            Assert.That(_store.HasAny(), Is.True, "the draft must already be on disk before the crash");
        }
        finally
        {
            crashed.DisposeAutosave(); // = the process was killed (no OnWindowClosedCleanup)
        }

        // 2) Restart: the same autosave directory
        var restarted = NewVm();
        try
        {
            var prompts = 0;
            restarted.RestoreDraftsPromptOverride = _ => { prompts++; return true; };

            var restored = restarted.RestoreDraftsOnStartup();

            Assert.That(prompts, Is.EqualTo(1), "a draft found means the user is asked exactly once");
            Assert.That(restored, Is.EqualTo(1));
            Assert.That(restarted.Documents, Has.Count.EqualTo(2), "the original unnamed tab plus the restored one");

            var doc = restarted.SelectedDocument;
            Assert.That(doc.Content, Is.EqualTo(typed), "restored content must be character-for-character identical");
            Assert.That(doc.IsDirty, Is.True, "the restored document is unsaved");
            Assert.That(doc.DisplayName, Does.EndWith(" •"), "the title must carry •");
        }
        finally
        {
            restarted.DisposeAutosave();
        }
    }

    [Test]
    public void StartupRestore_WithOriginalPath_TitleUsesOriginalFileName()
    {
        var original = Path.Combine(_dir, "file-with-path.md");
        File.WriteAllText(original, "old content on disk");
        _store.Write(DraftStore.GetKey(NamedDoc(original)), original, "unsaved new content", DateTime.UtcNow);

        var vm = NewVm();
        try
        {
            vm.RestoreDraftsPromptOverride = _ => true;
            Assert.That(vm.RestoreDraftsOnStartup(), Is.EqualTo(1));

            var doc = vm.SelectedDocument;
            Assert.That(doc.Metadata.FilePath, Is.EqualTo(original));
            Assert.That(doc.Metadata.Title, Is.EqualTo("file-with-path.md"));
            Assert.That(doc.Content, Is.EqualTo("unsaved new content"));
            Assert.That(doc.DisplayName, Does.EndWith(" •"));
        }
        finally
        {
            vm.DisposeAutosave();
        }
    }

    [Test]
    public void StartupRestore_UserDeclines_DraftsAreCleared_NoTabIsAdded()
    {
        _store.Write("tab-x", null, "content that is not wanted", DateTime.UtcNow);

        var vm = NewVm();
        try
        {
            var before = vm.Documents.Count;
            vm.RestoreDraftsPromptOverride = _ => false;

            Assert.That(vm.RestoreDraftsOnStartup(), Is.Zero);
            Assert.That(vm.Documents, Has.Count.EqualTo(before), "declining the restore must not add a single tab");
            Assert.That(_store.HasAny(), Is.False, "declined by the user, so it is cleaned up first");
        }
        finally
        {
            vm.DisposeAutosave();
        }
    }

    [Test]
    public void StartupScan_LeftoverMatchingDiskDoesNotPromptUser_IsCleanedUpDirectly()
    {
        var original = Path.Combine(_dir, "already-saved.md");
        File.WriteAllText(original, "content identical to the draft");
        _store.Write(DraftStore.GetKey(NamedDoc(original)), original, "content identical to the draft", DateTime.UtcNow);
        _store.Write("tab-empty", null, string.Empty, DateTime.UtcNow); // an empty draft has nothing to restore

        var vm = NewVm();
        try
        {
            var asked = 0;
            vm.RestoreDraftsPromptOverride = _ => { asked++; return true; };

            Assert.That(vm.RestoreDraftsOnStartup(), Is.Zero);
            Assert.That(asked, Is.Zero, "no unsaved content means the user must not be bothered");
            Assert.That(_store.HasAny(), Is.False, "stale leftovers are cleaned up directly");
        }
        finally
        {
            vm.DisposeAutosave();
        }
    }

    [Test]
    public void NormalWindowCloseCleanup_DraftsAreCleared_NoFalseAlarmOnNextLaunch()
    {
        var vm = NewVm();
        try
        {
            vm.SelectedDocument.Content = "typed, but the user chose not to save when closing the window";
            vm.FlushDirtyDraftsAsync().GetAwaiter().GetResult();
            Assert.That(_store.HasAny(), Is.True);

            vm.OnWindowClosedCleanup(); // finalization after the user has confirmed each document

            Assert.That(_store.HasAny(), Is.False, "a normal window close = the draft is no longer needed");
        }
        finally
        {
            vm.DisposeAutosave();
        }
    }

    [Test]
    public void TabDiscarded_MatchingDraftIsClearedImmediately()
    {
        var vm = NewVm();
        try
        {
            var path = Path.Combine(_dir, "tab2.txt");
            File.WriteAllText(path, "original content");
            vm.OpenFileFromExplorer(path);
            var doc = vm.SelectedDocument;
            doc.Content = "edited";
            vm.FlushDirtyDraftsAsync().GetAwaiter().GetResult();
            Assert.That(File.Exists(DraftFile(DraftStore.GetKey(doc))), Is.True);

            vm.ConfirmDiscardOverride = _ => true; // the user confirms discarding
            vm.CloseTabCommand.Execute(doc);

            Assert.That(vm.Documents.Contains(doc), Is.False);
            Assert.That(File.Exists(DraftFile(DraftStore.GetKey(doc))), Is.False, "discarded = no draft should remain either");
        }
        finally
        {
            vm.DisposeAutosave();
        }
    }

    // ===================== Helpers =====================

    private MainWindowVm NewVm()
    {
        var windowService = new StubWindowService();
        var settings = new SettingsService(Path.Combine(_dir, "settings.json"));
        return new MainWindowVm(windowService, new DocumentService(), settings, _store);
    }

    private sealed class StubWindowService : IWindowService
    {
        public void OpenNewWindow<T>() where T : System.Windows.Window { }
        public void Minimize(System.Windows.Window window) { }
        public void Maximize(System.Windows.Window window) { }
        public void Restore(System.Windows.Window window) { }
        public void SubscribeToWindowEvents(System.Windows.Window window) { }
        public void SwitchWindowTheme(System.Windows.Window window) { }
    }
}