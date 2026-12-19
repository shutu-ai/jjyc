namespace Qingniao.Core.Encode;

/// <summary>
/// 编码配置(M2-T6):画面尺寸、帧率与目标码率。构造即校验,越界抛 <see cref="ArgumentOutOfRangeException"/>,
/// 不存在"带非法值的配置对象"。
/// </summary>
/// <remarks>
/// <para><b>码率合法范围 1–20 Mbps</b>(设计 §8),默认 8 Mbps;帧率 1–240,默认 30;边长 1–<see cref="MaxDimension"/>。</para>
/// <para><b>尺寸</b>:<see cref="Width"/>×<see cref="Height"/> 是桌面像素尺寸(画面尺寸,可为奇数);
/// 编码在偶数对齐的 <see cref="CodedWidth"/>×<see cref="CodedHeight"/> 上进行(H.264 的 4:2:0 采样要求),
/// 与采集输出的 NV12 纹理尺寸一致(桌面为奇数尺寸时纹理比画面宽/高 1 像素)。</para>
/// <para><b>不可变</b>(record):分辨率变化在 MVP 结束会话后新建编码器,不做中途重配置。</para>
/// </remarks>
public sealed record EncodeConfig
{
    /// <summary>码率下限(设计 §8):1 Mbps。</summary>
    public const int MinBitrateKbps = 1000;

    /// <summary>码率上限(设计 §8):20 Mbps。</summary>
    public const int MaxBitrateKbps = 20000;

    /// <summary>默认码率:8 Mbps。</summary>
    public const int DefaultBitrateKbps = 8000;

    /// <summary>帧率下限。</summary>
    public const int MinFps = 1;

    /// <summary>帧率上限。</summary>
    public const int MaxFps = 240;

    /// <summary>默认帧率:30 fps。</summary>
    public const int DefaultFps = 30;

    /// <summary>边长上限(D3D11 的最大纹理边长)。</summary>
    public const int MaxDimension = 16384;

    /// <summary>创建编码配置。</summary>
    /// <param name="width">画面像素宽度(1–<see cref="MaxDimension"/>)。</param>
    /// <param name="height">画面像素高度(1–<see cref="MaxDimension"/>)。</param>
    /// <param name="fps">帧率(1–<see cref="MaxFps"/>)。</param>
    /// <param name="bitrateKbps">目标码率(kbps,<see cref="MinBitrateKbps"/>–<see cref="MaxBitrateKbps"/>)。</param>
    /// <exception cref="ArgumentOutOfRangeException">任一参数越界。</exception>
    public EncodeConfig(int width, int height, int fps = DefaultFps, int bitrateKbps = DefaultBitrateKbps)
    {
        ValidateDimension(width, nameof(width));
        ValidateDimension(height, nameof(height));
        if (fps is < MinFps or > MaxFps)
        {
            throw new ArgumentOutOfRangeException(nameof(fps), fps, $"帧率须在 {MinFps}–{MaxFps} 之间。");
        }

        if (bitrateKbps is < MinBitrateKbps or > MaxBitrateKbps)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bitrateKbps), bitrateKbps, $"码率须在 {MinBitrateKbps}–{MaxBitrateKbps} kbps(1–20 Mbps)之间。");
        }

        Width = width;
        Height = height;
        Fps = fps;
        BitrateKbps = bitrateKbps;
    }

    /// <summary>画面像素宽度(可为奇数)。</summary>
    public int Width { get; }

    /// <summary>画面像素高度(可为奇数)。</summary>
    public int Height { get; }

    /// <summary>帧率。</summary>
    public int Fps { get; }

    /// <summary>目标码率(kbps)。</summary>
    public int BitrateKbps { get; }

    /// <summary>码流宽度(像素):偶数对齐的纹理尺寸。</summary>
    public int CodedWidth => (Width + 1) & ~1;

    /// <summary>码流高度(像素):偶数对齐的纹理尺寸。</summary>
    public int CodedHeight => (Height + 1) & ~1;

    /// <summary>目标码率(bit/s;CODECAPI_AVEncCommonMeanBitRate 的单位)。</summary>
    public int BitrateBps => BitrateKbps * 1000;

    /// <summary>每帧时长(Media Foundation 的 100ns 时间基),用作输入样本的带内时间戳(编码器按此做码率控制)。</summary>
    public long FrameDuration100ns => 10_000_000L / Fps;

    private static void ValidateDimension(int value, string paramName)
    {
        if (value is < 1 or > MaxDimension)
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"边长须在 1–{MaxDimension} 之间。");
        }
    }
}
