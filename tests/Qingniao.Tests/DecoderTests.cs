// 真实解码器的单元测试(M2-T9 Step 1"解码器 Live 前先 Unit"):内置 Microsoft H264 Video Decoder MFT 在 WARP 设备上的
// 软件解码路径(设备没有视频能力 → 不绑设备管理器,系统内存输出后上传为 NV12 纹理)。无效 NAL 返回 null 不抛;
// T6 真实(软编)编码器进程内产出的码流逐帧解码:一进一出、画面尺寸取显示光圈、时间戳透传、像素可读回。
// 本机找不到内置解码器 / 内置软编,或建不出 WARP 设备时整组以可见原因跳过(T6 先例);不触碰桌面、不需要硬件 GPU。
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Qingniao.Core.Encode;
using Qingniao.ViewerCore;
using Qingniao.ViewerCore.Decode;
using Vortice.DXGI;
using Vortice.MediaFoundation;
using Vortice.Direct3D11;

namespace Qingniao.Tests;

/// <summary>需要内置 H.264 解码器与 WARP 设备的测试:缺任一即以可见原因跳过。</summary>
[SupportedOSPlatform("windows")]
internal class InBoxDecoderFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> LazyUnavailableReason = new(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

    public InBoxDecoderFactAttribute()
    {
        if (LazyUnavailableReason.Value is { } reason)
        {
            Skip = reason;
        }
    }

    private static string? Probe()
    {
        try
        {
            using var activate = H264DecodePrimitives.FindInBoxDecoder();
            if (activate is null)
            {
                return "本机经 MFTEnumEx 找不到内置 Microsoft H264 Video Decoder MFT(CLSID_CMSH264DecoderMFT)";
            }

            _ = EncoderTestGpu.WarpDevice;
            return null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return "探测内置解码器或 WARP 设备失败:" + exception.Message;
        }
    }
}

/// <summary>还需要内置软编(进程内产出测试码流,T6 的兜底编码器):同样以可见原因跳过。</summary>
[SupportedOSPlatform("windows")]
internal sealed class SoftwareRoundTripFactAttribute : InBoxDecoderFactAttribute
{
    private static readonly Lazy<string?> LazySoftwareUnavailableReason = new(ProbeSoftware, LazyThreadSafetyMode.ExecutionAndPublication);

    public SoftwareRoundTripFactAttribute()
    {
        if (LazySoftwareUnavailableReason.Value is { } reason)
        {
            Skip = reason;
        }
    }

    private static string? ProbeSoftware()
    {
        try
        {
            return EncoderCapabilities.FindSoftwareFallback() is null
                ? "本机经 MFTEnumEx 找不到内置软编 H264 Encoder MFT(CLSID_CMSH264EncoderMFT)"
                : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return "探测内置软编失败:" + exception.Message;
        }
    }
}

[SupportedOSPlatform("windows")]
public class DecoderTests
{
    private static readonly TimeSpan Default = TimeSpan.FromSeconds(5);

    private static byte[] Garbage(int index) => index switch
    {
        0 => RandomBytes(512),                                                                // 随机字节
        1 => new byte[] { 0, 0, 0, 1, 0x67, 0xFF, 0xFF, 0xFF },                              // 伪造的 SPS
        2 => new byte[] { 0, 0, 0, 1, 0x65, 0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE, 0xF0 }, // 伪造的 IDR
        3 => [0xDE, 0xAD, 0xBE, 0xEF],                                                       // 没有起始码,根本不是 NAL
        4 => new byte[100_000],                                                              // 全零
        _ => new byte[] { 0, 0, 0, 1, 0x09, 0xF0 },                                          // 只有一个 AUD
    };

    private static byte[] RandomBytes(int length)
    {
        var data = new byte[length];
        new Random(2026_12_20).NextBytes(data);
        return data;
    }

    /// <summary>用 T6 的真实编码器(软编兜底)在 WARP 上进程内编码若干合成帧。</summary>
    private static async Task<List<EncodedFrame>> EncodeSoftwareAsync(int width, int height, int count)
    {
        var device = EncoderTestGpu.WarpDevice;
        var encoder = new MediaFoundationH264Encoder();
        await encoder.ConfigureAsync(new EncodeConfig(width, height, 30, 8000), CancellationToken.None);
        var encoded = new List<EncodedFrame>(count);
        try
        {
            for (var index = 0; index < count; index++)
            {
                var frame = EncoderTestGpu.CreateFrame(device, width, height, index, 50_000_000L + (index * 333_333L), isKeyframeCandidate: index == 0);
                var output = await encoder.EncodeAsync(frame, CancellationToken.None); // 帧归编码器释放
                if (output is not null)
                {
                    encoded.Add(output);
                }
            }
        }
        finally
        {
            await encoder.DisposeAsync();
        }

        return encoded;
    }

