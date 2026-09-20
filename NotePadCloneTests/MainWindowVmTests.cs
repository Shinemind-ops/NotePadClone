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
/// Logic tests for the two v1.6 changes.
///
/// R1 — rightmost [+] in the tab strip: reuses OpenNewTabCommand (Documents.Count +1, selects a
///      new unnamed file, opens no new window), plus a static XAML lock (button exists, binds the
///      right command, uses MinWidth instead of a fixed Width); the static lock was tightened to
///      pin the "overlay" structure (same cell / ZIndex / top-right alignment) and forbid a
///      Width=Auto dedicated column.
/// R2 — path-bar "Go" in-place load: an unnamed tab is replaced by the new file at the same index
///      (count unchanged); unsaved content must prompt the user first; all other entry points
///      (sidebar / file explorer / startup argument) behave exactly as before.
///
/// Both test seams (NavigateErrorSink / ConfirmDiscardOverride) default to null = the production
/// path is unchanged (still uses the native MessageBox); they are injected here only to keep the
/// modal dialogs from hanging the tests.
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
    private readonly List<string> _errors = new();

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "CC123_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _errors.Clear();

        _windowService = new StubWindowService();
        // SettingsService's internal ctor points at a temp file so the real %LOCALAPPDATA%\NotePadClone\settings.json is not polluted.
        var settings = new SettingsService(Path.Combine(_dir, "settings.json"));
        _vm = new MainWindowVm(_windowService, new DocumentService(), settings);
        _vm.NavigateErrorSink = _errors.Add;
    }

    [TearDown]
    public void TearDown()
    {
        _vm?.DisposeConflictMonitor();
        if (_dir is not null && Directory.Exists(_dir))
        {
            try { Directory.Delete(_dir, true); }
            catch { /* ignore temp-dir cleanup failures */ }
        }
    }

    private string NewFile(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    // ===================== R1: rightmost [+] in the tab strip =====================

    /// <summary>R1 main test: clicking [+] (= OpenNewTabCommand) adds a tab, focuses a new unnamed file, and opens no new window.</summary>
    [Test]
    public void R1_加號開新分頁_Count加一_選中未命名新檔_唔開新視窗()
    {
        var before = _vm.Documents.Count; // the window already has one "unnamed" tab at startup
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

    /// <summary>Clicking [+] with a named tab active: still "add a new unnamed file", never replaces the current tab.</summary>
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
    /// R1 static XAML lock: verify the tab strip really has a [+] button bound to OpenNewTabCommand
    /// and sized with MinWidth + Padding (not a fixed Width), so it is never clipped at any font
    /// scale or DPI.
    ///
    /// Tightened further: function is unchanged, but the structure must be an "overlay" — [+] shares
    /// the TabControl's Grid cell, sits above it via ZIndex, and aligns to the top-right; the old
    /// "tabs * / [+] Auto" two-column layout must not return.
    /// Root cause: giving [+] its own column (Width=Auto) made that column span the full window
    /// height, wasting a full-height horizontal strip.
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

        // ---- overlay-structure lock ----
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

        // Root cause of the white strip: a Grid dedicated a Width=Auto column to [+]; that column
        // held only the button yet spanned the whole Grid height (top to bottom of the window). This must not return.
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
    /// Layout red-line self-check (locked together with R1): every button in the path bar and sidebar
    /// uses MinWidth/Padding with no fixed Width, matching the approach shared with the long-label
    /// buttons in the warning dialog.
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

    // ===================== R2: path-bar "Go" in-place load =====================

    /// <summary>(1) Unnamed empty tab + valid path -> in-place load: tab count unchanged, SelectedDocument is that file.</summary>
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

        // After a successful load the path bar behaves as before: unnamed input cleared; named -> show the real path and the button becomes "Copy"
        Assert.That(_vm.PathBarText, Is.EqualTo(path));
        Assert.That(_vm.IsPathBarReadOnly, Is.True);
        Assert.That(_vm.PathBarActionButtonText, Is.EqualTo("Copy"));
        Assert.That(_vm.PathBarHint, Is.Null);
    }

    /// <summary>An in-place loaded file must land at the old blank tab's original index (not jump to the end, no extra slot).</summary>
    [Test]
    public void R2_就地載入_新檔落喺舊空白分頁同一個index()
    {
        var path = NewFile("mid.md", "# 標題");
        _vm.OpenNewTabCommand.Execute(null); // [unnamed0, unnamed1(selected)]
        var index = _vm.Documents.IndexOf(_vm.SelectedDocument);
        Assert.That(index, Is.EqualTo(1));

        _vm.PathBarText = path;
        _vm.NavigateToPath();

        Assert.That(_vm.Documents.Count, Is.EqualTo(2), "淨數量不變");
        Assert.That(_vm.Documents[index].Metadata.FilePath, Is.EqualTo(path), "新檔要落喺同一個 index");
        Assert.That(_vm.SelectedDocument, Is.SameAs(_vm.Documents[index]));
        Assert.That(_vm.Documents[0].Metadata.FilePath, Is.Null, "另一格未命名分頁唔受影響");
    }

    /// <summary>(2) Unnamed but non-empty + user clicks "Cancel" -> abort, no load, tab state fully unchanged.</summary>
    [Test]
    public void R2_未命名有內容_用戶取消確認_唔載入_分頁完全不變()
    {
        var path = NewFile("target.txt", "新檔內容");
        var blank = _vm.SelectedDocument;
        blank.Content = "我打咗嘅字"; // non-empty -> IsDirty

        var asked = 0;
        _vm.ConfirmDiscardOverride = _ => { asked++; return false; }; // simulate "Cancel"

        _vm.PathBarText = path;
        _vm.NavigateToPath();

        Assert.That(asked, Is.EqualTo(1), "有未儲存內容就一定要先問過用戶");
        Assert.That(_vm.Documents.Count, Is.EqualTo(1));
        Assert.That(_vm.SelectedDocument, Is.SameAs(blank), "取消 → 仍然係原本嗰個分頁");
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.Null, "取消 → 唔可以載入");
        Assert.That(_vm.SelectedDocument.Content, Is.EqualTo("我打咗嘅字"), "取消 → 內容原封不動");
    }

    /// <summary>② Unnamed but non-empty + user confirms discard -> still loads in place.</summary>
    [Test]
    public void R2_未命名有內容_用戶確認丟棄_就地載入()
    {
        var path = NewFile("target.txt", "新檔內容");
        var blank = _vm.SelectedDocument;
        blank.Content = "唔要嘅字";

        var asked = 0;
        _vm.ConfirmDiscardOverride = _ => { asked++; return true; }; // simulate "Don't save"

        _vm.PathBarText = path;
        _vm.NavigateToPath();

        Assert.That(asked, Is.EqualTo(1));
        Assert.That(_vm.Documents.Count, Is.EqualTo(1), "確認丟棄 → 就地載入，總數照樣不變");
        Assert.That(_vm.Documents.Contains(blank), Is.False);
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.EqualTo(path));
        Assert.That(_vm.SelectedDocument.Content, Is.EqualTo("新檔內容"));
    }

    /// <summary>Unnamed but empty (nothing to discard) -> no confirmation prompt, load in place directly.</summary>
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
    /// (3) Guard: in-place load only applies to "unnamed" tabs; a named current tab is never replaced
    /// (original behavior preserved).
    /// Note: a named tab's path bar is read-only, so "typing another path into a named tab" cannot
    /// happen in the UI; this test pins the guard that a named tab is never swapped out.
    /// </summary>
    [Test]
    public void R2_已命名分頁_唔會被就地頂替()
    {
        var path = NewFile("named.txt", "NAMED");
        _vm.PathBarText = path;
        _vm.NavigateToPath();
        var named = _vm.SelectedDocument;
        Assert.That(_vm.Documents.Count, Is.EqualTo(1));

        // Pressing "Go" again on a named tab (its own path) = the original "existing file -> switch" behavior: no extra tab, not replaced
        _vm.NavigateToPath();

        Assert.That(_vm.Documents.Count, Is.EqualTo(1), "唔會多開一個分頁");
        Assert.That(_vm.Documents.Contains(named), Is.True, "已命名分頁唔准被頂替");
        Assert.That(_vm.SelectedDocument, Is.SameAs(named));
        Assert.That(_vm.IsPathBarReadOnly, Is.True, "已命名分頁嘅路徑條維持唯讀（原有設計）");
    }

    /// <summary>
    /// (3) Guard (reachable path): non-path-bar entry points (sidebar click / explorer double-click /
    /// drag-drop / startup argument) always open a new tab even when the current tab is unnamed —
    /// in-place loading must not leak into them.
    /// </summary>
    [Test]
    public void R2_其他入口_未命名分頁照樣另開新分頁_唔會就地載入()
    {
        var path = NewFile("from-explorer.txt", "EXPLORER");
        var blank = _vm.SelectedDocument;
        Assert.That(_vm.Documents.Count, Is.EqualTo(1));

        _vm.OpenFileFromExplorer(path); // sidebar click / explorer double-click / drag-drop all take this path

        Assert.That(_vm.Documents.Count, Is.EqualTo(2), "路徑條以外嘅入口要維持『另開新分頁』");
        Assert.That(_vm.Documents.Contains(blank), Is.True, "未命名分頁唔准被其他入口頂替");
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.EqualTo(path));
    }

    /// <summary>(4) Path missing / is a directory / empty input -> error messages as before, tab state fully unchanged.</summary>
    [Test]
    public void R2_路徑唔存在或係資料夾或空白_只報錯_分頁狀態唔變()
    {
        var blank = _vm.SelectedDocument;

        _vm.PathBarText = string.Empty;
        _vm.NavigateToPath();
        Assert.That(_errors.Count, Is.EqualTo(1));
        Assert.That(_errors[^1], Does.Contain("Type the path"), "空輸入要有提示");

        var missing = Path.Combine(_dir, "冇呢個檔.txt");
        _vm.PathBarText = missing;
        _vm.NavigateToPath();
        Assert.That(_errors.Count, Is.EqualTo(2));
        Assert.That(_errors[^1], Does.Contain("File not found"), "唔存在嘅路徑要有提示");

        _vm.PathBarText = _dir; // an existing directory
        _vm.NavigateToPath();
        Assert.That(_errors.Count, Is.EqualTo(3));
        Assert.That(_errors[^1], Does.Contain("is a folder"), "資料夾要有專屬提示");

        Assert.That(_vm.Documents.Count, Is.EqualTo(1), "三次失敗都唔准改動分頁");
        Assert.That(_vm.Documents.Contains(blank), Is.True, "原本嘅未命名分頁要原封不動");
        Assert.That(_vm.SelectedDocument, Is.SameAs(blank));
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.Null);
    }

    /// <summary>Existing file -> switch to its tab (no extra tab, current tab not replaced); original behavior unchanged.</summary>
    [Test]
    public void R2_路徑指向已開啟嘅檔案_跳去嗰個分頁()
    {
        var first = NewFile("a.txt", "AAA");
        var second = NewFile("b.txt", "BBB");

        _vm.PathBarText = first;
        _vm.NavigateToPath();                       // unnamed -> load a in place
        var firstDoc = _vm.SelectedDocument;

        _vm.OpenFileFromExplorer(second);           // open b separately (other entry point)
        var secondDoc = _vm.SelectedDocument;
        Assert.That(_vm.Documents.Count, Is.EqualTo(2));

        _vm.OpenFileFromExplorer(first);            // open a again -> should switch back to the original tab

        Assert.That(_vm.Documents.Count, Is.EqualTo(2), "已開啟嘅檔案唔應該再開一個新分頁");
        Assert.That(_vm.SelectedDocument, Is.SameAs(firstDoc));
        Assert.That(_vm.Documents.Contains(secondDoc), Is.True);
    }

    // ===================== helpers =====================

    /// <summary>Walk up from the test output directory to find NotePadClone.sln (the XAML static lock reads MainWindow.xaml from the source tree).</summary>
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "NotePadClone.sln")))
            dir = dir.Parent;

        Assert.That(dir, Is.Not.Null, "搵唔到 NotePadClone.sln——XAML 靜態鎖要靠源碼樹");
        return dir!.FullName;
    }
}