using System.Runtime.Versioning;
using Qingniao.Core.Capture;
using Qingniao.Core.Encode;
using Qingniao.Core.Logging;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace Qingniao.Tests;

/// <summary>
/// <see cref="IVideoEncoder"/> 契约与编码器选路(M2-T6 Step 1)。<see cref="FakeEncoder"/>(可编程关键帧间隔 / 丢帧 / 异常)钉死 T8 worker
/// 将依赖的语义;<see cref="EncodeConfig"/> 越界即抛;<see cref="EncoderCandidate"/> 排序硬件优先;裁定 R-P5 的枚举缝——
/// 假枚举(零硬件候选)断言软编候选入选<b>并被激活</b>,硬编候选失败则依次后移直到软编兜底,全部失败则带明细抛出。
/// 真实编码路径只用 WARP 上的合成纹理与内置软编 MFT,不触碰桌面、不需要硬件 GPU(本机无内置软编时整组以可见原因跳过)。
/// </summary>
[SupportedOSPlatform("windows")]
public class EncoderFakeTests
{
    private const int Width = 320;
    private const int Height = 240;

    // ---------------------------------------------------------------- EncodeConfig(越界即抛)

    [Fact]
    public void EncodeConfig_Defaults_Are30FpsAnd8000Kbps()
    {
        var config = new EncodeConfig(Width, Height);

        Assert.Equal(Width, config.Width);
        Assert.Equal(Height, config.Height);
        Assert.Equal(30, config.Fps);
        Assert.Equal(8000, config.BitrateKbps);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(8000)]
    [InlineData(20000)]
    public void EncodeConfig_BitrateWithin1To20Mbps_IsAccepted(int bitrateKbps)
    {
        var config = new EncodeConfig(Width, Height, 30, bitrateKbps);

        Assert.Equal(bitrateKbps, config.BitrateKbps);
    }