    /// <summary>把解码帧画面的中心像素(Y / U / V)经 Staging 纹理读回(测试用;生产路径不回读)。</summary>
    private static (byte Y, byte U, byte V) ReadCenterPixel(ID3D11Device device, DecodedFrame frame)
    {
        var description = frame.Texture.Description;
        using var staging = device.CreateTexture2D(new Texture2DDescription(
            Format.NV12, description.Width, description.Height, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read, 1, 0, ResourceOptionFlags.None));
        var context = device.ImmediateContext;
        context.CopySubresourceRegion(staging, 0, 0, 0, 0, frame.Texture, (uint)frame.ArraySlice, null);
        var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var x = frame.Width / 2;
            var y = frame.Height / 2;
            var luma = Marshal.ReadByte(mapped.DataPointer, (int)(mapped.RowPitch * (uint)y) + x);
            var chromaOffset = (int)(mapped.RowPitch * (uint)description.Height) + (int)(mapped.RowPitch * (uint)(y / 2)) + (x & ~1);
            return (luma, Marshal.ReadByte(mapped.DataPointer, chromaOffset), Marshal.ReadByte(mapped.DataPointer, chromaOffset + 1));
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }

    // ---------------------------------------------------------------- 无效 NAL

    [InBoxDecoderFact]
    public async Task InvalidNal_ReturnsNull_DoesNotThrow_AndKeepsTheDecoderUsable()
    {
        var device = EncoderTestGpu.WarpDevice;
        var log = new RecordingLog();
        await using var decoder = new MediaFoundationH264Decoder(device, log);

        for (var index = 0; index < 6; index++)
        {
            var output = await decoder.DecodeAsync(new EncodedFrame(Garbage(index), KeyFrame: index == 1, CaptureTimestampTicks: index, 0, 0), CancellationToken.None);
            Assert.Null(output); // 无效 NAL:没有输出,也不抛
        }

        Assert.Equal(6, decoder.InputCount);
        Assert.Equal(0, decoder.OutputCount);
        Assert.Equal(0, log.ErrorCount);

        // 吃过垃圾之后仍能从合法关键帧起步
        var encoded = await EncodeSoftwareAsync(320, 240, 4);
        var decoded = new List<DecodedFrame>();
        foreach (var frame in encoded)
        {
            var output = await decoder.DecodeAsync(frame, CancellationToken.None);
            if (output is not null)
            {
                decoded.Add(output);
            }
        }

        Assert.Equal(encoded.Count, decoded.Count);
        Assert.True(decoded[0].KeyFrame);
        Assert.Equal(10, decoder.InputCount);
        foreach (var frame in decoded)
        {
            frame.Dispose();
        }
    }

    [InBoxDecoderFact]
    public async Task DeltaFramesBeforeAnyKeyframe_ProduceNoOutput_AndNoError()
    {
        var device = EncoderTestGpu.WarpDevice;
        var log = new RecordingLog();
        var encoded = await EncodeSoftwareAsync(320, 240, 3);
        await using var decoder = new MediaFoundationH264Decoder(device, log);

        // 没有参考帧的差分帧:解码器不出帧、不报错,随后关键帧到达即恢复
        Assert.Null(await decoder.DecodeAsync(encoded[2], CancellationToken.None));
        Assert.Null(await decoder.DecodeAsync(encoded[1], CancellationToken.None));
        var keyOutput = await decoder.DecodeAsync(encoded[0], CancellationToken.None);
        Assert.NotNull(keyOutput);
        keyOutput!.Dispose();
        var deltaOutput = await decoder.DecodeAsync(encoded[1], CancellationToken.None);
        Assert.NotNull(deltaOutput);
        deltaOutput!.Dispose();
        Assert.Equal(0, log.ErrorCount);
    }

