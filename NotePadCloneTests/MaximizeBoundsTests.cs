using NUnit.Framework;

using NotePadClone.Services;

namespace NotePadCloneTests;

/// <summary>
/// WM_GETMINMAXINFO 要填嘅最大化尺寸算式（多顯示器）。
///
/// 呢部機只有一個 1920x1080 @96dpi 嘅 mon，真機第二個 mon 驗唔到；
/// 所以「次顯示器／左邊任務欄／負座標」呢幾種排法全部用純函數單元測試守住，
/// 真窗驗收（verify_cc121_r1.py）就守住單 mon 嘅實際行為。
///
/// 關鍵：ptMaxPosition／ptMaxSize 係相對「將要最大化嘅嗰個監視器」，
/// 所以一定要 rcWork − rcMonitor 左上角，唔係就（次顯示器）會飛去主屏。
/// </summary>
[TestFixture]
public class MaximizeBoundsTests
{
    [Test]
    public void 主顯示器_工作區避開底部任務欄_位置為原點()
    {
        var r = MaximizeBounds.FromMonitorAndWork(0, 0, 0, 0, 1920, 1032);
        Assert.That(r.X, Is.EqualTo(0));
        Assert.That(r.Y, Is.EqualTo(0));
        Assert.That(r.Width, Is.EqualTo(1920));
        Assert.That(r.Height, Is.EqualTo(1032), "高度要係工作區高（1080−48 任務欄），唔係整個顯示器");
    }

    [Test]
    public void 第二顯示器_喺右邊_位置要相對該監視器而非主屏()
    {
        // 次 mon：rcMonitor=(1920,0,3840,1080)、rcWork=(1920,0,3840,1032)
        var r = MaximizeBounds.FromMonitorAndWork(1920, 0, 1920, 0, 3840, 1032);
        Assert.That(r.X, Is.EqualTo(0), "要係 0（相對次 mon）——填 1920 就會飛去主屏");
        Assert.That(r.Y, Is.EqualTo(0));
        Assert.That(r.Width, Is.EqualTo(1920));
        Assert.That(r.Height, Is.EqualTo(1032));
    }

    [Test]
    public void 第二顯示器_喺左邊負座標_位置仍然相對該監視器()
    {
        // 次 mon 擺喺主屏左邊：rcMonitor=(-1920,0,0,1080)、rcWork=(-1920,0,0,1032)
        var r = MaximizeBounds.FromMonitorAndWork(-1920, 0, -1920, 0, 0, 1032);
        Assert.That(r.X, Is.EqualTo(0));
        Assert.That(r.Y, Is.EqualTo(0));
        Assert.That(r.Width, Is.EqualTo(1920));
        Assert.That(r.Height, Is.EqualTo(1032));
    }

    [Test]
    public void 任務欄擺左邊_工作區有正偏移要補返()
    {
        // 任務欄 60px 擺左：rcMonitor=(0,0,1920,1080)、rcWork=(60,0,1920,1080)
        var r = MaximizeBounds.FromMonitorAndWork(0, 0, 60, 0, 1920, 1080);
        Assert.That(r.X, Is.EqualTo(60), "左邊任務欄 → ptMaxPosition.X 要 60");
        Assert.That(r.Y, Is.EqualTo(0));
        Assert.That(r.Width, Is.EqualTo(1860));
        Assert.That(r.Height, Is.EqualTo(1080));
    }

    [Test]
    public void 任務欄擺頂部_工作區有正偏移要補返()
    {
        var r = MaximizeBounds.FromMonitorAndWork(0, 0, 0, 40, 1920, 1080);
        Assert.That(r.X, Is.EqualTo(0));
        Assert.That(r.Y, Is.EqualTo(40), "頂部任務欄 → ptMaxPosition.Y 要 40");
        Assert.That(r.Width, Is.EqualTo(1920));
        Assert.That(r.Height, Is.EqualTo(1040));
    }

    [Test]
    public void 自動隐藏任務欄_工作區等於顯示器_仍要填工作區值()
    {
        var r = MaximizeBounds.FromMonitorAndWork(0, 0, 0, 0, 1920, 1080);
        Assert.That(r.Width, Is.EqualTo(1920));
        Assert.That(r.Height, Is.EqualTo(1080));
    }

    [Test]
    public void 次顯示器_任務欄擺頂_監視器與工作區偏移同時存在()
    {
        // rcMonitor=(1920,0,3840,1080)、rcWork=(1920,40,3840,1080)
        var r = MaximizeBounds.FromMonitorAndWork(1920, 0, 1920, 40, 3840, 1080);
        Assert.That(r.X, Is.EqualTo(0));
        Assert.That(r.Y, Is.EqualTo(40));
        Assert.That(r.Width, Is.EqualTo(1920));
        Assert.That(r.Height, Is.EqualTo(1040));
    }

    [Test]
    public void 退化工作區_唔會出負數尺寸()
    {
        var r = MaximizeBounds.FromMonitorAndWork(0, 0, 500, 400, 500, 400);
        Assert.That(r.Width, Is.EqualTo(0));
        Assert.That(r.Height, Is.EqualTo(0));
        Assert.That(r.X, Is.EqualTo(500));
        Assert.That(r.Y, Is.EqualTo(400));
    }
}