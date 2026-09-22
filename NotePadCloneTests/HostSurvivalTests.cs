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
/// （宿主存活兜底）嘅單元測試。
///
/// 背景：用戶實測「打字凍幾秒，凍結期間再點一下窗口＝窗口成個消失，未儲存嘅字全失」。
/// 呢度鎖死三件事：
/// ・三層兜底：UI 線程／非 UI 線程／無人 await 嘅任務，全部都要有 handler；非致命一律
///        「標記已處理繼續活」——絕對唔准為咗一個渲染／綁定異常就殺死成個窗口；
/// ・         唯一准退出嘅情況（編輯區數據本身不可救）都要先強制 flush 草稿（死之前把字救返嚟）；
/// ・記錄機制自身唔准拋：寫唔入 log（目錄唯讀／路徑被鎖／磁碟滿）都要靜默，核心功能不受影響。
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
        _dir = Path.Combine(Path.GetTempPath(), "CC130_host_" + Guid.NewGuid().ToString("N"));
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
            // 臨時目錄清理失敗唔影響測試結論。
        }
    }

    // ===================== ErrorLog：記錄出口 =====================

    [Test]
    public void 記錄異常_寫入errorslog_唔拋()
    {
        var boom = new InvalidOperationException("宿主兜底測試");

        Assert.DoesNotThrow(() => ErrorLog.Append(boom));

        Assert.That(File.Exists(ErrorLog.Path), Is.True);
        var text = File.ReadAllText(ErrorLog.Path);
        Assert.That(text, Does.Contain("宿主兜底測試"));
        Assert.That(text, Does.Contain("InvalidOperationException"));
        Assert.That(ErrorLog.LastWriteSucceeded, Is.True);
    }

    [Test]
    public void 記錄機制自己爆_都要靜默_唔影響主流程()
    {
        // 指去一條「檔案」下面嘅路徑：Directory.CreateDirectory 一定失敗。
        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "我係一個檔案，唔係目錄");
        ErrorLog.Path = Path.Combine(blocker, "errors.log");

        Assert.DoesNotThrow(() => ErrorLog.Append(new Exception("寫唔到 log")), "記錄機制唔准為咗記錄錯誤而再製造錯誤");
        Assert.That(ErrorLog.LastWriteSucceeded, Is.False);
        Assert.DoesNotThrow(() => ErrorLog.Report(new Exception("寫唔到 log 又要上報")));
    }

    [Test]
    public void Report_記錄之外仲要上報一次_上報機制自己爆都唔准連累主流程()
    {
        var reported = new List<Exception>();
        var receiverThrows = false;
        void Handler(Exception ex)
        {
            reported.Add(ex);
            if (receiverThrows)
                throw new InvalidOperationException("接收者爆咗");
        }

        ErrorLog.Reported += Handler;
        try
        {
            var boom = new InvalidOperationException("非致命");
            ErrorLog.Report(boom);

            Assert.That(reported, Has.Count.EqualTo(1), "上報機制要有一次通知（App 收到負責彈非致命提示）");
            Assert.That(reported[0], Is.SameAs(boom));
            Assert.That(File.ReadAllText(ErrorLog.Path), Does.Contain("非致命"));

            // 上報接收者自己拋：唔准傳染返 Report 嘅調用方，記錄都要照樣寫落去。
            receiverThrows = true;
            Assert.DoesNotThrow(() => ErrorLog.Report(new Exception("照樣要活")));
            Assert.That(reported, Has.Count.EqualTo(2));
            Assert.That(File.ReadAllText(ErrorLog.Path), Does.Contain("照樣要活"));
        }
        finally
        {
            ErrorLog.Reported -= Handler;
        }
    }

    [Test]
    public void 異常分類_只有編輯區數據本身不可救先准退出()
    {
        Assert.That(ErrorLog.IsUnrecoverable(new InvalidOperationException()), Is.False, "渲染／綁定類異常＝降級繼續活");
        Assert.That(ErrorLog.IsUnrecoverable(new OutOfMemoryException()), Is.True);
        Assert.That(ErrorLog.IsUnrecoverable(new AccessViolationException()), Is.True);
    }

    // ===================== 退出前一定要救字 =====================

    [Test]
    public void 進程將亡_強制flush所有活躍窗口嘅草稿_死之前把字救返嚟()
    {
        var autosaveDir = Path.Combine(_dir, "autosave");
        var store = new DraftStore(autosaveDir);
        var doc = new Document { Content = "崩潰前打嘅最後一句【巢狀】" };
        var svc = new DraftAutosaveService(store, () => new IDocument[] { doc });

        try
        {
            Assert.That(svc.HasPendingDraft(doc), Is.True);

            // ＝App.OnAppDomainUnhandledException 行嘅嗰一步（進程跟住就會收皮，冇第二次機會）
            Assert.DoesNotThrow(DraftAutosaveService.FlushAllNow);

            var file = Path.Combine(autosaveDir, DraftStore.GetKey(doc) + ".draft");
            Assert.That(File.Exists(file), Is.True, "致命異常路徑都要留低草稿");
            Assert.That(store.Enumerate().Single().Content, Is.EqualTo("崩潰前打嘅最後一句【巢狀】"));
            Assert.That(svc.HasPendingDraft(doc), Is.False, "flush 之後＝已經落盤");
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Test]
    public void 逐個服務flush_一個爆唔准連累其他窗口嘅草稿()
    {
        var deadStore = new DraftStore(BrokenDirectory());
        var liveStore = new DraftStore(Path.Combine(_dir, "autosave2"));

        var deadSvc = new DraftAutosaveService(deadStore, () => Array.Empty<IDocument>());
        var doc = new Document { Content = "第二個窗口嘅心血" };
        var liveSvc = new DraftAutosaveService(liveStore, () => new IDocument[] { doc });

        try
        {
            deadSvc.FlushNow(new[] { new Document { Content = "寫唔到嘅窗" } }); // 令佢記住一個寫唔到嘅目標

            Assert.DoesNotThrow(DraftAutosaveService.FlushAllNow);
            Assert.That(File.Exists(Path.Combine(_dir, "autosave2", DraftStore.GetKey(doc) + ".draft")), Is.True,
                "一個窗口 flush 失敗，唔准連累另一個窗口嘅草稿");
        }
        finally
        {
            deadSvc.Dispose();
            liveSvc.Dispose();
        }
    }

    // ===================== 三層兜底：源碼靜態鎖 =====================

    /// <summary>
    /// App.xaml.cs 一定要註冊齊三層兜底，而且非致命路徑一定要 e.Handled = true（＝繼續活）。
    /// 呢個就係「再點一下，窗口成個消失」嗰條紅線——任何一層缺失，一條異常就可以殺死成個進程。
    /// </summary>
    [Test]
    public void App源碼_三層兜底齊全_非致命一律繼續活()
    {
        var path = Path.Combine(RepoRoot(), "NotePadClone", "App.xaml.cs");
        Assert.That(File.Exists(path), Is.True, $"搵唔到 {path}");
        var source = File.ReadAllText(path);

        Assert.That(source, Does.Contain("DispatcherUnhandledException +="), "① UI 線程兜底唔見咗");
        Assert.That(source, Does.Contain("AppDomain.CurrentDomain.UnhandledException +="), "② 非 UI 線程兜底唔見咗");
        Assert.That(source, Does.Contain("TaskScheduler.UnobservedTaskException +="), "③ 無人 await 嘅任務兜底唔見咗");
        Assert.That(source, Does.Contain("e.Handled = true"), "非致命異常一定要標記已處理（繼續活），唔准默認殺進程");
        Assert.That(source, Does.Contain("e.SetObserved()"), "背景任務異常要 SetObserved，唔准留返畀 GC 引爆進程");
        Assert.That(source, Does.Contain("FlushAllNow()"), "致命路徑（唯一准退出嘅情況）退出前要強制 flush 草稿");
    }

    private string BrokenDirectory()
    {
        var blocker = Path.Combine(_dir, "blocker2");
        File.WriteAllText(blocker, "檔案");
        return Path.Combine(blocker, "autosave");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "NotePadClone.sln")))
            dir = dir.Parent;

        Assert.That(dir, Is.Not.Null, "搵唔到 NotePadClone.sln——源碼靜態鎖要靠源碼樹");
        return dir!.FullName;
    }
}