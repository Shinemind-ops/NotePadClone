using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;

namespace NotePadClone.Services;

/// <summary>
/// Native MessageBox helper (standard #32770 dialog, directly locatable via Win32 during testing).
/// (1) Three-button warning: the standard MessageBox cannot customize button text, so once the
///    dialog appears a background thread locates the three buttons via GetDlgItem (fixed Control
///    IDs: IDYES=6 / IDNO=7 / IDCANCEL=2) and SetWindowText renames them to the specified labels.
/// (2) Double-confirmation box: OKCancel; error prompt: OK.
/// All use the main window as owner (MB_APPLMODAL disables the owner until the user answers, which is intrusive: the user must finish before continuing).
/// </summary>
public static class NativeMessageBox
{
    // Native MessageBox button Control IDs (values match MessageBoxResult: OK=1 / Cancel=2 / Yes=6 / No=7)
    private const uint MbOk = 0x00000000;
    private const uint MbOkCancel = 0x00000001;
    private const uint MbYesNoCancel = 0x00000003;
    private const uint MbIconError = 0x00000010;
    private const uint MbIconWarning = 0x00000030;
    private const uint MbDefButton2 = 0x00000100;

    private const int IdYes = 6;
    private const int IdNo = 7;
    private const int IdCancel = 2;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint uType);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetDlgItem(IntPtr hDlg, int nIDDlgItem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowText(IntPtr hWnd, string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    private const uint GwOwner = 4;
    private const string StandardDialogClass = "#32770";

    // ===== Warning dialog: strip the system button area =====
    // A standard MessageBox always has WS_SYSMENU: top-right minimize/maximize/close plus the top-left
    // system icon—an escape hatch for a warning that must be answered first (a missing button hides an unresolved conflict).
    private const int GwlStyle = -16;
    private const int WsSysMenu = 0x00080000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpFrameChanged = 0x0020;
    private const int ScClose = 0xF060;              // "Close" in the system menu
    private const uint MfByCommand = 0x00000000;
    private const uint MfGrayed = 0x00000001;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetSystemMenu(IntPtr hWnd, [MarshalAs(UnmanagedType.Bool)] bool bRevert);

    [DllImport("user32.dll")]
    private static extern uint EnableMenuItem(IntPtr hMenu, uint uIDEnableItem, uint uEnable);

    /// <summary>
    /// Three-button warning (for external-change conflicts). Once shown, the three buttons are renamed to the given labels.
    /// Returns Yes (= "Refresh") / No (= "Save") / Cancel (= "Save As and Refresh").
    /// </summary>
    public static MessageBoxResult ShowYesNoCancelWithLabels(
        IntPtr owner, string message, string caption,
        string yesLabel, string noLabel, string cancelLabel)
    {
        using var renameDone = new ManualResetEventSlim(false);
        var renameThread = new Thread(() => RenameLoop(owner, renameDone, yesLabel, noLabel, cancelLabel))
        {
            IsBackground = true,
            Name = "MessageBoxRename",
        };
        renameThread.Start();
        try
        {
            var result = MessageBoxW(owner, message, caption, MbYesNoCancel | MbIconWarning | MbDefButton2);
            // MB_YESNOCANCEL: buttons share the OK/Cancel/Yes/No Control IDs, so returns 6/7/2 map directly to MessageBoxResult
            return (MessageBoxResult)result;
        }
        finally
        {
            renameDone.Set(); // Dialog is gone; the rename thread exits
        }
    }

    /// <summary>Double-confirmation box (confirm = OK; cancel = Cancel).</summary>
    public static MessageBoxResult ShowOkCancel(IntPtr owner, string message, string caption)
        => (MessageBoxResult)MessageBoxW(owner, message, caption, MbOkCancel | MbIconWarning);

    /// <summary>Error prompt (single OK button).</summary>
    public static void ShowError(IntPtr owner, string message, string caption)
        => MessageBoxW(owner, message, caption, MbOk | MbIconError);

    /// <summary>
    /// While the MessageBox is up (its own modal loop), poll for the #32770 dialog,
    /// rename the three Yes/No/Cancel buttons by fixed Control ID, and strip the system button area.
    /// Filter by owner (GetWindow GW_OWNER): with multiple windows (OpenNewWindow) each warning is renamed correctly.
    /// </summary>
    private static void RenameLoop(IntPtr owner, ManualResetEventSlim renameDone, string yes, string no, string cancel)
    {
        while (!renameDone.Wait(50))
        {
            var hwnd = FindStandardDialog(owner);
            if (hwnd == IntPtr.Zero)
                continue;
            StripSystemButtons(hwnd);
            SetWindowText(GetDlgItem(hwnd, IdYes), yes);
            SetWindowText(GetDlgItem(hwnd, IdNo), no);
            SetWindowText(GetDlgItem(hwnd, IdCancel), cancel);
            FitButtonLabels(hwnd);   // After renaming, widen to fit the text; otherwise long labels are clipped on both sides
            renameDone.Set();
            return;
        }
    }

    // ===== Re-measure width to fit the text after renaming =====
    // Root cause: native MessageBox buttons are sized for their own short labels (Yes/No/Cancel),
    //       so after SetWindowText sets a 9-character label the button does not widen
    //       -> text is clipped on both sides (real-window test: button 88px, text 99px wide, zero padding).
    // Fix: measure the text with the button's own font, then widen via SetWindowPos; if the three buttons don't fit, widen the whole dialog.
    // Hard constraints: ESC/IDCANCEL semantics, Control IDs 6/7/2, and the system-button strip / Alt+F4 interception must not change.
    private const int WM_GETFONT = 0x0031;
    private const int MinButtonPaddingPx = 12;      // Spec: at least 12px total left+right
    private const int DialogSideMarginPx = 8;       // Minimum gap between the button group and the dialog edge
    private const uint SwpNoActivate = 0x0010;
    private const uint SpiGetWorkArea = 0x0030;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetTextExtentPoint32(IntPtr hdc, string lpString, int c, out SIZE lpSize);

    [DllImport("gdi32.dll", EntryPoint = "CreateFontIndirectW", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontIndirect(ref LOGFONT lplf);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static extern int GetObject(IntPtr h, int c, ref LOGFONT lpBuffer);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern int MapWindowPoints(IntPtr hWndFrom, IntPtr hWndTo, ref RECT lpPoints, uint cPoints);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref RECT pvParam, uint fWinIni);

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOGFONT
    {
        public int lfHeight;
        public int lfWidth;
        public int lfEscapement;
        public int lfOrientation;
        public int lfWeight;
        public byte lfItalic;
        public byte lfUnderline;
        public byte lfStrikeOut;
        public byte lfCharSet;
        public byte lfOutPrecision;
        public byte lfClipPrecision;
        public byte lfQuality;
        public byte lfPitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string lfFaceName;
    }

    private sealed class ButtonBox
    {
        public IntPtr Hwnd;
        public RECT Rect;    // Dialog client coordinates
        public int Want;     // Desired width (px, only grows, never shrinks)
    }

    /// <summary>
    /// Re-measure and re-lay out the three buttons to fit their label text.
    /// (1) Each Want = max(current width, text width + padding) (only grows; short labels stay as-is);
    /// (2) Keep the original gaps and group center (however the system centered it, keep it);
    /// (3) If space runs out, widen the whole dialog (symmetric expansion keeps the center, then clamp to the work area), then place the buttons;
    /// (4) All three share one top/bottom = bottom-aligned (as a standard MessageBox already is).
    /// </summary>
    private static bool FitButtonLabels(IntPtr dlg)
    {
        try
        {
            var boxes = new List<ButtonBox>();
            foreach (var id in new[] { IdYes, IdNo, IdCancel })
            {
                var h = GetDlgItem(dlg, id);
                if (h == IntPtr.Zero || !GetWindowRect(h, out var r))
                    continue;
                MapWindowPoints(IntPtr.Zero, dlg, ref r, 2);   // screen coords -> dialog client coords
                var text = GetWindowTextOf(h);
                var want = Math.Max(r.Right - r.Left, MeasureTextWidthPx(h, text) + ButtonPaddingPx(dlg));
                boxes.Add(new ButtonBox { Hwnd = h, Rect = r, Want = want });
            }
            if (boxes.Count == 0)
                return false;

            boxes.Sort((a, b) => a.Rect.Left.CompareTo(b.Rect.Left));

            int gaps = 0;
            for (int i = 0; i + 1 < boxes.Count; i++)
                gaps += Math.Max(0, boxes[i + 1].Rect.Left - boxes[i].Rect.Right);
            int total = gaps;
            foreach (var b in boxes)
                total += b.Want;

            int center = (boxes[0].Rect.Left + boxes[boxes.Count - 1].Rect.Right) / 2;
            int groupLeft = center - (total / 2);

            if (!GetClientRect(dlg, out var client))
                return false;
            int clientWidth = client.Right - client.Left;
            int overflow = Math.Max(DialogSideMarginPx - groupLeft,
                                    groupLeft + total - (clientWidth - DialogSideMarginPx));
            if (overflow > 0 && WidenDialog(dlg, overflow))
                groupLeft += overflow / 2;   // Dialog expanded left by half -> the client origin shifts along

            int top = int.MaxValue, bottom = int.MinValue;
            foreach (var b in boxes)
            {
                top = Math.Min(top, b.Rect.Top);
                bottom = Math.Max(bottom, b.Rect.Bottom);
            }

            int x = groupLeft;
            for (int i = 0; i < boxes.Count; i++)
            {
                var b = boxes[i];
                SetWindowPos(b.Hwnd, IntPtr.Zero, x, top, b.Want, bottom - top, SwpNoZOrder | SwpNoActivate);
                x += b.Want;
                if (i + 1 < boxes.Count)
                    x += Math.Max(0, boxes[i + 1].Rect.Left - b.Rect.Right);
            }
            return true;
        }
        catch
        {
            // Hard constraint: never let a failed measure/widen break the warning flow (worst case: text stays clipped, no worse).
            return false;
        }
    }

    /// <summary>
    /// Widen the dialog by extra px—expand symmetrically (center unchanged), then clamp to the work area so it stays on screen.
    /// Hard constraint: do not use SWP_FRAMECHANGED—WS_SYSMENU was already cleared; do not bring it back here.
    /// </summary>
    private static bool WidenDialog(IntPtr dlg, int extra)
    {
        if (!GetWindowRect(dlg, out var wr))
            return false;

        int width = wr.Right - wr.Left;
        int height = wr.Bottom - wr.Top;
        int left = wr.Left - (extra / 2);

        var wa = new RECT();
        if (SystemParametersInfo(SpiGetWorkArea, 0, ref wa, 0))
        {
            if (left + width + extra > wa.Right)
                left = wa.Right - (width + extra);
            if (left < wa.Left)
                left = wa.Left;
        }

        return SetWindowPos(dlg, IntPtr.Zero, left, wr.Top, width + extra, height,
                            SwpNoZOrder | SwpNoActivate);
    }

    /// <summary>
    /// Measure text width in real window pixels: WM_GETFONT gets the button font, GetObject reads the LOGFONT,
    /// create a local copy in this process (CreateFontIndirect), select it into a memory DC, then GetTextExtentPoint32.
    /// Note (hit this in testing): do not SelectObject another window's HFONT into the DC—it fails silently across processes,
    /// so you measure the DC default font instead (tested: 60px for 4 chars vs the true 44px, an over-wide result);
    /// GetDC(button) has the same problem. A local copy of the font is the most reliable, and it honors DPI (no 96dpi assumption).
    /// </summary>
    private static int MeasureTextWidthPx(IntPtr button, string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var font = SendMessage(button, WM_GETFONT, IntPtr.Zero, IntPtr.Zero);
        if (font == IntPtr.Zero)
            return 0;

        var lf = new LOGFONT { lfFaceName = string.Empty };
        if (GetObject(font, Marshal.SizeOf<LOGFONT>(), ref lf) == 0)
            return 0;

        var copy = CreateFontIndirect(ref lf);
        var dc = CreateCompatibleDC(IntPtr.Zero);
        var prev = IntPtr.Zero;
        try
        {
            if (copy != IntPtr.Zero)
                prev = SelectObject(dc, copy);
            return GetTextExtentPoint32(dc, text, text.Length, out var size) ? size.cx : 0;
        }
        finally
        {
            if (prev != IntPtr.Zero)
                SelectObject(dc, prev);
            if (copy != IntPtr.Zero)
                DeleteObject(copy);
            if (dc != IntPtr.Zero)
                DeleteDC(dc);
        }
    }

    /// <summary>Minimum total left+right padding for a button (scales with DPI, no 96dpi assumption).</summary>
    private static int ButtonPaddingPx(IntPtr dlg)
    {
        var dpi = 96u;
        try
        {
            var actual = GetDpiForWindow(dlg);
            if (actual >= 96)
                dpi = actual;
        }
        catch
        {
            // Older systems lack GetDpiForWindow: use 96 (= the 12px floor).
        }
        return Math.Max(MinButtonPaddingPx, (int)Math.Ceiling(MinButtonPaddingPx * dpi / 96.0));
    }

    private static string GetWindowTextOf(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>
    /// Warning-only: strip the system buttons at the right of the title bar (and the top-left system icon / Alt+Space menu),
    /// then hook a wndproc on the dialog to intercept SC_CLOSE (blocking Alt+F4).
    /// (1) Clear WS_SYSMENU then SWP_FRAMECHANGED to make the system recompute the non-client area = the whole button area disappears;
    /// (2) GetSystemMenu + EnableMenuItem(SC_CLOSE, MF_GRAYED) grays out "Close" (per spec)—but in testing this
    ///    is a no-op here: after clearing WS_SYSMENU the menu no longer reaches SC_CLOSE (returns -1) and Alt+F4 still closes;
    ///    what actually blocks it is InstallCloseGuard below.
    /// Hard constraint: do not touch ESC—ESC is the dialog's own IDCANCEL keyboard handling, unrelated to the system menu; behavior stays (="Save As and Refresh").
    /// </summary>
    private static void StripSystemButtons(IntPtr hwnd)
    {
        try
        {
            var style = GetWindowLong(hwnd, GwlStyle);
            SetWindowLong(hwnd, GwlStyle, style & ~WsSysMenu);
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SwpFrameChanged | SwpNoMove | SwpNoSize | SwpNoZOrder);

            var menu = GetSystemMenu(hwnd, false);
            if (menu != IntPtr.Zero)
                EnableMenuItem(menu, ScClose, MfByCommand | MfGrayed);

            InstallCloseGuard(hwnd);
        }
        catch
        {
            // Hard constraint: never let a failed strip break the warning flow (worst case: the close button stays).
        }
    }

    // ===== Block Alt+F4 =====
    // Real-window test (scripted matrix probe: real keyboard Alt+F4, dialog truly foreground, foreground hit confirmed):
    // Clearing WS_SYSMENU + EnableMenuItem(SC_CLOSE, MF_GRAYED) alone does not block Alt+F4
    // —the system turns Alt+F4 into WM_SYSCOMMAND/SC_CLOSE sent straight to the window proc, and DefDlgProc still handles and closes.
    // (Aside: after clearing WS_SYSMENU, the menu from GetSystemMenu no longer finds SC_CLOSE,
    //   EnableMenuItem returns -1 = no-op—so the two lines above don't count.)
    // So hook a wndproc on the dialog and swallow only the SC_CLOSE message.
    // Hard constraint: ESC = WM_KEYDOWN/VK_ESCAPE goes through the dialog manager as WM_COMMAND/IDCANCEL,
    //       never through this path—ESC behavior (= Cancel = Save As and Refresh) is untouched.
    private const uint WmSysCommand = 0x0112;
    private const uint WmNcDestroy = 0x0082;
    private const long ScCloseMask = 0xFFF0;          // The low 4 bits of WM_SYSCOMMAND are reserved by the system
    private const int GwlWndProc = -4;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg,
        IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private sealed class CloseGuard
    {
        public IntPtr PrevProc;
        public WndProcDelegate Proc = null!;   // Must keep a reference: letting go leaves unmanaged code pointing at a collected delegate
    }

    private static readonly Dictionary<IntPtr, CloseGuard> Guards = new();
    private static readonly object GuardsLock = new();

    /// <summary>Hook a wndproc on the dialog to intercept SC_CLOSE (= the Alt+F4 path). Skip if already hooked.</summary>
    private static void InstallCloseGuard(IntPtr hwnd)
    {
        lock (GuardsLock)
        {
            if (Guards.ContainsKey(hwnd))
                return;
            var prev = GetWindowLongPtr(hwnd, GwlWndProc);
            if (prev == IntPtr.Zero)
                return;
            var guard = new CloseGuard { PrevProc = prev, Proc = CloseGuardProc };
            SetWindowLongPtr(hwnd, GwlWndProc, Marshal.GetFunctionPointerForDelegate(guard.Proc));
            Guards[hwnd] = guard;
        }
    }

    private static IntPtr CloseGuardProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        CloseGuard? guard;
        lock (GuardsLock)
            guard = Guards.TryGetValue(hWnd, out var g) ? g : null;
        if (guard is null)
            return DefWindowProc(hWnd, msg, wParam, lParam);

        if (msg == WmNcDestroy)
        {
            // Dialog is gone: restore the previous wndproc and release the delegate (order matters)
            lock (GuardsLock)
                Guards.Remove(hWnd);
            try
            {
                SetWindowLongPtr(hWnd, GwlWndProc, guard.PrevProc);
            }
            catch
            {
                // Never throw even if the restore fails (the window is already being destroyed)
            }
            return CallWindowProc(guard.PrevProc, hWnd, msg, wParam, lParam);
        }

        // Alt+F4 -> WM_SYSCOMMAND/SC_CLOSE: swallow it so the dialog keeps waiting for the user's choice.
        if (msg == WmSysCommand && (wParam.ToInt64() & ScCloseMask) == ScClose)
            return IntPtr.Zero;

        return CallWindowProc(guard.PrevProc, hWnd, msg, wParam, lParam);
    }

    private static IntPtr FindStandardDialog(IntPtr owner)
    {
        IntPtr found = IntPtr.Zero;
        var currentPid = (uint)Environment.ProcessId;
        EnumWindows((hWnd, _) =>
        {
            if (hWnd != owner && GetClassNameOf(hWnd) == StandardDialogClass)
            {
                // Prefer filtering by owner; when owner is passed, only the dialog it owns qualifies.
                if (owner != IntPtr.Zero)
                {
                    if (GetWindow(hWnd, GwOwner) == owner)
                    {
                        found = hWnd;
                        return false;
                    }
                }
                else
                {
                    GetWindowThreadProcessId(hWnd, out var pid);
                    if (pid == currentPid)
                    {
                        found = hWnd;
                        return false;
                    }
                }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static string GetClassNameOf(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        var len = GetClassName(hWnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : string.Empty;
    }
}