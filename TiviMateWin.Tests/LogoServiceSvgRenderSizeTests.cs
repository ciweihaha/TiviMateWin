using TiviMateWin.Services;
using Xunit;

namespace TiviMateWin.Tests;

/// <summary>SVG 台标光栅化尺寸（v1.4.56）：极端长宽比不得撑爆渲染面；
/// 正常台标的尺寸与旧实现一致。</summary>
public class LogoServiceSvgRenderSizeTests
{
    [Fact]
    public void NormalLandscape_Unchanged()
    {
        // 100×50：旧算法 scale=0.8 → 80×40
        var (w, h, s) = SvgRenderSize.Compute(100, 50);
        Assert.Equal(80, w);
        Assert.Equal(40, h);
        Assert.Equal(0.8f, s);
    }

    [Fact]
    public void TallLogo_Unchanged()
    {
        // 40×200：旧算法 scale=2 → 80×400（宽高比 5:1，未超限）
        var (w, h, s) = SvgRenderSize.Compute(40, 200);
        Assert.Equal(80, w);
        Assert.Equal(400, h);
        Assert.Equal(2f, s);
    }

    [Fact]
    public void Square_Unchanged()
    {
        var (w, h, _) = SvgRenderSize.Compute(200, 200);
        Assert.Equal(80, w);
        Assert.Equal(80, h);
    }

    [Fact]
    public void ExtremeTall_ClampedToMaxHeight()
    {
        // 1×10000：旧算法渲染面 80×800000（约 244MB）；现高封顶 800，整图完整显示
        var (w, h, _) = SvgRenderSize.Compute(1, 10000);
        Assert.Equal(1, w);
        Assert.Equal(800, h);
    }

    [Fact]
    public void ExtremeWide_HeightAtLeastOne()
    {
        // 10000×1：宽 80、高不小于 1
        var (w, h, _) = SvgRenderSize.Compute(10000, 1);
        Assert.Equal(80, w);
        Assert.Equal(1, h);
    }

    [Fact]
    public void TinyWidth_ClampedToMaxHeight()
    {
        // 宽 0.01 的畸形画布：旧算法同样算出 800000 高，现封顶 800
        var (_, h, _) = SvgRenderSize.Compute(0.01f, 100);
        Assert.Equal(800, h);
    }

    [Fact]
    public void RenderSurfaceNeverExceedsCap()
    {
        // 任意极端尺寸：渲染面字节数永不超过 80×800×4
        foreach (var (rw, rh) in new[] { (1f, 10000f), (0.01f, 100f), (10000f, 10000f), (0.5f, 50000f) })
        {
            var (w, h, _) = SvgRenderSize.Compute(rw, rh);
            Assert.True(w >= 1 && w <= 80);
            Assert.True(h >= 1 && h <= 800);
        }
    }

    [Theory]
    [InlineData(0f, 100f)]
    [InlineData(-5f, 100f)]
    [InlineData(100f, 0f)]
    [InlineData(float.NaN, 100f)]
    [InlineData(100f, float.PositiveInfinity)]
    public void InvalidInput_FallsBackToSafeSize(float w, float h)
    {
        var (rw, rh, _) = SvgRenderSize.Compute(w, h);
        Assert.Equal(80, rw);
        Assert.Equal(80, rh);
    }
}
