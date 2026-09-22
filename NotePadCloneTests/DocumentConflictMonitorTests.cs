using System;
using System.IO;
using System.Threading;
using NUnit.Framework;
using NotePadClone.DocumentModel;
using NotePadClone.Services;

namespace NotePadCloneTests;

/// <summary>
/// 外部改動保護可靠性——用真實檔案 IO + Poll()（窗口 Activated 兜底）驅動，
/// 唔需要真窗口／watcher 事件嘅 dispatcher pump。check 係 fire-and-forget async，
/// 每輪以 ConflictDetected 事件 + 充足 timeout 同步等待，避免 flake。
/// </summary>
[TestFixture]
[Apartment(ApartmentState.STA)]
public class DocumentConflictMonitorTests
{
    private const int WaitTimeoutMs = 10_000;
    /// <summary>容 async check 完成（細檔 SHA-256 實際 &lt;10ms，呢個係極保守 settle）。</summary>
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
            catch { /* temp cleanup 唔使理 */ }
        }
    }

    private int FiredCount
    {
        get { lock (_sync) { return _fired; } }
    }

    /// <summary>壓力測試：開檔登記 → 外部改檔＋存 → 必須觸發 ConflictDetected，連續 20 輪全中。</summary>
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

            File.WriteAllText(path, $"第 {i} 輪外部改動 {new string((char)('a' + (i % 26)), 8)}"); // 真磁碟 IO
            _monitor.Poll(doc); // 模擬窗口 Activated 兜底

            var hit = _signal.Wait(WaitTimeoutMs) && FiredCount > before;
            TestContext.Progress.WriteLine($"第 {i}/20 輪：外部改檔+存 → ConflictDetected {(hit ? "觸發✓" : "冇觸發✗")}");
            Assert.That(hit, Is.True, $"壓力測試第 {i}/20 輪：外部改動後必須觸發 ConflictDetected");

            _monitor.OnResolved(doc); // 模擬用戶處理完衝突（收返警告狀態＋基線追平）
        }

        Assert.That(FiredCount, Is.EqualTo(20), "20 輪應全部觸發，冇任何一輪被吞");
    }

    /// <summary>鎖死：第一次外部改動判為非衝突（同 hash touch）→ PendingCheck 冇復位嘅 bug 會令後續真改動永遠唔再檢查。</summary>
    [Test]
    public void TouchSameContent_ThenRealChange_SecondStillDetects()
    {
        var path = Path.Combine(_dir, "touch.md");
        File.WriteAllText(path, "base-AAAA-content");
        var doc = new FakeDocument(path);
        _monitor.Register(doc);

        // ① touch：只改時間戳、內容唔變（hash 相同）→ 非衝突 → 靜默更新基線，唔彈窗
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        _monitor.Poll(doc);
        Thread.Sleep(CheckSettle); // 等 check 完成（修復後：無衝突出口復位 PendingCheck）
        Assert.That(FiredCount, Is.Zero, "touch（同內容）唔應該彈警告");

        // ② 真改動：修復前 PendingCheck 永久 true → 被吞；修復後必須偵測到
        _signal.Reset();
        File.WriteAllText(path, "real-change-BBBB-content");
        _monitor.Poll(doc);
        var hit = _signal.Wait(WaitTimeoutMs) && FiredCount > 0;
        TestContext.Progress.WriteLine($"鎖死驗證：touch→真改動 → ConflictDetected {(hit ? "觸發✓" : "冇觸發✗")}");
        Assert.That(hit, Is.True, "touch 之後嘅真改動必須仍能觸發（無衝突出口必須復位 PendingCheck）");
    }

    /// <summary>鎖死：開檔登記時基線捕獲失敗（檔被鎖）→ 修復前＝監視孤魂永唔再檢查；修復後＝先登記、Poll 補捕基線、後續改動照偵測。</summary>
    [Test]
    public void RegisterBaselineFailed_WhileLocked_ThenRecovered_DetectsSubsequentChange()
    {
        var path = Path.Combine(_dir, "locked.md");
        File.WriteAllText(path, "base-AAAA-content");
        var doc = new FakeDocument(path);

        using (var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            _monitor.Register(doc); // 檔被獨佔鎖住 → TryCaptureBaseline 失敗（修復前＝靜默放棄；修復後＝仍登記）
        }

        // 解鎖後外部程式改檔＋存（第 1 次）——修復後：Poll 補捕基線（＝呢個內容），唔應該誤彈
        File.WriteAllText(path, "external-edit-BBBB-content");
        _monitor.Poll(doc);
        Thread.Sleep(CheckSettle);
        Assert.That(FiredCount, Is.Zero, "補捕基線嗰一下唔應該誤彈");

        // 第 2 次外部改動——修復後呢個文件已「復活」，必須偵測到
        _signal.Reset();
        File.WriteAllText(path, "external-edit-CCCC-content");
        _monitor.Poll(doc);
        var hit = _signal.Wait(WaitTimeoutMs) && FiredCount > 0;
        TestContext.Progress.WriteLine($"鎖死驗證：註冊失敗→補捕復活→後續改動 → ConflictDetected {(hit ? "觸發✓" : "冇觸發✗")}");
        Assert.That(hit, Is.True, "註冊失敗嘅文件復活後必須偵測到後續外部改動");
    }

    /// <summary>鎖死：自己儲存（OnSelfSaved 追平基線）唔誤彈；真正外部改動照樣偵測。</summary>
    [Test]
    public void OnSelfSaved_NoSelfConflict_AfterExternalChangeStillDetects()
    {
        var path = Path.Combine(_dir, "self.md");
        File.WriteAllText(path, "v1-AAAA-content");
        var doc = new FakeDocument(path);
        _monitor.Register(doc);

        // 自己儲存：內容寫入磁碟 + OnSelfSaved 追平基線（自激防護）——唔應該誤判為外部衝突
        File.WriteAllText(path, "v2-self-BBBB-content");
        _monitor.OnSelfSaved(doc);
        _monitor.Poll(doc); // Activated 兜底照樣會跑，但基線已追平 → 零誤報
        Thread.Sleep(CheckSettle);
        Assert.That(FiredCount, Is.Zero, "自己 Save 之後嘅 Poll 唔應該誤彈");

        // 真正外部改動 → 必須偵測到
        _signal.Reset();
        File.WriteAllText(path, "v3-external-CCCC-content");
        _monitor.Poll(doc);
        var hit = _signal.Wait(WaitTimeoutMs) && FiredCount > 0;
        TestContext.Progress.WriteLine($"驗證：自存唔誤彈／外部改動 → 外部改動 ConflictDetected {(hit ? "觸發✓" : "冇觸發✗")}");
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