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

        // ===== Bottom-right diagonal resize hit band =====
        // WPF's default resize hit zone (WindowChrome ResizeBorderThickness=10) is too narrow, while native Windows Notepad
        // is easy to hit at the bottom-right; draw a ≥20px hit band there via WM_NCHITTEST — the larger, the easier to hit.
        // Mirror the same band to the bottom-left (HTBOTTOMLEFT) — native Notepad is easy to hit at both bottom corners; only one corner is inconsistent.
        // Also add the two top corners (HTTOPLEFT/HTTOPRIGHT) and the top/left edges (HTTOP/HTLEFT) — a full symmetric set of four corners plus four edges.
        private const int WM_NCHITTEST = 0x0084;

        // Maximized size — without handling this, custom WindowChrome covers the whole monitor (hiding the taskbar).
        private const int WM_GETMINMAXINFO = 0x0024;
        private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

        // HT* hit-test codes (WinUser.h)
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

        /// <summary>Structure pointed to by WM_GETMINMAXINFO's lParam (field order/size must not change).</summary>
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
        /// Resize hit band width = system frame baseline (SM_CXSIZEFRAME+SM_CXPADDEDBORDER) plus extra, minimum 20px.
        /// The diagonal band shares the same band as the bottom/right edge bands; the bottom-left diagonal band uses it too (left/right symmetric).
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
        /// WM_NCHITTEST hook — widens the bottom-right diagonal resize hit band.
        /// The same band is mirrored to the bottom-left corner (HTBOTTOMLEFT).
        /// Adds the two top corners (HTTOPLEFT/HTTOPRIGHT) plus the top (HTTOP)/left (HTLEFT) edges — a full symmetric set of four corners and four edges.
        /// Also handles WM_GETMINMAXINFO (maximize may only occupy the work area, not cover the taskbar).
        /// Hard constraints:
        /// 1. While maximized the hit test is left untouched (handed to the default handler); WM_GETMINMAXINFO is still handled;
        /// 2. Outside the hit band nothing changes (return 0, back to WindowChrome/DefWindowProc);
        /// 3. The actual Rects of the three caption system buttons (minimize/maximize/close) take priority and go back to the default, not stolen by the resize band;
        /// 4. The hit codes for the two bottom corners/right/bottom are exactly as before (the order is unchanged too).
        /// </summary>
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            // Maximized size — WindowState is ignored (the message arrives before maximizing).
            if (msg == WM_GETMINMAXINFO)
                return HandleGetMinMaxInfo(hwnd, lParam, ref handled);

            if (msg != WM_NCHITTEST || WindowState == WindowState.Maximized)
                return IntPtr.Zero;

            // lParam: screen coordinates (LOWORD=x, HIWORD=y)
            int x = (short)(lParam.ToInt64() & 0xFFFF);
            int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);

            GetWindowRect(hwnd, out RECT rect);

            // Outside the window (the point is not within the window at all): not our concern.
            int dxl = x - rect.Left;
            int dyt = y - rect.Top;
            int dxr = rect.Right - x;
            int dyb = rect.Bottom - y;
            if (dxl < 0 || dyt < 0 || dxr < 0 || dyb < 0)
                return IntPtr.Zero;

            // Hard constraint: the hit zones of the three caption system buttons go back to the default first.
            // They truly overlap the top-right diagonal band (buttons start 11px in from the window's top-right, 32×32), so the hard constraint yields:
            // No regression allowed — the overlapping part is handled by WindowChrome itself (HTCLOSE etc.).
            if (IsOverCaptionButton(rect, x, y))
                return IntPtr.Zero;

            int band = ResizeBand;

            bool left = dxl <= band, right = dxr <= band;
            bool top = dyt <= band, bottom = dyb <= band;

            // Outside the band: fully back to the default behavior, no change.
            if (!left && !right && !top && !bottom)
                return IntPtr.Zero;

            // Corners take priority; the order matches before (right/bottom-right first = zero regression):
            // When the window is narrow enough for corners to overlap: bottom-right > top-right > right > bottom-left > top-left > bottom > top > left.
            // Corners must be placed before edges: an edge condition (e.g. dyb ≤ band) also holds for a corner,
            // so placing them after would leave only HTRIGHT/HTBOTTOM (single-direction resize only).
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
        /// WM_GETMINMAXINFO — clamps the maximized size to "that monitor's work area".
        /// Root cause: with custom WindowChrome this message was never handled, so Windows used the default = covering the whole monitor (taskbar included).
        /// Fix: MonitorFromWindow (use whichever monitor the window is on) + GetMonitorInfo to read rcWork,
        /// then fill ptMaxPosition (work-area top-left, monitor-relative) + ptMaxSize (work-area size) + ptMaxTrackSize.
        /// handled = true: prevents WPF's WindowChrome from changing it back to "the whole monitor".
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
            // ptMaxTrackSize = work-area size, but must not be smaller than the system's own MinTrackSize
            // (a self-contradictory set of values makes Windows treat it as not filled in).
            mmi.ptMaxTrackSize.X = Math.Max(maxW, mmi.ptMinTrackSize.X);
            mmi.ptMaxTrackSize.Y = Math.Max(maxH, mmi.ptMinTrackSize.Y);
            Marshal.StructureToPtr(mmi, lParam, false);

            handled = true;
            return IntPtr.Zero;
        }

        // ===== Hit zones of the three caption system buttons (for yielding) =====
        private static readonly string[] CaptionButtonPartNames =
        {
            "PART_MinimizeButton", "PART_MaximizeButton", "PART_RestoreButton", "PART_CloseButton",
        };

        /// <summary>
        /// How many extra px to yield beyond the button Rect. The spec's hard constraint says "within the caption area, only when the X coordinate is not in the button zone
        /// do we return HTTOPRIGHT/HTTOPLEFT" = the button's actual hit zone (nothing added), so this is 0.
        /// No extra safety margin is needed: CaptionButtonRects above already rounds outward (top-left Floor, bottom-right Ceiling),
        /// so at high DPI a half-pixel error widens the protected zone by at most 1px (better to yield 1px more than to steal 1px from a button).
        /// The opposite error (protected zone shrinking 1px) cannot happen: Floor/Ceiling only rounds outward, never inward.
        /// </summary>
        private const int CaptionButtonSlackPx = 0;

        private (int Left, int Top, int Right, int Bottom)[]? _captionButtonRects;
        private (int Left, int Top, int Width, int Height, int State, double DpiX, double DpiY) _captionButtonKey;

        /// <summary>
        /// Screen-coordinate Rects of the three caption buttons (measured from the visual tree, not hardcoded 32×32).
        /// The layout only changes with "window position/size/DPI/maximized state", so cache with this key —
        /// WM_NCHITTEST is sent continuously during mouse move, so the visual tree cannot be walked every time.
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
                    // Visual tree not connected yet (very early/late): treat it as absent; must not crash WM_NCHITTEST.
                }
            }

            _captionButtonRects = list.ToArray();
            _captionButtonKey = key;
            return _captionButtonRects;
        }

        /// <summary>Whether the (screen) coordinate falls inside a caption button's actual Rect.</summary>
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

            _viewModel?.DisposeConflictMonitor(); // Release all file watchers
            // Normal window close (the user already confirmed every file) means the drafts are no longer needed; clear them so they are not reported spuriously on the next launch.
            // A crash or kill never reaches this point -- so in those cases the drafts stay and can be recovered on restart.
            _viewModel?.OnWindowClosedCleanup();
            base.OnClosing(e);
        }

        /// <summary>
        /// Removes the WM_NCHITTEST hook when the window is destroyed (it would be destroyed with the hwnd anyway; explicit cleanup here).
        /// </summary>
        protected override void OnClosed(EventArgs e)
        {
            _windowSource?.RemoveHook(WndProc);
            _windowSource = null;
            base.OnClosed(e);
        }

        /// <summary>
        /// Fallback comparison against the on-disk baseline when focus returns to the window — a second safeguard for external-change detection (2)
        /// (even if watcher events are lost, Activated is this fallback path).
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
            // eliminate the remaining clipboard-blocking sources — WPF's built-in TextBox copy (Ctrl+C / right-click copy)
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
                // that the TextBox fix above addressed. Route the FlowDocument selection's plain text through ClipboardWriter instead.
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

        // ===== Height sync for the [+] button at the far right of the tab strip =====
        //
        // The requirement is "visually on the same row as the tabs, matching their height". The tab-strip height is not a constant (theme version, font scaling, DPI
        // all affect it), so no hardcoded number: take the first TabItem container's ActualHeight as the [+] height,
        // then re-follow on every SizeChanged (theme switch/scaling change/DPI change all stay aligned).
        //
        // Why TabItem and not TabPanel: measured (Release-build visual-tree dump), MaterialDesign 4.9's
        // TabControl template uses a plain StackPanel as the tab-strip items host (inside a ScrollViewer),
        // not WPF's standard TabPanel — searching for TabPanel never finds anything. TabItem containers always exist on both sides,
        // and its height is exactly the visual height of "the tab-strip row".
        //
        // Choosing this approach instead of changing TabControl's ControlTemplate: MaterialDesign's template content lives in the DLL's
        // BAML, so overriding the whole template means rewriting ColorZone/ScrollViewer/selection indicator together, with a large regression surface;
        // adding an extra column only adds things and leaves the existing tab behavior untouched.

        private TabItem? _tabStripItem;

        private void HookAddTabButtonHeight()
        {
            _tabStripItem = GetFirstTabItem();
            if (_tabStripItem is null)
            {
                // Rare: the container is not generated yet at Loaded. Retry once on the next dispatcher cycle, without infinite retries.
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

        /// <summary>First tab container — if the generator cannot provide it, search the visual tree (both paths failing = null).</summary>
        private TabItem? GetFirstTabItem()
            => EditorTabControl?.ItemContainerGenerator.ContainerFromIndex(0) as TabItem
               ?? FindVisualDescendant<TabItem>(EditorTabControl);

        private void OnTabStripSizeChanged(object sender, SizeChangedEventArgs e)
            => SyncAddTabButtonHeight();

        private void SyncAddTabButtonHeight()
        {
            var height = _tabStripItem?.ActualHeight ?? 0;
            // If the tab height is unavailable (0/container not generated), do not set Height; keep the button style's natural height so it never shrinks away.
            if (height > 0 && AddTabButton is not null)
            {
                // Leave 6px of breathing room around the button (XAML Margin=2,6,4,6) so the rounded frame does not fill the whole row
                AddTabButton.Height = Math.Max(20, height - 12);
                // Right margin on the tab-strip scroll container — physically shortens the viewport so tabs cannot paint into
                // the [+] area at any scroll position (Padding/Clip neither changes the UIA bounds — proven ineffective, abandoned). Only affects the 48px header row.
                InsetTabStripBesidePlus();
            }
        }

        /// <summary>
        /// MaterialDesign 4.9's tab-strip items host is a plain StackPanel inside a ScrollViewer
        /// (proven from the visual tree). Give this ScrollViewer a right Margin = [+] measured width + margin + safety allowance,
        /// so the tab area's right edge physically stops before the [+] left edge — zero overlap, no full-height white column (what shows under [+] is the TabControl background,
        /// exactly like a browser tab strip's edge). Recomputed on SizeChanged.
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

            var inset = AddTabButton.ActualWidth + 16; // 32 + margin(2+4) + safety allowance
            var m = scroller.Margin;
            if (Math.Abs(m.Right - inset) > 0.5)
                scroller.Margin = new Thickness(m.Left, m.Top, inset, m.Bottom);
        }
        /// <summary>Depth-first search of the visual tree for the first T (the root itself does not count).</summary>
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

            // Install the WM_NCHITTEST hook to widen the bottom-right diagonal resize hit band
            // (WindowChrome's own ResizeBorderThickness=10 is too narrow to hit reliably).
            _windowSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _windowSource?.AddHook(WndProc);

            _windowService.SubscribeToWindowEvents(this);
            // Also hook the original theme-switch event — in MD browse mode, table lines/separators/quote borders must follow the dark theme's colors.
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

            // Top-level warnings use a native MessageBox with the main window as owner (it stays on top and blocks until the user handles it).
            _viewModel.MainWindowHandleProvider = () => new WindowInteropHelper(this).Handle;

            // "New-file defaults..." opens the default-settings panel (this window as Owner; applies the current theme; returns whether OK was pressed).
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
                var dialog = new OpenFolderDialog { Title = "Choose the file list root folder" };
                return dialog.ShowDialog() == true && Directory.Exists(dialog.FolderName)
                    ? dialog.FolderName
                    : null;
            };

            // v1.2 mod: when toggling the sidebar, set the sidebar column width to 0 or restore it, fully reverting the editor to the v1.1 layout.
            // same treatment for the right sidebar (the former status-bar toggle panel).
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            ApplySidebarColumnWidth();
            ApplyRightSidebarColumnWidth();

            // [+] button matches the tab-strip height (the first layout pass has completed, so TabItem can be measured).
            HookAddTabButtonHeight();

            // Startup autosave-draft scan -- unsaved content from a previous crash/kill is recovered here.
            // Queued at Background priority: ask after the window appears so the modal has clear context (and never blocks the first paint).
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                try
                {
                    _viewModel.RestoreDraftsOnStartup();
                }
                catch (Exception ex)
                {
                    // A failed recovery must not block startup (the data is still in the .draft file, retried next time) -- but it must be logged.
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
                $"Delete \"{name}\"?\n\nThe file will be moved to the Recycle Bin.",
                "NotePad (Mod)",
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
                MessageBox.Show($"Delete failed:\n{ex.Message}", "NotePad (Mod)", MessageBoxButton.OK, MessageBoxImage.Error);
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