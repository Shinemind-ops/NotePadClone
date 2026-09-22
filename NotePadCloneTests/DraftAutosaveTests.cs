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
/// （草稿自動拯救）嘅單元測試。
///
/// 要鎖死嘅契約：
/// ・每秒節流寫入（內容冇變唔重複寫）；未命名新檔都要保；
/// ・保存成功（MarkSaved）→ 對應 draft 即刻刪走（連 Save As 之前嗰筆孤兒草稿）；
/// ・啟動掃描：有草稿就問用戶、恢復成「標題帶 •」嘅未保存文檔；拒絕＝清理；
///        已經同磁碟一致嘅殘留唔准擾用戶（直接清走）；
/// ・寫盤一律喺 UI 線程外（唔准阻塞打字）；寫盤失敗靜默（唔准拋）。
/// ・崩潰後重開嘅完整流程（殺進程嗰下冇機會收尾）＝呢度用「同一個 autosave 目錄開新窗口」模擬。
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
        _dir = Path.Combine(Path.GetTempPath(), "CC130_draft_" + Guid.NewGuid().ToString("N"));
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
            // 清理失敗唔影響結論。
        }
    }

    private string DraftFile(string key) => Path.Combine(_autosaveDir, key + ".draft");

    /// <summary>「已經存咗上磁碟」嘅文檔（IsDirty=false）——乾淨文檔嘅基準。</summary>
    private static Document NamedDoc(string path, string content = "")
    {
        var doc = new Document { Content = content };
        doc.Metadata.FilePath = path;
        doc.MarkSaved();
        return doc;
    }

    // ===================== DraftStore：落盤格式 =====================

    [Test]
    public void 草稿往返_內容逐字一致_含換行引號反斜線()
    {
        const string key = "round-trip";
        var content = "第一行\r\n第二行 \"引號\" \\反斜線\\ {大括號}\n\t製表【巢狀【巢狀】】\n結尾 😀";

        _store.Write(key, @"C:\某處\檔案.md", content, new DateTime(2026, 9, 21, 12, 0, 0, DateTimeKind.Utc));

        var entries = _store.Enumerate();
        Assert.That(entries, Has.Count.EqualTo(1));
        Assert.That(entries[0].Content, Is.EqualTo(content), "內容要逐字一致（崩潰恢復要求分毫不差）");
        Assert.That(entries[0].OriginalPath, Is.EqualTo(@"C:\某處\檔案.md"));
        Assert.That(entries[0].LastModifiedUtc, Is.EqualTo(new DateTime(2026, 9, 21, 12, 0, 0, DateTimeKind.Utc)));
    }

    [Test]
    public void 未命名用tab身分_有路徑用路徑_兩者key都穩定()
    {
        var unnamed = new Document { Content = "x" };
        var named = NamedDoc(Path.Combine(_dir, "a.md"), "x");

        var unnamedKey = DraftStore.GetKey(unnamed);
        Assert.That(unnamedKey, Does.StartWith("tab-"), "未命名新檔用分頁身分做 key");
        Assert.That(DraftStore.GetKey(unnamed), Is.EqualTo(unnamedKey), "同一個分頁嘅 key 要穩定");

        var other = new Document { Content = "y" };
        Assert.That(DraftStore.GetKey(other), Is.Not.EqualTo(unnamedKey), "唔同分頁唔可以撞 key");

        var namedKey = DraftStore.GetKey(named);
        Assert.That(namedKey, Is.EqualTo(DraftStore.GetKey(named)), "有路徑嘅用路徑做 key");
        Assert.That(namedKey, Is.Not.EqualTo(DraftStore.GetKey(NamedDoc(Path.Combine(_dir, "b.md")))));
        // 大小寫唔同嘅同一條路徑（Windows）＝同一筆草稿
        Assert.That(DraftStore.GetKey(NamedDoc(Path.Combine(_dir, "a.md").ToUpperInvariant())), Is.EqualTo(namedKey));
    }

    [Test]
    public void 壞草稿壞tmp_唔准阻住列舉_順手清走()
    {
        _store.Write("good", null, "ok", DateTime.UtcNow);
        File.WriteAllText(DraftFile("broken"), "{ 唔係合法 JSON");
        File.WriteAllText(Path.Combine(_autosaveDir, "half-written.tmp"), "寫到一半");

        var entries = _store.Enumerate();

        Assert.That(entries.Select(e => e.Key), Is.EqualTo(new[] { "good" }));
        Assert.That(File.Exists(Path.Combine(_autosaveDir, "half-written.tmp")), Is.False, "殘留 .tmp 要清走");
    }

    // ===================== 節流寫入 =====================

    [Test]
    public void 只寫髒文檔_乾淨文檔唔會產生草稿()
    {
        var svc = new DraftAutosaveService(_store, () => Array.Empty<IDocument>());
        try
        {
            var cleanPath = Path.Combine(_dir, "clean.md");
            var dirtyPath = Path.Combine(_dir, "dirty.md");
            File.WriteAllText(cleanPath, "已儲存內容");
            File.WriteAllText(dirtyPath, "已儲存內容");

            var clean = new Document(cleanPath, "已儲存內容"); // 同磁碟一致＝乾淨
            var dirty = new Document(dirtyPath, "已儲存內容");
            dirty.Content = "改過嘅內容"; // 打字之後＝髒

            Assert.That(clean.IsDirty, Is.False, "前提：呢個文檔要真係乾淨");
            Assert.That(dirty.IsDirty, Is.True, "前提：呢個文檔要真係髒");

            svc.FlushNow(new[] { clean, dirty });

            Assert.That(File.Exists(DraftFile(DraftStore.GetKey(dirty))), Is.True, "髒文檔要有草稿");
            Assert.That(File.Exists(DraftFile(DraftStore.GetKey(clean))), Is.False, "乾淨文檔唔應該有草稿");
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Test]
    public void 未命名新檔都要保_內容一樣唔重複寫()
    {
        var svc = new DraftAutosaveService(_store, () => Array.Empty<IDocument>());
        try
        {
            var doc = new Document { Content = "未命名嘅心血" };
            var key = DraftStore.GetKey(doc);

            svc.FlushNow(new[] { doc });
            var file = DraftFile(key);
            Assert.That(File.Exists(file), Is.True, "未命名新檔嘅內容都要保");
            var firstWrite = File.GetLastWriteTimeUtc(file);

            svc.FlushNow(new[] { doc });
            Assert.That(File.GetLastWriteTimeUtc(file), Is.EqualTo(firstWrite), "內容冇變＝節流略過，唔准重複寫盤");
            Assert.That(svc.HasPendingDraft(doc), Is.False, "已經落盤＝冇 pending");

            doc.Content += "再多啲";
            Assert.That(svc.HasPendingDraft(doc), Is.True, "改過之後＝有 pending");
            svc.FlushNow(new[] { doc });
            Assert.That(_store.Enumerate().Single().Content, Is.EqualTo("未命名嘅心血再多啲"));
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Test]
    public void 寫盤全部喺UI線程外_打字期間零同步IO()
    {
        var svc = new DraftAutosaveService(_store, () => Array.Empty<IDocument>());
        try
        {
            var writeThreads = new List<int>();
            svc.WriteThreadObserver = writeThreads.Add;
            var uiThread = Environment.CurrentManagedThreadId;

            var doc = new Document { Content = "打字中" };
            svc.FlushNow(new[] { doc }); // 第一次：同步路徑（將亡路徑）——呢次唔驗線程

            doc.Content += "再多啲";
            writeThreads.Clear();
            svc.FlushAsync(new[] { doc }).GetAwaiter().GetResult();

            Assert.That(writeThreads, Is.Not.Empty, "非同步 flush 應該真係有寫過");
            Assert.That(writeThreads, Has.All.Not.EqualTo(uiThread), "寫盤一定唔准喺 UI 線程做");
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Test]
    public void 寫盤失敗_靜默唔拋_下一個tick會再試()
    {
        // 指去一條「檔案」下面嘅路徑：Directory.CreateDirectory 一定失敗。
        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "我係一個檔案，唔係目錄");
        var brokenStore = new DraftStore(Path.Combine(blocker, "autosave"));
        var svc = new DraftAutosaveService(brokenStore, () => Array.Empty<IDocument>());

        try
        {
            var doc = new Document { Content = "寫唔到都要保住編輯區" };

            Assert.DoesNotThrow(() => svc.FlushNow(new[] { doc }), "寫盤失敗一定要靜默");
            Assert.DoesNotThrow(() => svc.FlushAsync(new[] { doc }).GetAwaiter().GetResult());
            Assert.That(svc.HasPendingDraft(doc), Is.True, "失敗＝仲係 pending（下一個 tick 再試）");
            Assert.That(doc.Content, Is.EqualTo("寫唔到都要保住編輯區"));
        }
        finally
        {
            svc.Dispose();
        }
    }

    // ===================== 保存成功 → 刪草稿 =====================

    [Test]
    public void 窗口層_保存成功_MarkSaved之後草稿即刻消失()
    {
        var vm = NewVm();
        try
        {
            var doc = vm.SelectedDocument;
            doc.Content = "未儲存嘅字";
            vm.FlushDirtyDraftsAsync().GetAwaiter().GetResult();
            Assert.That(File.Exists(DraftFile(DraftStore.GetKey(doc))), Is.True);

            doc.MarkSaved(); // ＝_documentService.Save() 成功之後嘅一步

            Assert.That(File.Exists(DraftFile(DraftStore.GetKey(doc))), Is.False, "保存成功＝草稿要即刻刪走");
        }
        finally
        {
            vm.DisposeAutosave();
        }
    }

    [Test]
    public void 未命名另存之後_舊嘅tab草稿同新路徑草稿一齊清()
    {
        var vm = NewVm();
        try
        {
            var doc = vm.SelectedDocument;
            doc.Content = "未命名內容";
            vm.FlushDirtyDraftsAsync().GetAwaiter().GetResult();
            var tabKey = DraftStore.GetKey(doc);
            Assert.That(File.Exists(DraftFile(tabKey)), Is.True);

            var target = Path.Combine(_dir, "saved.md");
            doc.Metadata.FilePath = target; // Save As 嘅第一步（路徑轉咗）
            doc.MarkSaved();

            Assert.That(File.Exists(DraftFile(tabKey)), Is.False, "舊 tab key 嘅孤兒草稿要清走");
            Assert.That(File.Exists(DraftFile(DraftStore.GetKey(doc))), Is.False, "新路徑 key 亦唔應該有殘留");
        }
        finally
        {
            vm.DisposeAutosave();
        }
    }

    // ===================== 啟動掃描 / 恢復 =====================

    [Test]
    public void 崩潰後重開_用戶同意_恢復成未保存文檔_標題帶點_內容分毫不差()
    {
        // ① 第一次窗口：打字 → 草稿落盤 → 「崩潰」（冇任何收尾）
        var crashed = NewVm();
        var typed = "崩潰前打嘅字\n第二行【巢狀】";
        try
        {
            crashed.SelectedDocument.Content = typed;
            crashed.FlushDirtyDraftsAsync().GetAwaiter().GetResult();
            Assert.That(_store.HasAny(), Is.True, "崩潰前草稿必須已經落盤");
        }
        finally
        {
            crashed.DisposeAutosave(); // ＝進程被 kill（冇 OnWindowClosedCleanup）
        }

        // ② 重開：同一個 autosave 目錄
        var restarted = NewVm();
        try
        {
            var prompts = 0;
            restarted.RestoreDraftsPromptOverride = _ => { prompts++; return true; };

            var restored = restarted.RestoreDraftsOnStartup();

            Assert.That(prompts, Is.EqualTo(1), "發現草稿就要問一次用戶");
            Assert.That(restored, Is.EqualTo(1));
            Assert.That(restarted.Documents, Has.Count.EqualTo(2), "原本嗰個未命名分頁＋恢復出嚟嗰個");

            var doc = restarted.SelectedDocument;
            Assert.That(doc.Content, Is.EqualTo(typed), "恢復內容要逐字一致");
            Assert.That(doc.IsDirty, Is.True, "恢復出嚟嘅係未保存文檔");
            Assert.That(doc.DisplayName, Does.EndWith(" •"), "標題要帶 •");
        }
        finally
        {
            restarted.DisposeAutosave();
        }
    }

    [Test]
    public void 啟動恢復_有原路徑嘅_標題用原檔名()
    {
        var original = Path.Combine(_dir, "有路徑嘅檔.md");
        File.WriteAllText(original, "磁碟上嘅舊內容");
        _store.Write(DraftStore.GetKey(NamedDoc(original)), original, "未儲存嘅新內容", DateTime.UtcNow);

        var vm = NewVm();
        try
        {
            vm.RestoreDraftsPromptOverride = _ => true;
            Assert.That(vm.RestoreDraftsOnStartup(), Is.EqualTo(1));

            var doc = vm.SelectedDocument;
            Assert.That(doc.Metadata.FilePath, Is.EqualTo(original));
            Assert.That(doc.Metadata.Title, Is.EqualTo("有路徑嘅檔.md"));
            Assert.That(doc.Content, Is.EqualTo("未儲存嘅新內容"));
            Assert.That(doc.DisplayName, Does.EndWith(" •"));
        }
        finally
        {
            vm.DisposeAutosave();
        }
    }

    [Test]
    public void 啟動恢復_用戶拒絕_清走草稿_唔加任何分頁()
    {
        _store.Write("tab-x", null, "唔要嘅內容", DateTime.UtcNow);

        var vm = NewVm();
        try
        {
            var before = vm.Documents.Count;
            vm.RestoreDraftsPromptOverride = _ => false;

            Assert.That(vm.RestoreDraftsOnStartup(), Is.Zero);
            Assert.That(vm.Documents, Has.Count.EqualTo(before), "拒絕恢復＝一個分頁都唔准加");
            Assert.That(_store.HasAny(), Is.False, "用戶拒絕先清理");
        }
        finally
        {
            vm.DisposeAutosave();
        }
    }

    [Test]
    public void 啟動掃描_同磁碟一致嘅殘留唔問用戶_直接清走()
    {
        var original = Path.Combine(_dir, "已經存好.md");
        File.WriteAllText(original, "同草稿一樣嘅內容");
        _store.Write(DraftStore.GetKey(NamedDoc(original)), original, "同草稿一樣嘅內容", DateTime.UtcNow);
        _store.Write("tab-empty", null, string.Empty, DateTime.UtcNow); // 空白草稿冇嘢好恢復

        var vm = NewVm();
        try
        {
            var asked = 0;
            vm.RestoreDraftsPromptOverride = _ => { asked++; return true; };

            Assert.That(vm.RestoreDraftsOnStartup(), Is.Zero);
            Assert.That(asked, Is.Zero, "冇未儲存嘅內容就唔准擾用戶");
            Assert.That(_store.HasAny(), Is.False, "過期殘留直接清走");
        }
        finally
        {
            vm.DisposeAutosave();
        }
    }

    [Test]
    public void 正常關窗收尾_草稿清走_下次開機唔會誤報()
    {
        var vm = NewVm();
        try
        {
            vm.SelectedDocument.Content = "打咗但係用戶閂窗時揀咗唔儲存";
            vm.FlushDirtyDraftsAsync().GetAwaiter().GetResult();
            Assert.That(_store.HasAny(), Is.True);

            vm.OnWindowClosedCleanup(); // 用戶逐個文件確認完之後嘅收尾

            Assert.That(_store.HasAny(), Is.False, "正常閂窗＝草稿唔再需要");
        }
        finally
        {
            vm.DisposeAutosave();
        }
    }

    [Test]
    public void 分頁被丟棄_對應草稿即刻清走()
    {
        var vm = NewVm();
        try
        {
            var path = Path.Combine(_dir, "tab2.txt");
            File.WriteAllText(path, "原本內容");
            vm.OpenFileFromExplorer(path);
            var doc = vm.SelectedDocument;
            doc.Content = "改過";
            vm.FlushDirtyDraftsAsync().GetAwaiter().GetResult();
            Assert.That(File.Exists(DraftFile(DraftStore.GetKey(doc))), Is.True);

            vm.ConfirmDiscardOverride = _ => true; // 用戶確認丟棄
            vm.CloseTabCommand.Execute(doc);

            Assert.That(vm.Documents.Contains(doc), Is.False);
            Assert.That(File.Exists(DraftFile(DraftStore.GetKey(doc))), Is.False, "丟棄＝草稿都唔應該留");
        }
        finally
        {
            vm.DisposeAutosave();
        }
    }

    // ===================== 工具 =====================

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