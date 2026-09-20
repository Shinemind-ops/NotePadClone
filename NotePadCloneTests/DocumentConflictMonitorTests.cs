using System;
using System.IO;
using System.Threading;
using NUnit.Framework;
using NotePadClone.DocumentModel;
using NotePadClone.Services;

namespace NotePadCloneTests;

/// <summary>
/// External-change protection reliability — driven by real file IO + Poll() (the window Activated fallback),
/// needing no real window / watcher-event dispatcher pump. The check is fire-and-forget async, and each
/// round waits synchronously on the ConflictDetected event with a generous timeout to avoid flakiness.
/// </summary>
[TestFixture]
[Apartment(ApartmentState.STA)]
public class DocumentConflictMonitorTests
{
    private const int WaitTimeoutMs = 10_000;
    /// <summary>Allows the async check to finish (SHA-256 on a small file is actually &lt;10ms; this is a very conservative settle).</summary>
    private static readonly TimeSpan CheckSettle = TimeSpan.FromMilliseconds(800);

    private readonly object _sync = new();
    private string _dir = null!;
    private DocumentConflictMonitor _monitor = null!;
    private ManualResetEventSlim _signal = null!;
    private int _fired;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "CC119_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _monitor = new DocumentConflictMonitor();
        _signal = new ManualResetEventSlim(false);
        _fired = 0;
        _monitor.ConflictDetected += doc =>
        {
            lock (_sync) { _fired++; }
            _signal.Set();
        };
    }

    [TearDown]
    public void TearDown()
    {
        _monitor.DisposeAll();
        _signal.Dispose();
        if (Directory.Exists(_dir))
        {
            try { Directory.Delete(_dir, true); }
            catch { /* temp cleanup can be ignored */ }
        }
    }

    private int FiredCount
    {
        get { lock (_sync) { return _fired; } }
    }

    /// <summary>R3 stress test: register on open → externally edit and save → ConflictDetected must fire, all 20 rounds in a row.</summary>
    [Test]
    public void Stress_20Rounds_EveryExternalChangeDetected()
    {
        var path = Path.Combine(_dir, "stress.md");
        File.WriteAllText(path, "初版 baseline");
        var doc = new FakeDocument(path);
        _monitor.Register(doc);

        for (int i = 1; i <= 20; i++)
        {
            _signal.Reset();
            var before = FiredCount;

            File.WriteAllText(path, $"第 {i} 輪外部改動 {new string((char)('a' + (i % 26)), 8)}"); // real disk IO
            _monitor.Poll(doc); // simulate the window Activated fallback

            var hit = _signal.Wait(WaitTimeoutMs) && FiredCount > before;
            TestContext.Progress.WriteLine($"R3 第 {i}/20 輪：外部改檔+存 → ConflictDetected {(hit ? "觸發✓" : "冇觸發✗")}");
            Assert.That(hit, Is.True, $"壓力測試第 {i}/20 輪：外部改動後必須觸發 ConflictDetected");

            _monitor.OnResolved(doc); // simulate the user resolving the conflict (clear warning state + baseline caught up)
        }

        Assert.That(FiredCount, Is.EqualTo(20), "20 輪應全部觸發，冇任何一輪被吞");
    }

    /// <summary>Regression-locks R2: the first external change is judged non-conflicting (a same-hash touch) → the bug where PendingCheck is not reset means later real changes are never checked again.</summary>
    [Test]
    public void TouchSameContent_ThenRealChange_SecondStillDetects()
    {
        var path = Path.Combine(_dir, "touch.md");
        File.WriteAllText(path, "base-AAAA-content");
        var doc = new FakeDocument(path);
        _monitor.Register(doc);

        // (1) touch: only the timestamp changes, content unchanged (same hash) → non-conflicting → baseline silently updated, no prompt
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        _monitor.Poll(doc);
        Thread.Sleep(CheckSettle); // wait for the check to finish (after the fix, the no-conflict exit resets PendingCheck)
        Assert.That(FiredCount, Is.Zero, "touch（同內容）唔應該彈警告");

        // (2) real change: before the fix PendingCheck stayed true forever → swallowed; after the fix it must be detected
        _signal.Reset();
        File.WriteAllText(path, "real-change-BBBB-content");
        _monitor.Poll(doc);
        var hit = _signal.Wait(WaitTimeoutMs) && FiredCount > 0;
        TestContext.Progress.WriteLine($"R2 鎖死驗證：touch→真改動 → ConflictDetected {(hit ? "觸發✓" : "冇觸發✗")}");
        Assert.That(hit, Is.True, "touch 之後嘅真改動必須仍能觸發（無衝突出口必須復位 PendingCheck）");
    }

    /// <summary>Regression-locks R1: baseline capture fails when registering on open (file locked) → before the fix the watcher is orphaned and never checks again; after the fix it registers anyway, Poll back-fills the baseline, and later changes are still detected.</summary>
    [Test]
    public void RegisterBaselineFailed_WhileLocked_ThenRecovered_DetectsSubsequentChange()
    {
        var path = Path.Combine(_dir, "locked.md");
        File.WriteAllText(path, "base-AAAA-content");
        var doc = new FakeDocument(path);

        using (var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            _monitor.Register(doc); // file held under an exclusive lock → TryCaptureBaseline fails (before the fix = silently gives up; after the fix = still registers)
        }

        // after unlock, an external program edits and saves (1st time) — after the fix: Poll back-fills the baseline (= this content), so no false alert
        File.WriteAllText(path, "external-edit-BBBB-content");
        _monitor.Poll(doc);
        Thread.Sleep(CheckSettle);
        Assert.That(FiredCount, Is.Zero, "補捕基線嗰一下唔應該誤彈");

        // 2nd external change — after the fix this file has "come back to life" and must be detected
        _signal.Reset();
        File.WriteAllText(path, "external-edit-CCCC-content");
        _monitor.Poll(doc);
        var hit = _signal.Wait(WaitTimeoutMs) && FiredCount > 0;
        TestContext.Progress.WriteLine($"R1 鎖死驗證：註冊失敗→補捕復活→後續改動 → ConflictDetected {(hit ? "觸發✓" : "冇觸發✗")}");
        Assert.That(hit, Is.True, "註冊失敗嘅文件復活後必須偵測到後續外部改動");
    }

    /// <summary>Regression-locks R4: a self-save (OnSelfSaved catches up the baseline) raises no false alert; a real external change is still detected.</summary>
    [Test]
    public void OnSelfSaved_NoSelfConflict_AfterExternalChangeStillDetects()
    {
        var path = Path.Combine(_dir, "self.md");
        File.WriteAllText(path, "v1-AAAA-content");
        var doc = new FakeDocument(path);
        _monitor.Register(doc);

        // self-save: content written to disk + OnSelfSaved catches up the baseline (self-trigger guard) — must not be misjudged as an external conflict
        File.WriteAllText(path, "v2-self-BBBB-content");
        _monitor.OnSelfSaved(doc);
        _monitor.Poll(doc); // the Activated fallback still runs, but the baseline is already caught up → zero false positives
        Thread.Sleep(CheckSettle);
        Assert.That(FiredCount, Is.Zero, "自己 Save 之後嘅 Poll 唔應該誤彈");

        // real external change → must be detected
        _signal.Reset();
        File.WriteAllText(path, "v3-external-CCCC-content");
        _monitor.Poll(doc);
        var hit = _signal.Wait(WaitTimeoutMs) && FiredCount > 0;
        TestContext.Progress.WriteLine($"R4 驗證：自存唔誤彈／外部改動 → 外部改動 ConflictDetected {(hit ? "觸發✓" : "冇觸發✗")}");
        Assert.That(hit, Is.True, "自己儲存後嘅外部改動必須仍偵測到");
    }

    private sealed class FakeDocument : IDocument
    {
        public FakeDocument(string path) => Metadata.FilePath = path;

        public DocumentMetadata Metadata { get; } = new();
        public string Content { get; set; } = string.Empty;
        public bool IsDirty => false;
        public string DisplayName => Path.GetFileName(Metadata.FilePath ?? string.Empty);
        public void MarkSaved() { }
    }
}