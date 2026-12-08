namespace TiviMateWin.Services;

/// <summary>
/// SVG 台标光栅化尺寸（v1.4.56，纯逻辑，无 WPF/Skia 依赖，可单测）：
/// 正常台标按 80px 宽（2x 密度）等比渲染，再由 BitmapImage 压到 40px。
/// 旧实现只按宽算缩放：viewBox 1×10000 的畸形 SVG 会算出 80×800000 的渲染面，
/// 一次性申请约 244MB（80×800000×4 字节），台标地址来自播放列表源、属于外部输入，
/// 失控尺寸会把内存撑爆。现按宽 80px、高 800px（10:1）双上限取缩放：
/// 宽高比 ≤10:1 的正常台标行为与旧实现完全一致；超限的只等比缩小、整图仍完整显示
/// （不再只截上半部分），渲染面永不超过 80×800。
/// 非法输入（≤0、NaN、无穷）回落到 80×80 安全尺寸，调用方 DecodeSvg 本来就会
/// 在宽高 ≤0 时提前返回，这里是纵深防御。</summary>
public static class SvgRenderSize
{
    /// <summary>渲染宽（像素，2x 密度对应最终 40px 缩略图）。</summary>
    public const int RenderWidth = 80;

    /// <summary>渲染高上限（像素）：宽 80px 时宽高比不超过 10:1。</summary>
    public const int MaxRenderHeight = 800;

    /// <summary>按 SVG 画布尺寸算渲染尺寸与缩放：返回（渲染宽，渲染高，缩放倍数）。
    /// 正常台标：宽固定 80px 等比缩放；极端长宽比：按高上限重新缩放，整图完整显示。</summary>
    public static (int Width, int Height, float Scale) Compute(float rectWidth, float rectHeight)
    {
        if (!float.IsFinite(rectWidth) || !float.IsFinite(rectHeight) || rectWidth <= 0 || rectHeight <= 0)
            return (RenderWidth, RenderWidth, 1f);
        var scale = Math.Min(RenderWidth / rectWidth, MaxRenderHeight / rectHeight);
        var width = Math.Max(1, (int)Math.Round(rectWidth * scale));
        var height = Math.Max(1, (int)Math.Round(rectHeight * scale));
        return (width, height, scale);
    }
}
