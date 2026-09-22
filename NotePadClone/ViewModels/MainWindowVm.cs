using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using MaterialDesignThemes.Wpf;
using Microsoft.Win32;

using NotePadClone.DocumentModel;
using NotePadClone.Services;

using WpfEssentials.Base;

namespace NotePadClone.ViewModels;

/// <summary>
/// View model for the main window, representing the text editor.
/// </summary>
public class MainWindowVm : WindowVm
{
    /// <summary>Single source of truth for the message-box caption (English edition).</summary>
    private const string AppTitle = "NotePad (Mod)";

    private readonly IDocumentService _documentService;
    private readonly SettingsService _settingsService = null!; // DI assigns in the constructor; WPF dual-compile falsely reports CS8618, so an initializer avoids the landmine
    private IDocument _selectedDocument;

    // File-content conflict detection (a standalone mechanism, unrelated to the v1.2.1 sidebar-tree watcher) —
    // when an external program modifies an open file, lock editing and raise a three-button primary warning.
    private readonly DocumentConflictMonitor _conflictMonitor;

    // ===== Draft autosave =====

    private readonly DraftAutosaveService _drafts;
    private DispatcherTimer? _autosaveTimer;

    public IDocument SelectedDocument
    {
        get => _selectedDocument;
        set
        {
            var old = _selectedDocument;
            if (!SetField(ref _selectedDocument, value))
                return;
            // Switching tabs / opening a new file safely aborts the previous document's in-flight render (a separate task, so it never writes into the document that was switched away from).
            if (old is Document oldDoc)
                oldDoc.CancelRendering();
            // Subscribe to the new document's metadata — after Save As changes FilePath the path bar must refresh (the button may return to the "Copy" state).
            if (old?.Metadata is not null)
                old.Metadata.PropertyChanged -= OnDocumentMetadataPropertyChanged;
            if (_selectedDocument?.Metadata is not null)
                _selectedDocument.Metadata.PropertyChanged += OnDocumentMetadataPropertyChanged;
            FollowSelectedDocumentDirectory();
            RaisePathBarStateChanged();
        }
    }

    /// <summary>
    /// v1.2: when switching to a tab with a real path, the sidebar root automatically follows that file's directory.
    /// v1.2.1 change: once the user locks the root via "Open Folder…" / "Set as Root", it never auto-moves again
    /// — the app must not snatch away a folder the user picked by hand (vs. the complaint that the choice "is completely out of the user's hands").
    /// Auto-follow is kept only while unlocked (default "My Documents"), so it pays off from the first file opened.
    /// </summary>
    private void FollowSelectedDocumentDirectory()
    {
        if (_explorerRootIsDefault == false)
            return;
        var path = _selectedDocument?.Metadata.FilePath;
        if (string.IsNullOrEmpty(path))
            return;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            SetExplorerRoot(dir);
    }

    public ObservableCollection<IDocument> Documents { get; } = [ ];

    /// <summary>
    /// Delegate to open the file selection dialog in the view that uses this view model and return the selected path.
    /// </summary>
    public Func<string?>? OpenFileSelectionDialogHandler { get; set; }

    /// <summary>
    /// Delegate to open the save file dialog in the view that uses this view model and return the file's selected path.
    /// </summary>
    public Func<string?>? OpenSaveFileDialogHandler { get; set; }

    public DelegateCommand OpenNewTabCommand { get; }
    public DelegateCommand CloseTabCommand { get; }
    public DelegateCommand OpenDocumentCommand { get; }
    public DelegateCommand SaveDocumentCommand { get; }
    public DelegateCommand SaveDocumentAsCommand { get; }
    public DelegateCommand SaveOpenDocumentsCommand { get; }

    // ===== v1.3 modded addition: line-number display toggle (global setting, same across all tabs) =====

    private bool _showLineNumbers;
    /// <summary>Line-number visibility for THIS window. Setting it at runtime touches nothing persisted —
    /// the persisted "new-window default" only changes via the "New Document Defaults" panel.</summary>
    public bool ShowLineNumbers
    {
        get => _showLineNumbers;
        set => SetField(ref _showLineNumbers, value);
    }

    // ===== Modded additions =====

    private TextWrapping _wordWrapMode = TextWrapping.Wrap;
    /// <summary>Auto-wrap toggle (default on, matching Win11 Notepad). Bound to the editing area TextBox.TextWrapping.</summary>
    public TextWrapping WordWrapMode
    {
        get => _wordWrapMode;
        set => SetField(ref _wordWrapMode, value);
    }

    public bool WordWrapEnabled
    {
        get => _wordWrapMode == TextWrapping.Wrap;
        set
        {
            WordWrapMode = value ? TextWrapping.Wrap : TextWrapping.NoWrap;
            OnPropertyChanged(nameof(WordWrapEnabled));
        }
    }

    private bool _showPathBar;
    /// <summary>Whether the top file-path bar is visible.</summary>
    public bool ShowPathBar
    {
        get => _showPathBar;
        set => SetField(ref _showPathBar, value);
    }

    public DelegateCommand CopyPathCommand { get; }

    // ===== Path bar "Go" mode (an unnamed document can be opened by pasting a path) =====

    private string _pathBarInput = string.Empty;