    [InBoxDecoderFact]
    public async Task EmptyInput_ReturnsNull_WithoutFeedingTheTransform()
    {
        await using var decoder = new MediaFoundationH264Decoder(EncoderTestGpu.WarpDevice, new RecordingLog());

        Assert.Null(await decoder.DecodeAsync(new EncodedFrame([], false, 7, 0, 0), CancellationToken.None));
        Assert.Equal(0, decoder.InputCount);
        Assert.Equal(0, decoder.OutputCount);
    }

    // ---------------------------------------------------------------- 真实码流往返(软编 → 软解,WARP)

    [SoftwareRoundTripFact]
    public async Task SoftwareEncodedStream_DecodesToOneNv12FramePerInput_WithTimestampsAndPixels()
    {
        var device = EncoderTestGpu.WarpDevice;
        var log = new RecordingLog();
        var encoded = await EncodeSoftwareAsync(320, 240, 8);
        Assert.Equal(8, encoded.Count); // 320x240(16 对齐)一进一出:每个输入都有输出
        Assert.True(encoded[0].KeyFrame);

        await using var decoder = new MediaFoundationH264Decoder(device, log);
        Assert.False(decoder.UsesHardwareDecode); // WARP 没有视频能力:软件解码 + 纹理上传
        Assert.True(log.WarnCount >= 1, "软件回退应留有可见的 Warn");

        var centers = new List<(byte Y, byte U, byte V)>();
        for (var index = 0; index < encoded.Count; index++)
        {
            var frame = await decoder.DecodeAsync(encoded[index], CancellationToken.None);
            Assert.NotNull(frame);
            using (frame!)
            {
                Assert.Equal(320, frame.Width);
                Assert.Equal(240, frame.Height);
                Assert.Equal(encoded[index].CaptureTimestampTicks, frame.CaptureTimestampTicks); // 原样透传(发送端域)
                Assert.Equal(index == 0, frame.KeyFrame);
                Assert.Equal(0, frame.ArraySlice); // 软件路径:独立纹理,不是数组切片
                var description = frame.Texture.Description;
                Assert.Equal(Format.NV12, description.Format);
                Assert.Equal(320u, description.Width);
                Assert.Equal(240u, description.Height);
                centers.Add(ReadCenterPixel(device, frame));
            }
        }

        Assert.Equal(8, decoder.OutputCount);
        Assert.Equal(320, decoder.PictureWidth);
        Assert.Equal(240, decoder.PictureHeight);
        Assert.All(centers, center => Assert.NotEqual(((byte)0, (byte)0, (byte)0), center)); // 解码结果不是全黑
        Assert.True(centers.Distinct().Count() > 1, "逐帧变化的合成画面,解码后的中心像素不应全部相同");
        Assert.Equal(0, log.ErrorCount);
    }

    [SoftwareRoundTripFact]
    public async Task DecodedFrame_IsValidAfterTheDecoderIsGone_UntilItIsDisposed()
    {
        var device = EncoderTestGpu.WarpDevice;
        var encoded = await EncodeSoftwareAsync(320, 240, 2);
        DecodedFrame frame;
        await using (var decoder = new MediaFoundationH264Decoder(device, new RecordingLog()))
        {
            frame = (await decoder.DecodeAsync(encoded[0], CancellationToken.None))!;
        }

        using (frame)
        {
            Assert.False(frame.IsDisposed);
            Assert.Equal(320u, frame.Texture.Description.Width);
            Assert.NotEqual(((byte)0, (byte)0, (byte)0), ReadCenterPixel(device, frame));
        }

        Assert.True(frame.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => frame.Texture);
        frame.Dispose(); // 幂等
    }

    [SoftwareRoundTripFact]
    public async Task OddPictureHeight_PictureIsTheDisplayAperture_TextureIsMacroblockAligned()
    {
        var device = EncoderTestGpu.WarpDevice;
        var encoded = await EncodeSoftwareAsync(160, 90, 2); // 90 不是 16 的倍数:码流 coded 高度为 96
        await using var decoder = new MediaFoundationH264Decoder(device, new RecordingLog());

        var frame = await decoder.DecodeAsync(encoded[0], CancellationToken.None);
        Assert.NotNull(frame);
        using (frame!)
        {
            // 画面尺寸取输出媒体类型的显示光圈(MF_MT_MINIMUM_DISPLAY_APERTURE):160x90,而不是纹理所带的补齐高度
            Assert.Equal(160, frame.Width);
            Assert.Equal(90, frame.Height);
            Assert.True(frame.Texture.Description.Height >= 90);
        }

        Assert.Equal(160, decoder.PictureWidth);
        Assert.Equal(90, decoder.PictureHeight);
    }

