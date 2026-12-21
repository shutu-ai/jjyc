// 主控端解码 / 呈现的 Live 验收(M2-T9 Step 4)。Category=Live:不在自动提交门(dotnet test --filter Category!=Live)内,
// 由操作者在验收时手工执行。裁定 R-P7:测试资产不落盘——进程内用 T6 的真实编码器(硬编)产出 H.264,随即喂给解码器。
// 只使用合成 NV12 纹理,不采集桌面内容,普通用户权限即可;没有硬件时以可见原因跳过而不是失败。
// 断言只有尺寸 / 计数 / 非零像素 / 精确统计量,不设任何延迟阈值(M2-L)。
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Qingniao.Core.Encode;
using Qingniao.ViewerCore;
using Qingniao.ViewerCore.Decode;
using Qingniao.ViewerCore.Present;
using Qingniao.ViewerCore.Timing;
using Vortice.DXGI;
using Vortice.Direct3D11;
using Xunit.Abstractions;

namespace Qingniao.Tests;

/// <summary>
/// 主控端解码 / 呈现的 Live 验收(M2-T9 Step 4)。手工运行(仓库根目录):
/// <code>
/// dotnet test tests/Qingniao.Tests --filter "Category=Live&amp;FullyQualifiedName~DecodeLiveTests" --logger "console;verbosity=detailed"
/// </code>
/// 前置条件:本机有硬件显示适配器、硬件编码候选(沿用 T6 的 Live 前置)且内置 H.264 解码器可激活(经设备管理器走硬解)。
/// 逐帧解码 / 呈现耗时与 P50 / P95 / P99 随测试输出记录(M2-L:测得并记录)。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DecodeLiveTests : IDisposable
{
    private const int Width = 320;
    private const int Height = 240;
    private const int FrameCount = 30;
    private const long FirstCaptureTicks = 50_000_000L;
    private const long FrameDurationTicks = 10_000_000 / 30; // 30 fps,发送端域(10 MHz)

    private readonly ITestOutputHelper _output;
    private readonly RecordingLog _log = new();

    public DecodeLiveTests(ITestOutputHelper output) => _output = output;

    public void Dispose()
    {
        foreach (var warning in _log.Warnings)
        {
            _output.WriteLine($"[WARN] {warning}");
        }

        foreach (var error in _log.Errors)
        {
            _output.WriteLine($"[ERROR] {error}");
        }
    }

    // ---------------------------------------------------------------- (1) 硬编 → 硬解

    /// <summary>
    /// 硬件编码器进程内产出 320x240 码流(首个输出关键帧)→ 解码器经 D3D 设备管理器硬解:输出帧尺寸 320x240、NV12 纹理可读回
    /// (中心像素非零)、一进一出、采集时间戳原样透传(M2-G:只透传、不跨机求差)。逐帧解码耗时随输出记录(M2-L)。
    /// </summary>
    [Trait("Category", "Live")]
    [HardwareEncoderFact]
    public async Task HardwareEncodedStream_DecodesTo320x240Nv12Textures_CenterPixelNonZero()
    {
        var device = EncoderTestGpu.HardwareDevice;
        var encoded = await EncodeHardwareAsync(device);
        Assert.Equal(FrameCount, encoded.Count);
        Assert.True(encoded[0].KeyFrame);

        await using var decoder = new MediaFoundationH264Decoder(device, _log);
        Assert.True(decoder.UsesHardwareDecode, "硬件设备:应经设备管理器走硬解");

        var decodeTimes = new List<double>(encoded.Count);
        long keyFrames = 0;
        for (var index = 0; index < encoded.Count; index++)
        {
            var started = Stopwatch.GetTimestamp();
            var frame = await decoder.DecodeAsync(encoded[index], CancellationToken.None);
            decodeTimes.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Assert.NotNull(frame);
            using (frame!)
            {
                Assert.Equal(Width, frame.Width);
                Assert.Equal(Height, frame.Height);
                Assert.Equal(Format.NV12, frame.Texture.Description.Format);
                Assert.Equal(encoded[index].CaptureTimestampTicks, frame.CaptureTimestampTicks);
                keyFrames += frame.KeyFrame ? 1 : 0;
                Assert.NotEqual((0, 0, 0), ReadCenterPixel(device, frame));
            }
        }

        Assert.Equal(encoded.Count, decoder.OutputCount);
        Assert.True(keyFrames >= 1);
        Assert.Equal(Width, decoder.PictureWidth);
        Assert.Equal(Height, decoder.PictureHeight);
        _output.WriteLine($"硬解 {decodeTimes.Count} 帧:首帧 {decodeTimes[0]:F2} ms,其余 P50 {Percentile(decodeTimes.Skip(1).ToList(), 50):F2} ms");
        Assert.Equal(0, _log.ErrorCount);
    }

    // ---------------------------------------------------------------- (2) waitable 交换链呈现

    /// <summary>
    /// 隐藏窗口上的 waitable 交换链(最大帧延迟 1):硬解出的 NV12 纹理经视频处理器转成 RGB 呈现,30 帧全部送出;
    /// EnsureSize 改变尺寸即重建交换链,尺寸不变不重建。呈现段耗时随输出记录(M2-L:只测得并记录,不设阈值)。
    /// </summary>
    [Trait("Category", "Live")]
    [HardwareEncoderFact]
    public async Task SwapchainPresenter_PresentsDecodedFrames_AndRebuildsWhenSizeChanges()
    {
        var device = EncoderTestGpu.HardwareDevice;
        var encoded = await EncodeHardwareAsync(device);
        var window = CreateHiddenWindow(Width, Height);
        try
        {
            using var presenter = new SwapchainPresenter(window, device, _log);
            presenter.EnsureSize(Width, Height);
            Assert.Equal(Width, presenter.Width);
            Assert.Equal(Height, presenter.Height);
            var builds = presenter.RebuildCount;

            await using var decoder = new MediaFoundationH264Decoder(device, _log);
            var segments = new List<double>(encoded.Count);
            foreach (var frame in encoded)
            {
                var started = Stopwatch.GetTimestamp();
                var decoded = await decoder.DecodeAsync(frame, CancellationToken.None)
                    ?? throw new InvalidOperationException("硬解路径一进一出,应有输出。");
                presenter.Present(decoded); // 呈现器取走帧所有权,返回前释放
                Assert.True(decoded.IsDisposed);
                segments.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }

            Assert.Equal(encoded.Count, presenter.PresentedCount);
            Assert.Equal(0, presenter.DroppedCount);

            presenter.EnsureSize(Width / 2, Height / 2); // 尺寸变化:重建
            Assert.Equal(Width / 2, presenter.Width);
            Assert.Equal(Height / 2, presenter.Height);
            Assert.Equal(builds + 1, presenter.RebuildCount);
            using (var extra = await decoder.DecodeAsync(encoded[^1], CancellationToken.None))
            {
                presenter.Present(extra!);
            }

            presenter.EnsureSize(Width / 2, Height / 2); // 尺寸不变:不重建
            Assert.Equal(builds + 1, presenter.RebuildCount);
            Assert.Equal(encoded.Count + 1, presenter.PresentedCount);
            _output.WriteLine($"呈现段(解码开始 → 呈现返回){segments.Count} 帧:P50 {Percentile(segments, 50):F2} ms,P95 {Percentile(segments, 95):F2} ms,P99 {Percentile(segments, 99):F2} ms");
            Assert.Equal(0, _log.ErrorCount);
        }
        finally
        {
            DestroyWindow(window);
        }
    }

    // ---------------------------------------------------------------- (3) 合成发送端域时间戳上的计量

    /// <summary>
    /// 30 fps 的发送端域 captureTicks 序列(第 10 帧之后夹一次 100 ms 卡顿):帧间隔 P50 / P95 = 33.33 ms、P99 = 133.33 ms;
    /// 抖动(相邻间隔之差的绝对值)28 个样本里 26 个 0、2 个 100 ms,P50 = 0;平滑抖动按递推精确复算。
    /// </summary>
    [Trait("Category", "Live")]
    [Fact]
    public void JitterMeter_OnSyntheticSenderTimestamps_ComputesExactIntervalsAndJitter()
    {
        var meter = new JitterMeter(); // 默认刻度频率 = Stopwatch.Frequency(10 MHz,与发送端同域)
        for (var frame = 0; frame < FrameCount; frame++)
        {
            var stall = frame >= 10 ? 1_000_000L : 0; // 第 10 帧起整体延后 100 ms
            meter.OnFrame(FirstCaptureTicks + (frame * FrameDurationTicks) + stall);
        }

        // 29 个间隔:28 个 33.3333 ms + 1 个 133.3333 ms(第 10 个间隔)→ 最近秩:P50 = 第 15 个;P95 = 第 28 个;P99 = 第 29 个
        var intervals = meter.Snapshot();
        Assert.Equal(29, intervals.Count);
        Assert.Equal(33.3333, intervals.P50Ms, 0.0001);
        Assert.Equal(33.3333, intervals.P95Ms, 0.0001);
        Assert.Equal(133.3333, intervals.P99Ms, 0.0001);

        // 抖动:第 10、11 个间隔的差各为 100 ms,其余为 0
        var jitter = meter.JitterSnapshot();
        Assert.Equal(28, jitter.Count);
        Assert.Equal(0, jitter.P50Ms, 0.0001);
        Assert.Equal(100, jitter.P95Ms, 0.0001);
        Assert.Equal(100, jitter.P99Ms, 0.0001);

        var expected = 0.0;
        for (var interval = 2; interval <= 29; interval++)
        {
            var change = interval is 10 or 11 ? 100.0 : 0.0;
            expected += (change - expected) / 16;
        }

        Assert.Equal(expected, meter.SmoothedJitterMs, 1e-9);
        Assert.Equal(FrameCount, meter.FrameCount);
        Assert.Equal(0, meter.NonMonotonicCount);
    }

    // ---------------------------------------------------------------- 夹具

    /// <summary>用 T6 的真实编码器在硬件设备上进程内编码合成帧(绑定硬件候选)。</summary>
    private async Task<List<EncodedFrame>> EncodeHardwareAsync(ID3D11Device device)
    {
        await using var encoder = new MediaFoundationH264Encoder(_log);
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        var encoded = new List<EncodedFrame>(FrameCount);
        for (var index = 0; index < FrameCount; index++)
        {
            var frame = EncoderTestGpu.CreateFrame(device, Width, Height, index, FirstCaptureTicks + (index * FrameDurationTicks), isKeyframeCandidate: index == 0);
            var output = await encoder.EncodeAsync(frame, CancellationToken.None);
            if (output is not null)
            {
                encoded.Add(output);
            }
        }

        // 注意:IsHardwareEncoder/ActiveCandidate 为惰性绑定——首帧编码(才知道纹理所在设备)成功后才可断言
        // (MediaFoundationH264Encoder 选路文档;Configure 后立即断言恒为 false,系 T9 初版测试缺陷,2026-12-21 验收实测纠正)。
        if (!encoder.IsHardwareEncoder)
        {
            foreach (var failure in encoder.CandidateFailures)
            {
                _output.WriteLine($"[diag] 被否决:{failure.Candidate.Name}(hw={failure.Candidate.IsHardware}) —— {failure.Error}");
            }
        }
        Assert.True(encoded.Count > 0, "Live:合成帧应产出至少一帧输出");
        Assert.True(encoder.IsHardwareEncoder, "Live:应绑定硬件编码候选(绑定惰性发生于首帧)");

        _output.WriteLine($"编码器:{encoder.ActiveCandidate?.Name};{encoded.Count} 帧,关键帧 {encoded.Count(frame => frame.KeyFrame)} 个,首帧 {encoded[0].Data.Length} B");
        return encoded;
    }

    /// <summary>把解码帧画面的中心像素(Y / U / V)经 Staging 纹理读回(测试用;生产路径不回读)。</summary>
    private static (int Y, int U, int V) ReadCenterPixel(ID3D11Device device, DecodedFrame frame)
    {
        var description = frame.Texture.Description;
        using var staging = device.CreateTexture2D(new Texture2DDescription(
            Format.NV12, description.Width, description.Height, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read, 1, 0, ResourceOptionFlags.None));
        var context = device.ImmediateContext;
        context.CopySubresourceRegion(staging, 0, 0, 0, 0, frame.Texture, (uint)frame.ArraySlice, null);
        var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var luma = Marshal.ReadByte(mapped.DataPointer, (int)(mapped.RowPitch * (uint)(frame.Height / 2)) + (frame.Width / 2));
            var chromaOffset = (int)(mapped.RowPitch * (uint)description.Height) + (int)(mapped.RowPitch * (uint)(frame.Height / 4)) + ((frame.Width / 2) & ~1);
            return (luma, Marshal.ReadByte(mapped.DataPointer, chromaOffset), Marshal.ReadByte(mapped.DataPointer, chromaOffset + 1));
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }

    private static double Percentile(IReadOnlyList<double> samples, int percent)
    {
        var ordered = samples.OrderBy(value => value).ToArray();
        var rank = (int)Math.Ceiling(ordered.Length * percent / 100.0);
        return ordered[Math.Clamp(rank, 1, ordered.Length) - 1];
    }

    private static IntPtr CreateHiddenWindow(int width, int height) =>
        CreateWindowExW(0, "STATIC", "qingniao-t9-decode-live", 0x80000000 /* WS_POPUP,不可见 */, 0, 0, width, height, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);
}