    /// <summary>Path bar text. Unnamed document → accepts typing/pasting the path to navigate to; named document → shows the real path (read-only, unchanged).</summary>
    public string PathBarText
    {
        get => IsDocumentNamed ? SelectedDocument.Metadata.FilePath! : _pathBarInput;
        set
        {
            if (IsDocumentNamed)
                return;
            if (_pathBarInput == value)
                return;
            _pathBarInput = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Unnamed document → editable; named document → read-only.</summary>
    public bool IsPathBarReadOnly => IsDocumentNamed;

    /// <summary>Input hint text for an unnamed document (replaces the former "(Untitled — not saved)" display).</summary>
    public string? PathBarHint => IsDocumentNamed ? null : "(Untitled — not saved yet)";

    /// <summary>Path bar right-end button text — unnamed → "Go"; named → "Copy".</summary>
    public string PathBarActionButtonText => IsDocumentNamed ? "Copy" : "Go";

    public DelegateCommand PathBarActionCommand { get; }

    private bool IsDocumentNamed => !string.IsNullOrEmpty(SelectedDocument?.Metadata.FilePath);

    // ===== v1.2 modded addition: left file-tree sidebar =====

    private double _sidebarWidth = 220;
    private bool _showSidePanel = true;
    private string? _explorerRootPath;
    private bool _explorerRootIsDefault = true;
    private FileSystemWatcher? _explorerWatcher;
    private DispatcherTimer? _explorerRefreshDebounce;

    /// <summary>Sidebar visibility (two-way synced with the bottom "Sidebar" toggle button).</summary>
    public bool ShowSidePanel
    {
        get => _showSidePanel;
        set => SetField(ref _showSidePanel, value);
    }

    /// <summary>
    /// v1.2.1 StackOverflow fix — reentrancy guard: true while a programmatic reveal (SelectItem) is in progress.
    /// The TreeView's synchronous IsSelected binding easily re-fires SelectedItemChanged for a programmatic selection,
    /// so the code-behind handler skips opening files when it sees true, breaking the self-locking loop.
    /// </summary>
    public bool IsProgrammaticSelect
    {
        get => _isProgrammaticSelect;
        private set => SetField(ref _isProgrammaticSelect, value);
    }
    private bool _isProgrammaticSelect;

    /// <summary>Sidebar expanded width (px); saved while hidden, restored when shown. Updated live while dragging the splitter.</summary>
    public double SidebarWidth
    {
        get => _sidebarWidth;
        set => SetField(ref _sidebarWidth, value);
    }

    // ===== right sidebar (new home of the relocated bottom status-bar toggles) =====

    private bool _showRightSidebar = true;
    /// <summary>Right-sidebar visibility; toggled by the View menu "Show/Hide Right Sidebar" and Ctrl+R.</summary>
    public bool ShowRightSidebar
    {
        get => _showRightSidebar;
        set => SetField(ref _showRightSidebar, value);
    }

    private double _rightSidebarWidth = 200;
    /// <summary>Right-sidebar expanded width (px); mirror of SidebarWidth for the opposite side.</summary>
    public double RightSidebarWidth
    {
        get => _rightSidebarWidth;
        set => SetField(ref _rightSidebarWidth, value);
    }

    public DelegateCommand ToggleRightSidebarCommand { get; }

    /// <summary>"New Document Defaults…" menu command; the view wires up the actual dialog (OpenDefaultSettingsHandler).</summary>
    public DelegateCommand DefaultSettingsCommand { get; }

    /// <summary>Shows the default-settings dialog (injected by MainWindow so it gets an owner). Returns true when OK was pressed.</summary>
    public Func<bool>? OpenDefaultSettingsHandler { get; set; }

    /// <summary>Sidebar root folder (follows the current file's directory; "My Documents" when no file is open).</summary>
    public string? ExplorerRootPath
    {
        get => _explorerRootPath;
        private set => SetField(ref _explorerRootPath, value);
    }

    /// <summary>File-tree root node (single root folder, first level auto-expanded).</summary>
    public ObservableCollection<FileExplorerItem> ExplorerRootItems { get; } = new();

    /// <summary>Picker for the file list "Open Folder…" button (supplies a real window; injected by MainWindow).</summary>
    public Func<string?>? OpenFolderDialogHandler { get; set; }

    public DelegateCommand OpenFolderCommand { get; }

    /// <summary>Native owner HWND injected by the view (used as the native MessageBox owner, so it stays on top and blocks until the user acts).</summary>
    public Func<IntPtr>? MainWindowHandleProvider { get; set; }

    public MainWindowVm(IWindowService windowService, IDocumentService documentService, SettingsService settingsService, DraftStore? draftStore = null) : base(windowService)
    {
        _documentService = documentService;
        _settingsService = settingsService;

        // Conflict-detection monitor — after a conflict is confirmed it raises the warning on the UI thread, serializing the flow.
        _conflictMonitor = new DocumentConflictMonitor();
        _conflictMonitor.ConflictDetected += OnConflictDetected;

        // Draft autosave — registered before the Documents collection so every later add/remove is observed.
        _drafts = new DraftAutosaveService(draftStore ?? new DraftStore(), () => Documents);
        Documents.CollectionChanged += OnDocumentsCollectionChanged;

        Documents.Add(_documentService.CreateNewDocument());
        _selectedDocument = Documents.First();

        // Each window starts from the persisted NEW-WINDOW DEFAULTS (set only via
        // "New Document Defaults…"). These assignments are the "other" value set — current state per window,
        // independent from the defaults; nothing below persists back.
        _showLineNumbers = _settingsService?.ShowLineNumbers ?? false; // v1.3 original behavior kept (default off)
        IsDarkTheme = _settingsService?.DefaultDarkTheme ?? true;
        _showSidePanel = _settingsService?.DefaultShowSidePanel ?? true;
        _showPathBar = _settingsService?.DefaultShowPathBar ?? false;
        _wordWrapMode = _settingsService?.DefaultWordWrap == true ? TextWrapping.Wrap : TextWrapping.NoWrap;
        _showRightSidebar = _settingsService?.DefaultShowRightSidebar ?? true;
        ApplyDefaultDocumentState(_selectedDocument);

        OpenNewTabCommand = new DelegateCommand(_ => OpenNewTab());
        CloseTabCommand = new DelegateCommand(doc => CloseDocument(doc));
        OpenDocumentCommand = new DelegateCommand(_ => OpenDocument());
        SaveDocumentCommand = new DelegateCommand(_ => SaveDocument(SelectedDocument));
        SaveDocumentAsCommand = new DelegateCommand(_ => SaveDocumentAs(SelectedDocument));
        SaveOpenDocumentsCommand = new DelegateCommand(_ => SaveOpenDocuments());
        CopyPathCommand = new DelegateCommand(_ => CopyPathToClipboard());
        PathBarActionCommand = new DelegateCommand(_ => PathBarAction());
        OpenFolderCommand = new DelegateCommand(_ => OpenFolder());
        ToggleRightSidebarCommand = new DelegateCommand(_ => ShowRightSidebar = !ShowRightSidebar);
        DefaultSettingsCommand = new DelegateCommand(_ => OpenDefaultSettings());

        // Sidebar initial root: restore last session's root if it still exists, otherwise "My Documents".
        var savedRoot = _settingsService?.LastExplorerRoot;
        var defaultDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        _explorerRootIsDefault = string.IsNullOrEmpty(savedRoot) || !Directory.Exists(savedRoot);
        SetExplorerRoot(!_explorerRootIsDefault ? savedRoot! : defaultDir);
    }

    /// <summary>
    /// v1.2: set the sidebar root and rebuild the tree (root node auto-expanded, first level scanned only).
    /// v1.2.1 addition: the same root refreshes in place (keeping expanded subfolders); only a root change rebuilds;
    /// every set persists immediately (remembered root) and re-arms the FileSystemWatcher.
    /// </summary>
    public void SetExplorerRoot(string directory)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return;

        var sameRoot = string.Equals(ExplorerRootPath, directory, StringComparison.OrdinalIgnoreCase);
        ExplorerRootPath = directory;

        if (sameRoot && ExplorerRootItems.FirstOrDefault() is { IsDirectory: true } existingRoot)
        {
            RefreshExplorerTree();
            return;
        }

        ExplorerRootItems.Clear();
        var root = new FileExplorerItem(directory);
        ExplorerRootItems.Add(root);
        root.IsExpanded = true;

        if (_settingsService is not null)
            _settingsService.LastExplorerRoot = directory;
        RestartExplorerWatcher(directory);
    }

    /// <summary>
    /// v1.2.1: the "Open Folder…" button — opens a folder picker to lock the root manually.
    /// Once locked, auto-follow (FollowSelectedDocumentDirectory) stops — control returns to the user.
    /// </summary>
    private void OpenFolder()
    {
        if (OpenFolderDialogHandler is null)
            return;
        var directory = OpenFolderDialogHandler();
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return;
        LockExplorerRoot(directory);
    }

    /// <summary>"New Document Defaults…" — the handler injected by the view shows the defaults panel.</summary>
    private void OpenDefaultSettings()
    {
        OpenDefaultSettingsHandler?.Invoke();
    }

    /// <summary>v1.2.1: right-click "Set as Root" — locks the user-picked root folder.</summary>
    public void LockExplorerRoot(string directory)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return;
        _explorerRootIsDefault = false;
        SetExplorerRoot(directory);
    }

