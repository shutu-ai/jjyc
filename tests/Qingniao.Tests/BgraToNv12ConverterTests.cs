using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Qingniao.Core.Capture;
using Vortice.Direct3D;
using Vortice.DXGI;
using DxgiResultCode = Vortice.DXGI.ResultCode;
using Vortice.Direct3D11;
using MapFlags = Vortice.Direct3D11.MapFlags;

namespace Qingniao.Tests;

/// <summary>
/// <see cref="BgraToNv12Converter"/> 的色彩契约(审查 I-1 修复):输入按 RGB 全范围 0–255 解读,
/// 输出 NV12 为 BT.709 矩阵、有限范围 16–235。两层钉住——
/// <list type="number">
/// <item>标志层(不需要 GPU):提交给驱动的 <see cref="VideoProcessorColorSpace"/> 位域逐位等于 SDK 头
/// <c>D3D11_VIDEO_PROCESSOR_COLOR_SPACE</c> 的布局值(输入 0x24:RGB_Range=全范围 且 Nominal_Range=0_255;
/// 输出 0x14:Nominal_Range=16_235),文档与标志只能通过同名常量一起改。</item>
/// <item>像素层(合成纹理 → 真实视频处理器 → 读回,不触碰桌面):纯色转换结果落在 BT.709 limited 公式容差内;
/// 其中 RGB(16,16,16)→Y≈30、RGB(235,235,235)→Y≈218 是"输入按全范围解读"的判别锚点——输入若被当成
/// 16–235 会分别变成 16 与 235。软件渲染器(WARP)不实现视频处理器,这类测试在硬件上运行,无硬件时跳过。</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public class BgraToNv12ConverterTests
{
    private const int TestWidth = 64;
    private const int TestHeight = 32;

    /// <summary>全幅分量值(0–255 全范围的上端)。</summary>
    private const byte Full = 255;

    // ---------------------------------------------------------------- 标志层(无需 GPU)

    [Fact]
    public void InputColorSpace_IsFullRangeRgbBt709_PacksToNativeBits()
    {
        var input = BgraToNv12Converter.InputColorSpace;

        Assert.Equal(BgraToNv12Converter.VideoColorSpaceValues.UsagePlayback, input.Usage);
        Assert.Equal(BgraToNv12Converter.VideoColorSpaceValues.RgbFullRange0To255, input.RGB_Range);
        Assert.Equal(BgraToNv12Converter.VideoColorSpaceValues.MatrixBt709, input.YCbCr_Matrix);
        Assert.Equal(BgraToNv12Converter.VideoColorSpaceValues.XvYccDisabled, input.YCbCr_xvYCC);
        Assert.Equal(BgraToNv12Converter.VideoColorSpaceValues.NominalRange0To255, input.Nominal_Range); // 与 RGB_Range 同指全范围,不留"16–235"的解读余地

        // 位 0 Usage=0 | 位 1 RGB_Range=0 | 位 2 YCbCr_Matrix=1 | 位 3 xvYCC=0 | 位 4–5 Nominal_Range=2
        Assert.Equal(0x24u, ReadNativeBits(input));
    }

    [Fact]
    public void OutputColorSpace_IsLimitedRangeBt709_PacksToNativeBits()
    {
        var output = BgraToNv12Converter.OutputColorSpace;

        Assert.Equal(BgraToNv12Converter.VideoColorSpaceValues.UsagePlayback, output.Usage);
        Assert.Equal(BgraToNv12Converter.VideoColorSpaceValues.MatrixBt709, output.YCbCr_Matrix);
        Assert.Equal(BgraToNv12Converter.VideoColorSpaceValues.XvYccDisabled, output.YCbCr_xvYCC);
        Assert.Equal(BgraToNv12Converter.VideoColorSpaceValues.NominalRange16To235, output.Nominal_Range); // 显式 16–235,不留给驱动推断

        // 位 0 Usage=0 | 位 1 RGB_Range=0(对 YCbCr 输出无意义)| 位 2 YCbCr_Matrix=1 | 位 3 xvYCC=0 | 位 4–5 Nominal_Range=1
        Assert.Equal(0x14u, ReadNativeBits(output));
    }

    [Fact]
    public void ColorSpaceValues_MatchSdkDefinitions()
    {
        // d3d11.h:D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_UNDEFINED=0、_16_235=1、_0_255=2;
        // RGB_Range 0=全范围 1=有限范围;YCbCr_Matrix 0=BT.601 1=BT.709
        Assert.Equal(0u, BgraToNv12Converter.VideoColorSpaceValues.NominalRangeUndefined);
        Assert.Equal(1u, BgraToNv12Converter.VideoColorSpaceValues.NominalRange16To235);
        Assert.Equal(2u, BgraToNv12Converter.VideoColorSpaceValues.NominalRange0To255);
        Assert.Equal(0u, BgraToNv12Converter.VideoColorSpaceValues.RgbFullRange0To255);
        Assert.Equal(1u, BgraToNv12Converter.VideoColorSpaceValues.RgbLimitedRange16To235);
        Assert.Equal(0u, BgraToNv12Converter.VideoColorSpaceValues.MatrixBt601);
        Assert.Equal(1u, BgraToNv12Converter.VideoColorSpaceValues.MatrixBt709);
        Assert.Equal(0u, BgraToNv12Converter.VideoColorSpaceValues.UsagePlayback);
        Assert.Equal(0u, BgraToNv12Converter.VideoColorSpaceValues.XvYccDisabled);
    }

    [Fact]
    public void VorticeColorSpacePacking_MatchesSdkBitLayout()
    {
        // 绑定层结构体的真实位域须与 SDK 头一致:Usage 1 位、RGB_Range 1 位、YCbCr_Matrix 1 位、xvYCC 1 位、Nominal_Range 2 位。
        // 任一字段错位都会改变驱动看到的值——全置 1 后低 6 位应为 0b111111。
        var allSet = new VideoProcessorColorSpace { Usage = 1, RGB_Range = 1, YCbCr_Matrix = 1, YCbCr_xvYCC = 1, Nominal_Range = 3 };

        Assert.Equal(0b111111u, ReadNativeBits(allSet));
        Assert.Equal(0u, ReadNativeBits(default(VideoProcessorColorSpace)));
    }

    // ---------------------------------------------------------------- 像素层(真实视频处理器,合成纹理)

    [VideoProcessorFact]
    public void VideoContext_ReceivesConfiguredColorSpaces()
    {
        using var device = HardwareVideoDevice.Create();
        using var source = CreateSourceTexture(device);
        using var converter = new BgraToNv12Converter(device, source, TestWidth, TestHeight);
        var processor = ReadProcessor(converter);
        using var videoContext = device.ImmediateContext.QueryInterface<ID3D11VideoContext>();

        // 运行时实际保存的状态 = 我们提交的位域
        Assert.Equal(0x24u, ReadNativeBits(videoContext.VideoProcessorGetStreamColorSpace(processor, 0)));
        Assert.Equal(0x14u, ReadNativeBits(videoContext.VideoProcessorGetOutputColorSpace(processor)));
    }

    [VideoProcessorFact]
    public void SolidColors_ConvertToBt709LimitedNv12()
    {
        using var device = HardwareVideoDevice.Create();
        var adapterName = ReadAdapterName(device);
        using var source = CreateSourceTexture(device);
        using var upload = device.CreateTexture2D(new Texture2DDescription(
            BgraToNv12Converter.SourceFormat,
            TestWidth,
            TestHeight,
            1,
            1,
            BindFlags.ShaderResource,
            ResourceUsage.Dynamic,
            CpuAccessFlags.Write,
            1,
            0,
            ResourceOptionFlags.None));
        using var converter = new BgraToNv12Converter(device, source, TestWidth, TestHeight);
        var context = device.ImmediateContext;

        // 键 = BGRA 分量。gray16 / gray235 是"输入按全范围解读"的判别锚点:输入若被当成 16–235,
        // 它们会分别得到 Y=16 与 Y=235,而不是全范围公式的 29.7 与 217.8。
        (byte B, byte G, byte R)[] colors =
        [
            (Full, Full, Full), // 白
            (0, 0, 0), // 黑
            (128, 128, 128), // 中灰
            (0, 0, Full), // 红
            (0, Full, 0), // 绿
            (Full, 0, 0), // 蓝
            (16, 16, 16),
            (235, 235, 235),
        ];
        var measured = new Dictionary<(byte B, byte G, byte R), (int Y, int U, int V)>();
        var failures = new List<string>();
        foreach (var color in colors)
        {
            UploadSolid(context, upload, color.B, color.G, color.R);
            context.CopyResource(source, upload);
            using var nv12 = converter.CreateFrameTexture();
            converter.Convert(nv12);
            var center = ReadNv12Pixel(device, context, nv12, TestWidth / 2, TestHeight / 2);
            var corner = ReadNv12Pixel(device, context, nv12, 2, 2);
            measured[color] = center;
            var (expectedY, expectedU, expectedV) = Bt709Limited(color.B, color.G, color.R);

            if (Math.Abs(center.Y - corner.Y) > 1 || Math.Abs(center.U - corner.U) > 1 || Math.Abs(center.V - corner.V) > 1)
            {
                failures.Add($"BGRA={color}: 画面不均匀 中心 {center} 角落 {corner}");
            }

            if (Math.Abs(center.Y - expectedY) > 2 || Math.Abs(center.U - expectedU) > 3 || Math.Abs(center.V - expectedV) > 3)
            {
                failures.Add(
                    $"BGRA={color} 实测 Y={center.Y} U={center.U} V={center.V}," +
                    $"BT.709 limited 公式 Y={expectedY:F1} U={expectedU:F1} V={expectedV:F1}");
            }
        }

        Assert.True(failures.Count == 0, $"适配器 {adapterName}:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}");
        Assert.Equal(235, measured[(Full, Full, Full)].Y); // 有限范围白
        Assert.Equal(16, measured[(0, 0, 0)].Y); // 有限范围黑
        Assert.InRange(measured[(128, 128, 128)].Y, 124, 128); // 16 + 219×128/255 = 125.5
        Assert.InRange(measured[(16, 16, 16)].Y, 28, 32); // 全范围解读 29.7;按 16–235 解读则为 16
        Assert.InRange(measured[(235, 235, 235)].Y, 216, 220); // 全范围解读 217.8;按 16–235 解读则为 235
    }

    // ---------------------------------------------------------------- 辅助

    /// <summary>独立实现的 BT.709 矩阵、有限范围转换(16–235 / 色度以 128 为中性),RGB 分量按 0–255 全范围归一化。</summary>
    internal static (double Y, double U, double V) Bt709Limited(byte b, byte g, byte r)
    {
        double blue = b / 255.0, green = g / 255.0, red = r / 255.0;
        return (16 + 219 * (0.2126 * red + 0.7152 * green + 0.0722 * blue),
            128 + 224 * (-0.1146 * red - 0.3854 * green + 0.5 * blue),
            128 + 224 * (0.5 * red - 0.4542 * green - 0.0453 * blue));
    }

    /// <summary>读取 Vortice <see cref="VideoProcessorColorSpace"/> 的原生位域(私有 <c>_bitfield</c>),即驱动将看到的值。</summary>
    private static uint ReadNativeBits(VideoProcessorColorSpace colorSpace)
    {
        var field = typeof(VideoProcessorColorSpace).GetField("_bitfield", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.True(field is not null, "Vortice VideoProcessorColorSpace 的位域字段改名:需重新核对本测试的位布局断言");
        return (uint)field!.GetValue(colorSpace)!;
    }

    private static ID3D11Texture2D CreateSourceTexture(ID3D11Device device) => device.CreateTexture2D(new Texture2DDescription(
        BgraToNv12Converter.SourceFormat,
        TestWidth,
        TestHeight,
        1,
        1,
        BgraToNv12Converter.SourceTextureBindFlags,
        ResourceUsage.Default,
        CpuAccessFlags.None,
        1,
        0,
        ResourceOptionFlags.None));

    private static ID3D11VideoProcessor ReadProcessor(BgraToNv12Converter converter)
    {
        var field = typeof(BgraToNv12Converter).GetField("_processor", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.True(field is not null, "BgraToNv12Converter._processor 改名:需同步本测试");
        return (ID3D11VideoProcessor)field!.GetValue(converter)!;
    }

    private static string ReadAdapterName(ID3D11Device device)
    {
        using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        return adapter.Description.Description;
    }

    private static void UploadSolid(ID3D11DeviceContext context, ID3D11Texture2D target, byte b, byte g, byte r)
    {
        var row = new byte[TestWidth * 4];
        for (var x = 0; x < TestWidth; x++)
        {
            row[x * 4] = b;
            row[x * 4 + 1] = g;
            row[x * 4 + 2] = r;
            row[x * 4 + 3] = Full;
        }

        var mapped = context.Map(target, 0, MapMode.WriteDiscard, MapFlags.None);
        try
        {
            for (var y = 0; y < TestHeight; y++)
            {
                Marshal.Copy(row, 0, mapped.DataPointer + y * (int)mapped.RowPitch, row.Length);
            }
        }
        finally
        {
            context.Unmap(target, 0);
        }
    }

    private static (int Y, int U, int V) ReadNv12Pixel(ID3D11Device device, ID3D11DeviceContext context, ID3D11Texture2D nv12, int x, int y)
    {
        var width = (int)nv12.Description.Width;
        var height = (int)nv12.Description.Height;
        using var staging = device.CreateTexture2D(new Texture2DDescription(
            BgraToNv12Converter.OutputFormat, (uint)width, (uint)height, 1, 1,
            BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read, 1, 0, ResourceOptionFlags.None));
        context.CopyResource(staging, nv12);
        var mapped = context.Map(staging, 0, MapMode.Read, MapFlags.None);
        try
        {
            var pitch = (int)mapped.RowPitch;
            var luma = Marshal.ReadByte(mapped.DataPointer + y * pitch + x);
            var chromaX = x & ~1;
            var chromaY = y & ~1;
            var chromaOffset = pitch * height + (chromaY / 2) * pitch + chromaX;
            return (luma, Marshal.ReadByte(mapped.DataPointer + chromaOffset), Marshal.ReadByte(mapped.DataPointer + chromaOffset + 1));
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }

}

/// <summary>
/// 在第一个非软件显示适配器上创建 D3D11 设备(与 <see cref="DesktopDuplicationSession.DeviceFlags"/> 同标志),
/// 供需要真实视频处理器的合成纹理测试使用;调用方负责释放。调用前应已由 <see cref="VideoProcessorFactAttribute"/>
/// 确认本机可用。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class HardwareVideoDevice
{
    public static ID3D11Device Create()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint index = 0; ; index++)
        {
            var result = factory.EnumAdapters1(index, out IDXGIAdapter1? adapter);
            if (result == DxgiResultCode.NotFound)
            {
                throw new InvalidOperationException("本机没有硬件显示适配器。");
            }

            result.CheckError();
            using (adapter)
            {
                if (adapter!.Description1.Flags.HasFlag(AdapterFlags.Software))
                {
                    continue;
                }

                var created = D3D11.D3D11CreateDevice(
                    adapter,
                    DriverType.Unknown,
                    DesktopDuplicationSession.DeviceFlags,
                    [FeatureLevel.Level_11_0],
                    out ID3D11Device? device,
                    out ID3D11DeviceContext? immediateContext);
                immediateContext?.Dispose(); // 创建时返回的上下文引用立即归还;测试只借用 device.ImmediateContext
                created.CheckError();
                return device!;
            }
        }
    }
}
