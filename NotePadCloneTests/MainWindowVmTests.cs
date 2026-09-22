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
/// Rightmost [+] in the tab strip: reuses OpenNewTabCommand (Documents.Count +1, selects a new
/// unnamed file, opens no new window), plus a static XAML lock (button exists, binds the right
/// command, uses MinWidth instead of a fixed Width); the static lock was tightened to pin the
/// "overlay" structure (same cell / ZIndex / top-right alignment) and forbid a Width=Auto
/// dedicated column.
/// Path-bar "Go" in-place load: an unnamed tab is replaced by the new file at the same index
/// (count unchanged); unsaved content must prompt the user first; all other entry points
/// (sidebar / file explorer / startup argument) behave exactly as before.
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
    private DraftStore _store = null!;
    private readonly List<string> _errors = new();

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "mainwindow_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _errors.Clear();

        _windowService = new StubWindowService();
        // SettingsService's internal ctor points at a temp file so the real %LOCALAPPDATA%\NotePadClone\settings.json is not polluted.
        var settings = new SettingsService(Path.Combine(_dir, "settings.json"));
        // DraftStore also points at a temp directory so the real %LOCALAPPDATA%\NotePadClone\autosave is not polluted.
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
            catch { /* ignore temp-dir cleanup failures */ }
        }
    }

    private string NewFile(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    // ===================== rightmost [+] in the tab strip =====================

    /// <summary>Main test: clicking [+] (= OpenNewTabCommand) adds a tab, focuses a new unnamed file, and opens no new window.</summary>
    [Test]
    public void AddButton_CreatesNewTab_IncrementsCount_SelectsNewUntitledDocument()
    {
        var before = _vm.Documents.Count; // the window already has one "unnamed" tab at startup
        var previous = _vm.SelectedDocument;

        _vm.OpenNewTabCommand.Execute(null);

        Assert.That(_vm.Documents.Count, Is.EqualTo(before + 1), "the tab count must increase by 1 after clicking [+]");
        Assert.That(_vm.SelectedDocument, Is.Not.Null, "the new tab must be focused immediately");
        Assert.That(_vm.SelectedDocument, Is.Not.SameAs(previous), "the focused tab must be the newly opened one");
        Assert.That(_vm.Documents.Last(), Is.SameAs(_vm.SelectedDocument), "the new tab goes last (consistent with Ctrl+N)");
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.Null, "the new tab is an unnamed file (no path)");
        Assert.That(_vm.SelectedDocument.IsDirty, Is.False, "the new tab should be clean");
        Assert.That(_windowService.OpenNewWindowCount, Is.Zero, "no new window may open - tabs are added within the same window");
    }

    /// <summary>Clicking [+] with a named tab active: still "add a new unnamed file", never replaces the current tab.</summary>
    [Test]
    public void AddButton_WithNamedTabActive_StillAddsUntitledTab()
    {
        var path = NewFile("a.txt", "AAA");
        _vm.PathBarText = path;
        _vm.NavigateToPath();
        var named = _vm.SelectedDocument;
        Assert.That(named.Metadata.FilePath, Is.EqualTo(path));

        _vm.OpenNewTabCommand.Execute(null);

        Assert.That(_vm.Documents.Count, Is.EqualTo(2));
        Assert.That(_vm.Documents.Contains(named), Is.True, "the originally named tab must be kept untouched");
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.Null);
        Assert.That(_windowService.OpenNewWindowCount, Is.Zero);
    }

    /// <summary>
    /// Static XAML lock: verify the tab strip really has a [+] button bound to OpenNewTabCommand
    /// and sized with MinWidth + Padding (not a fixed Width), so it is never clipped at any font
    /// scale or DPI.
    ///
    /// Tightened further: function is unchanged, but the structure must be an "overlay" - [+] shares
    /// the TabControl's Grid cell, sits above it via ZIndex, and aligns to the top-right; the old
    /// "tabs * / [+] Auto" two-column layout must not return.
    /// Root cause: giving [+] its own column (Width=Auto) made that column span the full window
    /// height, wasting a full-height horizontal strip.
    /// </summary>
    [Test]
    public void Xaml_TabStripHasAddButton_BoundToOpenNewTabCommand_UsesMinWidth()
    {
        var xamlPath = Path.Combine(RepoRoot(), "NotePadClone", "MainWindow.xaml");
        Assert.That(File.Exists(xamlPath), Is.True, $"cannot find {xamlPath}");

        var doc = XDocument.Load(xamlPath);
        var button = doc.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "Button"
                                 && (string?)e.Attribute("AutomationProperties.AutomationId") == "AddTabButton");

        Assert.That(button, Is.Not.Null, "the tab strip should have a [+] button with AutomationId=AddTabButton");
        Assert.That((string?)button!.Attribute("Command"), Is.EqualTo("{Binding OpenNewTabCommand}"),
            "must reuse the existing OpenNewTabCommand - do not write separate tab-opening logic");
        Assert.That(button.Attribute("MinWidth"), Is.Not.Null, "must use MinWidth to size the width");
        Assert.That(button.Attribute("Width"), Is.Null, "must not use a fixed Width - it clips the content");
        Assert.That(button.Attribute("Padding"), Is.Not.Null, "must use Padding for inner spacing");

        // ---- overlay-structure lock ----
        var xName = XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");
        var tabControl = doc.Descendants().FirstOrDefault(e => (string?)e.Attribute(xName) == "EditorTabControl");
        Assert.That(tabControl, Is.Not.Null, "EditorTabControl should be found");

        Assert.That((string?)button.Attribute("Grid.Column"), Is.EqualTo((string?)tabControl!.Attribute("Grid.Column")),
            "[+] must share the same Grid column as the TabControl (i.e. overlay); it must not occupy its own column");
        Assert.That((string?)button.Attribute("Grid.Row"), Is.EqualTo((string?)tabControl.Attribute("Grid.Row")),
            "[+] must share the same Grid row as the TabControl (i.e. overlay)");
        Assert.That((string?)button.Attribute("Panel.ZIndex"), Is.EqualTo("1"),
            "[+] must sit above the TabControl (ZIndex) to receive clicks");
        Assert.That((string?)button.Attribute("HorizontalAlignment"), Is.EqualTo("Right"),
            "[+] must hug the right end of the tab strip");
        Assert.That((string?)button.Attribute("VerticalAlignment"), Is.EqualTo("Top"), "must hug the tab-strip row");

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
            "a Width=Auto dedicated column for [+] must not return - [+] must overlay the right end of the tab strip (zero space cost)");
    }

    /// <summary>
    /// Layout red-line self-check (locked together with the tab-strip lock): every button in the path
    /// bar and sidebar uses MinWidth/Padding with no fixed Width, matching the approach shared with
    /// the long-label buttons in the warning dialog.
    /// </summary>
    [Test]
    public void Xaml_NoButtonUsesFixedWidth_SoTextIsNeverClipped()
    {
        var xamlPath = Path.Combine(RepoRoot(), "NotePadClone", "MainWindow.xaml");
        var offenders = XDocument.Load(xamlPath).Descendants()
            .Where(e => e.Name.LocalName == "Button" && e.Attribute("Width") is not null)
            .Select(e => (string?)e.Attribute("AutomationProperties.AutomationId") ?? e.ToString())
            .ToList();

        Assert.That(offenders, Is.Empty, "MainWindow must not contain any button with a fixed Width (layout red line)");
    }

    // ===================== path-bar "Go" in-place load =====================

    /// <summary>(1) Unnamed empty tab + valid path -> in-place load: tab count unchanged, SelectedDocument is that file.</summary>
    [Test]
    public void UntitledEmptyTab_GoToValidPath_LoadsInPlace_TabCountUnchanged()
    {
        var path = NewFile("target.txt", "file content ABC");
        var blank = _vm.SelectedDocument;
        Assert.That(_vm.Documents.Count, Is.EqualTo(1));
        Assert.That(blank.Metadata.FilePath, Is.Null);

        _vm.PathBarText = path;
        _vm.NavigateToPath();

        Assert.That(_vm.Documents.Count, Is.EqualTo(1), "in-place load: the tab count must stay unchanged");
        Assert.That(_vm.Documents.Contains(blank), Is.False, "the old blank tab must be replaced");
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.EqualTo(path));
        Assert.That(_vm.SelectedDocument.Content, Is.EqualTo("file content ABC"));
        Assert.That(_vm.SelectedDocument.IsDirty, Is.False);
        Assert.That(_errors, Is.Empty, "a valid path must not report an error");

        // After a successful load the path bar behaves as before: unnamed input cleared; named -> show the real path and the button becomes "Copy"
        Assert.That(_vm.PathBarText, Is.EqualTo(path));
        Assert.That(_vm.IsPathBarReadOnly, Is.True);
        Assert.That(_vm.PathBarActionButtonText, Is.EqualTo("Copy"));
        Assert.That(_vm.PathBarHint, Is.Null);
    }

    /// <summary>An in-place loaded file must land at the old blank tab's original index (not jump to the end, no extra slot).</summary>
    [Test]
    public void InPlaceLoad_NewFileOccupiesSameIndexAsOldBlankTab()
    {
        var path = NewFile("mid.md", "# Title");
        _vm.OpenNewTabCommand.Execute(null); // [unnamed0, unnamed1(selected)]
        var index = _vm.Documents.IndexOf(_vm.SelectedDocument);
        Assert.That(index, Is.EqualTo(1));

        _vm.PathBarText = path;
        _vm.NavigateToPath();

        Assert.That(_vm.Documents.Count, Is.EqualTo(2), "net count unchanged");
        Assert.That(_vm.Documents[index].Metadata.FilePath, Is.EqualTo(path), "the new file must land at the same index");
        Assert.That(_vm.SelectedDocument, Is.SameAs(_vm.Documents[index]));
        Assert.That(_vm.Documents[0].Metadata.FilePath, Is.Null, "the other unnamed tab is unaffected");
    }

    /// <summary>(2) Unnamed but non-empty + user clicks "Cancel" -> abort, no load, tab state fully unchanged.</summary>
    [Test]
    public void UntitledWithContent_UserCancels_DoesNotLoad_TabUnchanged()
    {
        var path = NewFile("target.txt", "new file content");
        var blank = _vm.SelectedDocument;
        blank.Content = "my typed text"; // non-empty -> IsDirty

        var asked = 0;
        _vm.ConfirmDiscardOverride = _ => { asked++; return false; }; // simulate "Cancel"

        _vm.PathBarText = path;
        _vm.NavigateToPath();

        Assert.That(asked, Is.EqualTo(1), "unsaved content must prompt the user first");
        Assert.That(_vm.Documents.Count, Is.EqualTo(1));
        Assert.That(_vm.SelectedDocument, Is.SameAs(blank), "Cancel -> still the original tab");
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.Null, "Cancel -> must not load");
        Assert.That(_vm.SelectedDocument.Content, Is.EqualTo("my typed text"), "Cancel -> content untouched");
    }

    /// <summary>(2) Unnamed but non-empty + user confirms discard -> still loads in place.</summary>
    [Test]
    public void UntitledWithContent_UserConfirmsDiscard_LoadsInPlace()
    {
        var path = NewFile("target.txt", "new file content");
        var blank = _vm.SelectedDocument;
        blank.Content = "unwanted text";

        var asked = 0;
        _vm.ConfirmDiscardOverride = _ => { asked++; return true; }; // simulate "Don't save"

        _vm.PathBarText = path;
        _vm.NavigateToPath();

        Assert.That(asked, Is.EqualTo(1));
        Assert.That(_vm.Documents.Count, Is.EqualTo(1), "confirmed discard -> loads in place, count still unchanged");
        Assert.That(_vm.Documents.Contains(blank), Is.False);
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.EqualTo(path));
        Assert.That(_vm.SelectedDocument.Content, Is.EqualTo("new file content"));
    }

    /// <summary>Unnamed but empty (nothing to discard) -> no confirmation prompt, load in place directly.</summary>
    [Test]
    public void UntitledBlankTab_DoesNotTriggerConfirmation()
    {
        var path = NewFile("target.txt", "x");
        var asked = 0;
        _vm.ConfirmDiscardOverride = _ => { asked++; return false; };

        _vm.PathBarText = path;
        _vm.NavigateToPath();

        Assert.That(asked, Is.Zero, "a blank tab has no unsaved content, so it must not prompt");
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.EqualTo(path));
    }

    /// <summary>
    /// (3) Guard: in-place load only applies to "unnamed" tabs; a named current tab is never replaced
    /// (original behavior preserved).
    /// Note: a named tab's path bar is read-only, so "typing another path into a named tab" cannot
    /// happen in the UI; this test pins the guard that a named tab is never swapped out.
    /// </summary>
    [Test]
    public void NamedTab_IsNeverReplacedInPlace()
    {
        var path = NewFile("named.txt", "NAMED");
        _vm.PathBarText = path;
        _vm.NavigateToPath();
        var named = _vm.SelectedDocument;
        Assert.That(_vm.Documents.Count, Is.EqualTo(1));

        // Pressing "Go" again on a named tab (its own path) = the original "existing file -> switch" behavior: no extra tab, not replaced
        _vm.NavigateToPath();

        Assert.That(_vm.Documents.Count, Is.EqualTo(1), "does not open an extra tab");
        Assert.That(_vm.Documents.Contains(named), Is.True, "a named tab must not be replaced");
        Assert.That(_vm.SelectedDocument, Is.SameAs(named));
        Assert.That(_vm.IsPathBarReadOnly, Is.True, "a named tab's path bar stays read-only (original design)");
    }

    /// <summary>
    /// (3) Guard (reachable path): non-path-bar entry points (sidebar click / explorer double-click /
    /// drag-drop / startup argument) always open a new tab even when the current tab is unnamed -
    /// in-place loading must not leak into them.
    /// </summary>
    [Test]
    public void OtherEntryPoints_WithUntitledTab_OpenNewTab_DoNotLoadInPlace()
    {
        var path = NewFile("from-explorer.txt", "EXPLORER");
        var blank = _vm.SelectedDocument;
        Assert.That(_vm.Documents.Count, Is.EqualTo(1));

        _vm.OpenFileFromExplorer(path); // sidebar click / explorer double-click / drag-drop all take this path

        Assert.That(_vm.Documents.Count, Is.EqualTo(2), "entry points other than the path bar must keep opening a new tab");
        Assert.That(_vm.Documents.Contains(blank), Is.True, "an unnamed tab must not be replaced by other entry points");
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.EqualTo(path));
    }

    /// <summary>(4) Path missing / is a directory / empty input -> error messages as before, tab state fully unchanged.</summary>
    [Test]
    public void MissingFolderOrBlankPath_OnlyReportsError_TabStateUnchanged()
    {
        var blank = _vm.SelectedDocument;

        _vm.PathBarText = string.Empty;
        _vm.NavigateToPath();
        Assert.That(_errors.Count, Is.EqualTo(1));
        Assert.That(_errors[^1], Does.Contain("Type the path"), "empty input must produce a hint");

        var missing = Path.Combine(_dir, "missing.txt");
        _vm.PathBarText = missing;
        _vm.NavigateToPath();
        Assert.That(_errors.Count, Is.EqualTo(2));
        Assert.That(_errors[^1], Does.Contain("File not found"), "a missing path must produce a hint");

        _vm.PathBarText = _dir; // an existing directory
        _vm.NavigateToPath();
        Assert.That(_errors.Count, Is.EqualTo(3));
        Assert.That(_errors[^1], Does.Contain("is a folder"), "a directory must produce its own hint");

        Assert.That(_vm.Documents.Count, Is.EqualTo(1), "none of the three failures may modify tabs");
        Assert.That(_vm.Documents.Contains(blank), Is.True, "the original unnamed tab must stay untouched");
        Assert.That(_vm.SelectedDocument, Is.SameAs(blank));
        Assert.That(_vm.SelectedDocument.Metadata.FilePath, Is.Null);
    }

    /// <summary>Existing file -> switch to its tab (no extra tab, current tab not replaced); original behavior unchanged.</summary>
    [Test]
    public void PathToAlreadyOpenFile_SwitchesToThatTab()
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

        Assert.That(_vm.Documents.Count, Is.EqualTo(2), "an already-open file must not open another new tab");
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

        Assert.That(dir, Is.Not.Null, "cannot find NotePadClone.sln - the XAML static lock needs the source tree");
        return dir!.FullName;
    }
}