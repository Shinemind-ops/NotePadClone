using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Navigation;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;

using MaterialDesignThemes.Wpf;

using Microsoft.Win32;

using System.Windows.Interop;

using NotePadClone.DocumentModel;
using NotePadClone.Services;
using NotePadClone.ViewModels;

using WpfEssentials.Base;

namespace NotePadClone
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// inherits from WindowChromeCommands
    /// </summary>
    public partial class MainWindow : Window
    {
        readonly IWindowService? _windowService;
        readonly MainWindowVm? _viewModel;
        readonly SettingsService? _settingsService; // feeds the default-settings panel

        // ===== 右下角斜角 resize 命中帶 =====
        // WPF 默認 resize 命中區(WindowChrome ResizeBorderThickness=10)太窄,Windows 原生記事本
        // 喺右下角容易命中;用 WM_NCHITTEST 喺右下角畫一條 ≥20px 嘅命中帶,愈大愈易命中。
        // 同一套帶鏡像一份到左下方(HTBOTTOMLEFT)——原生記事本左右下角都易命中,得一隻角好唔一致。
        // 再補齊上兩角(HTTOPLEFT/HTTOPRIGHT)同頂邊/左邊(HTTOP/HTLEFT)——四角＋四邊全套對稱。
        private const int WM_NCHITTEST = 0x0084;

        // 最大化尺寸——冇處理嘅話自訂 WindowChrome 會鋪滿整個顯示器(遮住任務欄)。
        private const int WM_GETMINMAXINFO = 0x0024;
        private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

        // HT* 命中碼(WinUser.h)
        private const int HTLEFT = 10;
        private const int HTRIGHT = 11;
        private const int HTTOP = 12;
        private const int HTTOPLEFT = 13;
        private const int HTTOPRIGHT = 14;
        private const int HTBOTTOM = 15;
        private const int HTBOTTOMLEFT = 16;
        private const int HTBOTTOMRIGHT = 17;

        private const int SM_CXSIZEFRAME = 32;
        private const int SM_CXPADDEDBORDER = 92;

        private HwndSource? _windowSource;
        private int _resizeBand = -1;

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        /// <summary>WM_GETMINMAXINFO 嘅 lParam 指向嘅結構(欄位順序／大小唔可以改)。</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        /// <summary>
        /// resize 命中帶寬度 = 系統邊框基準(SM_CXSIZEFRAME+SM_CXPADDEDBORDER)再加寬,下限 20px。
        /// 對角帶同底/右邊緣命中帶共用同一個 band;左下角斜角帶亦用同一個 band(左右對稱)。
        /// </summary>
        private int ResizeBand
        {
            get
            {
                if (_resizeBand < 0)
                    _resizeBand = Math.Max(20, GetSystemMetrics(SM_CXSIZEFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER) + 6);
                return _resizeBand;
            }
        }

        /// <summary>
        /// WM_NCHITTEST hook——擴大右下角斜角命中帶。
        /// 同一條帶鏡像到左下角(HTBOTTOMLEFT)。
        /// 補齊上兩角(HTTOPLEFT/HTTOPRIGHT)＋頂邊(HTTOP)／左邊(HTLEFT)——四角四邊全套對稱。
        /// 順手處理 WM_GETMINMAXINFO(最大化只准佔工作區,唔准遮任務欄)。
        /// 紅線:
        /// 1. Maximized 時命中測試唔郁(直接交由默認處理);WM_GETMINMAXINFO 照處理;
        /// 2. 命中帶外零變化(return 0,交返 WindowChrome/DefWindowProc);
        /// 3. caption 三粒系統按鈕(最小化／最大化／關閉)嘅實際 Rect 優先交返默認,唔 resize 帶搶;
        /// 4. 下面兩角／右／底嘅命中碼同上面完全一致(次序都冇改)。
        /// </summary>
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            // 最大化尺寸——唔理 WindowState(訊息係喺最大化之前送嚟嘅)。
            if (msg == WM_GETMINMAXINFO)
                return HandleGetMinMaxInfo(hwnd, lParam, ref handled);

            if (msg != WM_NCHITTEST || WindowState == WindowState.Maximized)
                return IntPtr.Zero;

            // lParam: screen 座標 (LOWORD=x, HIWORD=y)
            int x = (short)(lParam.ToInt64() & 0xFFFF);
            int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);

            GetWindowRect(hwnd, out RECT rect);

            // 窗口外(座標根本唔喺窗口內):唔關我哋事。
            int dxl = x - rect.Left;
            int dyt = y - rect.Top;
            int dxr = rect.Right - x;
            int dyb = rect.Bottom - y;
            if (dxl < 0 || dyt < 0 || dxr < 0 || dyb < 0)
                return IntPtr.Zero;

            // 紅線:caption 三粒系統按鈕嘅命中區優先交返默認。
            // 真係同右上角斜角帶重叠(掣由窗口右上角入 11px 起、32×32),依規格紅線讓路:
            // 唔准退化,重叠嗰橛由 WindowChrome 自己處理(HTCLOSE 等)。
            if (IsOverCaptionButton(rect, x, y))
                return IntPtr.Zero;

            int band = ResizeBand;

            bool left = dxl <= band, right = dxr <= band;
            bool top = dyt <= band, bottom = dyb <= band;

            // 帶外:完全交回默認行為,零變化。
            if (!left && !right && !top && !bottom)
                return IntPtr.Zero;

            // 角優先,次序同上面一致(右／右下先行＝零回歸):
            // 窗口窄到兩隻角重叠時,右下 > 右上 > 右 > 左下 > 左上 > 底 > 頂 > 左。
            // 角一定要擺喺邊之前:邊嘅條件(例如 dyb ≤ band)對角一樣成立,
            // 擺後就會淨係得 HTRIGHT/HTBOTTOM(只可單方向拉)。
            int hit;
            if (right && bottom) hit = HTBOTTOMRIGHT;
            else if (right && top) hit = HTTOPRIGHT;
            else if (right) hit = HTRIGHT;
            else if (left && bottom) hit = HTBOTTOMLEFT;
            else if (left && top) hit = HTTOPLEFT;
            else if (bottom) hit = HTBOTTOM;
            else if (top) hit = HTTOP;
            else if (left) hit = HTLEFT;
            else return IntPtr.Zero;

            handled = true;
            return (IntPtr)hit;
        }

        /// <summary>
        /// WM_GETMINMAXINFO——最大化尺寸夾返落「該顯示器嘅工作區」。
        /// 根因:自訂 WindowChrome 下完全冇處理呢個訊息,Windows 用預設值＝鋪滿整個顯示器(連任務欄)。
        /// 修法:MonitorFromWindow(窗口邊個 mon 就用邊個)＋GetMonitorInfo 讀 rcWork,
        /// 填 ptMaxPosition(工作區左上角,監視器相對)＋ptMaxSize(工作區大小)＋ptMaxTrackSize。
        /// handled = true:唔畀後面 WPF 嘅 WindowChrome 再改返做「整個顯示器」。
        /// </summary>
        private IntPtr HandleGetMinMaxInfo(IntPtr hwnd, IntPtr lParam, ref bool handled)
        {
            var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero)
                return IntPtr.Zero;

            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(monitor, ref mi))
                return IntPtr.Zero;

            var (maxX, maxY, maxW, maxH) = MaximizeBounds.FromMonitorAndWork(
                mi.rcMonitor.Left, mi.rcMonitor.Top,
                mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);

            var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            mmi.ptMaxPosition.X = maxX;
            mmi.ptMaxPosition.Y = maxY;
            mmi.ptMaxSize.X = maxW;
            mmi.ptMaxSize.Y = maxH;
            // ptMaxTrackSize＝工作區大小,但唔可以細過系統本身嘅 MinTrackSize
            // (填一組自相矛盾嘅數,Windows 會當冇填過)。
            mmi.ptMaxTrackSize.X = Math.Max(maxW, mmi.ptMinTrackSize.X);
            mmi.ptMaxTrackSize.Y = Math.Max(maxH, mmi.ptMinTrackSize.Y);
            Marshal.StructureToPtr(mmi, lParam, false);

            handled = true;
            return IntPtr.Zero;
        }

        // ===== caption 三粒系統按鈕嘅命中區(讓路用) =====
        private static readonly string[] CaptionButtonPartNames =
        {
            "PART_MinimizeButton", "PART_MaximizeButton", "PART_RestoreButton", "PART_CloseButton",
        };

        /// <summary>
        /// 掣 Rect 以外仲要讓路幾多 px。規格紅線寫嘅係「caption 區內只喺 X 坐標唔喺按鈕區時
        /// 先回 HTTOPRIGHT/HTTOPLEFT」＝按鈕實際命中區（唔加料）,所以呢度係 0。
        /// 唔使再加安全邊:上面 CaptionButtonRects 已經係向外取整（左上 Floor、右下 Ceiling）,
        /// 高 DPI 下嘅半像素誤差最多只會令保護區闊 1px（寧願多讓 1px,都唔好搶咗掣 1px）。
        /// 另一方向嘅誤差（保護區縮 1px）唔會發生:Floor/Ceiling 只會向外,唔會向內。
        /// </summary>
        private const int CaptionButtonSlackPx = 0;

        private (int Left, int Top, int Right, int Bottom)[]? _captionButtonRects;
        private (int Left, int Top, int Width, int Height, int State, double DpiX, double DpiY) _captionButtonKey;

        /// <summary>
        /// caption 三粒按鈕嘅 screen 座標 Rect(由視覺樹實測,唔係硬編 32×32)。
        /// 版面只「窗口位置／尺寸／DPI／最大化狀態」變陣變,用呢個 key 快取——
        /// WM_NCHITTEST  mouse move 期間會密密送,唔可以每次都行視覺樹。
        /// </summary>
        private (int Left, int Top, int Right, int Bottom)[] CaptionButtonRects(in RECT rect)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var key = (rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
                       (int)WindowState, dpi.DpiScaleX, dpi.DpiScaleY);
            if (_captionButtonRects is not null && _captionButtonKey.Equals(key))
                return _captionButtonRects;

            var list = new List<(int, int, int, int)>();
            foreach (var partName in CaptionButtonPartNames)
            {
                if (Template?.FindName(partName, this) is not FrameworkElement fe ||
                    fe.Visibility != Visibility.Visible ||
                    fe.ActualWidth <= 0 || fe.ActualHeight <= 0)
                    continue;
                try
                {
                    var topLeft = fe.PointToScreen(new Point(0, 0));
                    var bottomRight = fe.PointToScreen(new Point(fe.ActualWidth, fe.ActualHeight));
                    list.Add(((int)Math.Floor(topLeft.X), (int)Math.Floor(topLeft.Y),
                              (int)Math.Ceiling(bottomRight.X), (int)Math.Ceiling(bottomRight.Y)));
                }
                catch (InvalidOperationException)
                {
                    // 視覺樹未接好(極早／極晚):當佢唔存在,唔准炸 WM_NCHITTEST。
                }
            }

            _captionButtonRects = list.ToArray();
            _captionButtonKey = key;
            return _captionButtonRects;
        }

        /// <summary>座標(screen)係唔係落喺 caption 按鈕嘅實際 Rect 內。</summary>
        private bool IsOverCaptionButton(in RECT rect, int x, int y)
        {
            foreach (var b in CaptionButtonRects(rect))
            {
                if (x >= b.Left - CaptionButtonSlackPx && x < b.Right + CaptionButtonSlackPx &&
                    y >= b.Top - CaptionButtonSlackPx && y < b.Bottom + CaptionButtonSlackPx)
                    return true;
            }
            return false;
        }

        public MainWindow()
        {
            InitializeComponent();
        }

        public MainWindow(MainWindowVm viewModel, IWindowService windowService, SettingsService settingsService) : this()
        {
            _windowService = windowService;
            _viewModel = viewModel;
            _settingsService = settingsService;
            DataContext = _viewModel;
        }

        /// <summary>
        /// mod: ask about unsaved changes before the window closes.
        /// </summary>
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (_viewModel is not null && !_viewModel.ConfirmCloseWindow())
            {
                e.Cancel = true;
                return;
            }

            _viewModel?.DisposeConflictMonitor(); // 釋放所有檔案 watcher
            // 正常關窗（用戶已經逐個文件確認過）＝草稿全部唔再需要，清走免得下次開機誤報。
            // 崩潰／被 kill 行唔到呢度——所以嗰啲情況草稿照留，重開就有得救。
            _viewModel?.OnWindowClosedCleanup();
            base.OnClosing(e);
        }

        /// <summary>
        /// 窗口銷毀時解除 WM_NCHITTEST hook(唔解除都會隨 hwnd 銷毀,呢度顯式清理).
        /// </summary>
        protected override void OnClosed(EventArgs e)
        {
            _windowSource?.RemoveHook(WndProc);
            _windowSource = null;
            base.OnClosed(e);
        }

        /// <summary>
        /// 焦點回到窗口時兜底比對磁碟基線——外部改動偵測雙保險 ②
        /// （watcher 事件丟失都有 Activated 呢條後備道路）。
        /// </summary>
        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            _viewModel?.PollExternalChanges();
        }

        /// <summary>
        /// mod: reliable Cut (copy selection + delete it). We intercept Cut in the Window's
        /// PreviewExecuted stage — this runs BEFORE the TextBox class handler for Cut, so the
        /// built-in cut (whose delete step gets reverted by the editor's TwoWay Text binding)
        /// never runs. Serves both Ctrl+X and the context menu.
        /// </summary>
        private void OnPreviewExecuted(object sender, ExecutedRoutedEventArgs e)
        {
            // Eliminate the remaining clipboard-blocking sources — WPF's built-in TextBox copy (Ctrl+C / right-click copy)
            // also calls OpenClipboard synchronously on the UI thread; any local clipboard-chain tool grabbing the lock freezes us ~0.5s.
            // Intercept in PreviewExecuted (pipeline stage, before the TextBox class handler), same as Cut, and
            // route the write through ClipboardWriter (a persistent STA worker thread) so the UI thread returns immediately.
            if (e.Command == ApplicationCommands.Copy)
            {
                if (e.OriginalSource is TextBox copyBox && copyBox.SelectionLength > 0)
                {
                    ClipboardWriter.WriteText(copyBox.SelectedText);
                    e.Handled = true;
                    return;
                }

                // Markdown browse-mode body paragraphs/titles. WPF's built-in FlowDocumentScrollViewer
                // copy calls Clipboard.SetDataObject synchronously on the UI thread — the same ~0.5s freeze
                // Already fixed for TextBox. Route the FlowDocument selection's plain text through ClipboardWriter instead.
                if (e.OriginalSource is FlowDocumentScrollViewer viewer && !viewer.Selection.IsEmpty)
                {
                    ClipboardWriter.WriteText(viewer.Selection.Text);
                    e.Handled = true;
                }
                return;
            }

            if (e.Command != ApplicationCommands.Cut)
                return;

            if (e.OriginalSource is not TextBox box || box.SelectionLength == 0)
            {
                // Nothing to cut; swallow the broken built-in anyway.
                e.Handled = true;
                return;
            }

            var selected = box.SelectedText;
            var caret = box.SelectionStart;

            // Delete first — this order cannot be undone by the binding.
            box.SelectedText = string.Empty;
            box.CaretIndex = caret;

            e.Handled = true;

            // Write the clipboard AFTER returning to the message loop, via the shared
            // ClipboardWriter (Dispatcher.Background + try/catch + up to 3 retries).
            // Clipboard.SetText blocks the UI thread until clipboard-chain listeners
            // (history/sync tools) acknowledge; doing it inline stalls the paint and the
            // deleted text visibly lingers (~0.4s). Background priority = runs after
            // rendering is done.
            ClipboardWriter.WriteText(selected);
        }

        // ===== 分頁條最右端 [+] 按鈕嘅高度同步 =====
        //
        // 需求係「視覺上跟分頁同一條、貼齊高度」。分頁條嘅高度唔係一個常數（主題版本、字體縮放、DPI
        // 都會影響），所以唔硬編數字：攞第一個 TabItem 容器嘅 ActualHeight 做 [+] 嘅高度，
        // 之後每次 SizeChanged 再跟（換主題／改縮放／DPI 變都一樣貼齊）。
        //
        // 點解係 TabItem 而唔係 TabPanel：實測（Release build 視覺樹 dump）MaterialDesign 4.9 嘅
        // TabControl 模板，分頁條 items host 係一個普通 StackPanel（喺 ScrollViewer 入面），
        // 唔係 WPF 標準嘅 TabPanel——搵 TabPanel 永遠搵唔到。TabItem 容器兩邊都一定有，
        // 而且佢嘅高度就係「分頁條嗰一行」嘅視覺高度。
        //
        // 揀呢個做法而唔改 TabControl 嘅 ControlTemplate：MaterialDesign 個模板內容喺 DLL 嘅
        // BAML 度，整個模板覆蓋要連 ColorZone／ScrollViewer／選中指示一齊重寫，回歸面大；
        // 外掛一欄只係加嘢，唔郁原有分頁行為。

        private TabItem? _tabStripItem;

        private void HookAddTabButtonHeight()
        {
            _tabStripItem = GetFirstTabItem();
            if (_tabStripItem is null)
            {
                // 罕見：Loaded 嗰刻容器仲未生成。下一個 dispatcher cycle 再試一次，唔無限重試。
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    _tabStripItem = GetFirstTabItem();
                    if (_tabStripItem is null)
                        return;
                    _tabStripItem.SizeChanged += OnTabStripSizeChanged;
                    SyncAddTabButtonHeight();
                }));
                return;
            }
            _tabStripItem.SizeChanged += OnTabStripSizeChanged;
            SyncAddTabButtonHeight();
        }

        /// <summary>第一個分頁容器——生成器攞唔到就落視覺樹搵（兩條路都唔得＝null）。</summary>
        private TabItem? GetFirstTabItem()
            => EditorTabControl?.ItemContainerGenerator.ContainerFromIndex(0) as TabItem
               ?? FindVisualDescendant<TabItem>(EditorTabControl);

        private void OnTabStripSizeChanged(object sender, SizeChangedEventArgs e)
            => SyncAddTabButtonHeight();

        private void SyncAddTabButtonHeight()
        {
            var height = _tabStripItem?.ActualHeight ?? 0;
            // 攞唔到分頁高度（0／容器未生成）就唔設 Height，維持按鈕樣式本身嘅自然高度，唔會縮到冇。
            if (height > 0 && AddTabButton is not null)
            {
                // 按鈕四周留 6px 呼吸位（XAML Margin=2,6,4,6），圓角框唔食滿成行
                AddTabButton.Height = Math.Max(20, height - 12);
                // 分頁條滾動容器右側 Margin——物理縮短視口，分頁任何滾動位置都繪唔入
                // [+] 地盤（Padding/Clip 均不改變 UIA 界、實證無效，已棄）。只影響 48px header 行。
                InsetTabStripBesidePlus();
            }
        }

        /// <summary>
        /// MaterialDesign 4.9 分頁條 items host 係 ScrollViewer 入面一個普通 StackPanel
        /// （視覺樹實證）。俾呢個 ScrollViewer 加右 Margin = [+] 實測寬＋margin＋安全餘量，
        /// 分頁區右緣物理停喺 [+] 左緣之前——零重疊、無全高白欄（[+] 底下露出嘅係 TabControl 背景，
        /// 同瀏覽器分頁條收線一模一樣）。跟住 SizeChanged 重算。
        /// </summary>
        private ScrollViewer? _tabStripScroller;
        private bool _insetHooked;

        private void InsetTabStripBesidePlus()
        {
            if (_tabStripItem is null) return;
            _tabStripScroller ??= FindVisualAncestor<ScrollViewer>(_tabStripItem);
            var scroller = _tabStripScroller;
            if (scroller is null || AddTabButton is null) return;

            if (!_insetHooked)
            {
                _insetHooked = true;
                scroller.SizeChanged += (_, _) => InsetTabStripBesidePlus();
                AddTabButton.SizeChanged += (_, _) => InsetTabStripBesidePlus();
            }

            var inset = AddTabButton.ActualWidth + 16; // 32 + margin(2+4) + 安全餘量
            var m = scroller.Margin;
            if (Math.Abs(m.Right - inset) > 0.5)
                scroller.Margin = new Thickness(m.Left, m.Top, inset, m.Bottom);
        }
        /// <summary>視覺樹深度優先搵第一個 T（由 root 自己開始唔算）。</summary>
        private static T? FindVisualDescendant<T>(DependencyObject? root) where T : DependencyObject
        {
            if (root is null)
                return null;
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T hit)
                    return hit;
                var found = FindVisualDescendant<T>(child);
                if (found is not null)
                    return found;
            }
            return null;
        }

        // ===== mod: tab drag-reorder =====

        private const string TabDragFormat = "NotePadClone.TabItem";

        private Point _tabDragStart;
        private TabItem? _draggedTab;

        private void OnTabControlPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _draggedTab = FindVisualAncestor<TabItem>(e.OriginalSource as DependencyObject);
            _tabDragStart = e.GetPosition(null);
        }

        private void OnTabControlMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || _draggedTab is null)
                return;

            var diff = _tabDragStart - e.GetPosition(null);
            if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            DragDrop.DoDragDrop(_draggedTab, new DataObject(TabDragFormat, _draggedTab), DragDropEffects.Move);
            _draggedTab = null;
        }

        private void OnTabControlDrop(object sender, DragEventArgs e)
        {
            // v1.2.1: drag files from Explorer/Desktop into the window → open directly (path gets revealed in the tree).
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                DropFilesOntoWindow(e);
                return;
            }

            if (_draggedTab is null
                || sender is not TabControl tabs
                || tabs.DataContext is not MainWindowVm vm)
                return;

            var target = FindVisualAncestor<TabItem>(e.OriginalSource as DependencyObject);
            if (target is null || ReferenceEquals(target, _draggedTab))
                return;

            var from = vm.Documents.IndexOf((IDocument)_draggedTab.DataContext);
            var to = vm.Documents.IndexOf((IDocument)target.DataContext);

            if (from >= 0 && to >= 0)
                vm.Documents.Move(from, to);
        }

        private static T? FindVisualAncestor<T>(DependencyObject? current) where T : DependencyObject
        {
            while (current is not null && current is not T)
                current = GetParentSafe(current);

            return current as T;
        }

        /// <summary>
        /// v1.2 crash fix: walking up to the parent node must be fault-tolerant.
        /// VisualTreeHelper.GetParent only accepts Visual/Visual3D; content elements in Markdown
        /// browse mode (FlowDocument / Run / Paragraph etc.) are not Visuals — passing them throws
        /// InvalidOperationException ("not a Visual or Visual3D") and kills the whole process.
        /// For non-visual nodes, walk up via LogicalTreeHelper instead; on any exception treat as no parent and return null safely.
        /// </summary>
        private static DependencyObject? GetParentSafe(DependencyObject node)
        {
            if (node is Visual || node is Visual3D)
            {
                try
                {
                    return VisualTreeHelper.GetParent(node);
                }
                catch (InvalidOperationException)
                {
                    // Rare case (node not yet connected to the tree, etc.): fall back to the logical tree; if that fails, treat as no parent.
                    return LogicalTreeHelper.GetParent(node);
                }
            }

            // Content elements (FlowDocument and its Run/Paragraph/Table...) can only find their parent via the logical tree.
            return LogicalTreeHelper.GetParent(node);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_viewModel is null) throw new InvalidOperationException("View model is null.");
            if (_windowService is null) throw new InvalidOperationException("Window service is null.");

            // 安裝 WM_NCHITTEST hook 擴張右下角斜角 resize 命中帶
            // (WindowsChrome 本身嘅 ResizeBorderThickness=10 太窄,難命中)。
            _windowSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _windowSource?.AddHook(WndProc);

            _windowService.SubscribeToWindowEvents(this);
            // 掛埋原本嘅主題切換事件——MD 瀏覽模式嘅表格線／分隔線／引用邊框要跟夜間模式轉色。
            _viewModel.SwitchThemeAction = () =>
            {
                _windowService.SwitchWindowTheme(this);
                MarkdownToFlowDocument.ApplyTheme(_viewModel.IsDarkTheme);
            };

            // apply the window's own default theme now (App.xaml always boots dark).
            // Needed when the persisted new-window default is light; harmless (idempotent) otherwise.
            _viewModel.SwitchThemeAction?.Invoke();

            _viewModel.OpenFileSelectionDialogHandler = () => OpenFileDialog(new OpenFileDialog());
            _viewModel.OpenSaveFileDialogHandler = () => OpenFileDialog(new SaveFileDialog());

            // 一級警告用原生 MessageBox＋以主窗口做 owner（遮得住、要人處理完先繼續到）。
            _viewModel.MainWindowHandleProvider = () => new WindowInteropHelper(this).Handle;

            // 「新檔默認值設置…」彈出默認態面板（以本視窗為 Owner；套用目前主題；回傳有無按確定）。
            _viewModel.OpenDefaultSettingsHandler = () =>
            {
                if (_settingsService is null)
                    return false;
                var dialog = new Controls.DefaultSettingsWindow(_settingsService, _viewModel.IsDarkTheme) { Owner = this };
                return dialog.ShowDialog() == true;
            };

            // v1.2.1: "Open Folder..." uses the .NET 8 native folder picker.
            _viewModel.OpenFolderDialogHandler = () =>
            {
                var dialog = new OpenFolderDialog { Title = "選擇文件列表根資料夾" };
                return dialog.ShowDialog() == true && Directory.Exists(dialog.FolderName)
                    ? dialog.FolderName
                    : null;
            };

            // v1.2 mod: when toggling the sidebar, set the sidebar column width to 0 or restore it, fully reverting the editor to the v1.1 layout.
            // same treatment for the right sidebar (原狀態欄開關面板).
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            ApplySidebarColumnWidth();
            ApplyRightSidebarColumnWidth();

            // [+] 按鈕貼齊分頁條高度（版面已經行完第一次 layout，TabItem 實測得到）。
            HookAddTabButtonHeight();

            // 啟動掃描 autosave 草稿——上次崩潰／被 kill 嘅未儲存內容喺呢度救返。
            // 排喺 Background：等窗口出咗嚟先問，個模態框有個清楚嘅上下文（唔會阻住首次繪製）。
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                try
                {
                    _viewModel.RestoreDraftsOnStartup();
                }
                catch (Exception ex)
                {
                    // 恢復流程失敗唔准阻住開機（數據仍然喺 .draft 度，下次再試）——但一定要留低記錄。
                    Services.ErrorLog.Append(ex);
                }
            }));
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainWindowVm.ShowSidePanel))
                ApplySidebarColumnWidth();
            if (e.PropertyName == nameof(MainWindowVm.ShowRightSidebar))
                ApplyRightSidebarColumnWidth();
        }

        private void ApplySidebarColumnWidth()
        {
            if (_viewModel is null)
                return;
            SidebarColumn.Width = new GridLength(_viewModel.ShowSidePanel ? Math.Max(40, _viewModel.SidebarWidth) : 0);
        }

        private void OnExplorerSplitterDragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (_viewModel is null)
                return;
            var width = SidebarColumn.ActualWidth;
            if (width >= 40)
                _viewModel.SidebarWidth = width;
        }

        // ===== right-sidebar visibility/width (mirrors the left-sidebar pattern) =====

        private void ApplyRightSidebarColumnWidth()
        {
            if (_viewModel is null)
                return;
            RightSidebarColumn.Width = new GridLength(_viewModel.ShowRightSidebar ? Math.Max(40, _viewModel.RightSidebarWidth) : 0);
        }

        private void OnRightSidebarSplitterDragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (_viewModel is null)
                return;
            var width = RightSidebarColumn.ActualWidth;
            if (width >= 40)
                _viewModel.RightSidebarWidth = width;
        }

        private void OnExplorerTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (e.NewValue is not FileExplorerItem item)
                return;

            // v1.2.1 StackOverflow fix: while a programmatic reveal is inside SelectItem (IsProgrammaticSelect=true),
            // return directly here, breaking the self-locking loop "Select→IsSelected binding sync→handleSelected→event→Select again"
            // (the dump shows the whole thread stacking TreeViewItem.Select/ChangeSelection frame over frame until the stack blows with
            // 0xC0000409). Only a real user click on the tree opens a file; programmatic selection must not re-enter.
            if (_viewModel is { IsProgrammaticSelect: true })
                return;
            if (item.IsTextFile)
                _viewModel?.OpenFileFromExplorer(item.FullPath);

            // v1.2.1 reveal (auto-locate): after external open/drop, when the tree selects the target, scroll it into view and focus it.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (e.NewValue is not FileExplorerItem sel)
                    return;
                var tvi = FindTreeViewItemContainer(ExplorerTree, sel);
                tvi?.BringIntoView();
                tvi?.Focus();
            }));
        }

        // ===== v1.2.1 file-list context menu =====

        private void OnExplorerRefreshClick(object sender, RoutedEventArgs e)
        {
            _viewModel?.RefreshExplorerNode(GetContextItem(sender));
        }

        private void OnExplorerOpenInExplorerClick(object sender, RoutedEventArgs e)
        {
            var item = GetContextItem(sender);
            if (item is null)
                return;
            try
            {
                // File node: open Explorer with the file selected; folder node: open the folder directly.
                var args = item.IsDirectory
                    ? $"\"{item.FullPath}\""
                    : $"/select,\"{item.FullPath}\"";
                System.Diagnostics.Process.Start("explorer.exe", args);
            }
            catch (Exception)
            {
                // Explorer launch failure: ignore (nothing in the app depends on it).
            }
        }

        private void OnExplorerSetRootClick(object sender, RoutedEventArgs e)
        {
            var item = GetContextItem(sender);
            if (item is not { IsDirectory: true })
                return;
            // Manual root lock: auto-follow is disabled immediately — control goes back to the user.
            _viewModel?.LockExplorerRoot(item.FullPath);
        }

        private void OnExplorerDeleteClick(object sender, RoutedEventArgs e)
        {
            var item = GetContextItem(sender);
            if (item is null || item.IsDirectory || !File.Exists(item.FullPath))
                return;

            var name = item.Name;
            var result = MessageBox.Show(
                $"確定要刪除「{name}」嗎？\n\n此檔案會移到資源回收筒。",
                "記事本",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (result != MessageBoxResult.Yes)
                return;

            try
            {
                // Delete to Recycle Bin, not permanently. (UIOption lives in the Microsoft.VisualBasic.FileIO namespace.)
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    item.FullPath,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                _viewModel?.RefreshExplorerNode(item);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"刪除失敗：\n{ex.Message}", "記事本", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static FileExplorerItem? GetContextItem(object sender)
        {
            // The sender of MenuItem.Click is the MenuItem itself; its DataContext is inherited from the ContextMenu (= the tree node).
            return (sender as MenuItem)?.DataContext as FileExplorerItem;
        }

        // ===== v1.2.1 drag-and-drop open =====

        private void DropFilesOntoWindow(DragEventArgs e)
        {
            if (_viewModel is null)
                return;
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files)
                return;
            foreach (var file in files)
            {
                if (File.Exists(file))
                    _viewModel.OpenFileFromExplorer(file);
            }
        }

        // ===== v1.2.1 tree container lookup (used for reveal scrolling) =====

        private static TreeViewItem? FindTreeViewItemContainer(ItemsControl parent, object item)
        {
            var container = parent.ItemContainerGenerator.ContainerFromItem(item) as TreeViewItem;
            if (container is not null)
                return container;
            foreach (var child in parent.Items)
            {
                var childContainer = parent.ItemContainerGenerator.ContainerFromItem(child) as TreeViewItem;
                if (childContainer is null)
                    continue;
                var found = FindTreeViewItemContainer(childContainer, item);
                if (found is not null)
                    return found;
            }
            return null;
        }

        private static string? OpenFileDialog(FileDialog dialog)
        {
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }
    }
}