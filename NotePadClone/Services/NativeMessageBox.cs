using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;

namespace NotePadClone.Services;

/// <summary>
/// 原生 MessageBox 工具（標準 #32770 對話框，自測用 Win32 直查得到）。
/// ① 三按鈕一級警告：標準 MessageBox 冇得自訂按鈕文字，所以喺對話框出現後用後台執行緒
///    經 GetDlgItem 揾到三粒按鈕（固定 Control ID：IDYES=6 / IDNO=7 / IDCANCEL=2），
///    SetWindowText 改成規格指定嘅「重新整理／儲存／另存新檔並重新整理」。
/// ② 二重確認框：OKCancel；錯誤提示：OK。
/// 全部以主窗口做 owner（MB_APPLMODAL 會停用 owner 直到用戶答完＝妨礙性大、要人處理完先繼續到）。
/// </summary>
public static class NativeMessageBox
{
    // 原生 MessageBox 按鈕 Control ID（數值同 MessageBoxResult 一致：OK=1 / Cancel=2 / Yes=6 / No=7）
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

    // ===== 一級警告對話框拆走系統按鈕區 =====
    // 標準 MessageBox 一定有 WS_SYSMENU：右上角（最小化／最大化／關閉）＋左上角系統圖示，
    // 對一個「要人答完三選一先繼續到」嘅警告嚟講係走佬門（掣唔見咗就冇人知衝突未解決）。
    private const int GwlStyle = -16;
    private const int WsSysMenu = 0x00080000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpFrameChanged = 0x0020;
    private const int ScClose = 0xF060;              // 系統選單嘅「關閉」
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
    /// 三按鈕一級警告（外部改動衝突專用）。畫面出現後三粒按鈕會被改成指定標籤。
    /// 返回 Yes（=「重新整理」）／No（=「儲存」）／Cancel（=「另存新檔並重新整理」）。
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
            // MB_YESNOCANCEL：按鈕 = OK/Cancel/Yes/No 同一套 Control ID，返回 6/7/2 直接對應 MessageBoxResult
            return (MessageBoxResult)result;
        }
        finally
        {
            renameDone.Set(); // 對話框已收，改名執行緒退出
        }
    }

    /// <summary>二重確認框（確定 = OK；取消 = Cancel）。</summary>
    public static MessageBoxResult ShowOkCancel(IntPtr owner, string message, string caption)
        => (MessageBoxResult)MessageBoxW(owner, message, caption, MbOkCancel | MbIconWarning);

    /// <summary>錯誤提示（單一確定鈕）。</summary>
    public static void ShowError(IntPtr owner, string message, string caption)
        => MessageBoxW(owner, message, caption, MbOk | MbIconError);

    /// <summary>
    /// 喺 MessageBox 出現期間（自己嘅 modal loop 度）輪詢返個 #32770 對話框，
    /// 用固定 Control ID 定位 Yes/No/Cancel 三粒按鈕改名，同時拆走系統按鈕區。
    /// 用 owner（GetWindow GW_OWNER）過濾：多窗口（OpenNewWindow）各自嘅警告唔會改錯。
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
            FitButtonLabels(hwnd);   // 改名之後要跟文字拉闊,否則長標籤左右齊截
            renameDone.Set();
            return;
        }
    }

    // ===== 改名之後跟文字重新量寬 =====
    // 根因：原生 MessageBox 嘅按鈕係跟佢自己嘅短標籤（是／否／取消）配死闊度，
    //       SetWindowText 改成「另存新檔並重新整理」9 個中文字之後按鈕冇跟住變闊
    //       → 文字左右齊截（真窗實測：按鈕 88px、文字實寬 99px、墨水頂到兩邊 0 空白）。
    // 修法：用「按鈕自己嘅字體」量文字實寬，再 SetWindowPos 拉闊；三粒總闊唔夠位就成個對話框加闊。
    // 紅線：ESC＝IDCANCEL 語義、Control ID 6/7/2、系統按鈕剝除／Alt+F4 攔截全部唔郁。
    private const int WM_GETFONT = 0x0031;
    private const int MinButtonPaddingPx = 12;      // 規格：左右加埋 ≥12px
    private const int DialogSideMarginPx = 8;       // 按鈕組同對話框邊最少留幾多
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
        public RECT Rect;    // 對話框 client 座標
        public int Want;     // 想用嘅闊度（px，只加唔減）
    }

    /// <summary>
    /// 三粒按鈕跟標籤文字重新量寬／重排。
    /// ① 每粒 Want = max(現有闊, 文字實寬 + padding)（只加唔減，短標籤維持原狀）；
    /// ② 間距照舊、整組保持原本中心點（系統原本點置中就點置中）；
    /// ③ 位唔夠就成個對話框加闊（左右對稱擴＝中心唔郁，再夾返落工作區），然後放按鈕；
    /// ④ 三粒共用同一 top／bottom＝底部對齊（標準 MessageBox 本身就係咁）。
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
                MapWindowPoints(IntPtr.Zero, dlg, ref r, 2);   // 幕座標 → 對話框 client 座標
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
                groupLeft += overflow / 2;   // 對話框向左擴咗一半 → client 原點跟住移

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
            // 紅線：量唔到／拉唔到都唔准炸警告流程（最壞情況＝照舊截字，唔會更差）。
            return false;
        }
    }

    /// <summary>
    /// 對話框加闊 extra px——左右對稱擴（中心唔郁），再夾返落工作區唔好頂出螢幕。
    /// 紅線：唔用 SWP_FRAMECHANGED——已經清走 WS_SYSMENU，唔准喺呢度整返出嚟。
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
    /// 量文字實寬（窗口實際像素）——WM_GETFONT 攞按鈕字體 → GetObject 讀 LOGFONT
    /// → 喺本進程複製一份（CreateFontIndirect）→ 入記憶體 DC → GetTextExtentPoint32。
    /// 註（實測踩過）：唔可以就咁將別的窗口嘅 HFONT SelectObject 入 DC——跨進程會靜靜哋失敗，
    /// 度出嚟其實係 DC 默認字體（實測 4 字 60px vs 真值 44px，會拉得過闊）；
    /// 亦唔可以用 GetDC(按鈕)：同上。自己複製一份字體最穩陣，DPI 亦跟足（唔假設 96dpi）。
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

    /// <summary>按鈕左右加埋最少留幾多空白（跟 DPI 放大，唔假設 96dpi）。</summary>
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
            // 舊系統冇 GetDpiForWindow：用 96（＝12px 下限）照做。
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
    /// 一級警告專用——拆走標題列右邊嘅系統按鈕區（連左上角系統圖示／Alt+Space 系統選單），
    /// 再喺對話框掛一層 wndproc 攔 SC_CLOSE（擋 Alt+F4）。
    /// ① 清 WS_SYSMENU 再 SWP_FRAMECHANGED 叫系統重新計算非客戶區＝整個系統按鈕區消失；
    /// ② GetSystemMenu + EnableMenuItem(SC_CLOSE, MF_GRAYED) 灰掉「關閉」（按規格指定）——但實測喺
    ///    呢個環境係空轉：清咗 WS_SYSMENU 之後個選單已經唔到 SC_CLOSE（回 -1），Alt+F4 照閂；
    ///    真正落閘嘅係下面 InstallCloseGuard。
    /// 紅線：唔郁 ESC——ESC 係對話框自己嘅 IDCANCEL 鍵盤處理，同系統選單無關，行為照舊（＝「另存新檔並重新整理」）。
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
            // 紅線：拆唔到都唔准炸警告流程（最壞情況＝照舊有個關閉掣）
        }
    }

    // ===== 擋 Alt+F4 =====
    // 真窗實測（probe_cc120_r4_matrix.py：真鍵盤 Alt+F4、對話框真前景、前景命中已確認）：
    // 淨係清 WS_SYSMENU ＋ EnableMenuItem(SC_CLOSE, MF_GRAYED) 係擋唔住 Alt+F4 嘅
    // ——Alt+F4 由系統化成 WM_SYSCOMMAND/SC_CLOSE 直接送去窗口程序，DefDlgProc 照收照閂。
    // （順帶：清咗 WS_SYSMENU 之後 GetSystemMenu 出嘅選單已經揾唔到 SC_CLOSE，
    //   EnableMenuItem 回 -1＝空轉——所以上面嗰兩句唔可以當數。）
    // 所以喺對話框掛一層 wndproc，淨係吞 SC_CLOSE 呢一個訊息。
    // 紅線：ESC＝WM_KEYDOWN/VK_ESCAPE，經對話框管理器出 WM_COMMAND/IDCANCEL，
    //       完全唔經呢條路——ESC 行為（＝取消＝另存新檔並重新整理）原封不動。
    private const uint WmSysCommand = 0x0112;
    private const uint WmNcDestroy = 0x0082;
    private const long ScCloseMask = 0xFFF0;          // WM_SYSCOMMAND 低 4 bit 係系統自用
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
        public WndProcDelegate Proc = null!;   // 一定要留引用：放走＝unmanaged 指向已回收嘅 delegate
    }

    private static readonly Dictionary<IntPtr, CloseGuard> Guards = new();
    private static readonly object GuardsLock = new();

    /// <summary>喺對話框掛 wndproc 攔 SC_CLOSE（＝Alt+F4 條路）。已經掛過就唔重覆掛。</summary>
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
            // 對話框收咗：還原原 wndproc ＋ 放走 delegate（順序唔可以掉亂）
            lock (GuardsLock)
                Guards.Remove(hWnd);
            try
            {
                SetWindowLongPtr(hWnd, GwlWndProc, guard.PrevProc);
            }
            catch
            {
                // 還原唔到都唔准炸（窗口已經喺銷毀程序度）
            }
            return CallWindowProc(guard.PrevProc, hWnd, msg, wParam, lParam);
        }

        // Alt+F4 → WM_SYSCOMMAND/SC_CLOSE：吞佢，對話框繼續等用戶三選一。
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
                // 優先按 owner 過濾；owner 傳入時只有歸佢管嘅嗰個對話框啱。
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