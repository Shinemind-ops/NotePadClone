using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Xml.Linq;

using NUnit.Framework;

using NotePadClone.Services;
using NotePadClone.ViewModels;

namespace NotePadCloneTests;

/// <summary>
/// v1.6 兩項改版嘅邏輯測試。
///
/// —— 分頁欄最右端 [+]：複用 OpenNewTabCommand（Documents.Count +1、選中未命名新檔、唔開新視窗），
///        ＋一條 XAML 靜態鎖（按鈕存在、綁啱命令、用 MinWidth 唔用固定 Width）；
///        靜態鎖加碼：鎖實「疊加層」結構（同格／ZIndex／右上對齊）＋禁止 Width=Auto 獨立欄。
/// —— 路徑條「前往」就地載入：未命名分頁被新檔喺同一個 index 頂替（總數不變）；
///        有未儲存內容要先問過用戶；其他入口（側欄／檔案瀏覽器／啟動參數）行為完全不變。
///
/// 兩個測試接縫（NavigateErrorSink／ConfirmDiscardOverride）預設都係 null ＝ 正式路徑
/// 完全唔變（照樣用原生 MessageBox）；呢度注入只係為咗避免模態框卡死測試。
/// </summary>
[TestFixture]
[Apartment(ApartmentState.STA)]
public class MainWindowVmTests
{
    private sealed class StubWindowService : IWindowService
    {
        public int OpenNewWindowCount { get; private set; }

        public void OpenNewWindow<T>() where T : Window => OpenNewWindowCount++;
        public void Minimize(Window window) { }
        public void Maximize(Window window) { }
        public void Restore(Window window) { }
        public void SubscribeToWindowEvents(Window window) { }
        public void SwitchWindowTheme(Window window) { }
    }

    private string _dir = null!;
    private StubWindowService _windowService = null!;
    private MainWindowVm _vm = null!;
    private DraftStore _store = null!;
    private readonly List<string> _errors = new();

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "CC123_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _errors.Clear();

