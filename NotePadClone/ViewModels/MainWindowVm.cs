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
    
    private readonly IDocumentService _documentService;
    private readonly SettingsService _settingsService = null!; // DI assigns in the constructor; WPF dual-compile falsely reports CS8618, so an initializer avoids the landmine
    private IDocument _selectedDocument;

    // 文件內容衝突偵測（獨立機制，同 v1.2.1 側欄樹 watcher 無關）——
    // 偵測到外部程式改動已打開嘅檔案就鎖編輯＋彈三按鈕一級警告。
    private readonly DocumentConflictMonitor _conflictMonitor;

    // ===== 草稿自動拯救 =====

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
            // 切 tab／開新檔→安全中止舊文件進行緊嘅渲染（獨立任務，唔會寫入已切走嘅文件）。
            if (old is Document oldDoc)
                oldDoc.CancelRendering();
            // 訂閱新檔 metadata——儲存(Save As)後 FilePath 改變要刷新路徑列（按鈕可回「複製」態）。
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
    /// v1.2.1 change: once the user locks the root via 「開啟資料夾…」 (Open Folder…) / 「設為根目錄」 (Set as Root), it never auto-moves again
    /// — the app must not snatch away a folder the user picked by hand (vs. the complaint that the choice "is completely out of the user's hands").
    /// Auto-follow is kept only while unlocked (default 「我的文件夾」 (My Documents)), so it pays off from the first file opened.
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
    /// the persisted "new-window default" only changes via the 「新檔默認值設置」 panel.</summary>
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

    // ===== 路徑列「前往」模式（未命名文件可貼路徑直接打開） =====

    private string _pathBarInput = string.Empty;

    /// <summary>路徑列文字。未命名文件 → 可直接輸入/貼上要前往的路徑；已命名文件 → 顯示真實路徑（只讀，保持現況）。</summary>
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

    /// <summary>未命名文件 → 可編輯；已命名文件 → 只讀。</summary>
    public bool IsPathBarReadOnly => IsDocumentNamed;

    /// <summary>未命名文件的輸入提示文字（原「(未命名 — 尚未儲存)」顯示）。</summary>
    public string? PathBarHint => IsDocumentNamed ? null : "(未命名 — 尚未儲存)";

    /// <summary>路徑列右端按鈕文字——未命名 →「前往」；已命名 →「複製」。</summary>
    public string PathBarActionButtonText => IsDocumentNamed ? "複製" : "前往";

    public DelegateCommand PathBarActionCommand { get; }

    private bool IsDocumentNamed => !string.IsNullOrEmpty(SelectedDocument?.Metadata.FilePath);

    // ===== v1.2 modded addition: left file-tree sidebar =====

    private double _sidebarWidth = 220;
    private bool _showSidePanel = true;
    private string? _explorerRootPath;
    private bool _explorerRootIsDefault = true;
    private FileSystemWatcher? _explorerWatcher;
    private DispatcherTimer? _explorerRefreshDebounce;

    /// <summary>Sidebar visibility (two-way synced with the bottom 「側欄」 (Sidebar) toggle button).</summary>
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

    // ===== right sidebar (原底部狀態欄開關的遷移之家) =====

    private bool _showRightSidebar = true;
    /// <summary>Right-sidebar visibility; toggled by the View menu 「顯示/隱藏右側欄」 and Ctrl+R.</summary>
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

    /// <summary>「新檔默認值設置…」選單命令；由視窗掛上實際對話框（OpenDefaultSettingsHandler）。</summary>
    public DelegateCommand DefaultSettingsCommand { get; }

    /// <summary>Shows the default-settings dialog (injected by MainWindow so it gets an owner). Returns true when OK was pressed.</summary>
    public Func<bool>? OpenDefaultSettingsHandler { get; set; }

    /// <summary>Sidebar root folder (follows the current file's directory; 「我的文件夾」 (My Documents) when no file is open).</summary>
    public string? ExplorerRootPath
    {
        get => _explorerRootPath;
        private set => SetField(ref _explorerRootPath, value);
    }

    /// <summary>File-tree root node (single root folder, first level auto-expanded).</summary>
    public ObservableCollection<FileExplorerItem> ExplorerRootItems { get; } = new();

    /// <summary>Picker for the file list 「開啟資料夾…」 (Open Folder…) button (supplies a real window; injected by MainWindow).</summary>
    public Func<string?>? OpenFolderDialogHandler { get; set; }

    public DelegateCommand OpenFolderCommand { get; }

    /// <summary>由視窗注入原生 owner HWND（用嚟做原生 MessageBox 嘅 owner＝遮得住、要人處理完先繼續）。</summary>
    public Func<IntPtr>? MainWindowHandleProvider { get; set; }

    public MainWindowVm(IWindowService windowService, IDocumentService documentService, SettingsService settingsService, DraftStore? draftStore = null) : base(windowService)
    {
        _documentService = documentService;
        _settingsService = settingsService;

        // 衝突偵測監視器——衝突確認後喺 UI 線程彈警告，流程序列化處理。
        _conflictMonitor = new DocumentConflictMonitor();
        _conflictMonitor.ConflictDetected += OnConflictDetected;

        // 草稿拯救——註冊喺 Documents 之前，令之後每次增刪都收到通知。
        _drafts = new DraftAutosaveService(draftStore ?? new DraftStore(), () => Documents);
        Documents.CollectionChanged += OnDocumentsCollectionChanged;

        Documents.Add(_documentService.CreateNewDocument());
        _selectedDocument = Documents.First();

        // Each window starts from the persisted NEW-WINDOW DEFAULTS (set only via
        // 「新檔默認值設置…」). These assignments are the "other" value set — current state per window,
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

        // Sidebar initial root: restore last session's root if it still exists, otherwise 「我的文件夾」 (My Documents).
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
    /// v1.2.1: the 「開啟資料夾…」 (Open Folder…) button — opens a folder picker to lock the root manually.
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

    /// <summary>「新檔默認值設置…」—— 由視窗注入的 handler 彈出默認態面板。</summary>
    private void OpenDefaultSettings()
    {
        OpenDefaultSettingsHandler?.Invoke();
    }

    /// <summary>v1.2.1: right-click 「設為根目錄」 (Set as Root) — locks the user-picked root folder.</summary>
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

    /// <summary>v1.2.1: right-click 「重新整理」 (Refresh) — folder nodes rescan themselves; file nodes refresh their parent folder.</summary>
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
    /// 註：瀏覽開關已對一切文件開放，但「新檔默認值」維持只對 .md/.markdown 生效——避免預設瀏覽下
    /// 空白新檔（未命名）一開就唯讀、連打字都要先反轉開關；已開嘅 tab 保留自己嘅模式，唔受影響。</summary>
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
        // The constructor pre-opens a blank 「未命名」 (Untitled) tab; after a command-line file opens successfully, if that blank
        // tab is still pristine (no path, no edits), close it — it must not crowd out the user's file.
        var blank = Documents.FirstOrDefault(d =>
            d.Metadata.FilePath is null && !d.IsDirty);
        if (blank is not null && Documents.Count > 1 && !ReferenceEquals(blank, SelectedDocument))
            Documents.Remove(blank);
    }

    /// <summary>
    /// 打開一個路徑嘅文件。全部呼叫方（側欄單擊、檔案瀏覽器雙擊、拖放、啟動參數）都用預設
    /// <paramref name="reuseUnnamedTab"/> = false ＝「另開新分頁」，行為同以往一模一樣。
    /// </summary>
    /// <param name="reuseUnnamedTab">只由路徑條「前往」(NavigateToPath) 傳 true——
    /// 當前分頁係「未命名」（無 FilePath）時就地載入：新檔喺同一個 index 頂替舊空白分頁，
    /// 分頁總數不變、唔會多開一個。</param>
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

        // 就地載入前置——先確認當前未命名分頁可以讓位（有未儲存內容就先問用戶，
        // 取消＝中止，唔載入、分頁狀態完全不變）。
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

        // 就地載入：喺舊空白分頁嘅位置插入新檔（同一個 index），先選中新檔，最後先移除舊分頁——
        // 分頁淨數量由頭到尾唔變，亦唔會出現「冇任何分頁被選中」嘅空窗。收尾次序跟足 OpenDocument。
        var index = Documents.IndexOf(replaced);
        Documents.Insert(index, document);
        SelectedDocument = document;
        if (reveal) RevealInExplorer(fullPath);
        ApplyDefaultDocumentState(document);
        RegisterForConflictMonitoring(document);
        Documents.Remove(replaced);
        _conflictMonitor.Unregister(replaced); // 舊空白分頁冇路徑、通常冇登記；有就一併收檔
    }

    /// <summary>
    /// 當前選中分頁係唔係「未命名」（完全冇 FilePath）＝可以喺原位被載入嘅檔案頂替。
    /// 已命名分頁／冇選中任何分頁 → null（維持原本「另開新分頁」行為）。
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
    /// (click → 「沒有回應」 (Not Responding) → window vanished). Now it queues an async write via ClipboardWriter at
    /// Dispatcher.Background priority, with try/catch + up to 3 retries, never blocking the UI.
    /// </remarks>
    private void CopyPathToClipboard() => ClipboardWriter.WriteText(SelectedDocument?.Metadata.FilePath);

    /// <summary>路徑列右端按鈕統一入口——未命名 → 前往（打開輸入的路徑）；已命名 → 複製（原功能）。</summary>
    private void PathBarAction()
    {
        if (IsDocumentNamed)
        {
            CopyPathToClipboard();
            return;
        }
        NavigateToPath();
    }

    /// <summary>把輸入的路徑當成「打開該文件」處理，完全走既有的打開文件管道（OpenFileFromPathCore，
    /// 與側欄單擊/檔案瀏覽器雙擊同一條邏輯）。路徑不存在/是資料夾/無權限時給清晰提示，不崩潰。</summary>
    public void NavigateToPath()
    {
        var raw = PathBarText?.Trim().Trim('"', '\'') ?? string.Empty;
        if (string.IsNullOrEmpty(raw))
        {
            ShowNavigateError("請先輸入要前往的檔案路徑。");
            return;
        }

        if (Directory.Exists(raw))
        {
            ShowNavigateError($"「{raw}」是一個資料夾，不是檔案。\n\n請輸入完整的檔案路徑（含副檔名）。");
            return;
        }

        if (!File.Exists(raw))
        {
            ShowNavigateError($"找不到檔案：\n{raw}");
            return;
        }

        try
        {
            // 路徑條「前往」係唯一准就地載入嘅入口——當前分頁係未命名就頂替佢，
            // 唔會多開一個分頁。其他呼叫方一律維持「另開新分頁」。
            OpenFileFromPathCore(raw, reveal: true, reuseUnnamedTab: true);
            _pathBarInput = string.Empty;
            RaisePathBarStateChanged();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            ShowNavigateError($"無法讀取檔案（可能沒有權限）：\n{raw}\n\n{ex.Message}");
        }
    }

    /// <summary>測試接縫——null（預設）＝正式路徑完全唔變，照樣用原生 MessageBox。
    /// 有值＝只喺測試度收集提示文字，避免彈出模態框卡死測試。</summary>
    internal Action<string>? NavigateErrorSink { get; set; }

    private void ShowNavigateError(string message)
    {
        if (NavigateErrorSink is not null)
        {
            NavigateErrorSink(message);
            return;
        }
        MessageBox.Show(message, "記事本", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>文件存成有路徑後（Save As）或切 tab 時，刷新路徑列三件套——文字、只讀、按鈕文字。</summary>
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
        _conflictMonitor.Unregister(doc); // 停止監視該文件嘅外部改動
    }

    /// <summary>測試接縫——null（預設）＝正式路徑完全唔變。
    /// 有值＝只喺「真係有未儲存變更」時取代原生 MessageBox（模擬用戶揀取消／丟棄）。</summary>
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
            $"「{name}」有未儲存的變更。\n\n關閉前要先儲存嗎？",
            "記事本",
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
        // 自激防護：追平磁碟基線＋開忽略窗口——自己嘅寫入唔會彈自己嘅衝突警告。
        // 另存被取消時 OnSelfSaved 係安全 no-op（路徑未變、檔冇寫過）。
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

    // ===== 外部改動衝突偵測（禁編輯＋三按鈕一級警告＋二重確認） =====

    /// <summary>有路徑嘅文件開咗就開始監視外部改動。</summary>
    private void RegisterForConflictMonitoring(IDocument document)
    {
        if (!string.IsNullOrEmpty(document?.Metadata.FilePath))
            _conflictMonitor.Register(document);
    }

    /// <summary>窗口 Activated 兜底檢查——watcher 事件丟失都照樣比對到底（雙保險 ②）。</summary>
    public void PollExternalChanges()
    {
        foreach (var document in Documents)
            _conflictMonitor.Poll(document);
    }

    /// <summary>窗口關閉時釋放所有 watcher（OnClosing 最後調用）。</summary>
    public void DisposeConflictMonitor()
        => _conflictMonitor.DisposeAll();

    // ===== 草稿自動拯救（每一個有髒內容嘅文檔都保住，崩潰都救得返） =====

    private void OnDocumentsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (var item in e.OldItems.OfType<IDocument>())
            {
                // 唔改 IDocument 介面（避免要動既有測試嘅假物件）：真文檔（Document）本身係 INPC。
                if (item is INotifyPropertyChanged oldInpc)
                    oldInpc.PropertyChanged -= OnDocumentPropertyChanged;
                // 分頁離開窗口（用戶確認丟棄／已儲存後關閉）＝嗰筆草稿唔再需要，清走免得下次開機誤報。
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

        // 保存成功（MarkSaved 會令 IsDirty 變 false）→ 對應草稿即刻刪走。
        if (!document.IsDirty)
            _drafts.DeleteFor(document);

        UpdateAutosaveTimer();
    }

    /// <summary>
    /// 有髒文檔就開住 1 秒節流計時器，冇就收。
    /// 留意唔可以每鍵 Start()——DispatcherTimer.Start() 會重設倒數，連續打字之下永遠唔會 fire。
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
            // 冇 dispatcher（極端環境）：唔開計時器，編輯照舊；崩潰前嘅 flush 仍然由兜底機制接手。
        }
    }

    /// <summary>
    /// 把當前窗口所有髒文檔嘅草稿寫落盤（UI 線程外）。
    /// 節流計時器每個 tick 行一次；測試同「關窗／致命異常前強制 flush」都行呢個入口。
    /// </summary>
    internal Task FlushDirtyDraftsAsync() => _drafts.FlushAsync(Documents);

    /// <summary>測試接縫——null（預設）＝原生 MessageBox 問用戶；有值＝單測注入答案。</summary>
    internal Func<int, bool>? RestoreDraftsPromptOverride { get; set; }

    /// <summary>
    /// 啟動掃描 autosave 目錄。發現草稿 → 問用戶「恢復上次未儲存的內容？」→
    /// 恢復成未保存文檔（IsDirty=true＝標題帶 •）；用戶拒絕＝清走嗰批草稿。
    /// 崩潰（kill）之後重開都係行呢條路。
    /// </summary>
    /// <returns>實際恢復嘅文檔數。</returns>
    public int RestoreDraftsOnStartup()
    {
        IReadOnlyList<DraftStore.DraftEntry> entries;
        try
        {
            entries = _drafts.GetRestorableDrafts();
        }
        catch
        {
            return 0; // 掃描失敗唔准阻住開機
        }

        if (entries.Count == 0)
            return 0;

        if (!ConfirmRestoreDrafts(entries))
        {
            _drafts.DiscardDrafts(entries); // 用戶拒絕先清理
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
                // 個別草稿壞掉唔准連累其他——繼續恢復下一個。
            }
        }

        return restored;
    }

    private bool ConfirmRestoreDrafts(IReadOnlyList<DraftStore.DraftEntry> entries)
    {
        if (RestoreDraftsPromptOverride is not null)
            return RestoreDraftsPromptOverride(entries.Count);

        var names = string.Join("、", entries
            .Take(5)
            .Select(e => string.IsNullOrEmpty(e.OriginalPath) ? "未命名" : Path.GetFileName(e.OriginalPath)));
        var more = entries.Count > 5 ? $"…（共 {entries.Count} 個）" : string.Empty;

        var result = MessageBox.Show(
            $"發現上次未儲存嘅內容：\n\n{names}{more}\n\n要恢復嗎？（選擇「否」會清除呢批草稿）",
            "記事本",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.Yes);

        return result == MessageBoxResult.Yes;
    }

    /// <summary>
    /// 草稿 → 未保存文檔。次序唔可以反：先落內容（令 IsDirty=true、標題帶 •），
    /// 後落路徑（標題變成原檔名）。反咗嘅話新 Document 會當「同磁碟一致」嘅乾淨文檔，用戶一閂就冇咗。
    /// </summary>
    private static Document BuildRestoredDocument(DraftStore.DraftEntry entry)
    {
        var document = new Document { Content = entry.Content };
        if (!string.IsNullOrEmpty(entry.OriginalPath))
            document.Metadata.FilePath = entry.OriginalPath;
        return document;
    }

    /// <summary>
    /// 窗口正常關閉時收尾——確認冇未處理變更之後，呢個窗口嘅草稿全部唔再需要
    /// （唔清嘅話下次開機會誤報「上次未儲存」）。崩潰／kill 行唔到呢度，所以嗰啲草稿照留。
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
            // 收尾失敗唔准影響關窗。
        }
        _drafts.Dispose();
    }

    /// <summary>測試收尾用（等同關窗收尾，但唔刪草稿——測試要驗證草稿內容）。</summary>
    internal void DisposeAutosave()
    {
        _autosaveTimer?.Stop();
        _autosaveTimer = null;
        _drafts.Dispose();
    }

    /// <summary>
    /// 衝突確認後（UI 線程）：先鎖編輯（只鎖受影響文件），再行三選一流程。
    /// </summary>
    private void OnConflictDetected(IDocument document)
    {
        if (document is not Document doc)
            return;
        doc.IsConflictLocked = true;
        ShowExternalChangeWarning(doc);
    }

    /// <summary>
    /// 一級警告流程（MessageBox 級別、妨礙性大）：三按鈕三選一。
    /// ・重新整理 + 另存新檔並重新整理 → 二重確認窗（確定先繼續；取消就返返去警告）；
    /// ・另存新檔並重新整理 → 直接開另存對話框（另存唔丟資料，唔設二重確認）。
    /// 任何取消＝衝突未處理，警告返嚟再揀（仍然鎖住編輯），直到真正完成一個行動。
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
                $"檔案「{name}」已被其他程式喺磁碟上修改。\n\n請選擇處理方式（未處理完之前，呢個檔案唔可以繼續編輯）：\n\n" +
                "・重新整理　— 顯示磁碟上嘅最新內容（未儲存嘅編輯會作廢）。\n" +
                "・儲存　— 用目前視窗嘅內容覆寫磁碟（外部程式嘅修改會作廢）。\n" +
                "・另存新檔並重新整理　— 先將目前內容另存去其他位置，再載入磁碟上嘅最新內容。",
                "記事本",
                "重新整理", "儲存", "另存新檔並重新整理");

            switch (result)
            {
                case MessageBoxResult.Yes: // 重新整理
                    if (ConfirmOverride("未儲存的編輯會遺失，真的確定嗎?")
                        && ReloadFromDiskAndResolve(document))
                        return;
                    break;

                case MessageBoxResult.No: // 儲存
                    if (ConfirmOverride("外部編輯會遺失，真的確定嗎?")
                        && SaveLocalToDiskAndResolve(document))
                        return;
                    break;

                case MessageBoxResult.Cancel: // 另存新檔並重新整理（唔設二重確認）
                    if (SaveAsElsewhereAndReload(document))
                        return;
                    break;

                default: // 理論上唔會（MessageBox 失敗）：唔好無限彈框，收工
                    return;
            }
        }
    }

    /// <summary>二重確認框：確定先繼續（取消 → False → 返返去一級警告）。</summary>
    private bool ConfirmOverride(string message)
        => NativeMessageBox.ShowOkCancel(GetOwner(), message, "記事本") == MessageBoxResult.OK;

    /// <summary>「重新整理」：丟棄內存編輯、由磁碟重載、追平基線、解鎖。</summary>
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
            NativeMessageBox.ShowError(GetOwner(), $"無法重新載入檔案：\n{path}\n\n{ex.Message}", "記事本");
            return false;
        }
    }

    /// <summary>「儲存」：內存內容寫入磁碟（自激防護由 OnSelfSaved 追平基線），解鎖。</summary>
    private bool SaveLocalToDiskAndResolve(Document document)
    {
        var path = document.Metadata.FilePath;
        if (string.IsNullOrEmpty(path))
            return false;
        try
        {
            _documentService.Save(document); // 同正常 Ctrl+S 同一條管線
            _conflictMonitor.OnSelfSaved(document);
            ResolveConflict(document);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            NativeMessageBox.ShowError(GetOwner(), $"無法寫入磁碟：\n{path}\n\n{ex.Message}", "記事本");
            return false;
        }
    }

    /// <summary>
    /// 「另存新檔並重新整理」：內存編輯寫去用戶另選嘅位置（原編輯保留喺另存檔），
    /// 再從原路徑磁碟重載（編輯區顯示磁碟版、唔 repoint 文件），解鎖。
    /// </summary>
    private bool SaveAsElsewhereAndReload(Document document)
    {
        var originalPath = document.Metadata.FilePath;
        if (string.IsNullOrEmpty(originalPath))
            return false;

        var targetPath = OpenSaveFileDialogHandler?.Invoke(); // SaveFileDialog（用戶自由選位置）
        if (string.IsNullOrEmpty(targetPath))
            return false; // 用戶取消另存 → 返去一級警告再揀

        try
        {
            File.WriteAllText(targetPath, document.Content); // 原內存編輯留在另存檔
            document.Content = File.ReadAllText(originalPath); // 編輯區＝磁碟原版
            document.MarkSaved();
            ResolveConflict(document);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            NativeMessageBox.ShowError(GetOwner(), $"另存或重新載入失敗：\n{ex.Message}", "記事本");
            return false;
        }
    }

    private void ResolveConflict(IDocument document)
    {
        _conflictMonitor.OnResolved(document); // 收返警告狀態＋基線追平磁碟
        if (document is Document doc)
            doc.IsConflictLocked = false;     // 解鎖（瀏覽態嘅只讀唔會誤解禁——算式係 OR）
    }

    private IntPtr GetOwner()
        => MainWindowHandleProvider?.Invoke() ?? IntPtr.Zero;
}