    [Theory]
    [InlineData(25000)] // 简报点名:越界 bitrate 25000 必须抛
    [InlineData(20001)]
    [InlineData(999)]
    [InlineData(0)]
    [InlineData(-1)]
    public void EncodeConfig_BitrateOutOfBounds_ThrowsArgumentOutOfRange(int bitrateKbps)
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => new EncodeConfig(Width, Height, 30, bitrateKbps));

        Assert.Equal(bitrateKbps, exception.ActualValue);
    }

    [Theory]
    [InlineData(0, 240)]
    [InlineData(320, 0)]
    [InlineData(-1, 240)]
    [InlineData(320, -1)]
    [InlineData(16385, 240)]
    [InlineData(320, 16385)]
    public void EncodeConfig_InvalidDimensions_ThrowArgumentOutOfRange(int width, int height)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new EncodeConfig(width, height));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(241)]
    public void EncodeConfig_InvalidFps_ThrowsArgumentOutOfRange(int fps)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new EncodeConfig(Width, Height, fps));
    }

    [Fact]
    public void EncodeConfig_OddPictureSize_CodedSizeRoundsUpToEven()
    {
        var odd = new EncodeConfig(1919, 1079);
        var even = new EncodeConfig(320, 240);

        Assert.Equal((1920, 1080), (odd.CodedWidth, odd.CodedHeight)); // 桌面奇数尺寸:纹理比画面宽/高 1 像素
        Assert.Equal((320, 240), (even.CodedWidth, even.CodedHeight));
    }

    [Fact]
    public void EncodeConfig_SameValues_AreEqualRecords()
    {
        Assert.Equal(new EncodeConfig(320, 240, 30, 8000), new EncodeConfig(320, 240));
        Assert.NotEqual(new EncodeConfig(320, 240), new EncodeConfig(320, 240, 60));
    }

    // ---------------------------------------------------------------- FakeEncoder:IVideoEncoder 契约

    [Fact]
    public async Task FakeEncoder_FirstFrameAndEveryNth_AreKeyframes_OthersAreDeltaFrames()
    {
        var encoder = new FakeEncoder(keyframeInterval: 3);
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);

        var flags = new List<bool>();
        for (var index = 0; index < 7; index++)
        {
            var output = await EncodeSyntheticAsync(encoder, index);
            flags.Add(output!.KeyFrame);
        }

        Assert.Equal([true, false, false, true, false, false, true], flags); // 首帧必为关键帧,其后每 3 帧一个
    }

    [Fact]
    public async Task FakeEncoder_ProgrammedDrops_ReturnNull_AndEncodingContinues()
    {
        var encoder = new FakeEncoder(keyframeInterval: 1) { DropIndices = [1, 2] };
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);

        var outputs = new List<EncodedFrame?>();
        for (var index = 0; index < 4; index++)
        {
            outputs.Add(await EncodeSyntheticAsync(encoder, index));
        }

        Assert.NotNull(outputs[0]);
        Assert.Null(outputs[1]); // 丢帧 = 返回 null,不抛、不打断后续帧
        Assert.Null(outputs[2]);
        Assert.NotNull(outputs[3]);
        Assert.Equal(4, encoder.InputCount); // 丢掉的帧同样已消费
    }

    [Fact]
    public async Task FakeEncoder_ProgrammedException_Throws()
    {
        var encoder = new FakeEncoder { ExceptionAt = index => index == 1 ? new EncoderException("脚本化失败", unchecked((int)0xC00D6D72)) : null };
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        Assert.NotNull(await EncodeSyntheticAsync(encoder, 0)); // 第 0 帧正常

        var exception = await Assert.ThrowsAsync<EncoderException>(() => EncodeSyntheticAsync(encoder, 1));

        Assert.Equal(unchecked((int)0xC00D6D72), exception.ResultCode);
    }

    [Fact]
    public async Task FakeEncoder_TimestampPassthrough_EncodedFrameCarriesCaptureTicks()
    {
        var encoder = new FakeEncoder();
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        var frame = EncoderTestGpu.CreateFrame(EncoderTestGpu.WarpDevice, Width, Height, frameIndex: 0, captureTimestampTicks: 987_654_321L);

        var output = await encoder.EncodeAsync(frame, CancellationToken.None);

        Assert.Equal(987_654_321L, output!.CaptureTimestampTicks); // 透传,不做任何换算(M2-G)
        Assert.Equal(Width, output.Width);
        Assert.Equal(Height, output.Height);
    }

    [Fact]
    public async Task FakeEncoder_DisposesFrameItWasGiven_EvenWhenDropping()
    {
        var encoder = new FakeEncoder { DropIndices = [0] };
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        var frame = EncoderTestGpu.CreateFrame(EncoderTestGpu.WarpDevice, Width, Height, frameIndex: 0, captureTimestampTicks: 1);

        var output = await encoder.EncodeAsync(frame, CancellationToken.None);

        Assert.Null(output);
        Assert.True(frame.IsDisposed); // 契约:EncodeAsync 取得帧的所有权,返回前释放(含丢帧/失败路径)
    }

    [Fact]
    public async Task FakeEncoder_EncodeBeforeConfigure_ThrowsInvalidOperation()
    {
        var encoder = new FakeEncoder();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => encoder.EncodeAsync(EncoderTestGpu.CreateFrame(EncoderTestGpu.WarpDevice, Width, Height, 0, 1), CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task FakeEncoder_AfterDispose_ThrowsObjectDisposed()
    {
        var encoder = new FakeEncoder();
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        await encoder.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => encoder.EncodeAsync(EncoderTestGpu.CreateFrame(EncoderTestGpu.WarpDevice, Width, Height, 0, 1), CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task FakeEncoder_DisposeTwice_IsIdempotent()
    {
        var encoder = new FakeEncoder();

        await encoder.DisposeAsync();
        await encoder.DisposeAsync();

        Assert.Equal(1, encoder.DisposeCount);
    }

    /// <summary>T8 的 HelperSessionWorker 将采用的循环原型:取帧 → null(超时)则重试 → 编码 → 有输出则收集;帧由编码器释放。</summary>
    [Fact]
    public async Task ConsumerLoop_OverFakeCaptureAndFakeEncoder_FramesFlowInOrder_TimestampsCarried()
    {
        var capture = new FakeCaptureSource()
            .EnqueueFrame(Width, Height, keyframe: true)
            .EnqueueTimeout()
            .EnqueueFrame(Width, Height)
            .EnqueueFrame(Width, Height);
        var encoder = new FakeEncoder(keyframeInterval: 2);
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        await capture.StartAsync(CancellationToken.None);
        var outputs = new List<EncodedFrame>();
        var attempts = 0;

        while (encoder.InputCount < 3 && attempts++ < 6)
        {
            var frame = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);
            if (frame is null)
            {
                continue; // 超时不是错误
            }

            var encoded = await encoder.EncodeAsync(frame, CancellationToken.None); // 契约:编码器负责 frame.Dispose()
            if (encoded is not null)
            {
                outputs.Add(encoded);
            }
        }

        Assert.Equal(3, encoder.InputCount);
        Assert.Equal([true, false, true], outputs.Select(output => output.KeyFrame));
        Assert.Equal(encoder.SeenTicks, outputs.Select(output => output.CaptureTimestampTicks)); // 按序、原样
    }

    // ---------------------------------------------------------------- 候选排序:硬件优先

    [Fact]
    public void OrderHardwareFirst_MixedActivations_PutsHardwareBeforeSoftware_KeepsOrderWithinGroups()
    {
        var hardwareA = new FakeActivation("硬编A", isHardware: true);
        var software = new FakeActivation("软编", isHardware: false);
        var hardwareB = new FakeActivation("硬编B", isHardware: true);

        var ordered = EncoderCapabilities.OrderHardwareFirst([software, hardwareB, hardwareA]);

        Assert.Equal(["硬编B", "硬编A", "软编"], ordered.Select(activation => activation.Candidate.Name)); // 组内保持输入顺序
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OrderHardwareFirst_UniformOrEmptyInput_ReturnsSameOrder(bool hardware)
    {
        var first = new FakeActivation("一", hardware);
        var second = new FakeActivation("二", hardware);

        Assert.Equal(["一", "二"], EncoderCapabilities.OrderHardwareFirst([first, second]).Select(activation => activation.Candidate.Name));
        Assert.Empty(EncoderCapabilities.OrderHardwareFirst([]));
    }

    [Fact]
    public void H264EncoderProbe_RealEnumeration_ListsHardwareBeforeSoftware_WithAtMostOneSoftware()
    {
        var probe = EncoderCapabilities.H264EncoderProbe();

        var flags = probe.Select(candidate => candidate.IsHardware).ToArray();
        Assert.False(flags.SkipWhile(flag => flag).Any(flag => flag), "硬件候选之后不得再出现硬件候选(须硬件优先)");
        var software = probe.Where(candidate => !candidate.IsHardware).ToArray();
        Assert.True(software.Length <= 1, "内置软编兜底至多一个");
        Assert.All(software, candidate => Assert.Equal(EncoderCapabilities.SoftwareEncoderClsid, candidate.Clsid));
    }

    // ---------------------------------------------------------------- 软编兜底选路(裁定 R-P5:假枚举缝)

    /// <summary>R-P5:无过滤枚举给出<b>零</b>硬件候选时,软编候选入选<b>并被激活</b>,真实编码路径可用。</summary>
    [SoftwareEncoderFact]
    public async Task FallbackSelection_NoHardwareCandidates_SelectsAndActivatesSoftwareEncoder()
    {
        using var software = EncoderCapabilities.FindSoftwareFallback();
        var log = new RecordingLog();
        await using var encoder = new MediaFoundationH264Encoder(log, () => [software!]); // 假枚举:只有软编,零硬件候选
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        var frame = EncoderTestGpu.CreateFrame(EncoderTestGpu.WarpDevice, Width, Height, frameIndex: 0, captureTimestampTicks: 111_111L);

        var output = await encoder.EncodeAsync(frame, CancellationToken.None);

        Assert.NotNull(output);
        Assert.True(output.KeyFrame); // 首帧为关键帧
        Assert.True(output.Data.Length > 0);
        Assert.Equal(111_111L, output.CaptureTimestampTicks);
        Assert.Equal(Width, output.Width);
        Assert.Equal(Height, output.Height);
        Assert.False(encoder.ActiveCandidate!.IsHardware); // EncoderCandidate.IsHardware 区分兜底
        Assert.Equal(EncoderCapabilities.SoftwareEncoderClsid, encoder.ActiveCandidate.Clsid);
        Assert.True(frame.IsDisposed);
    }

    [SoftwareEncoderFact]
    public async Task FallbackSelection_HardwareCandidateFailsToActivate_TriesNextCandidateThenSoftware()
    {
        using var software = EncoderCapabilities.FindSoftwareFallback();
        var broken = new FakeActivation("驱动故障的硬编", isHardware: true, error: "激活失败:E_FAIL(0x80004005)");
        var log = new RecordingLog();
        await using var encoder = new MediaFoundationH264Encoder(log, () => [broken, software!]);

        var output = await EncodeFirstFrameAsync(encoder, EncoderTestGpu.WarpDevice);

        Assert.NotNull(output);
        Assert.False(encoder.ActiveCandidate!.IsHardware); // 后移到软编
        Assert.Equal(EncoderCapabilities.SoftwareEncoderClsid, encoder.ActiveCandidate.Clsid);
        var failure = Assert.Single(encoder.CandidateFailures); // 被否决的候选及原因留痕
        Assert.Equal("驱动故障的硬编", failure.Candidate.Name);
        Assert.Contains("激活失败", failure.Error);
    }

    /// <summary>冒充硬编的真实 MFT(内置软编不支持 D3D 设备管理器):走到真实绑定路径上失败,再后移到软编。</summary>
    [SoftwareEncoderFact]
    public async Task FallbackSelection_HardwareFlaggedRealMftFailsBinding_FallsBackToSoftware()
    {
        using var impostorSource = EncoderCapabilities.FindSoftwareFallback();
        using var software = EncoderCapabilities.FindSoftwareFallback();
        var impostor = new FakeActivation("冒充硬编", isHardware: true, clsid: impostorSource!.Candidate.Clsid, activate: impostorSource.Activate);
        var log = new RecordingLog();
        await using var encoder = new MediaFoundationH264Encoder(log, () => [impostor, software!]);

        var output = await EncodeFirstFrameAsync(encoder, EncoderTestGpu.WarpDevice);

        Assert.NotNull(output);
        Assert.False(encoder.ActiveCandidate!.IsHardware);
        var failure = Assert.Single(encoder.CandidateFailures);
        Assert.Equal("冒充硬编", failure.Candidate.Name);
        Assert.Contains("0x", failure.Error); // 失败原因带原生结果码
    }

    [SoftwareEncoderFact]
    public async Task AllCandidatesFail_ThrowsEncoderExceptionListingEveryFailure_AndDisposesFrame()
    {
        var first = new FakeActivation("硬编甲", isHardware: true, error: "激活失败:E_FAIL(0x80004005)");
        var second = new FakeActivation("硬编乙", isHardware: true, error: "协商失败:MF_E_INVALIDMEDIATYPE(0xC00D36B4)");
        await using var encoder = new MediaFoundationH264Encoder(new RecordingLog(), () => [first, second]);
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        var frame = EncoderTestGpu.CreateFrame(EncoderTestGpu.WarpDevice, Width, Height, frameIndex: 0, captureTimestampTicks: 7);

        var exception = await Assert.ThrowsAsync<EncoderException>(() => encoder.EncodeAsync(frame, CancellationToken.None).AsTask());

        Assert.Contains("硬编甲", exception.Message);
        Assert.Contains("硬编乙", exception.Message);
        Assert.Equal(["硬编甲", "硬编乙"], exception.CandidateFailures.Select(failure => failure.Candidate.Name));
        Assert.Equal(exception.CandidateFailures, encoder.CandidateFailures);
        Assert.Null(encoder.ActiveCandidate);
        Assert.True(frame.IsDisposed); // 失败路径同样释放帧
        Assert.Equal(0, encoder.InputFrameCount);

        // 绑定失败后编码器不可再用:后续调用给出同一原因,而不是误导性的"候选为空"
        var again = EncoderTestGpu.CreateFrame(EncoderTestGpu.WarpDevice, Width, Height, frameIndex: 1, captureTimestampTicks: 8);
        var repeated = await Assert.ThrowsAsync<EncoderException>(() => encoder.EncodeAsync(again, CancellationToken.None).AsTask());
        Assert.Contains("硬编甲", repeated.Message);
        Assert.True(again.IsDisposed);
    }

    [Fact]
    public async Task ConfigureAsync_WithoutAnyCandidate_ThrowsEncoderException()
    {
        await using var encoder = new MediaFoundationH264Encoder(new RecordingLog(), () => []);

        await Assert.ThrowsAsync<EncoderException>(() => encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None));

        Assert.Empty(encoder.Candidates);
    }

    [SoftwareEncoderFact]
    public async Task ConfigureAsync_SameConfigAgain_IsNoOp_DifferentConfig_Throws()
    {
        using var software = EncoderCapabilities.FindSoftwareFallback();
        var config = new EncodeConfig(Width, Height);
        await using var encoder = new MediaFoundationH264Encoder(new RecordingLog(), () => [software!]);

        await encoder.ConfigureAsync(config, CancellationToken.None);
        await encoder.ConfigureAsync(config, CancellationToken.None); // 相同配置:幂等

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => encoder.ConfigureAsync(new EncodeConfig(640, 480), CancellationToken.None)); // 分辨率变化在 MVP 结束会话,不重配置
    }

    // ---------------------------------------------------------------- 真实编码路径(内置软编 + WARP 合成纹理)

    [SoftwareEncoderFact]
    public async Task Encode_SyntheticFramesWithSoftwareEncoder_ProducesKeyframeThenDeltaFrames_TimestampsPassThrough()
    {
        using var software = EncoderCapabilities.FindSoftwareFallback();
        var log = new RecordingLog();
        await using var encoder = new MediaFoundationH264Encoder(log, () => [software!]);
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        var outputs = new List<EncodedFrame>();

        for (var index = 0; index < 8; index++)
        {
            var ticks = 5_000_000L + (index * 333_333L);
            var frame = EncoderTestGpu.CreateFrame(EncoderTestGpu.WarpDevice, Width, Height, index, ticks, isKeyframeCandidate: index == 4);
            var output = await encoder.EncodeAsync(frame, CancellationToken.None) ?? throw new InvalidOperationException($"第 {index} 帧无输出");
            outputs.Add(output);
        }

        Assert.True(outputs[0].KeyFrame, "首帧须为关键帧(SPS/PPS + IDR)");
        Assert.Contains(outputs.Skip(1), output => !output.KeyFrame); // 后续差分帧
        Assert.True(outputs[4].KeyFrame, "IsKeyframeCandidate 应触发强制关键帧(内置软编支持 AVEncVideoForceKeyFrame)");
        Assert.Equal(8, outputs.Count);
        Assert.Equal(8, encoder.InputFrameCount);
        Assert.Equal(8, encoder.OutputFrameCount);
        Assert.Equal(2, encoder.KeyFrameCount);
        Assert.Equal(0, encoder.RebindCount);
        Assert.Equal(
            outputs.Select(output => output.CaptureTimestampTicks),
            Enumerable.Range(0, 8).Select(index => 5_000_000L + (index * 333_333L))); // 时间戳原样透传
        Assert.All(outputs, output => Assert.Equal((Width, Height), (output.Width, output.Height)));
        Assert.Equal(0, log.ErrorCount);
    }

    /// <summary>低延迟配置逐项钉死:CBR 的枚举值是 0(计划文本写的 1 是 PeakConstrainedVBR)、GOP=30、无 B 帧、码率原值、可按需强制关键帧。</summary>
    [SoftwareEncoderFact]
    public async Task Encode_SoftwareSession_ReportsVerifiedLowLatencySettings()
    {
        using var software = EncoderCapabilities.FindSoftwareFallback();
        await using var encoder = new MediaFoundationH264Encoder(new RecordingLog(), () => [software!]);

        Assert.NotNull(await EncodeFirstFrameAsync(encoder, EncoderTestGpu.WarpDevice));

        var settings = encoder.Settings;
        Assert.NotNull(settings);
        Assert.Equal(EncoderSettings.Cbr, settings.RateControlMode); // eAVEncCommonRateControlMode_CBR = 0
        Assert.Equal(0u, settings.RateControlMode);
        Assert.Equal(8_000_000, settings.BitrateBps);
        Assert.Equal(30u, settings.GopSize);
        Assert.True(settings.BFrameCountSetToZero); // 内置软编提供 B 帧数属性,已置 0
        Assert.True(settings.CanForceKeyFrame);
    }

    [SoftwareEncoderFact]
    public async Task Encode_OddPictureSize_EncodesAtEvenAlignedTextureSize()
    {
        using var software = EncoderCapabilities.FindSoftwareFallback();
        await using var encoder = new MediaFoundationH264Encoder(new RecordingLog(), () => [software!]);
        await encoder.ConfigureAsync(new EncodeConfig(1919, 1079), CancellationToken.None); // 纹理为 1920x1080
        var frame = EncoderTestGpu.CreateFrame(EncoderTestGpu.WarpDevice, 1919, 1079, frameIndex: 0, captureTimestampTicks: 1);

        var output = await encoder.EncodeAsync(frame, CancellationToken.None);

        Assert.NotNull(output);
        Assert.Equal((1920, 1080), (output.Width, output.Height)); // EncodedFrame 报告码流实际尺寸
    }

    [SoftwareEncoderFact]
    public async Task Encode_FrameSizeDiffersFromConfig_ThrowsInvalidOperation_AndDisposesFrame()
    {
        using var software = EncoderCapabilities.FindSoftwareFallback();
        await using var encoder = new MediaFoundationH264Encoder(new RecordingLog(), () => [software!]);
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        var frame = EncoderTestGpu.CreateFrame(EncoderTestGpu.WarpDevice, 640, 480, frameIndex: 0, captureTimestampTicks: 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => encoder.EncodeAsync(frame, CancellationToken.None).AsTask());

        Assert.True(frame.IsDisposed);
        Assert.Equal(0, encoder.InputFrameCount);
    }

    [SoftwareEncoderFact]
    public async Task Encode_PreCancelledToken_ThrowsOperationCanceled_WithoutEncoding_AndDisposesFrame()
    {
        using var software = EncoderCapabilities.FindSoftwareFallback();
        await using var encoder = new MediaFoundationH264Encoder(new RecordingLog(), () => [software!]);
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        var frame = EncoderTestGpu.CreateFrame(EncoderTestGpu.WarpDevice, Width, Height, frameIndex: 0, captureTimestampTicks: 1);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => encoder.EncodeAsync(frame, new CancellationToken(canceled: true)).AsTask());

        Assert.True(frame.IsDisposed);
        Assert.Equal(0, encoder.InputFrameCount);
    }

    /// <summary>采集会话静默重建会换 D3D11 设备(尺寸不变时不触发 Resized):编码器须察觉并重新绑定,新会话首帧为关键帧。</summary>
    [SoftwareEncoderFact]
    public async Task Encode_DeviceChangesBetweenFrames_Rebinds_AndFirstFrameOnNewDeviceIsKeyframe()
    {
        using var software = EncoderCapabilities.FindSoftwareFallback();
        await using var encoder = new MediaFoundationH264Encoder(new RecordingLog(), () => [software!, SoftwareAgain()]);
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        var outputs = new List<EncodedFrame>();

        for (var index = 0; index < 6; index++)
        {
            var device = index < 3 ? EncoderTestGpu.WarpDevice : EncoderTestGpu.SecondWarpDevice;
            var frame = EncoderTestGpu.CreateFrame(device, Width, Height, index, captureTimestampTicks: 100 + index);
            var output = await encoder.EncodeAsync(frame, CancellationToken.None) ?? throw new InvalidOperationException($"第 {index} 帧无输出");
            outputs.Add(output);
        }

        Assert.Equal(1, encoder.RebindCount);
        Assert.Equal(6, outputs.Count);
        Assert.Equal([true, false, false, true, false, false], outputs.Select(output => output.KeyFrame)); // 换设备后的首帧重新以 IDR 起
        Assert.Equal(Enumerable.Range(0, 6).Select(index => 100L + index), outputs.Select(output => output.CaptureTimestampTicks));

        static IEncoderActivation SoftwareAgain() =>
            EncoderCapabilities.FindSoftwareFallback() ?? throw new InvalidOperationException("找不到内置软编");
    }

    [SoftwareEncoderFact]
    public async Task DisposeAsync_ReleasesSession_ActiveCandidateCleared_FurtherCallsThrow()
    {
        using var software = EncoderCapabilities.FindSoftwareFallback();
        await using var encoder = new MediaFoundationH264Encoder(new RecordingLog(), () => [software!]);
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        await EncodeFirstFrameAsync(encoder, EncoderTestGpu.WarpDevice);
        Assert.NotNull(encoder.ActiveCandidate);

        await encoder.DisposeAsync();
        await encoder.DisposeAsync(); // 幂等

        Assert.Null(encoder.ActiveCandidate);
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => encoder.EncodeAsync(EncoderTestGpu.CreateFrame(EncoderTestGpu.WarpDevice, Width, Height, 0, 1), CancellationToken.None).AsTask());
    }

    // ---------------------------------------------------------------- GPU 回读(软编输入路径)

    [Fact]
    public void Nv12Readback_ReadsBackExactlyTheUploadedPixels_OnEveryPlane()
    {
        using var texture = EncoderTestGpu.CreateNv12Texture(EncoderTestGpu.WarpDevice, Width, Height, frameIndex: 3);
        using var readback = new Nv12GpuReadback(EncoderTestGpu.WarpDevice, Width, Height);
        var buffer = new byte[readback.Length];

        readback.CopyTo(texture, buffer);

        Assert.Equal(EncoderTestGpu.SyntheticNv12(Width, Height, frameIndex: 3), buffer); // 逐字节一致:平面顺序、行距、色度平面偏移都正确
        Assert.Throws<ArgumentException>(() => readback.CopyTo(texture, new byte[readback.Length - 1]));
    }

    // ---------------------------------------------------------------- 夹具

    private static async Task<EncodedFrame?> EncodeFirstFrameAsync(MediaFoundationH264Encoder encoder, ID3D11Device device)
    {
        if (encoder.Configuration is null)
        {
            await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        }

        return await encoder.EncodeAsync(EncoderTestGpu.CreateFrame(device, Width, Height, frameIndex: 0, captureTimestampTicks: 1), CancellationToken.None);
    }

    private static async Task<EncodedFrame?> EncodeSyntheticAsync(FakeEncoder encoder, int frameIndex) =>
        await encoder.EncodeAsync(EncoderTestGpu.CreateFrame(EncoderTestGpu.WarpDevice, Width, Height, frameIndex, captureTimestampTicks: 1_000 + frameIndex), CancellationToken.None);
}