        _windowService = new StubWindowService();
        // SettingsService 用 internal ctor 指去臨時檔——唔會污染真 %LOCALAPPDATA%\NotePadClone\settings.json。
        var settings = new SettingsService(Path.Combine(_dir, "settings.json"));
        // DraftStore 一樣指去臨時目錄——唔會污染真 %LOCALAPPDATA%\NotePadClone\autosave。
        _store = new DraftStore(Path.Combine(_dir, "autosave"));
        _vm = new MainWindowVm(_windowService, new DocumentService(), settings, _store);
        _vm.NavigateErrorSink = _errors.Add;
    }

    [TearDown]
    public void TearDown()
    {
        _vm?.DisposeAutosave();
        _vm?.DisposeConflictMonitor();
        if (_dir is not null && Directory.Exists(_dir))
        {
            try { Directory.Delete(_dir, true); }
            catch { /* 臨時目錄清理唔使理 */ }
        }
    }

    private string NewFile(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    // ===================== 分頁欄最右端 [+] =====================

    /// <summary>主測試：點 [+]（＝OpenNewTabCommand）→ 分頁 +1、聚焦未命名新檔、唔開新視窗。</summary>
    [Test]
    public void R1_加號開新分頁_Count加一_選中未命名新檔_唔開新視窗()
    {
        var before = _vm.Documents.Count; // 視窗開機時已經有一個「未命名」分頁
        var previous = _vm.SelectedDocument;

        _vm.OpenNewTabCommand.Execute(null);

        Assert.That(_vm.Documents.Count, Is.EqualTo(before + 1), "點 [+] 之後分頁總數要 +1");
        Assert.That(_vm.SelectedDocument, Is.Not.Null, "新分頁要即刻聚焦");
        Assert.That(_vm.SelectedDocument, Is.Not.SameAs(previous), "聚焦嘅要係新開嗰個分頁");
        Assert.That(_vm.Documents.Last(), Is.SameAs(_vm.SelectedDocument), "新分頁排喺最後（同 Ctrl+N 一致）");
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.Null, "新分頁係未命名新檔（無路徑）");
        Assert.That(_vm.SelectedDocument.IsDirty, Is.False, "新分頁應該乾淨");
        Assert.That(_windowService.OpenNewWindowCount, Is.Zero, "唔准開新視窗——只喺同一個視窗內加分頁");
    }

    /// <summary>已命名分頁下點 [+]：同樣係「加一個未命名新檔」，唔會頂替當前分頁。</summary>
    [Test]
    public void R1_已命名分頁下點加號_照樣新增未命名分頁()
    {
        var path = NewFile("a.txt", "AAA");
        _vm.PathBarText = path;
        _vm.NavigateToPath();
        var named = _vm.SelectedDocument;
        Assert.That(named.Metadata.FilePath, Is.EqualTo(path));

        _vm.OpenNewTabCommand.Execute(null);

        Assert.That(_vm.Documents.Count, Is.EqualTo(2));
        Assert.That(_vm.Documents.Contains(named), Is.True, "原本已命名嘅分頁要原封不動保留");
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.Null);
        Assert.That(_windowService.OpenNewWindowCount, Is.Zero);
    }

    /// <summary>
    /// XAML 靜態鎖：確認分頁欄右端真有粒 [+] 掣、綁住 OpenNewTabCommand、
    /// 而且係用 MinWidth + Padding（唔係固定 Width）——保證任何字體縮放／DPI 下都唔會被截斷。
    ///
    /// 收緊：功能語義不變，但結構一定要係「疊加層」——[+] 同 TabControl 同一個 Grid 單元格、
    /// ZIndex 疊上去、靠右上角對齊；並且唔准再出現「分頁 *／[+] Auto」兩欄結構。
    /// 根因：[+] 獨佔一欄（Width=Auto）＝嗰一欄由視窗最頂佔到最底，白咗一條全高橫向空間。
    /// </summary>
    [Test]
    public void R1_XAML_分頁欄右端有加號按鈕_綁住OpenNewTabCommand_用MinWidth()
    {
        var xamlPath = Path.Combine(RepoRoot(), "NotePadClone", "MainWindow.xaml");
        Assert.That(File.Exists(xamlPath), Is.True, $"搵唔到 {xamlPath}");

        var doc = XDocument.Load(xamlPath);
        var button = doc.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "Button"
                                 && (string?)e.Attribute("AutomationProperties.AutomationId") == "AddTabButton");

        Assert.That(button, Is.Not.Null, "分頁欄右端應該有一粒 AutomationId=AddTabButton 嘅 [+] 按鈕");
        Assert.That((string?)button!.Attribute("Command"), Is.EqualTo("{Binding OpenNewTabCommand}"),
            "要複用現有 OpenNewTabCommand——唔准自己另寫開新分頁邏輯");
        Assert.That(button.Attribute("MinWidth"), Is.Not.Null, "要用 MinWidth 撐闊度");
        Assert.That(button.Attribute("Width"), Is.Null, "唔准用固定 Width——會令內容被截斷");
        Assert.That(button.Attribute("Padding"), Is.Not.Null, "要用 Padding 預留內距");

        // ---- 疊加層結構鎖 ----
        var xName = XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");
        var tabControl = doc.Descendants().FirstOrDefault(e => (string?)e.Attribute(xName) == "EditorTabControl");
        Assert.That(tabControl, Is.Not.Null, "應該搵到 EditorTabControl");

        Assert.That((string?)button.Attribute("Grid.Column"), Is.EqualTo((string?)tabControl!.Attribute("Grid.Column")),
            "[+] 要同 TabControl 同一個 Grid 欄（＝疊加），唔准自己獨佔一欄");
        Assert.That((string?)button.Attribute("Grid.Row"), Is.EqualTo((string?)tabControl.Attribute("Grid.Row")),
            "[+] 要同 TabControl 同一個 Grid 列（＝疊加）");
        Assert.That((string?)button.Attribute("Panel.ZIndex"), Is.EqualTo("1"),
            "[+] 要疊喺 TabControl 之上（ZIndex）先收得到點擊");
        Assert.That((string?)button.Attribute("HorizontalAlignment"), Is.EqualTo("Right"),
            "[+] 要貼住分頁條右端");
        Assert.That((string?)button.Attribute("VerticalAlignment"), Is.EqualTo("Top"), "要貼住分頁條嗰一行");

        // 白欄嘅根源：一個 Grid 特登為 [+] 開咗 Width=Auto 嘅獨立欄——嗰條欄淨係得粒 [+]，
        // 高度卻係整個 Grid（＝視窗最頂到最底）。呢個結構唔准再出現。
        var autoColumnHostingAddButton = doc.Descendants()
            .Where(e => e.Name.LocalName == "Grid")
            .Where(g => (g.Element("Grid.ColumnDefinitions")?.Elements("ColumnDefinition")
                         ?? Enumerable.Empty<XElement>()).Any(c => (string?)c.Attribute("Width") == "Auto")
                        && g.Descendants().Any(d => d.Name.LocalName == "Button"
                                                    && (string?)d.Attribute("AutomationProperties.AutomationId") == "AddTabButton"))
            .ToList();
        Assert.That(autoColumnHostingAddButton, Is.Empty,
            "唔准再為 [+] 開 Width=Auto 嘅獨立欄——[+] 要疊加喺分頁條右端（零空間成本）");
    }

    /// <summary>
    /// 排版紅線自查（一齊鎖）：路徑條同側欄嘅按鈕一律「MinWidth/Padding、冇固定 Width」，
    /// 特別係同警告窗長標籤按鈕同源嘅做法。
    /// </summary>
    [Test]
    public void R1_XAML_冇任何按鈕用固定Width_以免文字被截斷()
    {
        var xamlPath = Path.Combine(RepoRoot(), "NotePadClone", "MainWindow.xaml");
        var offenders = XDocument.Load(xamlPath).Descendants()
            .Where(e => e.Name.LocalName == "Button" && e.Attribute("Width") is not null)
            .Select(e => (string?)e.Attribute("AutomationProperties.AutomationId") ?? e.ToString())
            .ToList();

        Assert.That(offenders, Is.Empty, "MainWindow 內唔應該有固定 Width 嘅按鈕（排版紅線）");
    }

    // ===================== 路徑條「前往」就地載入 =====================

    /// <summary>①未命名空分頁 + 有效路徑 → 就地載入：分頁總數不變、SelectedDocument 就係嗰個檔。</summary>
    [Test]
    public void R2_未命名空分頁_前往有效路徑_就地載入_分頁總數不變()
    {
        var path = NewFile("target.txt", "檔案內容 ABC");
        var blank = _vm.SelectedDocument;
        Assert.That(_vm.Documents.Count, Is.EqualTo(1));
        Assert.That(blank.Metadata.FilePath, Is.Null);

        _vm.PathBarText = path;
        _vm.NavigateToPath();

        Assert.That(_vm.Documents.Count, Is.EqualTo(1), "就地載入：分頁總數一定要不變");
        Assert.That(_vm.Documents.Contains(blank), Is.False, "舊空白分頁要被頂替走");
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.EqualTo(path));
        Assert.That(_vm.SelectedDocument.Content, Is.EqualTo("檔案內容 ABC"));
        Assert.That(_vm.SelectedDocument.IsDirty, Is.False);
        Assert.That(_errors, Is.Empty, "有效路徑唔應該報錯");

        // 載入成功之後路徑條行為同以往一樣：未命名輸入清空、已命名 → 顯示真路徑＋按鈕變「複製」
        Assert.That(_vm.PathBarText, Is.EqualTo(path));
        Assert.That(_vm.IsPathBarReadOnly, Is.True);
        Assert.That(_vm.PathBarActionButtonText, Is.EqualTo("複製"));
        Assert.That(_vm.PathBarHint, Is.Null);
    }

    /// <summary>就地載入嘅新檔要落喺舊空白分頁原本嗰個 index（唔會跳到最尾、亦唔會多一格）。</summary>
    [Test]
    public void R2_就地載入_新檔落喺舊空白分頁同一個index()
    {
        var path = NewFile("mid.md", "# 標題");
        _vm.OpenNewTabCommand.Execute(null); // [未命名0, 未命名1(選中)]
        var index = _vm.Documents.IndexOf(_vm.SelectedDocument);
        Assert.That(index, Is.EqualTo(1));

        _vm.PathBarText = path;
        _vm.NavigateToPath();

        Assert.That(_vm.Documents.Count, Is.EqualTo(2), "淨數量不變");
        Assert.That(_vm.Documents[index].Metadata.FilePath, Is.EqualTo(path), "新檔要落喺同一個 index");
        Assert.That(_vm.SelectedDocument, Is.SameAs(_vm.Documents[index]));
        Assert.That(_vm.Documents[0].Metadata.FilePath, Is.Null, "另一格未命名分頁唔受影響");
    }

    /// <summary>②未命名但唔空 + 用戶按「取消」→ 中止，唔載入，分頁狀態完全不變。</summary>
    [Test]
    public void R2_未命名有內容_用戶取消確認_唔載入_分頁完全不變()
    {
        var path = NewFile("target.txt", "新檔內容");
        var blank = _vm.SelectedDocument;
        blank.Content = "我打咗嘅字"; // 非空 → IsDirty

        var asked = 0;
        _vm.ConfirmDiscardOverride = _ => { asked++; return false; }; // 模擬「取消」

        _vm.PathBarText = path;
        _vm.NavigateToPath();

        Assert.That(asked, Is.EqualTo(1), "有未儲存內容就一定要先問過用戶");
        Assert.That(_vm.Documents.Count, Is.EqualTo(1));
        Assert.That(_vm.SelectedDocument, Is.SameAs(blank), "取消 → 仍然係原本嗰個分頁");
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.Null, "取消 → 唔可以載入");
        Assert.That(_vm.SelectedDocument.Content, Is.EqualTo("我打咗嘅字"), "取消 → 內容原封不動");
    }

    /// <summary>②未命名但唔空 + 用戶確認丟棄 → 照樣就地載入。</summary>
    [Test]
    public void R2_未命名有內容_用戶確認丟棄_就地載入()
    {
        var path = NewFile("target.txt", "新檔內容");
        var blank = _vm.SelectedDocument;
        blank.Content = "唔要嘅字";

        var asked = 0;
        _vm.ConfirmDiscardOverride = _ => { asked++; return true; }; // 模擬「不儲存」

        _vm.PathBarText = path;
        _vm.NavigateToPath();

        Assert.That(asked, Is.EqualTo(1));
        Assert.That(_vm.Documents.Count, Is.EqualTo(1), "確認丟棄 → 就地載入，總數照樣不變");
        Assert.That(_vm.Documents.Contains(blank), Is.False);
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.EqualTo(path));
        Assert.That(_vm.SelectedDocument.Content, Is.EqualTo("新檔內容"));
    }

    /// <summary>未命名但係空嘅（無嘢好丟）→ 唔應該彈確認，直接就地載入。</summary>
    [Test]
    public void R2_未命名空白分頁_唔會觸發確認()
    {
        var path = NewFile("target.txt", "x");
        var asked = 0;
        _vm.ConfirmDiscardOverride = _ => { asked++; return false; };

        _vm.PathBarText = path;
        _vm.NavigateToPath();

        Assert.That(asked, Is.Zero, "空白分頁冇未儲存內容，唔應該問");
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.EqualTo(path));
    }

    /// <summary>
    /// ③守門：就地載入只認「未命名」分頁——當前分頁已命名就唔會被頂替（維持原本行為）。
    /// 註：已命名分頁嘅路徑條係唯讀（設計），所以「已命名分頁輸入另一條路徑」
    /// 喺 UI 上根本無得發生；呢度鎖死「已命名分頁永遠唔會被換走」呢個守門條件。
    /// </summary>
    [Test]
    public void R2_已命名分頁_唔會被就地頂替()
    {
        var path = NewFile("named.txt", "NAMED");
        _vm.PathBarText = path;
        _vm.NavigateToPath();
        var named = _vm.SelectedDocument;
        Assert.That(_vm.Documents.Count, Is.EqualTo(1));

        // 已命名分頁再按「前往」（自己條路徑）＝原本嘅「已存在檔案 → 跳轉」行為：唔會多開、唔會被換走
        _vm.NavigateToPath();

        Assert.That(_vm.Documents.Count, Is.EqualTo(1), "唔會多開一個分頁");
        Assert.That(_vm.Documents.Contains(named), Is.True, "已命名分頁唔准被頂替");
        Assert.That(_vm.SelectedDocument, Is.SameAs(named));
        Assert.That(_vm.IsPathBarReadOnly, Is.True, "已命名分頁嘅路徑條維持唯讀（原有設計）");
    }

    /// <summary>
    /// ③守門（可達路徑）：非路徑條入口（側欄單擊／檔案瀏覽器雙擊／拖放／啟動參數）
    /// 就算當前分頁係未命名，都一定係「另開新分頁」——就地載入唔准漏出去。
    /// </summary>
    [Test]
    public void R2_其他入口_未命名分頁照樣另開新分頁_唔會就地載入()
    {
        var path = NewFile("from-explorer.txt", "EXPLORER");
        var blank = _vm.SelectedDocument;
        Assert.That(_vm.Documents.Count, Is.EqualTo(1));

        _vm.OpenFileFromExplorer(path); // 側欄單擊 / 檔案瀏覽器雙擊 / 拖放 走同一條路

        Assert.That(_vm.Documents.Count, Is.EqualTo(2), "路徑條以外嘅入口要維持『另開新分頁』");
        Assert.That(_vm.Documents.Contains(blank), Is.True, "未命名分頁唔准被其他入口頂替");
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.EqualTo(path));
    }

    /// <summary>④路徑唔存在／係資料夾／空輸入 → 報錯提示同以往一致，分頁狀態完全不變。</summary>
    [Test]
    public void R2_路徑唔存在或係資料夾或空白_只報錯_分頁狀態唔變()
    {
        var blank = _vm.SelectedDocument;

        _vm.PathBarText = string.Empty;
        _vm.NavigateToPath();
        Assert.That(_errors.Count, Is.EqualTo(1));
        Assert.That(_errors[^1], Does.Contain("請先輸入"), "空輸入要有提示");

        var missing = Path.Combine(_dir, "冇呢個檔.txt");
        _vm.PathBarText = missing;
        _vm.NavigateToPath();
        Assert.That(_errors.Count, Is.EqualTo(2));
        Assert.That(_errors[^1], Does.Contain("找不到檔案"), "唔存在嘅路徑要有提示");

        _vm.PathBarText = _dir; // 一個真實存在嘅資料夾
        _vm.NavigateToPath();
        Assert.That(_errors.Count, Is.EqualTo(3));
        Assert.That(_errors[^1], Does.Contain("是一個資料夾"), "資料夾要有專屬提示");

        Assert.That(_vm.Documents.Count, Is.EqualTo(1), "三次失敗都唔准改動分頁");
        Assert.That(_vm.Documents.Contains(blank), Is.True, "原本嘅未命名分頁要原封不動");
        Assert.That(_vm.SelectedDocument, Is.SameAs(blank));
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.Null);
    }

    /// <summary>已存在嘅檔案 → 跳去嗰個分頁（唔會多開、唔會換走當前分頁）——原有行為不變。</summary>
    [Test]
    public void R2_路徑指向已開啟嘅檔案_跳去嗰個分頁()
    {
        var first = NewFile("a.txt", "AAA");
        var second = NewFile("b.txt", "BBB");

        _vm.PathBarText = first;
        _vm.NavigateToPath();                       // 未命名 → 就地載入 a
        var firstDoc = _vm.SelectedDocument;

        _vm.OpenFileFromExplorer(second);           // 另開 b（其他入口）
        var secondDoc = _vm.SelectedDocument;
        Assert.That(_vm.Documents.Count, Is.EqualTo(2));

        _vm.OpenFileFromExplorer(first);            // 再開 a → 應該跳返去原本嗰個分頁

        Assert.That(_vm.Documents.Count, Is.EqualTo(2), "已開啟嘅檔案唔應該再開一個新分頁");
        Assert.That(_vm.SelectedDocument, Is.SameAs(firstDoc));
        Assert.That(_vm.Documents.Contains(secondDoc), Is.True);
    }

    // ===================== 工具 =====================

    /// <summary>由測試輸出目錄向上行搵 NotePadClone.sln（XAML 靜態鎖要讀源碼樹嘅 MainWindow.xaml）。</summary>
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "NotePadClone.sln")))
            dir = dir.Parent;

        Assert.That(dir, Is.Not.Null, "搵唔到 NotePadClone.sln——XAML 靜態鎖要靠源碼樹");
        return dir!.FullName;
    }
}