using System;

namespace NotePadClone.Services;

/// <summary>
/// 最大化尺寸計算（純函數——多顯示器算式唔靠實機第二個 mon 都驗得到）。
///
/// 背景：自訂 WindowChrome 嘅 WPF 視窗最大化時會鋪滿整個顯示器（連 Windows 任務欄），
/// 因為冇人處理 WM_GETMINMAXINFO。要填嘅係「工作區」(rcWork) 而唔係「顯示器」(rcMonitor)。
///
/// ptMaxPosition／ptMaxSize 係相對於「將要最大化嘅嗰個監視器」（Windows 8 起；經典 MSDN
/// 樣板碼亦係咁寫），所以一定要用 rcWork 減 rcMonitor 左上角：
///   ・次顯示器（rcMonitor.Left = 1920）先唔會飛去主屏；
///   ・任務欄擺喺頂／左邊嘅 mon，rcWork 有正偏移都補得啱。
/// </summary>
public static class MaximizeBounds
{
    /// <summary>
    /// 由監視器矩形＋工作區矩形算出 WM_GETMINMAXINFO 要填嘅
    /// (ptMaxPosition.X, ptMaxPosition.Y, ptMaxSize.X, ptMaxSize.Y)。
    /// 全部係整數像素（呼叫者用 GetMonitorInfo 嘅實際像素，唔使假設 96dpi）。
    /// </summary>
    public static (int X, int Y, int Width, int Height) FromMonitorAndWork(
        int monitorLeft, int monitorTop, int workLeft, int workTop, int workRight, int workBottom)
    {
        var width = Math.Max(0, workRight - workLeft);
        var height = Math.Max(0, workBottom - workTop);
        return (workLeft - monitorLeft, workTop - monitorTop, width, height);
    }
}