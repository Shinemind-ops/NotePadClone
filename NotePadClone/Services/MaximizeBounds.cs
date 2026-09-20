using System;

namespace NotePadClone.Services;

/// <summary>
/// Maximized-bounds calculation (pure function: the multi-monitor math is
/// verifiable without a second physical display).
///
/// Background: a WPF window with custom WindowChrome maximizes across the whole
/// display (including the Windows taskbar) because nothing handles
/// WM_GETMINMAXINFO. The values must come from the work area (rcWork), not from
/// the monitor rect (rcMonitor).
///
/// ptMaxPosition/ptMaxSize are relative to the monitor being maximized (Windows 8+;
/// the classic MSDN sample does the same), so rcWork minus the rcMonitor top-left
/// corner is required:
///   - a secondary monitor (rcMonitor.Left = 1920) then stays on its own screen
///     instead of jumping to the primary one;
///   - for a monitor whose taskbar sits on the top/left edge, the positive rcWork
///     offset is compensated correctly.
/// </summary>
public static class MaximizeBounds
{
    /// <summary>
    /// Computes the WM_GETMINMAXINFO values
    /// (ptMaxPosition.X, ptMaxPosition.Y, ptMaxSize.X, ptMaxSize.Y) from the monitor
    /// and work-area rectangles.
    /// All values are integer pixels (the caller passes real pixel values from
    /// GetMonitorInfo, so no 96-dpi assumption is needed).
    /// </summary>
    public static (int X, int Y, int Width, int Height) FromMonitorAndWork(
        int monitorLeft, int monitorTop, int workLeft, int workTop, int workRight, int workBottom)
    {
        var width = Math.Max(0, workRight - workLeft);
        var height = Math.Max(0, workBottom - workTop);
        return (workLeft - monitorLeft, workTop - monitorTop, width, height);
    }
}