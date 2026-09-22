using NUnit.Framework;

using NotePadClone.Services;

namespace NotePadCloneTests;

/// <summary>
/// Maximize-size formula to fill WM_GETMINMAXINFO (multi-monitor).
///
/// This machine has only one 1920x1080 @96dpi monitor, so a second monitor cannot be validated
/// here; the "secondary monitor / left taskbar / negative coordinates" layouts are covered by
/// pure-function unit tests, while the real-window check (a separate harness script) covers
/// the single-monitor behavior.
///
/// Key point: ptMaxPosition / ptMaxSize are relative to the monitor being maximized, so the
/// top-left must be rcWork - rcMonitor; otherwise (on a secondary monitor) the window flies to
/// the primary screen.
/// </summary>
[TestFixture]
public class MaximizeBoundsTests
{
    [Test]
    public void PrimaryMonitor_WorkAreaExcludesBottomTaskbar_OriginPosition()
    {
        var r = MaximizeBounds.FromMonitorAndWork(0, 0, 0, 0, 1920, 1032);
        Assert.That(r.X, Is.EqualTo(0));
        Assert.That(r.Y, Is.EqualTo(0));
        Assert.That(r.Width, Is.EqualTo(1920));
        Assert.That(r.Height, Is.EqualTo(1032), "the height must be the work-area height (1080 - 48 taskbar), not the whole monitor");
    }

    [Test]
    public void SecondaryMonitor_OnTheRight_PositionRelativeToThatMonitorNotPrimary()
    {
        // secondary monitor: rcMonitor=(1920,0,3840,1080), rcWork=(1920,0,3840,1032)
        var r = MaximizeBounds.FromMonitorAndWork(1920, 0, 1920, 0, 3840, 1032);
        Assert.That(r.X, Is.EqualTo(0), "must be 0 (relative to the secondary monitor) - filling 1920 would fly to the primary screen");
        Assert.That(r.Y, Is.EqualTo(0));
        Assert.That(r.Width, Is.EqualTo(1920));
        Assert.That(r.Height, Is.EqualTo(1032));
    }

    [Test]
    public void SecondaryMonitor_OnTheLeftNegativeCoordinates_PositionStillRelativeToThatMonitor()
    {
        // secondary monitor placed left of the primary: rcMonitor=(-1920,0,0,1080), rcWork=(-1920,0,0,1032)
        var r = MaximizeBounds.FromMonitorAndWork(-1920, 0, -1920, 0, 0, 1032);
        Assert.That(r.X, Is.EqualTo(0));
        Assert.That(r.Y, Is.EqualTo(0));
        Assert.That(r.Width, Is.EqualTo(1920));
        Assert.That(r.Height, Is.EqualTo(1032));
    }

    [Test]
    public void TaskbarOnTheLeft_PositiveWorkAreaOffsetMustBeCompensated()
    {
        // taskbar 60px on the left: rcMonitor=(0,0,1920,1080), rcWork=(60,0,1920,1080)
        var r = MaximizeBounds.FromMonitorAndWork(0, 0, 60, 0, 1920, 1080);
        Assert.That(r.X, Is.EqualTo(60), "left taskbar -> ptMaxPosition.X must be 60");
        Assert.That(r.Y, Is.EqualTo(0));
        Assert.That(r.Width, Is.EqualTo(1860));
        Assert.That(r.Height, Is.EqualTo(1080));
    }

    [Test]
    public void TaskbarAtTheTop_PositiveWorkAreaOffsetMustBeCompensated()
    {
        var r = MaximizeBounds.FromMonitorAndWork(0, 0, 0, 40, 1920, 1080);
        Assert.That(r.X, Is.EqualTo(0));
        Assert.That(r.Y, Is.EqualTo(40), "top taskbar -> ptMaxPosition.Y must be 40");
        Assert.That(r.Width, Is.EqualTo(1920));
        Assert.That(r.Height, Is.EqualTo(1040));
    }

    [Test]
    public void AutoHiddenTaskbar_WorkAreaEqualsMonitor_StillUsesWorkAreaValues()
    {
        var r = MaximizeBounds.FromMonitorAndWork(0, 0, 0, 0, 1920, 1080);
        Assert.That(r.Width, Is.EqualTo(1920));
        Assert.That(r.Height, Is.EqualTo(1080));
    }

    [Test]
    public void SecondaryMonitor_TaskbarAtTop_MonitorAndWorkAreaOffsetsCoexist()
    {
        // rcMonitor=(1920,0,3840,1080), rcWork=(1920,40,3840,1080)
        var r = MaximizeBounds.FromMonitorAndWork(1920, 0, 1920, 40, 3840, 1080);
        Assert.That(r.X, Is.EqualTo(0));
        Assert.That(r.Y, Is.EqualTo(40));
        Assert.That(r.Width, Is.EqualTo(1920));
        Assert.That(r.Height, Is.EqualTo(1040));
    }

    [Test]
    public void DegenerateWorkArea_NeverProducesNegativeSize()
    {
        var r = MaximizeBounds.FromMonitorAndWork(0, 0, 500, 400, 500, 400);
        Assert.That(r.Width, Is.EqualTo(0));
        Assert.That(r.Height, Is.EqualTo(0));
        Assert.That(r.X, Is.EqualTo(500));
        Assert.That(r.Y, Is.EqualTo(400));
    }
}