    /// <summary>v1.2.1: auto-refresh the tree when files/folders under the root are added/deleted/renamed externally. Watches only one level of subdirectories.</summary>
    public void RefreshExplorerTree()
    {
        var root = ExplorerRootItems.FirstOrDefault();
        if (root is null || string.IsNullOrEmpty(ExplorerRootPath))
            return;

        // Remember which direct subfolders were expanded; re-expand them after the rescan.
        var expandedPaths = root.Children
            .Where(c => c.IsDirectory && c.IsExpanded)
            .Select(c => c.FullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        root.ReloadChildren();

        foreach (var sub in root.Children)
        {
            if (sub.IsDirectory && expandedPaths.Contains(sub.FullPath))
                sub.IsExpanded = true; // setter triggers lazy loading
        }
    }

    /// <summary>v1.2.1: right-click "Refresh" — folder nodes rescan themselves; file nodes refresh their parent folder.</summary>
    public void RefreshExplorerNode(FileExplorerItem? item)
    {
        if (item is null)
            return;
        if (item.IsDirectory)
        {
            item.ReloadChildren();
            return;
        }
        var parent = item.Parent ?? ExplorerRootItems.FirstOrDefault();
        if (parent is { IsDirectory: true })
            parent.ReloadChildren();
    }

    // ===== v1.2.1 FileSystemWatcher auto-refresh =====

    private void RestartExplorerWatcher(string rootPath)
    {
        if (_explorerWatcher is not null)
        {
            _explorerWatcher.EnableRaisingEvents = false;
            _explorerWatcher.Dispose();
            _explorerWatcher = null;
        }

        try
        {
            var watcher = new FileSystemWatcher(rootPath)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
            };
            watcher.Created += OnExplorerFsChanged;
            watcher.Deleted += OnExplorerFsChanged;
            watcher.Changed += OnExplorerFsChanged;
            watcher.Renamed += OnExplorerFsRenamed;
            watcher.EnableRaisingEvents = true;
            _explorerWatcher = watcher;
        }
        catch (Exception)
        {
            // If watching fails (permissions/network drive etc.), manual sidebar refresh still works.
        }
    }