/// <summary>
/// 可编程的 <see cref="IVideoEncoder"/> 测试替身(M2-T6 Step 1):关键帧间隔 / 指定帧序号丢帧(返回 null)/ 脚本化异常;
/// 语义与真实编码器一致——未配置即编码抛 InvalidOperationException、释放后抛 ObjectDisposedException、
/// EncodeAsync 取得帧的所有权并在返回前释放、<see cref="EncodedFrame.CaptureTimestampTicks"/> 原样透传。供 T8 worker 测试直接使用。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FakeEncoder : IVideoEncoder
{
    private int _disposed;

    /// <param name="keyframeInterval">关键帧间隔:首帧恒为关键帧,其后每 N 帧一个(小于 1 视为 1)。</param>
    public FakeEncoder(int keyframeInterval = 30)
    {
        KeyframeInterval = Math.Max(1, keyframeInterval);
    }

    /// <summary>关键帧间隔(帧)。</summary>
    public int KeyframeInterval { get; }

    /// <summary>这些输入帧序号(从 0 起)返回 null(模拟编码器暂无输出/丢帧)。</summary>
    public HashSet<int> DropIndices { get; init; } = [];

    /// <summary>返回非 null 的异常时,在对应输入帧序号上抛出。</summary>
    public Func<int, Exception?>? ExceptionAt { get; init; }

    public EncodeConfig? Configuration { get; private set; }

    /// <summary>收到的输入帧数(含被丢掉的)。</summary>
    public int InputCount { get; private set; }

    /// <summary>收到的每帧采集时间戳(按序)。</summary>
    public List<long> SeenTicks { get; } = [];

    public int DisposeCount { get; private set; }

    public Task ConfigureAsync(EncodeConfig config, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(config);
        Configuration = config;
        return Task.CompletedTask;
    }

    public ValueTask<EncodedFrame?> EncodeAsync(CaptureFrame frame, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(frame);
        cancellationToken.ThrowIfCancellationRequested();
        if (Configuration is null)
        {
            throw new InvalidOperationException("编码器尚未配置:请先调用 ConfigureAsync。");
        }

        var index = InputCount++;
        SeenTicks.Add(frame.CaptureTimestampTicks);
        var keyframe = index % KeyframeInterval == 0;
        var (width, height, ticks) = (frame.Width, frame.Height, frame.CaptureTimestampTicks);
        frame.Dispose(); // 契约:编码器负责释放收到的帧
        if (ExceptionAt?.Invoke(index) is { } exception)
        {
            throw exception;
        }

        return new ValueTask<EncodedFrame?>(
            DropIndices.Contains(index)
                ? null
                : new EncodedFrame([0, 0, 0, 1, keyframe ? (byte)0x65 : (byte)0x41], keyframe, ticks, width, height));
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            DisposeCount++;
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// <see cref="IEncoderActivation"/> 测试替身:可按名/硬编标记/CLSID 伪造候选,可脚本化激活失败,
/// 也可包裹一个真实激活(把真实 MFT 冒充成硬编,走真实绑定路径直到失败)。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FakeActivation(
    string name,
    bool isHardware,
    Guid? clsid = null,
    Func<IMFTransform>? activate = null,
    string? error = null) : IEncoderActivation
{
    private readonly Guid _clsid = clsid ?? new Guid("00000000-0000-0000-0000-000000000001");

    public EncoderCandidate Candidate => new(name, isHardware, _clsid);

    public int ActivateCount { get; private set; }

    public int ShutdownCount { get; private set; }

    public bool IsDisposed { get; private set; }

    public IMFTransform Activate()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ActivateCount++;
        if (error is not null)
        {
            throw new EncoderException(error);
        }

        return activate?.Invoke() ?? throw new InvalidOperationException("测试替身没有可激活的 MFT。");
    }

    public SharpGen.Runtime.Result Shutdown()
    {
        ShutdownCount++;
        return SharpGen.Runtime.Result.Ok;
    }

    public void Dispose() => IsDisposed = true;
}
