using OtakKvm.Input.Injection;
using OtakKvm.Input.State;

namespace OtakKvm.Input.Tests;

public class CoordinateMapperTests
{
    [Fact]
    public void PixelToNormalized_SinglePrimaryMonitor_MapsEndpoints()
    {
        var screen = new ScreenConfiguration(0, 0, 1920, 1080);

        CoordinateMapper.PixelToNormalized(0, 0, screen).ShouldBe((0, 0));
        CoordinateMapper.PixelToNormalized(1920, 1080, screen).ShouldBe((65535, 65535));
    }

    [Fact]
    public void PixelToNormalized_MultiMonitorWithNegativeOrigin_Translates()
    {
        // Portrait 1200x1920 to the left of a 2560x1440 landscape.
        var screen = new ScreenConfiguration(-1200, 0, 1200 + 2560, 1920);

        // Pixel at the far-left of the portrait (origin).
        CoordinateMapper.PixelToNormalized(-1200, 0, screen).ShouldBe((0, 0));

        // Pixel at the right edge of the landscape.
        CoordinateMapper.PixelToNormalized(2560, 1920, screen).ShouldBe((65535, 65535));

        // Pixel at the virtual origin (seam between monitors, x=0).
        var (nx, _) = CoordinateMapper.PixelToNormalized(0, 0, screen);
        // 1200 / 3760 * 65535 ≈ 20926 (±1 rounding).
        nx.ShouldBeInRange(20900, 20960);
    }

    [Fact]
    public void NormalizedToPixel_IsInverseOfPixelToNormalized()
    {
        var screen = new ScreenConfiguration(0, 0, 1920, 1080);
        for (var i = 0; i <= 10; i++)
        {
            var (nx, ny) = CoordinateMapper.PixelToNormalized(i * 192, i * 108, screen);
            var (px, py) = CoordinateMapper.NormalizedToPixel(nx, ny, screen);
            px.ShouldBeInRange(i * 192 - 1, i * 192 + 1);
            py.ShouldBeInRange(i * 108 - 1, i * 108 + 1);
        }
    }

    [Fact]
    public void PixelToNormalized_OutOfBounds_IsClamped()
    {
        var screen = new ScreenConfiguration(0, 0, 1920, 1080);
        CoordinateMapper.PixelToNormalized(-100, -100, screen).ShouldBe((0, 0));
        CoordinateMapper.PixelToNormalized(5000, 5000, screen).ShouldBe((65535, 65535));
    }

    [Fact]
    public void ZeroExtent_DegradesGracefully()
    {
        // Defensive: if SM_CXVIRTUALSCREEN is 0 somehow (RDP headless etc.),
        // the mapper must not divide by zero.
        var screen = new ScreenConfiguration(0, 0, 0, 0);
        CoordinateMapper.PixelToNormalized(100, 100, screen).ShouldBe((0, 0));
        CoordinateMapper.NormalizedToPixel(32000, 32000, screen).ShouldBe((0, 0));
    }
}