    private void OnExplorerFsChanged(object sender, FileSystemEventArgs e) => ScheduleExplorerRefresh(e.FullPath);

    private void OnExplorerFsRenamed(object sender, RenamedEventArgs e) => ScheduleExplorerRefresh(e.FullPath);

    /// <summary>Event-storm protection: all changes coalesce into one debounce(300ms) timer; the tree refreshes once things go quiet.</summary>
    private void ScheduleExplorerRefresh(string fullPath)
    {
        if (IsBeyondWatchedDepth(fullPath))
            return;

        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_explorerRefreshDebounce is null)
            {
                _explorerRefreshDebounce = new DispatcherTimer(
                    TimeSpan.FromMilliseconds(300),
                    DispatcherPriority.Background,
                    (_, _) => StopExplorerDebounceAndRefresh(),
                    dispatcher);
            }
            _explorerRefreshDebounce.Stop();
            _explorerRefreshDebounce.Start();
        }));
    }

    private void StopExplorerDebounceAndRefresh()
    {
        _explorerRefreshDebounce?.Stop();
        _explorerRefreshDebounce = null;
        RefreshExplorerTree();
    }

    /// <summary>Only watch changes under the root + one level of subdirectories (depth ≤ 2); ignore deeper ones to save resources.</summary>
    private bool IsBeyondWatchedDepth(string fullPath)
    {
        if (string.IsNullOrEmpty(ExplorerRootPath) || string.IsNullOrEmpty(fullPath))
            return true;
        var rootWithSep = ExplorerRootPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            return true;
        var remainder = fullPath.Substring(rootWithSep.Length);
        return remainder.Split(Path.DirectorySeparatorChar).Length > 2;
    }

    // ===== v1.2.1 auto-reveal on file open =====

    /// <summary>If the file is in the tree, expand parent folders level by level and select it (VS Code reveal behavior).</summary>
    public void RevealInExplorer(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath) || string.IsNullOrEmpty(ExplorerRootPath) || !IsInsideRoot(fullPath))
            return;

        var current = ExplorerRootItems.FirstOrDefault();
        if (current is null)
            return;
        current.IsExpanded = true;

        var rel = Path.GetRelativePath(ExplorerRootPath, fullPath);
        var parts = rel.Split(Path.DirectorySeparatorChar);

        var curPath = ExplorerRootPath;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            curPath = Path.Combine(curPath, parts[i]);
            var child = current.Children.FirstOrDefault(c => c.IsDirectory && string.Equals(c.FullPath, curPath, StringComparison.OrdinalIgnoreCase));
            if (child is null)
            {
                current.ReloadChildren(); // Folder just appeared — rescan once
                child = current.Children.FirstOrDefault(c => c.IsDirectory && string.Equals(c.FullPath, curPath, StringComparison.OrdinalIgnoreCase));
            }
            if (child is null)
                return;
            child.IsExpanded = true;
            current = child;
        }

        _isProgrammaticSelect = true;
        try
        {
            SelectItem(current.Children.FirstOrDefault(c => string.Equals(c.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            _isProgrammaticSelect = false;
        }
    }

    private static void SelectItem(FileExplorerItem? target)
    {
        if (target is null)
            return;
        if (target.Parent is not null)
        {
            foreach (var sibling in target.Parent.Children)
                sibling.IsSelected = false;
        }
        target.IsSelected = true;
    }

    private bool IsInsideRoot(string fullPath)
    {
        if (string.IsNullOrEmpty(ExplorerRootPath))
            return false;
        var rootWithSep = ExplorerRootPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)
            || string.Equals(fullPath, ExplorerRootPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>v1.2: single-click a text file in the sidebar → switch to it if already open, else open a new Tab via the existing open flow.</summary>
    public void OpenFileFromExplorer(string fullPath)
        => OpenFileFromPathCore(fullPath, reveal: true);

    /// <summary>When a NEW document enters the window, honor the persisted browse-mode default.
    /// Note: the browse toggle is now open to every document, but the "new-document default" still applies only to .md/.markdown —
    /// otherwise a blank new (unnamed) document would open read-only under the default browse setting and even typing would need the toggle flipped first; already-open tabs keep their own mode and are unaffected.</summary>
    private void ApplyDefaultDocumentState(IDocument document)
    {
        if (document is not Document doc || !doc.IsMarkdown)
            return;
        if (_settingsService?.DefaultBrowseMode == true)
            doc.IsBrowseMode = true; // setter renders the preview once, exactly like a manual toggle
    }

    /// <summary>A file passed via command line / right-click "Open with" is opened directly at startup, with no Explorer reveal.</summary>
    public void OpenFileFromPathOnStartup(string fullPath)
    {
        OpenFileFromPathCore(fullPath, reveal: false);
        // The constructor pre-opens a blank "Untitled" tab; after a command-line file opens successfully, if that blank
        // tab is still pristine (no path, no edits), close it — it must not crowd out the user's file.
        var blank = Documents.FirstOrDefault(d =>
            d.Metadata.FilePath is null && !d.IsDirty);
        if (blank is not null && Documents.Count > 1 && !ReferenceEquals(blank, SelectedDocument))
            Documents.Remove(blank);
    }

    /// <summary>
    /// Open a file at a path. All callers (sidebar single-click, file-explorer double-click, drag-drop, startup argument) use the
    /// default <paramref name="reuseUnnamedTab"/> = false ("open a new tab"), exactly as before.
    /// </summary>
    /// <param name="reuseUnnamedTab">Only the path bar's "Go" (NavigateToPath) passes true —
    /// when the current tab is "Untitled" (no FilePath) it loads in place: the new file replaces the old blank tab at the same index,
    /// so the tab count is unchanged and no extra tab is opened.</param>
    private void OpenFileFromPathCore(string fullPath, bool reveal, bool reuseUnnamedTab = false)
    {
        if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
            return;

        var existing = Documents.FirstOrDefault(d =>
            string.Equals(d.Metadata.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            SelectedDocument = existing;
            if (reveal) RevealInExplorer(fullPath);
            return;
        }

        // In-place load precondition — first confirm the current unnamed tab may yield (if it has unsaved content, ask the user first;
        // cancel aborts: no load, tab state completely unchanged).
        var replaced = reuseUnnamedTab ? GetReplaceableUnnamedTab() : null;
        if (replaced is not null && !ConfirmDiscardDocument(replaced))
            return;

        // Reuse the existing IDocumentService.OpenDocument: pass a selector that returns the fixed path.
        var document = _documentService.OpenDocument(() => fullPath);
        if (document is null)
            return;

        if (replaced is null)
        {
            Documents.Add(document);
            SelectedDocument = document;
            if (reveal) RevealInExplorer(fullPath);
            ApplyDefaultDocumentState(document);
            RegisterForConflictMonitoring(document);
            return;
        }

        // In-place load: insert the new file at the old blank tab's position (same index), select it first, remove the old tab last —
        // the tab count never changes and there is never a gap with no tab selected. The teardown order follows OpenDocument.
        var index = Documents.IndexOf(replaced);
        Documents.Insert(index, document);
        SelectedDocument = document;
        if (reveal) RevealInExplorer(fullPath);
        ApplyDefaultDocumentState(document);
        RegisterForConflictMonitoring(document);
        Documents.Remove(replaced);
        _conflictMonitor.Unregister(replaced); // the old blank tab had no path and is usually not registered; unregister it too if it was
    }

    /// <summary>
    /// Is the currently selected tab "Untitled" (no FilePath at all) = it can be replaced in place by a loaded file.
    /// Named tab / nothing selected → null (keeps the original "open a new tab" behavior).
    /// </summary>
    private IDocument? GetReplaceableUnnamedTab()
    {
        var current = SelectedDocument;
        if (current is null || !Documents.Contains(current))
            return null;
        return string.IsNullOrEmpty(current.Metadata.FilePath) ? current : null;
    }

    /// <summary>Modded addition: copy the current tab file's full path to the clipboard.</summary>
    /// <remarks>
    /// v1.2 crash fix: the old synchronous Clipboard.SetText blocked the UI thread indefinitely under local clipboard-history/sync software
    /// (click → "Not Responding" → window vanished). Now it queues an async write via ClipboardWriter at
    /// Dispatcher.Background priority, with try/catch + up to 3 retries, never blocking the UI.
    /// </remarks>
    private void CopyPathToClipboard() => ClipboardWriter.WriteText(SelectedDocument?.Metadata.FilePath);

    /// <summary>Single entry point for the path bar's right-end button — unnamed → Go (open the typed path); named → Copy (original behavior).</summary>
    private void PathBarAction()
    {
        if (IsDocumentNamed)
        {
            CopyPathToClipboard();
            return;
        }
        NavigateToPath();
    }

    /// <summary>Treat the typed path as "open this file", going entirely through the existing open-file pipeline (OpenFileFromPathCore,
    /// the same logic as a sidebar single-click / file-explorer double-click). A missing path / a folder / no permission gives a clear message instead of crashing.</summary>
    public void NavigateToPath()
    {
        var raw = PathBarText?.Trim().Trim('"', '\'') ?? string.Empty;
        if (string.IsNullOrEmpty(raw))
        {
            ShowNavigateError("Type the path of the file you want to go to first.");
            return;
        }

        if (Directory.Exists(raw))
        {
            ShowNavigateError($"\"{raw}\" is a folder, not a file.\n\nEnter a full file path (including the extension).");
            return;
        }

        if (!File.Exists(raw))
        {
            ShowNavigateError($"File not found:\n{raw}");
            return;
        }

        try
        {
            // The path bar's "Go" is the only entry that allows in-place loading — if the current tab is unnamed it is replaced rather
            // than duplicated. All other callers keep "open a new tab".
            OpenFileFromPathCore(raw, reveal: true, reuseUnnamedTab: true);
            _pathBarInput = string.Empty;
            RaisePathBarStateChanged();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            ShowNavigateError($"Could not read the file (permission denied?):\n{raw}\n\n{ex.Message}");
        }
    }

    /// <summary>Test seam — null (default) keeps the shipping path unchanged, still the native MessageBox.
    /// Non-null collects the message for tests only, so no modal dialog can deadlock the test run.</summary>
    internal Action<string>? NavigateErrorSink { get; set; }

    private void ShowNavigateError(string message)
    {
        if (NavigateErrorSink is not null)
        {
            NavigateErrorSink(message);
            return;
        }
        MessageBox.Show(message, "NotePad (Mod)", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>After a document gains a path (Save As) or the tab changes, refresh the path bar trio — text, read-only, button text.</summary>
    private void OnDocumentMetadataPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DocumentMetadata.FilePath))
            RaisePathBarStateChanged();
    }

    private void RaisePathBarStateChanged()
    {
        OnPropertyChanged(nameof(PathBarText));
        OnPropertyChanged(nameof(IsPathBarReadOnly));
        OnPropertyChanged(nameof(PathBarHint));
        OnPropertyChanged(nameof(PathBarActionButtonText));
    }
       

    private void CloseDocument(object? document)
    {
        document ??= SelectedDocument;

        if (document is not IDocument doc) throw new ArgumentException("The document must be of type IDocument.", nameof(document));

        // mod: closing the last tab closes the window; the window's Closing handler
        // already asks about unsaved changes, so don't prompt twice here.
        if (Documents.Count <= 1)
        {
            CloseWindowCommand.Execute(null);
            return;
        }

        // mod: ask before discarding unsaved changes (returns false = user cancelled).
        if (!ConfirmDiscardDocument(doc))
            return;

        var index = Documents.IndexOf(doc);
        Documents.Remove(doc);
        SelectedDocument = Documents[Math.Min(index, Documents.Count - 1)];
        _conflictMonitor.Unregister(doc); // stop monitoring this document for external changes
    }

    /// <summary>Test seam — null (default) leaves the production path untouched.
    /// Non-null replaces the native MessageBox only when there really are unsaved changes (simulating the user choosing cancel / discard).</summary>
    internal Func<IDocument, bool>? ConfirmDiscardOverride { get; set; }

    /// <summary>
    /// mod: asks the user to save/discard a document that has unsaved changes.
    /// </summary>
    /// <returns>True if the document may be closed, false if the user cancelled.</returns>
    public bool ConfirmDiscardDocument(IDocument document)
    {
        if (!document.IsDirty)
            return true;

        if (ConfirmDiscardOverride is not null)
            return ConfirmDiscardOverride(document);

        var name = string.IsNullOrEmpty(document.Metadata.FilePath) ? document.Metadata.Title : Path.GetFileName(document.Metadata.FilePath);
        var result = MessageBox.Show(
            $"\"{name}\" has unsaved changes.\n\nDo you want to save it before closing?",
            "NotePad (Mod)",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Yes);

        switch (result)
        {
            case MessageBoxResult.Yes:
                SaveDocument(document);
                // If the Save-As dialog was cancelled the document is still dirty -> treat as cancel.
                return !document.IsDirty;

            case MessageBoxResult.No:
                return true;

            default: // Cancel or dialog closed
                return false;
        }
    }

    /// <summary>
    /// mod: asks about every dirty document before the window closes.
    /// </summary>
    /// <returns>True if the window may close, false if the user cancelled.</returns>
    public bool ConfirmCloseWindow()
    {
        // Snapshot: the list may change while dialogs are open.
        foreach (var document in Documents.ToList())
        {
            if (!ConfirmDiscardDocument(document))
                return false;
        }

        return true;
    }

    private void OpenNewTab()
    {
        Documents.Add(_documentService.CreateNewDocument());
        SelectedDocument = Documents.Last();
        ApplyDefaultDocumentState(SelectedDocument);
    }   

    private void OpenDocument()
    {
        var document = _documentService.OpenDocument(OpenFileSelectionDialogHandler);
        if (document is not null)
        {
            Documents.Add(document);
            SelectedDocument = Documents.Last();
            RevealInExplorer(document.Metadata.FilePath ?? string.Empty);
            ApplyDefaultDocumentState(document);
            RegisterForConflictMonitoring(document);
        }
    }

    private void SaveDocument(IDocument document)
    {
        if (!string.IsNullOrEmpty(document.Metadata.FilePath))
        {
            _documentService.Save(document);
        }
        else
        {
            SaveDocumentAs(document);
        }
        // Self-trigger guard: catch the baseline up to disk and open an ignore window — our own write must not raise our own conflict warning.
        // When Save As is cancelled OnSelfSaved is a safe no-op (path unchanged, file never written).
        _conflictMonitor.OnSelfSaved(document);
    }

    private void SaveDocumentAs(IDocument document)
    {
        _documentService.SaveAs(OpenSaveFileDialogHandler, document);
        _conflictMonitor.OnSelfSaved(document);
    }

    private void SaveOpenDocuments()
    {
        foreach (var document in Documents)
        {
            SaveDocument(document);
        }
    }

    // ===== External-change conflict detection (lock editing + three-button primary warning + double confirm) =====

    /// <summary>A document with a path is monitored for external changes as soon as it opens.</summary>
    private void RegisterForConflictMonitoring(IDocument document)
    {
        if (!string.IsNullOrEmpty(document?.Metadata.FilePath))
            _conflictMonitor.Register(document);
    }

    /// <summary>Window-Activated fallback check — even if watcher events are lost, the comparison still happens (second line of defense).</summary>
    public void PollExternalChanges()
    {
        foreach (var document in Documents)
            _conflictMonitor.Poll(document);
    }

    /// <summary>Release all watchers when the window closes (called last from OnClosing).</summary>
    public void DisposeConflictMonitor()
        => _conflictMonitor.DisposeAll();

    // ===== Draft autosave (every document with unsaved content is preserved and survives a crash) =====

    private void OnDocumentsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (var item in e.OldItems.OfType<IDocument>())
            {
                // Do not change the IDocument interface (that would mean touching existing test fakes): the real document (Document) is already INPC.
                if (item is INotifyPropertyChanged oldInpc)
                    oldInpc.PropertyChanged -= OnDocumentPropertyChanged;
                // A tab leaving the window (user confirmed discard / closed after saving) no longer needs its draft; delete it so the next launch does not report a false recovery.
                _drafts.DeleteFor(item);
            }
        }

        if (e.NewItems is not null)
        {
            foreach (var item in e.NewItems.OfType<IDocument>())
            {
                if (item is INotifyPropertyChanged newInpc)
                    newInpc.PropertyChanged += OnDocumentPropertyChanged;
            }
        }

        UpdateAutosaveTimer();
    }

    private void OnDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not IDocument document)
            return;
        if (e.PropertyName != nameof(IDocument.IsDirty) && e.PropertyName != nameof(IDocument.Content))
            return;

        // The save succeeded (MarkSaved flips IsDirty to false) -> delete the matching draft at once.
        if (!document.IsDirty)
            _drafts.DeleteFor(document);

        UpdateAutosaveTimer();
    }

    /// <summary>
    /// While a document is dirty, keep a 1-second throttle timer running; stop it when none are.
    /// Note it must not Start() on every keystroke — DispatcherTimer.Start() resets the countdown, so continuous typing would never let it fire.
    /// </summary>
    private void UpdateAutosaveTimer()
    {
        try
        {
            if (_drafts.AnyDirty(Documents))
            {
                _autosaveTimer ??= new DispatcherTimer(
                    DraftAutosaveService.Interval,
                    DispatcherPriority.Background,
                    (_, _) => _ = FlushDirtyDraftsAsync(),
                    Dispatcher.CurrentDispatcher);

                if (!_autosaveTimer.IsEnabled)
                    _autosaveTimer.Start();
            }
            else
            {
                _autosaveTimer?.Stop();
            }
        }
        catch
        {
            // No dispatcher (extreme environment): the timer is not started and editing carries on; the pre-crash flush is still covered elsewhere.
        }
    }

    /// <summary>
    /// Write every dirty document's draft to disk for this window (off the UI thread).
    /// Runs on each throttle-timer tick; tests and the forced flush before a window close / fatal exception also use this entry point.
    /// </summary>
    internal Task FlushDirtyDraftsAsync() => _drafts.FlushAsync(Documents);

    /// <summary>Test seam — null (default) asks the user through the native MessageBox; non-null injects the answer in unit tests.</summary>
    internal Func<int, bool>? RestoreDraftsPromptOverride { get; set; }

    /// <summary>
    /// Scan the autosave directory at startup. If drafts are found, ask the user "Restore your unsaved content from last session?" ->
    /// restore them as unsaved documents (IsDirty=true, so the title carries the •); if the user declines, discard that batch of drafts.
    /// Restarting after a crash (kill) goes down this same path.
    /// </summary>
    /// <returns>The number of documents actually restored.</returns>
    public int RestoreDraftsOnStartup()
    {
        IReadOnlyList<DraftStore.DraftEntry> entries;
        try
        {
            entries = _drafts.GetRestorableDrafts();
        }
        catch
        {
            return 0; // A failed scan must not block startup
        }

        if (entries.Count == 0)
            return 0;

        if (!ConfirmRestoreDrafts(entries))
        {
            _drafts.DiscardDrafts(entries); // the user declined, so clean up
            return 0;
        }

        var restored = 0;
        foreach (var entry in entries)
        {
            try
            {
                var document = BuildRestoredDocument(entry);
                Documents.Add(document);
                SelectedDocument = document;
                RegisterForConflictMonitoring(document);
                restored++;
            }
            catch
            {
                // One corrupt draft must not take down the rest — carry on restoring the next one.
            }
        }

        return restored;
    }

    private bool ConfirmRestoreDrafts(IReadOnlyList<DraftStore.DraftEntry> entries)
    {
        if (RestoreDraftsPromptOverride is not null)
            return RestoreDraftsPromptOverride(entries.Count);

        var names = string.Join(", ", entries
            .Take(5)
            .Select(e => string.IsNullOrEmpty(e.OriginalPath) ? "Untitled" : Path.GetFileName(e.OriginalPath)));
        var more = entries.Count > 5 ? $"… ({entries.Count} in total)" : string.Empty;

        var result = MessageBox.Show(
            $"Unsaved content from your last session was found:\n\n{names}{more}\n\nRestore it? (Choosing \"No\" discards these drafts)",
            "NotePad (Mod)",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.Yes);

        return result == MessageBoxResult.Yes;
    }

    /// <summary>
    /// Draft -> unsaved document. The order must not be reversed: set the content first (so IsDirty=true and the title carries the •),
    /// then set the path (the title becomes the original file name). Reversed, the new Document would look like a clean document matching
    /// disk, so closing it would silently lose the user's work.
    /// </summary>
    private static Document BuildRestoredDocument(DraftStore.DraftEntry entry)
    {
        var document = new Document { Content = entry.Content };
        if (!string.IsNullOrEmpty(entry.OriginalPath))
            document.Metadata.FilePath = entry.OriginalPath;
        return document;
    }

    /// <summary>
    /// Clean up when the window closes normally — once no changes are pending, this window's drafts are no longer needed
    /// (leaving them would make the next launch falsely report "unsaved content last time"). A crash / kill never reaches here, so those drafts remain.
    /// </summary>
    public void OnWindowClosedCleanup()
    {
        _autosaveTimer?.Stop();
        _autosaveTimer = null;
        try
        {
            _drafts.DiscardAll(Documents);
        }
        catch
        {
            // A failed cleanup must not affect window close.
        }
        _drafts.Dispose();
    }

    /// <summary>Used to clean up in tests (same as the window-close cleanup, but keeps the drafts — the tests need to verify their content).</summary>
    internal void DisposeAutosave()
    {
        _autosaveTimer?.Stop();
        _autosaveTimer = null;
        _drafts.Dispose();
    }

    /// <summary>
    /// After a conflict is confirmed (UI thread): lock editing first (only the affected document), then run the three-way choice flow.
    /// </summary>
    private void OnConflictDetected(IDocument document)
    {
        if (document is not Document doc)
            return;
        doc.IsConflictLocked = true;
        ShowExternalChangeWarning(doc);
    }

    /// <summary>
    /// Primary warning flow (MessageBox level, highly intrusive): three buttons, pick one.
    /// - Refresh + Save As and Refresh → double-confirm dialog (proceed only on OK; cancel returns to the warning);
    /// - Save As and Refresh → opens the Save As dialog directly (Save As loses no data, so no double confirm).
    /// Any cancel = the conflict is unresolved, the warning reappears for another choice (editing stays locked) until an action actually completes.
    /// </summary>
    private void ShowExternalChangeWarning(Document document)
    {
        var name = Path.GetFileName(document.Metadata.FilePath ?? string.Empty);
        if (string.IsNullOrEmpty(name))
            name = document.Metadata.Title;

        while (true)
        {
            var result = NativeMessageBox.ShowYesNoCancelWithLabels(
                GetOwner(),
                $"The file \"{name}\" was modified on disk by another program.\n\nChoose how to resolve it (until you do, this file cannot be edited):\n\n" +
                "• Refresh — show the latest content from disk (your unsaved edits are discarded).\n" +
                "• Save — overwrite the disk copy with what is in this window (the external changes are discarded).\n" +
                "• Save As & Refresh — save the current content to another location first, then load the latest content from disk.",
                "NotePad (Mod)",
                "Refresh", "Save", "Save As && Refresh");

            switch (result)
            {
                case MessageBoxResult.Yes: // Refresh
                    if (ConfirmOverride("Your unsaved edits will be lost. Are you sure?")
                        && ReloadFromDiskAndResolve(document))
                        return;
                    break;

                case MessageBoxResult.No: // Save
                    if (ConfirmOverride("The external edits will be lost. Are you sure?")
                        && SaveLocalToDiskAndResolve(document))
                        return;
                    break;

                case MessageBoxResult.Cancel: // Save As and Refresh (no double confirm)
                    if (SaveAsElsewhereAndReload(document))
                        return;
                    break;

                default: // Should not happen (MessageBox failed): do not loop the dialog forever, bail out
                    return;
            }
        }
    }

    /// <summary>Double-confirm dialog: proceed only on OK (cancel → False → back to the primary warning).</summary>
    private bool ConfirmOverride(string message)
        => NativeMessageBox.ShowOkCancel(GetOwner(), message, AppTitle) == MessageBoxResult.OK;

    /// <summary>"Refresh": discard in-memory edits, reload from disk, catch the baseline up, unlock.</summary>
    private bool ReloadFromDiskAndResolve(Document document)
    {
        var path = document.Metadata.FilePath;
        if (string.IsNullOrEmpty(path))
            return false;
        try
        {
            document.Content = File.ReadAllText(path);
            document.MarkSaved();
            ResolveConflict(document);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            NativeMessageBox.ShowError(GetOwner(), $"Could not reload the file:\n{path}\n\n{ex.Message}", AppTitle);
            return false;
        }
    }

    /// <summary>"Save": write in-memory content to disk (the self-trigger guard catches the baseline up via OnSelfSaved), unlock.</summary>
    private bool SaveLocalToDiskAndResolve(Document document)
    {
        var path = document.Metadata.FilePath;
        if (string.IsNullOrEmpty(path))
            return false;
        try
        {
            _documentService.Save(document); // same pipeline as a normal Ctrl+S
            _conflictMonitor.OnSelfSaved(document);
            ResolveConflict(document);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            NativeMessageBox.ShowError(GetOwner(), $"Could not write to disk:\n{path}\n\n{ex.Message}", AppTitle);
            return false;
        }
    }

    /// <summary>
    /// "Save As and Refresh": write the in-memory edits to a location the user picks (the original edits are kept in the saved-as file),
    /// then reload from the original path on disk (the editor shows the disk version and the document is not repointed), and unlock.
    /// </summary>
    private bool SaveAsElsewhereAndReload(Document document)
    {
        var originalPath = document.Metadata.FilePath;
        if (string.IsNullOrEmpty(originalPath))
            return false;

        var targetPath = OpenSaveFileDialogHandler?.Invoke(); // SaveFileDialog (the user picks the location freely)
        if (string.IsNullOrEmpty(targetPath))
            return false; // the user cancelled Save As → back to the primary warning for another choice

        try
        {
            File.WriteAllText(targetPath, document.Content); // the original in-memory edits stay in the saved-as file
            document.Content = File.ReadAllText(originalPath); // editor shows the disk original
            document.MarkSaved();
            ResolveConflict(document);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            NativeMessageBox.ShowError(GetOwner(), $"Save As or reload failed:\n{ex.Message}", AppTitle);
            return false;
        }
    }

    private void ResolveConflict(IDocument document)
    {
        _conflictMonitor.OnResolved(document); // clear the warning state and catch the baseline up to disk
        if (document is Document doc)
            doc.IsConflictLocked = false;     // unlock (browse-mode read-only is not mistaken for a lock — the expression is an OR)
    }

    private IntPtr GetOwner()
        => MainWindowHandleProvider?.Invoke() ?? IntPtr.Zero;
}