    [SoftwareRoundTripFact]
    public async Task MissingReferenceFrame_DecoderConcealsAndContinues()
    {
        var device = EncoderTestGpu.WarpDevice;
        var log = new RecordingLog();
        var encoded = await EncodeSoftwareAsync(320, 240, 6);
        await using var decoder = new MediaFoundationH264Decoder(device, log);

        // 帧 1 丢失(重排缓冲缺口超时后的形态):后续差分帧照常出帧,不抛
        var outputs = new List<long>();
        foreach (var index in new[] { 0, 2, 3, 4, 5 })
        {
            var frame = await decoder.DecodeAsync(encoded[index], CancellationToken.None);
            if (frame is not null)
            {
                outputs.Add(frame.CaptureTimestampTicks);
                frame.Dispose();
            }
        }

        Assert.Equal(encoded.Where((_, index) => index != 1).Select(frame => frame.CaptureTimestampTicks), outputs);
        Assert.Equal(0, log.ErrorCount);
    }

    // ---------------------------------------------------------------- 生命周期与失败语义

    [InBoxDecoderFact]
    public async Task PreCancelledToken_ThrowsWithoutFeedingTheTransform()
    {
        await using var decoder = new MediaFoundationH264Decoder(EncoderTestGpu.WarpDevice, new RecordingLog());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => decoder.DecodeAsync(new EncodedFrame([1, 2, 3], false, 1, 0, 0), cancellation.Token).AsTask());
        Assert.Equal(0, decoder.InputCount);
    }

    [InBoxDecoderFact]
    public async Task Dispose_IsIdempotent_AndDecodeAfterDisposeThrows()
    {
        var decoder = new MediaFoundationH264Decoder(EncoderTestGpu.WarpDevice, new RecordingLog());
        await decoder.DisposeAsync();
        await decoder.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => decoder.DecodeAsync(new EncodedFrame([1], false, 1, 0, 0), CancellationToken.None).AsTask());
    }

    [Fact]
    public void MissingInBoxDecoder_FailsClosedWithDecoderException()
    {
        // 枚举缝给出空:不悄悄换别的解码器,响亮失败
        var exception = Assert.Throws<DecoderException>(() => new MediaFoundationH264Decoder(EncoderTestGpu.WarpDevice, new RecordingLog(), () => null));
        Assert.Contains("H.264", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, exception.ResultCode);
    }

    [Fact]
    public void NullDevice_IsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new MediaFoundationH264Decoder(null!, new RecordingLog()));
    }

    [Fact]
    public void InBoxDecoderConstant_MatchesTheWindowsSdk()
    {
        // wmcodecdsp.h:DECLSPEC_UUID("62CE7E72-4C71-4d20-B15D-452831A87D9D") CMSH264DecoderMFT
        Assert.Equal("62ce7e72-4c71-4d20-b15d-452831a87d9d", H264DecodePrimitives.InBoxDecoderClsid.ToString());
    }

    // ---------------------------------------------------------------- 输出形态的判定规则(审查修复波 I-1)

    [Theory]
    [InlineData(OutputStreamInfoFlags.OutputStreamWholeSamples | OutputStreamInfoFlags.OutputStreamSingleSamplePerBuffer | OutputStreamInfoFlags.OutputStreamFixedSampleSize, "UploadedTexture")]
    [InlineData(OutputStreamInfoFlags.OutputStreamWholeSamples | OutputStreamInfoFlags.OutputStreamSingleSamplePerBuffer | OutputStreamInfoFlags.OutputStreamFixedSampleSize | OutputStreamInfoFlags.OutputStreamProvidesSamples, "DecoderSurfaces")]
    public void OutputPath_FollowsWhatTheTransformDeclares_NotWhetherAManagerWasSent(OutputStreamInfoFlags outputFlags, string expected)
    {
        // 两行输入分别是尖刺实测的软解(不绑 / 被拒设备管理器)与硬解(接受了设备管理器)输出流标志:
        // 输出形态只看 MFT 自己声明的是否自备样本——送出了设备管理器而 MFT 没接受时,仍是"调用方提供样本",不能去 QI 表面缓冲
        Assert.Equal(expected, H264DecodePrimitives.ResolveOutputPath(outputFlags).ToString()); // internal 枚举按名字比对
    }
}
