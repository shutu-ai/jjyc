using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Qingniao.Core.Capture;
using Qingniao.Core.Encode;
using Qingniao.Core.Input;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;
using Qingniao.SessionHelper;
using static Qingniao.Tests.NoiseTestSupport;

namespace Qingniao.Tests;

/// <summary>
/// 会话助手 worker(M2-T8,<see cref="HelperSessionWorker"/>)与助手侧管道客户端(<see cref="HelperChannel"/>)的生命周期测试。
/// 全部在<b>真实</b>命名管道上进行(测试侧的假服务见 <see cref="FakeServicePipe"/>),采集 / 编码 / 注入用替身
/// (<see cref="ProbeCapture"/> / <see cref="ProbeEncoder"/> 包着 T5 / T6 的 FakeCaptureSource / FakeEncoder)。
/// <list type="bullet">
/// <item><b>握手</b>:连管道 → 发 HelperReady(首条消息)→ 等 SessionStart。</item>
/// <item><b>上行</b>:首帧取桌面尺寸 → 配置编码器 → 采集帧经编码按序上行(帧标识自 0 递增,采集时间戳与关键帧标记随帧头透传);
/// 编码器对某帧无输出则不上行。</item>
/// <item><b>收尾</b>(任一路径都是「全链路释放、各恰好一次」):服务下发 SessionEnded / 管道 EOF / 桌面分辨率变化 /
/// 采集启动失败 / 编码失败 / 宿主取消。先关管道端(服务随即读到 EOF,不必等慢资源),再释放编码器、采集。</item>
/// <item><b>下行输入</b>:InputBatch 解码后按序注入,成功即上行 InputAck(带回 seq / tick);注入失败只告警、会话继续;
/// 信封非法即报告 inputRejected 并结束。</item>
/// <item><b>协议</b>:首条消息不是 SessionStart、服务下行帧、非法控制行 → 报告 protocolError 并结束;未知类型只告警。</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public class HelperWorkerTests
{
    private const string SessionEndedType = "SessionEnded";

    private const string AckType = "InputAck";

    // ---------------------------------------------------------------- 握手

    [Fact]
    public async Task RunAsync_ConnectsAndAnnouncesHelperReady_AsTheFirstMessage()
    {
        await using var harness = await WorkerHarness.StartAsync();

        var first = Assert.Single(harness.Uplink.Messages); // SessionStart 之前助手不发别的
        var line = Assert.IsType<HelperControlLine>(first);

        Assert.Equal("""{"type":"HelperReady"}""", Encoding.UTF8.GetString(line.Message.ToUtf8())); // T7 §5:启动即发,须是首条消息
        Assert.True(harness.Channel.IsConnected);
        Assert.Equal(1, harness.Parts.Capture.StartCalls); // 收到 SessionStart 后才启动采集
    }

    [Fact]
    public async Task BeforeSessionStart_CaptureIsNotStarted()
    {
        await using var harness = await WorkerHarness.StartAsync(handshake: false);

        Assert.False(harness.Run.IsCompleted); // 会话尚未开始:worker 在等 SessionStart,不碰采集
        Assert.Equal(0, harness.Parts.Capture.StartCalls);
        Assert.Equal(0, harness.Parts.Encoder.ConfigureCalls);
    }

    // ---------------------------------------------------------------- 上行:采集 → 编码 → 帧

    [Fact]
    public async Task AfterSessionStart_EncodesCapturedFrames_AndUploadsThemInOrder()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source
                .EnqueueFrame(320, 240, keyframe: true)
                .EnqueueFrame(320, 240)
                .EnqueueTimeout()
                .EnqueueFrame(320, 240)
                .EnqueuePendingUntilCanceled(),
            start: new HelperSessionStart("session-a", 0, 0, 24, 6000));

        await harness.Uplink.WaitFrameAsync(2); // 第三帧到达 = 三帧全部上行

        var frames = harness.Uplink.Frames();
        Assert.Equal(3, frames.Count);
        Assert.Equal([0UL, 1UL, 2UL], frames.Select(frame => frame.Header.FrameId)); // 帧标识自 0 起单调递增(接收端按其保序)
        Assert.Equal([true, false, false], frames.Select(frame => frame.Header.IsKeyFrame)); // 关键帧标记随帧头透传
        Assert.Equal(
            harness.Parts.Encoder.Inner.SeenTicks,
            frames.Select(frame => frame.Header.CaptureTimestampTicks)); // 采集时间戳原样透传(发送端域,M2-G)
        Assert.Equal([0x65, 0x41, 0x41], frames.Select(frame => frame.H264Nals[4])); // 载荷 = FakeEncoder 的输出:末字节 关键帧 0x65 / 差分帧 0x41
        Assert.All(frames, frame => Assert.Equal(new byte[] { 0, 0, 0, 1 }, frame.H264Nals.Take(4).ToArray()));
        Assert.Equal(new EncodeConfig(320, 240, 24, 6000), harness.Parts.Encoder.Inner.Configuration); // 尺寸取首帧(桌面原生),帧率 / 码率取 SessionStart
        Assert.Equal(3, harness.Parts.Source.ProducedFrameCount);
    }

    [Fact]
    public async Task EncoderReturnsNoOutputForACapturedFrame_NothingIsUploaded_AndTheStreamContinues()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts =>
            {
                parts.Encoder = new ProbeEncoder(new FakeEncoder { DropIndices = { 1 } });
                parts.Source.EnqueueFrame(320, 240, keyframe: true).EnqueueFrame(320, 240).EnqueueFrame(320, 240).EnqueuePendingUntilCanceled();
            });

        await harness.WaitUntilAsync(() => harness.Parts.Encoder.Inner.InputCount == 3);
        await harness.Uplink.WaitFrameAsync(1);

        var frames = harness.Uplink.Frames();
        Assert.Equal(3, harness.Parts.Encoder.Inner.InputCount); // 第二帧照常送进编码器:暂无输出不是错误
        Assert.Equal([0UL, 1UL], frames.Select(frame => frame.Header.FrameId)); // 只上行有输出的帧;帧标识按已发送的输出计数、不跳号
        Assert.Equal(harness.Parts.Encoder.Inner.SeenTicks.Where((_, index) => index != 1), frames.Select(frame => frame.Header.CaptureTimestampTicks));
    }

    [Fact]
    public async Task SessionStart_WithExplicitSizeMatchingTheDesktop_IsUsedForTheEncoder()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source.EnqueueFrame(1280, 720, keyframe: true).EnqueuePendingUntilCanceled(),
            start: new HelperSessionStart("session-b", 1280, 720, 30, 4000));

        await harness.Uplink.WaitFrameAsync(0);

        Assert.Equal(new EncodeConfig(1280, 720, 30, 4000), harness.Parts.Encoder.Inner.Configuration);
    }

    [Fact]
    public async Task SessionStart_WithSizeDifferentFromTheDesktop_EndsWithSizeMismatch_AndReleasesTheFrame()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source.EnqueueFrame(1280, 720, keyframe: true),
            start: new HelperSessionStart("session-c", 1920, 1080, 30, 8000));

        var result = await Within(harness.Run);

        Assert.Equal(HelperSessionEnd.SizeMismatch, result.End); // M2 不做缩放:尺寸对不上就明确结束,不把帧喂给按别的尺寸配置的编码器
        var ended = HelperSessionEnded.FromMessage(await harness.Uplink.WaitControlAsync(SessionEndedType));
        Assert.Equal("sizeMismatch", ended.Reason);
        Assert.Equal("sizeMismatch", result.ReportedReason);
        Assert.Equal(0, harness.Parts.Encoder.ConfigureCalls); // 编码器从未配置
        Assert.True(harness.Parts.Capture.LastFrame!.IsDisposed); // 不进编码器的帧由 worker 就地释放
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
        await harness.Uplink.AwaitClosedAsync(); // 报告之后关端:服务读到干净 EOF
        Assert.Null(harness.Uplink.Failure);
    }

    // ---------------------------------------------------------------- 收尾:服务结束 / 断开 → 全链路释放

    [Fact]
    public async Task ServiceSessionEnded_StopsTheWorker_AndReleasesCaptureEncoderAndPipe_ExactlyOnce()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source.EnqueueFrame(320, 240, keyframe: true).EnqueueFrame(320, 240).EnqueuePendingUntilCanceled());

        await harness.Uplink.WaitFrameAsync(1);
        await harness.Service.SendSessionEndedAsync("viewerDisconnected");

        var result = await Within(harness.Run); // RunAsync 返回时资源已全部释放

        Assert.Equal(HelperSessionEnd.ServiceEnded, result.End);
        Assert.Equal("viewerDisconnected", result.PeerReason);
        Assert.Null(result.ReportedReason); // 服务主动结束:助手不需要再报告
        Assert.Equal(2, result.FramesSent);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls); // DisposeAsync 恰好一次(按调用次数计,不依赖替身自身的幂等)
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
        Assert.False(harness.Channel.IsConnected); // 管道端已关
        await harness.Uplink.AwaitClosedAsync(); // 服务读到 EOF
        Assert.Null(harness.Uplink.Failure);
        Assert.Equal([HelperMessageTypes.HelperReady], harness.Uplink.Controls().Select(control => control.Type)); // 上行只有 HelperReady:没有多余的控制行
        Assert.Equal(0, harness.Parts.Log.ErrorCount);
    }

    [Fact]
    public async Task ServiceDisconnectsWithoutSessionEnded_EofStopsTheWorker_AndReleasesEverything()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source.EnqueueFrame(320, 240, keyframe: true).EnqueuePendingUntilCanceled());

        await harness.Uplink.WaitFrameAsync(0);
        harness.Service.Disconnect(); // 服务进程退出 / 崩溃的等价物

        var result = await Within(harness.Run);

        Assert.Equal(HelperSessionEnd.PipeClosed, result.End);
        Assert.Null(result.ReportedReason); // 对端已不在:无可报告
        Assert.Equal(1, result.FramesSent);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
        Assert.False(harness.Channel.IsConnected);
        Assert.Equal(0, harness.Parts.Log.ErrorCount);
    }

    [Fact]
    public async Task PipeClosesBeforeSlowResourcesAreReleased_ServiceSeesEofWhileCaptureDisposalIsStillBlocked()
    {
        using var gate = new ManualResetEventSlim(false);
        await using var harness = await WorkerHarness.StartAsync(
            parts =>
            {
                parts.Capture.DisposeGate = gate; // 采集的收尾卡住不放
                parts.Source.EnqueueFrame(320, 240, keyframe: true).EnqueuePendingUntilCanceled();
            });

        await harness.Uplink.WaitFrameAsync(0);
        await harness.Service.SendSessionEndedAsync("shutdown");

        await harness.Uplink.AwaitClosedAsync(); // 采集仍被卡住时服务已读到 EOF:T7 的 3 秒关停宽限不必等慢资源收尾(否则这里超时)

        Assert.False(harness.Run.IsCompleted); // worker 自己还在等采集释放,收尾没有半途而废
        gate.Set();

        var result = await Within(harness.Run);
        Assert.Equal(HelperSessionEnd.ServiceEnded, result.End);
        Assert.Equal(1, harness.Parts.Capture.DisposeCompleted);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
    }

    // ---------------------------------------------------------------- 收尾:桌面分辨率变化(MVP 不中途换挡)

    [Fact]
    public async Task DesktopResized_ReportsSessionEndedResized_ThenStopsAndReleasesEverything()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source
                .EnqueueFrame(1920, 1080, keyframe: true)
                .EnqueueFrame(1920, 1080)
                .EnqueueFrame(1920, 1080)
                .EnqueuePendingUntilCanceled());

        await harness.Uplink.WaitFrameAsync(2);
        harness.Parts.Capture.RaiseResized(2560, 1440);

        var ended = HelperSessionEnded.FromMessage(await harness.Uplink.WaitControlAsync(SessionEndedType));
        var result = await Within(harness.Run);

        Assert.Equal("resized", ended.Reason); // T7 §5 钉死:{"type":"SessionEnded","reason":"resized"}
        Assert.Equal(HelperSessionEnd.Resized, result.End);
        Assert.Equal("resized", result.ReportedReason);
        Assert.Equal(3, result.FramesSent); // 结束前已上行的帧完整送达
        Assert.Equal(3, harness.Uplink.Frames().Count);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
        await harness.Uplink.AwaitClosedAsync(); // 报告之后关端(先写后关):服务读到那一行与干净 EOF
        Assert.Null(harness.Uplink.Failure);
        Assert.False(harness.Channel.IsConnected);
    }

    [Fact]
    public async Task ResizedRaisedWhileACaptureFrameIsBeingReturned_FrameIsReleasedNotEncoded()
    {
        // T5:Resized 在 WaitFrameAsync 返回一帧之前于调用线程派发 —— 此刻交回的帧已是新分辨率,不得进入按旧尺寸配置的编码器
        var returned = 0;
        await using var harness = await WorkerHarness.StartAsync(
            parts =>
            {
                parts.Source.EnqueueFrame(320, 240, keyframe: true).EnqueueFrame(320, 240).EnqueuePendingUntilCanceled();
                parts.Capture.AfterFrameReturned = _ =>
                {
                    if (++returned == 2) // 第二帧交回的同时触发(第一帧用于取尺寸,须先成功编码)
                        parts.Capture.RaiseResized(2560, 1440);
                };
            });

        await harness.Uplink.WaitFrameAsync(0);
        var result = await Within(harness.Run);

        Assert.Equal(HelperSessionEnd.Resized, result.End);
        Assert.Equal(1, harness.Parts.Encoder.Inner.InputCount); // 与 Resized 同时到达的帧没有进编码器
        Assert.True(harness.Parts.Capture.LastFrame!.IsDisposed); // 就地释放:不泄漏 GPU 纹理
        Assert.Single(harness.Uplink.Frames());
        Assert.Equal("resized", HelperSessionEnded.FromMessage(await harness.Uplink.WaitControlAsync(SessionEndedType)).Reason);
    }

    // ---------------------------------------------------------------- 收尾:采集 / 编码失败

    [Fact]
    public async Task CaptureStartFailure_ReportsCaptureFailed_ReleasesEverything_EncoderNeverConfigured()
    {
        var failure = new DesktopCaptureException("桌面复制不可用(DXGI_ERROR_UNSUPPORTED)", unchecked((int)0x887A0004));

        await using var harness = await WorkerHarness.StartAsync(parts => parts.Capture.StartFailure = failure);

        var result = await Within(harness.Run);

        Assert.Equal(HelperSessionEnd.CaptureFailed, result.End);
        Assert.Equal("captureFailed", result.ReportedReason);
        Assert.Same(failure, result.Exception);
        Assert.Equal("captureFailed", HelperSessionEnded.FromMessage(await harness.Uplink.WaitControlAsync(SessionEndedType)).Reason);
        Assert.Equal(1, harness.Parts.Capture.StartCalls);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls); // 启动失败的采集保持可释放,照样释放一次
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
        Assert.Equal(0, harness.Parts.Encoder.ConfigureCalls);
        Assert.False(harness.Channel.IsConnected);
    }

    [Fact]
    public async Task EncoderConfigureFailure_ReportsEncodeFailed_AndReleasesTheHeldFrame()
    {
        var failure = new EncoderException("没有可用的 H.264 编码器", unchecked((int)0xC00D36B9));

        await using var harness = await WorkerHarness.StartAsync(
            parts =>
            {
                parts.Encoder = new ProbeEncoder(new FakeEncoder()) { ConfigureFailure = failure };
                parts.Source.EnqueueFrame(320, 240, keyframe: true);
            });

        var result = await Within(harness.Run);

        Assert.Equal(HelperSessionEnd.EncodeFailed, result.End);
        Assert.Equal("encodeFailed", result.ReportedReason);
        Assert.Same(failure, result.Exception);
        Assert.True(harness.Parts.Capture.LastFrame!.IsDisposed); // 配置期间由 worker 持有的首帧:失败路径同样就地释放
        Assert.Equal(0, harness.Parts.Encoder.Inner.InputCount);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
    }

    [Fact]
    public async Task EncoderFailureMidSession_ReportsEncodeFailed_AfterEarlierFramesWereUploaded()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts =>
            {
                parts.Encoder = new ProbeEncoder(new FakeEncoder
                {
                    ExceptionAt = index => index == 2 ? new EncoderException("编码器报错", unchecked((int)0xC00D6D72)) : null,
                });
                parts.Source
                    .EnqueueFrame(320, 240, keyframe: true)
                    .EnqueueFrame(320, 240)
                    .EnqueueFrame(320, 240)
                    .EnqueueFrame(320, 240)
                    .EnqueuePendingUntilCanceled();
            });

        var result = await Within(harness.Run);

        Assert.Equal(HelperSessionEnd.EncodeFailed, result.End);
        Assert.Equal(2, result.FramesSent); // 失败之前的两帧已上行,之后的不复存在
        Assert.Equal([0UL, 1UL], harness.Uplink.Frames().Select(frame => frame.Header.FrameId));
        Assert.Equal("encodeFailed", HelperSessionEnded.FromMessage(await harness.Uplink.WaitControlAsync(SessionEndedType)).Reason);
        Assert.Equal(3, harness.Parts.Encoder.Inner.InputCount);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
        await harness.Uplink.AwaitClosedAsync();
    }

    [Fact]
    public async Task ServiceEndsWhileTheEncoderIsBeingConfigured_ConfigurationIsCancelled_AndTheFrameIsReleasedNotEncoded()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); // 始终不放行:配置只能被取消打断

        await using var harness = await WorkerHarness.StartAsync(
            parts =>
            {
                parts.Encoder = new ProbeEncoder(new FakeEncoder()) { ConfigureGate = gate };
                parts.Source.EnqueueFrame(320, 240, keyframe: true).EnqueuePendingUntilCanceled();
            });

        await harness.WaitUntilAsync(() => harness.Parts.Encoder.ConfigureCalls == 1); // worker 正卡在配置上,手里握着首帧
        await harness.Service.SendSessionEndedAsync("viewerDisconnected");

        var result = await Within(harness.Run);

        Assert.Equal(HelperSessionEnd.ServiceEnded, result.End);
        Assert.True(harness.Parts.Capture.LastFrame!.IsDisposed); // 配置期间会话结束:帧不进编码器,就地释放
        Assert.Equal(0, harness.Parts.Encoder.Inner.InputCount);
        Assert.Equal(0, result.FramesSent);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
    }

    // ---------------------------------------------------------------- 下行输入:注入与回执

    [Fact]
    public async Task InputBatch_IsDecodedAndInjectedInOrder_ThenAcknowledgedUpstream()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source.EnqueueFrame(640, 360, keyframe: true).EnqueuePendingUntilCanceled());
        InputEvent[] events =
        [
            new MouseAbsolute(0.25, 0.75),
            new MouseButton(MouseButton.Left, true),
            new MouseButton(MouseButton.Left, false),
            new Wheel(-240),
            new KeyScan(0x1E, up: false),
            new UnicodeText("你好"),
        ];

        await harness.Service.SendInputBatchAsync(7, 12345, events);

        await harness.WaitUntilAsync(() => harness.Parts.Injector.Batches.Count == 1);
        Assert.Equal(events, Assert.Single(harness.Parts.Injector.Batches)); // 解码后的事件与查看端发出的逐项相等、同序
        var ack = await harness.Uplink.WaitControlAsync(AckType);
        Assert.Equal("""{"type":"InputAck","seq":7,"tick":12345}""", Encoding.UTF8.GetString(ack.ToUtf8())); // T7 §5 的回执形状:原样带回 seq / tick(查看端据此测输入响应 RTT,M2-G)
    }

    [Fact]
    public async Task MultipleInputBatches_AreInjectedAndAcknowledged_InArrivalOrder()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source.EnqueueFrame(640, 360).EnqueuePendingUntilCanceled());

        await harness.Service.SendInputBatchAsync(1, 100, new KeyScan(0x1E, up: false));
        await harness.Service.SendInputBatchAsync(2, 200, new KeyScan(0x1E, up: true));
        await harness.Service.SendInputBatchAsync(3, 300, new Wheel(120));

        await harness.WaitUntilAsync(() => harness.Uplink.Controls().Count(control => control.Type == AckType) == 3);
        var batches = harness.Parts.Injector.Batches;
        Assert.Equal([1, 1, 1], batches.Select(batch => batch.Count));
        Assert.Equal([new KeyScan(0x1E, up: false), new KeyScan(0x1E, up: true), new Wheel(120)], batches.SelectMany(batch => batch));
        Assert.Equal(
            [
                """{"type":"InputAck","seq":1,"tick":100}""",
                """{"type":"InputAck","seq":2,"tick":200}""",
                """{"type":"InputAck","seq":3,"tick":300}""",
            ],
            harness.Uplink.Controls().Where(control => control.Type == AckType).Select(control => Encoding.UTF8.GetString(control.ToUtf8())));
    }

    [Fact]
    public async Task InputInjectionFailure_IsLoggedAsWarning_NotAcknowledged_AndTheSessionContinues()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source.EnqueueFrame(640, 360).EnqueueFrame(640, 360).EnqueuePendingUntilCanceled());
        harness.Parts.Injector.Failure = new InputInjectionException("SendInput 被拒", 5, 0, 1);

        await harness.Service.SendInputBatchAsync(1, 100, new KeyScan(0x1E, up: false));

        await harness.Uplink.WaitFrameAsync(1); // 会话照常出帧
        Assert.Equal(1, harness.Parts.Injector.CallCount);
        Assert.DoesNotContain(harness.Uplink.Controls(), control => control.Type == AckType); // 注入失败不回执:查看端的 RTT 计量不拿到假样本
        await harness.WaitUntilAsync(() => harness.Parts.Log.WarnCount >= 1);
        Assert.Contains(harness.Parts.Log.Warnings, warning => warning.Contains("注入", StringComparison.Ordinal));
        Assert.Equal(0, harness.Parts.Log.ErrorCount); // OS 层的注入失败(如 UIPI 拦截)是降级,不是会话级错误
        Assert.False(harness.Run.IsCompleted);

        harness.Parts.Injector.Failure = null; // 恢复后照常注入并回执
        await harness.Service.SendInputBatchAsync(2, 200, new KeyScan(0x1E, up: true));

        var ack = await harness.Uplink.WaitControlAsync(AckType);
        Assert.Equal("""{"type":"InputAck","seq":2,"tick":200}""", Encoding.UTF8.GetString(ack.ToUtf8()));
        Assert.Equal(2, harness.Parts.Injector.CallCount);
    }

    [Fact]
    public async Task MalformedInputBatch_ReportsInputRejected_NothingIsInjected()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source.EnqueueFrame(640, 360).EnqueuePendingUntilCanceled());

        // 结构合法的控制行、信封非法:服务不解释内容,拦不住,由助手把关(fail-closed)
        await harness.Service.WriteControlAsync(
            new HelperControlMessage
            {
                Type = HelperMessageTypes.InputBatch,
                Body = JsonSerializer.SerializeToElement(new { seq = 1, tick = 2, events = "not-an-array" }),
            },
            CancellationToken.None);

        var result = await Within(harness.Run);

        Assert.Equal(HelperSessionEnd.InputRejected, result.End);
        Assert.Equal("inputRejected", HelperSessionEnded.FromMessage(await harness.Uplink.WaitControlAsync(SessionEndedType)).Reason); // 与 T7 服务侧的 inputRejected 同词
        Assert.Equal(0, harness.Parts.Injector.CallCount);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
    }

    // ---------------------------------------------------------------- 协议:助手把服务也当外部输入来校验

    [Fact]
    public async Task FirstMessageThatIsNotSessionStart_ReportsProtocolError_AndNeverStartsCapture()
    {
        await using var harness = await WorkerHarness.StartAsync(handshake: false);

        await harness.Service.SendInputBatchAsync(1, 1, new KeyScan(0x1E, up: false));

        var result = await Within(harness.Run);

        Assert.Equal(HelperSessionEnd.ProtocolError, result.End);
        Assert.Equal("protocolError", HelperSessionEnded.FromMessage(await harness.Uplink.WaitControlAsync(SessionEndedType)).Reason);
        Assert.Equal(0, harness.Parts.Injector.CallCount); // 会话未开始就到达的输入不注入
        Assert.Equal(0, harness.Parts.Capture.StartCalls);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
    }

    [Fact]
    public async Task FirstMessageIsSessionEnded_EndsQuietly_WithoutStartingCapture()
    {
        await using var harness = await WorkerHarness.StartAsync(handshake: false);

        await harness.Service.SendSessionEndedAsync("viewerDisconnected"); // 查看端在 HelperReady 与 SessionStart 之间就断了

        var result = await Within(harness.Run);

        Assert.Equal(HelperSessionEnd.ServiceEnded, result.End);
        Assert.Equal("viewerDisconnected", result.PeerReason);
        Assert.Equal(0, harness.Parts.Capture.StartCalls);
        Assert.Equal([HelperMessageTypes.HelperReady], harness.Uplink.Controls().Select(control => control.Type)); // 没有会话可结束:不报告
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        await harness.Uplink.AwaitClosedAsync();
    }

    [Fact]
    public async Task ServiceClosesBeforeSessionStarted_EndsAsPipeClosed()
    {
        await using var harness = await WorkerHarness.StartAsync(handshake: false);

        harness.Service.Disconnect();

        var result = await Within(harness.Run);

        Assert.Equal(HelperSessionEnd.PipeClosed, result.End);
        Assert.Equal(0, harness.Parts.Capture.StartCalls);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
    }

    [Fact]
    public async Task MalformedControlLineFromTheService_ReportsProtocolError_AndEndsTheSession()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source.EnqueueFrame(640, 360).EnqueuePendingUntilCanceled());

        await harness.Uplink.WaitFrameAsync(0);
        await harness.Service.WriteRawAsync("this is not json"u8.ToArray(), CancellationToken.None);

        var result = await Within(harness.Run);

        Assert.Equal(HelperSessionEnd.ProtocolError, result.End);
        Assert.Equal("protocolError", HelperSessionEnded.FromMessage(await harness.Uplink.WaitControlAsync(SessionEndedType)).Reason);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
    }

    [Fact]
    public async Task VideoFrameSentDownstreamByTheService_IsAProtocolViolation()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source.EnqueueFrame(640, 360).EnqueuePendingUntilCanceled());

        await harness.Service.WriteFrameDownAsync(new FrameHeader { FrameId = 0, CaptureTimestampTicks = 1 }, [0, 0, 0, 1, 0x65]);

        var result = await Within(harness.Run);

        Assert.Equal(HelperSessionEnd.ProtocolError, result.End); // 帧只上行:服务下行帧即协议违例
        Assert.Equal("protocolError", HelperSessionEnded.FromMessage(await harness.Uplink.WaitControlAsync(SessionEndedType)).Reason);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
    }

    [Fact]
    public async Task UnknownControlTypeFromTheService_IsIgnoredWithAWarning_AndTheSessionContinues()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source.EnqueueFrame(640, 360).EnqueueFrame(640, 360).EnqueuePendingUntilCanceled());

        await harness.Uplink.WaitFrameAsync(1);
        await harness.Service.WriteControlAsync(
            new HelperControlMessage { Type = "FutureMessage", Body = JsonSerializer.SerializeToElement(new { note = 1 }) },
            CancellationToken.None);

        await harness.WaitUntilAsync(() => harness.Parts.Log.Warnings.Any(warning => warning.Contains("FutureMessage", StringComparison.Ordinal)));
        Assert.Equal(0, harness.Parts.Log.ErrorCount); // 未知类型是告警级,不是错误
        Assert.DoesNotContain(harness.Uplink.Controls(), control => control.Type == SessionEndedType); // 未知类型(将来的协议扩展)不杀死进行中的会话
        Assert.False(harness.Run.IsCompleted);

        await harness.Service.SendInputBatchAsync(5, 50, new KeyScan(0x10, up: false));
        await harness.Uplink.WaitControlAsync(AckType); // 会话仍然活着:照常注入并回执
        Assert.Single(harness.Parts.Injector.Batches);
    }

    // ---------------------------------------------------------------- 收尾:宿主取消与重复释放

    [Fact]
    public async Task HostCancellation_ReportsShutdown_AndReleasesEverything()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source.EnqueueFrame(640, 360, keyframe: true).EnqueuePendingUntilCanceled());

        await harness.Uplink.WaitFrameAsync(0);
        harness.CancelRun(); // Ctrl+C / 宿主停止

        var result = await Within(harness.Run);

        Assert.Equal(HelperSessionEnd.Cancelled, result.End);
        Assert.Equal("shutdown", HelperSessionEnded.FromMessage(await harness.Uplink.WaitControlAsync(SessionEndedType)).Reason);
        Assert.Equal(1, result.FramesSent);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
        await harness.Uplink.AwaitClosedAsync();
        Assert.Null(harness.Uplink.Failure);
    }

    [Fact]
    public async Task DisposeWithoutRunning_ReleasesCaptureEncoderAndChannel_ExactlyOnce()
    {
        var parts = new WorkerParts();
        await using var service = FakeServicePipe.Create();
        var channel = new HelperChannel(service.PipeName);
        await using var worker = new HelperSessionWorker(channel, parts.Capture, parts.Encoder, parts.Injector, parts.Log);

        await worker.DisposeAsync();

        Assert.Equal(1, parts.Capture.DisposeCalls);
        Assert.Equal(1, parts.Encoder.DisposeCalls);
        Assert.True(channel.IsDisposed);
    }

    [Fact]
    public async Task DisposeAfterTheSessionEnded_DoesNotReleaseAnythingTwice()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source.EnqueueFrame(640, 360, keyframe: true).EnqueuePendingUntilCanceled());
        await harness.Uplink.WaitFrameAsync(0);
        await harness.Service.SendSessionEndedAsync("viewerDisconnected");
        await Within(harness.Run);

        await harness.Worker.DisposeAsync(); // 组合根的 await using:会话已收尾,这里是空操作

        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
    }

    [Fact]
    public async Task DisposeWhileRunning_StopsTheSession_AndReleasesEverything()
    {
        await using var harness = await WorkerHarness.StartAsync(
            parts => parts.Source.EnqueueFrame(640, 360, keyframe: true).EnqueuePendingUntilCanceled());

        await harness.Uplink.WaitFrameAsync(0);
        await harness.Worker.DisposeAsync().AsTask().WaitAsync(WorkerTestSupport.Short); // 在途会话:先停后放,不悬不挂

        var result = await Within(harness.Run);
        Assert.Equal(HelperSessionEnd.Cancelled, result.End);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
        await harness.Uplink.AwaitClosedAsync();
    }

    [Fact]
    public async Task RunAsync_CalledTwice_IsRejected()
    {
        await using var harness = await WorkerHarness.StartAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Worker.RunAsync(CancellationToken.None));
    }

    // ---------------------------------------------------------------- 背压:帧写入被堵住时结束会话,不留半截帧

    [Fact]
    public async Task UplinkBlockedByBackpressure_WhenResized_ReportsAfterCompleteFrames_NoPartialFrame()
    {
        const int frameCount = 16;
        const int frameBytes = 64 * 1024;
        await using var harness = await WorkerHarness.StartAsync(
            parts =>
            {
                parts.Encoder = new ProbeEncoder(new FakeEncoder()) { OutputBytes = frameBytes };
                for (var index = 0; index < frameCount; index++)
                    parts.Source.EnqueueFrame(1920, 1080);
                parts.Source.EnqueuePendingUntilCanceled();
            },
            handshake: false,
            readUplink: false); // 上行无人读:管道的 256 KiB 入缓冲只装得下 4 帧,之后助手的帧写入被背压堵住

        // 手工完成握手(读侧此后仍无人占用)
        var ready = await Within(harness.Service.ReadRawAsync(CancellationToken.None));
        Assert.True(ready is HelperControlLine line && HelperReadyMessage.Is(line.Message));
        await harness.Service.WriteControlAsync(WorkerHarness.DefaultStart.ToMessage(), CancellationToken.None);

        // 等写入确实被堵住:4 帧消息共 262,260 字节,比 256 KiB 的入缓冲多 116 字节——第 4 帧的写进行到一半就挂起,
        // 此时已编码 4 帧(内核若把缓冲向上取整则多一两帧,阈值取下界)
        await harness.WaitUntilAsync(() => harness.Parts.Encoder.Inner.InputCount >= 4);
        await Task.Delay(200);
        Assert.False(harness.Run.IsCompleted);

        harness.Parts.Capture.RaiseResized(2560, 1440); // 会话在「一次帧写入进行到一半」的时候结束

        harness.Uplink.Start(); // 现在才开始读:放行被堵住的写入,把上行读到 EOF

        var result = await Within(harness.Run);
        await harness.Uplink.AwaitClosedAsync();

        Assert.Null(harness.Uplink.Failure); // 每条消息都完整:没有半截帧把字节流弄乱
        var frames = harness.Uplink.Frames();
        Assert.InRange(frames.Count, 1, frameCount);
        Assert.Equal(Enumerable.Range(0, frames.Count).Select(index => (ulong)index), frames.Select(frame => frame.Header.FrameId));
        for (var index = 0; index < frames.Count; index++)
            Assert.Equal(ProbeEncoder.Pattern(index, frameBytes), frames[index].H264Nals);
        Assert.Equal("resized", HelperSessionEnded.FromMessage(Assert.Single(harness.Uplink.Controls(), control => control.Type == SessionEndedType)).Reason); // 结束报告跟在完整的帧之后
        Assert.Equal(HelperSessionEnd.Resized, result.End);
        Assert.Equal(frames.Count, result.FramesSent);
        Assert.Equal(1, harness.Parts.Capture.DisposeCalls);
        Assert.Equal(1, harness.Parts.Encoder.DisposeCalls);
    }
}
