using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Documents;
using System.Windows.Threading;

using NUnit.Framework;

using NotePadClone.DocumentModel;
using NotePadClone.Services;

namespace NotePadCloneTests;

/// <summary>
/// （渲染防抖）＋ （渲染異常降級）嘅單元測試。
///
/// 背景：v1.6.2 嘅 Content setter 每敲一個鍵就同步全量重解析重渲染整個 Markdown 預覽
/// （Document.cs `if (IsMarkdown &amp;&amp; _previewDocument is not null) RefreshPreview();`），
/// 文件愈長每鍵愈慢＝用戶實測「動不動卡幾秒」。呢度鎖死：
/// ・打字期間零渲染（只排 400ms 防抖）；
/// ・停筆 400ms 先渲染一次，期間再打會重新倒數（合併，唔排隊）；
/// ・渲染一律行非同步分批管道（Document 源碼唔准再出現同步全量 Render 呼叫）；
/// ・冇 Application（單測／無窗口環境）都唔准 NRE；
/// ・渲染異常＝清預覽、寫 errors.log、編輯區內容一分不少、唔准拋出去。
/// </summary>
[TestFixture]
[Apartment(ApartmentState.STA)]
public class DocumentPreviewDebounceTests
{
    private string _dir = null!;
    private string _originalLogPath = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "CC130_debounce_" + Guid.NewGuid().ToString("N"));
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

    /// <summary>真喺硬碟開一個 .md 檔（DocumentMetadata 會去讀檔案大細，唔存在會拋）。</summary>
    private string TempMd(string name = "note.md")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, string.Empty);
        return path;
    }

    /// <summary>假渲染管道：只數次數，唔真起 FlowDocument（唔會 attach 預覽）。</summary>
    private static Func<FlowDocument, string, Action<double>, CancellationToken, Task> Counting(
        List<string> rendered, Action<int>? onCall = null)
        => (_, content, _, _) =>
        {
            rendered.Add(content);
            onCall?.Invoke(rendered.Count);
            return Task.CompletedTask;
        };

    // ===================== 防抖 =====================

    [Test]
    public void 連打五十個鍵_一次都唔准渲染_停筆之後合併成一輪()
    {
        var rendered = new List<string>();
        var doc = new Document { RenderPipelineOverride = Counting(rendered) };

        doc.Metadata.FilePath = TempMd(); // .md → 首輪渲染（UpdateMarkdownState）
        Assert.That(rendered.Count, Is.EqualTo(1), "變成 .md 之後應該起一次渲染");

        var delays = new List<TimeSpan>();
        var pending = new List<Action>();
        doc.DebounceScheduler = (delay, action) =>
        {
            delays.Add(delay);
            pending.Add(action);
        };

        for (var i = 0; i < 50; i++)
            doc.Content += "字";

        Assert.That(rendered.Count, Is.EqualTo(1), "打字期間一個鍵都唔准觸發渲染（v1.6.2 就係每鍵都渲染）");
        Assert.That(delays, Is.Not.Empty, "每次輸入都應該排一次防抖");
        Assert.That(delays, Has.All.EqualTo(TimeSpan.FromMilliseconds(Document.PreviewDebounceMs)),
            $"防抖時長必須係 {Document.PreviewDebounceMs}ms");
        Assert.That(delays, Has.Count.EqualTo(50), "50 次輸入 → 50 次重排（真計時器之下會互相覆蓋＝合併）");

        pending[^1](); // 停筆：防抖 fire

        Assert.That(rendered.Count, Is.EqualTo(2), "停筆之後只渲染一次——50 個鍵合併成一輪，唔會排隊");
        Assert.That(rendered[^1], Is.EqualTo(doc.Content), "渲染用嘅一定係最新內容");
    }

    [Test]
    public void 真計時器_未夠四百毫秒唔渲染_打斷會重新倒數()
    {
        var rendered = new List<string>();
        var doc = new Document { RenderPipelineOverride = Counting(rendered) };
        doc.Metadata.FilePath = TempMd();
        Assert.That(rendered.Count, Is.EqualTo(1));

        doc.Content += "x"; // 排防抖
        Pump(TimeSpan.FromMilliseconds(220));
        Assert.That(rendered.Count, Is.EqualTo(1), "未夠 400ms 唔准渲染");

        doc.Content += "y"; // 打斷 → 重新倒數
        Pump(TimeSpan.FromMilliseconds(220));
        Assert.That(rendered.Count, Is.EqualTo(1), "打斷之後重新倒數，仍然未夠鐘");

        Pump(TimeSpan.FromMilliseconds(400));
        Assert.That(rendered.Count, Is.EqualTo(2), "停筆夠 400ms 就渲染（合併成一輪）");
    }

    /// <summary>未命名新檔（非 .md、未畫過預覽）打字完全唔應該排渲染。</summary>
    [Test]
    public void 未命名新檔打字_完全唔排渲染()
    {
        var doc = new Document();
        var scheduled = 0;
        var rendered = new List<string>();
        doc.DebounceScheduler = (_, _) => scheduled++;
        doc.RenderPipelineOverride = Counting(rendered);

        doc.Content = "我打咗好多字";
        doc.Content += "再多啲";

        Assert.That(scheduled, Is.Zero, "未命名／非 MD 文檔冇即時預覽需要");
        Assert.That(rendered, Is.Empty);
    }

    [Test]
    public void 打字期間唔會寫Content以外嘅嘢_dirty同顯示名照更新()
    {
        var doc = new Document { RenderPipelineOverride = Counting(new List<string>()) };
        doc.Metadata.FilePath = TempMd();

        doc.Content = "字";
        Assert.That(doc.IsDirty, Is.True);
        Assert.That(doc.DisplayName, Does.EndWith(" •"), "標題要帶 •");
    }

    // ===================== 同步路徑必須消失 + 渲染中斷 =====================

    /// <summary>
    /// 源碼靜態鎖（同倉庫既有嘅 XAML 靜態鎖同一路數）：Document.cs 唔准再出現同步全量
    /// <c>MarkdownToFlowDocument.Render(</c> 呼叫——嗰個就係「小檔同步構建」凍 UI 嘅入口。
    /// </summary>
    [Test]
    public void Document源碼_唔准再同步全量渲染()
    {
        var path = Path.Combine(RepoRoot(), "NotePadClone", "DocumentModel", "Document.cs");
        Assert.That(File.Exists(path), Is.True, $"搵唔到 {path}");

        var lines = File.ReadAllLines(path)
            .Select((line, i) => (Text: line, Number: i + 1))
            .Where(l => l.Text.Contains("MarkdownToFlowDocument.Render(", StringComparison.Ordinal))
            .ToList();

        Assert.That(lines, Is.Empty,
            "Document.cs 唔准再呼叫同步 Render()（剁走同步小檔路徑）；" +
            string.Join(" / ", lines.Select(l => $"L{l.Number}: {l.Text.Trim()}")));
    }

    [Test]
    public void 渲染進行中再打字_即刻取消當前嗰輪()
    {
        CancellationToken? inFlight = null;
        var doc = new Document
        {
            RenderPipelineOverride = async (_, _, _, ct) =>
            {
                inFlight = ct;
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            },
        };

        doc.Metadata.FilePath = TempMd();
        Assert.That(inFlight.HasValue, Is.True, "應該已經起咗一輪渲染");
        Assert.That(inFlight!.Value.IsCancellationRequested, Is.False);

        doc.Content = "打咗新字"; // 渲染中嘅新輸入 → 舊嗰輪過時，即刻取消

        Assert.That(inFlight.Value.IsCancellationRequested, Is.True,
            "渲染進行中嘅新輸入要即刻取消當前渲染（唔准燒 CPU 完成過時嘅內容）");
    }

    // ===================== 渲染異常降級 =====================

    [Test]
    public void 渲染異常_清預覽_寫errorslog_通知非致命_編輯區保住_唔拋出()
    {
        var reported = new List<Exception>();
        void Handler(Exception ex) => reported.Add(ex);
        ErrorLog.Reported += Handler;

        try
        {
            var doc = new Document { Content = "呢啲字一分都不能少" };
            doc.RenderPipelineOverride = (_, _, _, _) => throw new InvalidOperationException("注入渲染異常");

            Assert.DoesNotThrow(() => doc.Metadata.FilePath = TempMd("boom.md"),
                "渲染異常唔准逃出去（逃出去＝UI 線程兜底／更壞＝窗口消失）");

            Assert.That(doc.PreviewDocument, Is.Null, "渲染類異常降級＝清預覽（唔留半成品）");
            Assert.That(doc.Content, Is.EqualTo("呢啲字一分都不能少"), "編輯區內容絕對唔准受影響");
            Assert.That(doc.IsRenderBusy, Is.False, "降級之後唔准卡住 busy 旗（否則瀏覽開關會鎖死）");

            Assert.That(File.Exists(ErrorLog.Path), Is.True, "errors.log 一定要有記錄");
            Assert.That(File.ReadAllText(ErrorLog.Path), Does.Contain("注入渲染異常"));
            Assert.That(reported, Has.Count.EqualTo(1), "要有一次非致命通知（App 收到負責彈提示）");
        }
        finally
        {
            ErrorLog.Reported -= Handler;
        }
    }

    [Test]
    public void 真渲染管道_無Application都畫到預覽_唔NRE()
    {
        var doc = new Document { Content = "# 標題\n\n段落【巢狀】內容\n\n| A | B |\n|---|---|\n| 1 | 2 |" };
        doc.Metadata.FilePath = TempMd("real.md");

        Assert.That(doc.PreviewDocument, Is.Not.Null, "冇 Application 嘅環境（單測）都要行到管道");
        Assert.That(doc.IsRenderBusy, Is.False);
    }

    // ===================== 病態輸入唔准爆棧／唔准拖死 =====================

    [Test]
    public void 病態marker湯_渲染唔爆棧_唔拋出()
    {
        var soup = new string('*', 2000) + new string('_', 2000) + "[a](b" + new string('`', 500)
                    + "【巢狀【巢狀【巢狀】】】" + new string('\\', 500) + new string('|', 500);

        Assert.DoesNotThrow(() => MarkdownToFlowDocument.Render(soup));
        Assert.DoesNotThrow(() => MarkdownToFlowDocument.Render(soup + "\n\n" + soup));
    }

    // ===================== 工具 =====================

    /// <summary>跑 message pump 一段時間（真 DispatcherTimer 要有 pump 先 fire）。</summary>
    private static void Pump(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var stopper = new DispatcherTimer(duration, DispatcherPriority.Background, (_, _) => frame.Continue = false,
            Dispatcher.CurrentDispatcher);
        stopper.Start();
        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            stopper.Stop();
        }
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