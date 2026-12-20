// ViewClient 的单元测试(M2-T9 Step 1):假会话上的帧事件顺序(按 FrameId 重排)、输入发送携带 seq + 查看端 tick(经假会话断言载荷)、
// 输入回执 → RTT、控制消息(会话结束 / 占用 / 信任询问)、取消与释放、呈现段计量;另有真实回环 QUIC 上的一体化冒烟。
// 时钟由测试显式推进(毫秒时钟),所有等待带上限;不断言任何延迟阈值(M2-L)。
using System.Collections.Concurrent;
using System.Net;
using System.Net.Quic;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;
using Qingniao.Core.Input;
using Qingniao.Core.Transport;
using Qingniao.ViewerCore;
using Qingniao.ViewerCore.Present;
using Qingniao.ViewerCore.Timing;

namespace Qingniao.Tests;

[SupportedOSPlatform("windows")]
public class ViewClientTests
{
    /// <summary>连接并启动接收循环(假连接器不碰网络)。</summary>
    private static async Task<Task> ConnectAndRunAsync(ViewClient client, CancellationToken cancellationToken = default)
    {
        await client.ConnectAsync(ViewerTestSupport.Remote, NoiseTestSupport.NewIdentity(), ViewerTestSupport.RemoteFingerprint, CancellationToken.None);
        return client.RunAsync(cancellationToken);
    }

    // ---------------------------------------------------------------- 帧:顺序与重排

    [Fact]
    public async Task FramesInOrder_AreDecodedAndPresentedInOrder()
    {
        var session = new FakeViewSession();
        var decoder = new ScriptedDecoder();
        var presenter = new FakePresenter();
        var client = ViewerTestSupport.CreateWindowedClient(session, decoder, presenter, MillisecondClock.Create());
        var presented = new ConcurrentQueue<ulong>();
        client.FramePresented += (_, args) => presented.Enqueue(args.FrameId);
        var run = await ConnectAndRunAsync(client);

        session.EnqueueFrame(0, 1000, keyFrame: true, [10, 11]);
        session.EnqueueFrame(1, 1033, payload: [20]);
        session.EnqueueFrame(2, 1066, payload: [30, 31, 32]);
        await ViewerTestSupport.UntilAsync(() => presented.Count == 3, "3 帧呈现"); // 等事件送达,而不是只看计数器

        Assert.Equal(new ulong[] { 0, 1, 2 }, presented.ToArray());
        Assert.Equal(new byte[] { 10, 20, 30 }, decoder.Seen.Select(frame => frame.Data[0]).ToArray());
        Assert.Equal(new long[] { 1000, 1033, 1066 }, decoder.Seen.Select(frame => frame.CaptureTimestampTicks).ToArray());
        Assert.True(decoder.Seen.All(frame => frame.Width == 0 && frame.Height == 0)); // 帧头不带尺寸:解码器从码流取画面尺寸
        Assert.Equal(3, presenter.Frames.Count);
        Assert.All(presenter.Frames, frame => Assert.False(frame.WasDisposedOnEntry));
        Assert.Equal(new long[] { 1000, 1033, 1066 }, presenter.Frames.Select(frame => frame.CaptureTimestampTicks).ToArray());
        Assert.Equal(new[] { true, false, false }, presenter.Frames.Select(frame => frame.KeyFrame).ToArray());
        Assert.Equal(6, client.BytesReceived); // 2 + 1 + 3 字节载荷
        Assert.Equal(3, client.FramesDecoded);
        Assert.True(client.SessionEndReason is null);
        Assert.Equal(0, session.DisposeCount);

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(1, decoder.DisposeCount);
        Assert.Equal(1, presenter.DisposeCount);
    }

    [Fact]
    public async Task FramesOutOfOrder_ArePresentedInFrameIdOrder()
    {
        var session = new FakeViewSession();
        var decoder = new ScriptedDecoder();
        var presenter = new FakePresenter();
        var client = ViewerTestSupport.CreateWindowedClient(session, decoder, presenter, MillisecondClock.Create());
        var presented = new ConcurrentQueue<ulong>();
        client.FramePresented += (_, args) => presented.Enqueue(args.FrameId);
        var run = await ConnectAndRunAsync(client);

        // T7 实测的形态:相邻两帧后发先至
        session.EnqueueFrame(1, 1033, payload: [1]);
        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        session.EnqueueFrame(3, 1099, payload: [3]);
        session.EnqueueFrame(2, 1066, payload: [2]);
        await ViewerTestSupport.UntilAsync(() => presented.Count == 4, "4 帧呈现"); // 等事件送达,而不是只看计数器

        Assert.Equal(new ulong[] { 0, 1, 2, 3 }, presented.ToArray());
        Assert.Equal(new byte[] { 0, 1, 2, 3 }, decoder.Seen.Select(frame => frame.Data[0]).ToArray());
        Assert.Equal(new long[] { 1000, 1033, 1066, 1099 }, presenter.Frames.Select(frame => frame.CaptureTimestampTicks).ToArray());
        Assert.Equal(0, client.FramesDropped);
        Assert.Equal(3, client.Jitter.Snapshot().Count); // 4 帧 → 3 个发送端域帧间隔
        Assert.Equal(4, client.Jitter.FrameCount);

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }

    [Fact]
    public async Task GapTimesOut_BufferedFramesAreReleased_AndTheStragglerIsDroppedWhenItFinallyArrives()
    {
        var clock = MillisecondClock.Create();
        var session = new FakeViewSession();
        var decoder = new ScriptedDecoder();
        var presenter = new FakePresenter();
        var client = ViewerTestSupport.CreateWindowedClient(session, decoder, presenter, clock);
        var presented = new ConcurrentQueue<ulong>();
        client.FramePresented += (_, args) => presented.Enqueue(args.FrameId);
        var run = await ConnectAndRunAsync(client);

        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        session.EnqueueFrame(2, 1066, payload: [2]);
        session.EnqueueFrame(3, 1099, payload: [3]);

        // 查看端时钟不走:缺口永不到期,帧 2、3 一直等(T7 实测相邻帧后发先至的常态是几毫秒内补齐)
        await Task.Delay(150);
        Assert.Equal(1, client.FramesPresented);

        clock.AdvanceMilliseconds(100); // 到期:跳过帧 1,放行帧 2、3
        await ViewerTestSupport.UntilAsync(() => presented.Count == 3, "缺口超时后放行 2 帧");
        Assert.Equal(new ulong[] { 0, 2, 3 }, presented.ToArray());

        // 迟到的帧 1:已越过,丢弃,不回退呈现
        session.EnqueueFrame(1, 1033, payload: [1]);
        session.EnqueueFrame(4, 1132, payload: [4]);
        await ViewerTestSupport.UntilAsync(() => presented.Count == 4, "帧 4 呈现");
        Assert.Equal(new ulong[] { 0, 2, 3, 4 }, presented.ToArray());
        Assert.Equal(1, client.FramesDropped);
        Assert.Equal(new byte[] { 0, 2, 3, 4 }, decoder.Seen.Select(frame => frame.Data[0]).ToArray());

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }

    [Fact]
    public async Task NonKeyFramesBeforeTheKeyframe_AreNotDecoded_UntilTheKeyframeArrives()
    {
        var session = new FakeViewSession();
        var decoder = new ScriptedDecoder();
        var presenter = new FakePresenter();
        var client = ViewerTestSupport.CreateWindowedClient(session, decoder, presenter, MillisecondClock.Create());
        var run = await ConnectAndRunAsync(client);

        // 解码器需要从关键帧起步:先到的非关键帧不能喂给它
        session.EnqueueFrame(1, 1033, payload: [1]);
        await Task.Delay(60);
        Assert.Empty(decoder.Seen);

        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        await ViewerTestSupport.UntilAsync(() => client.FramesPresented == 2, "关键帧到达后两帧呈现");
        Assert.Equal(new byte[] { 0, 1 }, decoder.Seen.Select(frame => frame.Data[0]).ToArray());
        Assert.True(decoder.Seen.First().KeyFrame);
        Assert.True(presenter.Frames[0].KeyFrame);

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }

    [Fact]
    public async Task DecoderReturnsNull_NothingIsPresented_AndTheLoopContinues()
    {
        var session = new FakeViewSession();
        var decoder = new ScriptedDecoder { Produce = frame => frame.Data[0] == 1 ? null : ScriptedDecoder.CreateFrame(frame) };
        var presenter = new FakePresenter();
        var client = ViewerTestSupport.CreateWindowedClient(session, decoder, presenter, MillisecondClock.Create());
        var run = await ConnectAndRunAsync(client);

        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        session.EnqueueFrame(1, 1033, payload: [1]);
        session.EnqueueFrame(2, 1066, payload: [2]);
        await ViewerTestSupport.UntilAsync(() => client.FramesPresented == 2, "2 帧呈现(帧 1 无输出)");
        Assert.Equal(3, decoder.Seen.Count);
        Assert.Equal(2, client.FramesDecoded);
        Assert.Equal(new long[] { 1000, 1066 }, presenter.Frames.Select(frame => frame.CaptureTimestampTicks).ToArray());

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }

    [Fact]
    public async Task Headless_DecodedFramesAreReleased_AndCountedAsPresented()
    {
        var session = new FakeViewSession();
        var decoder = new ScriptedDecoder();
        var client = ViewerTestSupport.CreateHeadlessClient(session, decoder, MillisecondClock.Create());
        Assert.Null(client.Presenter);
        var run = await ConnectAndRunAsync(client);

        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        session.EnqueueFrame(1, 1033, payload: [1]);
        await ViewerTestSupport.UntilAsync(() => client.FramesPresented == 2, "2 帧无窗呈现");
        Assert.All(decoder.ProducedFrames, frame => Assert.True(frame.IsDisposed)); // 无窗:解完即还,不占显存

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }

    // ---------------------------------------------------------------- 输入:seq + 查看端 tick + 回执

    [Fact]
    public async Task SendInput_EncodesTheSharedEnvelope_WithSequenceAndViewerMonotonicTick()
    {
        var clock = MillisecondClock.Create();
        clock.Set(123_456);
        var session = new FakeViewSession();
        var client = ViewerTestSupport.CreateHeadlessClient(session, new ScriptedDecoder(), clock);
        var run = await ConnectAndRunAsync(client);

        InputEvent[] events = [new KeyScan(0x1E, up: false), new MouseAbsolute(0.25, 0.75), new Wheel(120)];
        await client.SendInputAsync(events, CancellationToken.None);
        clock.AdvanceMilliseconds(500);
        await client.SendInputAsync([new MouseButton(MouseButton.Left, down: true)], CancellationToken.None);
        await client.SendInputAsync([], CancellationToken.None); // 空批次:T8 也回执,可当输入通路探测

        // 载荷必须能被助手端同一份实现解析(T8 的 InputBatchEnvelope),seq 递增,tick 是查看端时钟读数
        var first = InputBatchEnvelope.Parse(session.SentInputs.ElementAt(0));
        Assert.Equal((ushort)1, first.Seq);
        Assert.Equal(123_456, first.Tick);
        Assert.Equal(3, first.Events.Count);
        Assert.Equal(new KeyScan(0x1E, up: false), first.Events[0]);
        Assert.Equal(new MouseAbsolute(0.25, 0.75), first.Events[1]);
        Assert.Equal(new Wheel(120), first.Events[2]);

        var second = InputBatchEnvelope.Parse(session.SentInputs.ElementAt(1));
        Assert.Equal((ushort)2, second.Seq);
        Assert.Equal(123_956, second.Tick); // 500 ms 之后:查看端单调钟
        Assert.Equal(new MouseButton(MouseButton.Left, down: true), Assert.Single(second.Events));

        var third = InputBatchEnvelope.Parse(session.SentInputs.ElementAt(2));
        Assert.Equal((ushort)3, third.Seq);
        Assert.Empty(third.Events);

        // 线上形状:T7 服务只认 type = InputBatch 的 JSON 对象
        Assert.StartsWith("""{"type":"InputBatch","seq":1,"tick":123456,"events":""", Encoding.UTF8.GetString(session.SentInputs.ElementAt(0)));
        Assert.Equal(3, client.Rtt.OutstandingInputs);
        Assert.Equal(3, client.InputsSent);

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }

    [Fact]
    public async Task InputAck_RecordsRoundTripTimeOnTheViewerClock()
    {
        var clock = MillisecondClock.Create();
        var session = new FakeViewSession();
        var client = ViewerTestSupport.CreateHeadlessClient(session, new ScriptedDecoder(), clock);
        var run = await ConnectAndRunAsync(client);

        clock.Set(1_000);
        await client.SendInputAsync([new KeyScan(0x1E, up: false)], CancellationToken.None);
        clock.AdvanceMilliseconds(12);
        session.SendInputAck(1, tick: 1_000);
        await ViewerTestSupport.UntilAsync(() => client.Rtt.Snapshot().Count == 1, "输入 RTT 计入 1 个样本");
        Assert.Equal(new LatencyStats(12, 12, 12, 1), client.Rtt.Snapshot());
        Assert.Equal(0, client.Rtt.OutstandingInputs);
        Assert.Null(client.SessionEndReason); // 回执不是会话结束,循环继续

        clock.AdvanceMilliseconds(100);
        await client.SendInputAsync([new KeyScan(0x1E, up: true)], CancellationToken.None);
        clock.AdvanceMilliseconds(5);
        session.SendInputAck(2, tick: 1_112);
        await ViewerTestSupport.UntilAsync(() => client.Rtt.Snapshot().Count == 2, "输入 RTT 计入 2 个样本");
        // 样本 {12, 5} → 排序 [5, 12]:P50 = 5;P95 = 12
        Assert.Equal(new LatencyStats(5, 12, 12, 2), client.Rtt.Snapshot());

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }

    [Fact]
    public async Task InputAck_ForUnknownSequence_OrMalformed_IsIgnoredWithoutEndingTheSession()
    {
        var session = new FakeViewSession();
        var log = new RecordingLog();
        var client = ViewerTestSupport.CreateHeadlessClient(session, new ScriptedDecoder(), MillisecondClock.Create(), log);
        var run = await ConnectAndRunAsync(client);

        session.SendInputAck(42); // 没发过的序号
        session.SendControl(new ControlMessage { Type = "InputAck", Body = JsonSerializer.SerializeToElement(new { tick = 1 }) }); // 缺 seq
        session.SendControl(new ControlMessage { Type = "InputAck", Body = JsonSerializer.SerializeToElement(new { seq = "abc" }) }); // seq 不是整数
        session.SendControl(new ControlMessage { Type = "SomeFutureMessage", Body = JsonSerializer.SerializeToElement(new { x = 1 }) }); // 未知类型:只记录

        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        await ViewerTestSupport.UntilAsync(() => client.FramesPresented == 1, "控制消息不干扰帧循环");
        await Task.Delay(50); // 给控制泵读完四条消息的时间
        Assert.Equal(0, client.Rtt.Snapshot().Count);
        Assert.Equal(1, client.Rtt.UnmatchedAcks);
        Assert.Equal(0, log.ErrorCount);
        Assert.True(log.WarnCount >= 3);

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }

    // ---------------------------------------------------------------- 控制消息:会话结束 / 占用 / 信任询问

    [Fact]
    public async Task SessionEndedFromService_StopsTheLoop_RaisesEvent_AndDisposesTheSession()
    {
        var session = new FakeViewSession();
        var presenter = new FakePresenter();
        var client = ViewerTestSupport.CreateWindowedClient(session, new ScriptedDecoder(), presenter, MillisecondClock.Create());
        var ended = new TaskCompletionSource<ViewSessionEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SessionEnded += (_, args) => ended.TrySetResult(args);
        var run = await ConnectAndRunAsync(client);

        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        session.SendSessionEnded("resized");
        await NoiseTestSupport.Within(run); // 循环自行收场:即使帧通道上再也没有数据

        var args = await NoiseTestSupport.Within(ended.Task);
        Assert.Equal("resized", args.Reason);
        Assert.Equal(ViewSessionEndOrigin.Remote, args.Origin);
        Assert.Null(args.Error);
        Assert.Equal(1, args.FramesPresented);
        Assert.Equal("resized", client.SessionEndReason);
        Assert.Equal(1, session.DisposeCount);

        await client.DisposeAsync();
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task SessionBusy_EndsTheSessionBeforeAnyFrame()
    {
        var session = new FakeViewSession();
        var client = ViewerTestSupport.CreateHeadlessClient(session, new ScriptedDecoder(), MillisecondClock.Create());
        var run = await ConnectAndRunAsync(client);

        session.SendControl(new ControlMessage { Type = "SessionBusy", Body = JsonSerializer.SerializeToElement(new { }) });
        await NoiseTestSupport.Within(run);

        Assert.Equal(ViewSessionEndReasons.SessionBusy, client.SessionEndReason);
        Assert.Equal(1, session.DisposeCount);
        await client.DisposeAsync();
    }

    [Fact]
    public async Task MalformedSessionEnded_StillEndsTheSession_WithTheErrorAttached()
    {
        var session = new FakeViewSession();
        var client = ViewerTestSupport.CreateHeadlessClient(session, new ScriptedDecoder(), MillisecondClock.Create());
        var ended = new TaskCompletionSource<ViewSessionEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SessionEnded += (_, args) => ended.TrySetResult(args);
        var run = await ConnectAndRunAsync(client);

        session.SendControl(new ControlMessage { Type = "SessionEnded", Body = JsonSerializer.SerializeToElement(new { }) }); // 缺 reason
        await NoiseTestSupport.Within(run);

        var args = await NoiseTestSupport.Within(ended.Task);
        Assert.Equal(ViewSessionEndReasons.InvalidControlMessage, args.Reason);
        Assert.NotNull(args.Error);
        Assert.Equal(1, session.DisposeCount);
        await client.DisposeAsync();
    }

    [Fact]
    public async Task TrustPrompt_IsSurfacedToTheHost_AndTheSessionKeepsWaiting()
    {
        var session = new FakeViewSession();
        var client = ViewerTestSupport.CreateHeadlessClient(session, new ScriptedDecoder(), MillisecondClock.Create());
        var prompts = new ConcurrentQueue<TrustPromptEventArgs>();
        client.TrustPrompt += (_, args) => prompts.Enqueue(args);
        var run = await ConnectAndRunAsync(client);

        session.SendTrustPrompt("设备-1a2b3c4d", 60);
        await ViewerTestSupport.UntilAsync(() => prompts.Count == 1, "信任询问事件");
        var prompt = Assert.Single(prompts);
        Assert.Equal("设备-1a2b3c4d", prompt.DisplayName);
        Assert.Equal(TimeSpan.FromSeconds(60), prompt.Timeout);

        // 询问期间会话没有结束:批准之后帧照常到来
        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        await ViewerTestSupport.UntilAsync(() => client.FramesPresented == 1, "批准后出帧");
        Assert.Null(client.SessionEndReason);

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }

    // ---------------------------------------------------------------- 连接故障、取消与释放

    [Fact]
    public async Task ConnectionClosed_EndsTheSessionWithTheError_AndDisposesTheSession()
    {
        var session = new FakeViewSession();
        var log = new RecordingLog();
        var client = ViewerTestSupport.CreateHeadlessClient(session, new ScriptedDecoder(), MillisecondClock.Create(), log);
        var ended = new TaskCompletionSource<ViewSessionEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SessionEnded += (_, args) => ended.TrySetResult(args);
        var run = await ConnectAndRunAsync(client);

        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        session.CloseVideo(new NoiseProtocolException("连接已关闭,不再有视频帧可接收。"));
        await NoiseTestSupport.Within(run);

        var args = await NoiseTestSupport.Within(ended.Task);
        Assert.Equal(ViewSessionEndReasons.ConnectionClosed, args.Reason);
        Assert.Equal(ViewSessionEndOrigin.Local, args.Origin);
        // 假会话的通道把完成异常包在 ChannelClosedException 里(真实载体直接抛 NoiseProtocolException / QuicException)
        Assert.True(args.Error is NoiseProtocolException || args.Error?.InnerException is NoiseProtocolException, args.Error?.ToString());
        Assert.Equal(1, session.DisposeCount);
        Assert.True(log.WarnCount + log.ErrorCount >= 1);
        await client.DisposeAsync();
    }

    [Fact]
    public async Task ControlChannelFailure_EndsTheSessionToo()
    {
        var session = new FakeViewSession();
        var client = ViewerTestSupport.CreateHeadlessClient(session, new ScriptedDecoder(), MillisecondClock.Create());
        var run = await ConnectAndRunAsync(client);

        session.CloseControl(new IOException("控制流故障"));
        await NoiseTestSupport.Within(run);

        Assert.Equal(ViewSessionEndReasons.ConnectionClosed, client.SessionEndReason);
        Assert.Equal(1, session.DisposeCount);
        await client.DisposeAsync();
    }

    [Fact]
    public async Task Cancellation_StopsTheLoop_AndDisposesTheSession()
    {
        var session = new FakeViewSession();
        var decoder = new ScriptedDecoder();
        var presenter = new FakePresenter();
        var client = ViewerTestSupport.CreateWindowedClient(session, decoder, presenter, MillisecondClock.Create());
        var ended = new TaskCompletionSource<ViewSessionEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SessionEnded += (_, args) => ended.TrySetResult(args);
        using var cancellation = new CancellationTokenSource();
        var run = await ConnectAndRunAsync(client, cancellation.Token);

        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        await ViewerTestSupport.UntilAsync(() => client.FramesPresented == 1, "1 帧呈现");

        cancellation.Cancel();
        await NoiseTestSupport.Within(run); // 取消不算故障:RunAsync 正常返回

        var args = await NoiseTestSupport.Within(ended.Task);
        Assert.Equal(ViewSessionEndReasons.Cancelled, args.Reason);
        Assert.Equal(ViewSessionEndOrigin.Local, args.Origin);
        Assert.Null(args.Error);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(0, decoder.DisposeCount); // 解码器随 ViewClient 释放,不随会话

        await client.DisposeAsync();
        Assert.Equal(1, decoder.DisposeCount);
        Assert.Equal(1, presenter.DisposeCount);
    }

    [Fact]
    public async Task Dispose_WhileRunning_StopsTheLoop_AndReleasesEverythingOnce()
    {
        var session = new FakeViewSession();
        var decoder = new ScriptedDecoder();
        var presenter = new FakePresenter();
        var client = ViewerTestSupport.CreateWindowedClient(session, decoder, presenter, MillisecondClock.Create());
        var run = await ConnectAndRunAsync(client);
        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        await ViewerTestSupport.UntilAsync(() => client.FramesPresented == 1, "1 帧呈现");

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(1, decoder.DisposeCount);
        Assert.Equal(1, presenter.DisposeCount);
        Assert.Equal(ViewSessionEndReasons.Cancelled, client.SessionEndReason);

        await client.DisposeAsync(); // 幂等
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(1, decoder.DisposeCount);
        Assert.Equal(1, presenter.DisposeCount);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.ConnectAsync(ViewerTestSupport.Remote, NoiseTestSupport.NewIdentity(), ViewerTestSupport.RemoteFingerprint, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.SendInputAsync([new Wheel(1)], CancellationToken.None));
    }

    [Fact]
    public async Task DecoderFailure_EndsTheSessionWithDecodeFailed()
    {
        var session = new FakeViewSession();
        var decoder = new ScriptedDecoder { OnDecode = _ => throw new DecoderException("解码器错误事件:0xC00D6D72", unchecked((int)0xC00D6D72)) };
        var presenter = new FakePresenter();
        var client = ViewerTestSupport.CreateWindowedClient(session, decoder, presenter, MillisecondClock.Create());
        var ended = new TaskCompletionSource<ViewSessionEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SessionEnded += (_, args) => ended.TrySetResult(args);
        var run = await ConnectAndRunAsync(client);

        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        session.EnqueueFrame(1, 1033, payload: [1]);
        await NoiseTestSupport.Within(run);

        var args = await NoiseTestSupport.Within(ended.Task);
        Assert.Equal(ViewSessionEndReasons.DecodeFailed, args.Reason);
        Assert.IsType<DecoderException>(args.Error);
        Assert.Equal(0, client.FramesPresented);
        Assert.Equal(1, session.DisposeCount);
        await client.DisposeAsync();
    }

    [Fact]
    public async Task PresenterFailure_EndsTheSessionWithPresentFailed()
    {
        var session = new FakeViewSession();
        var presenter = new FakePresenter { OnPresent = _ => throw new PresenterException("交换链已失效。") };
        var client = ViewerTestSupport.CreateWindowedClient(session, new ScriptedDecoder(), presenter, MillisecondClock.Create());
        var ended = new TaskCompletionSource<ViewSessionEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SessionEnded += (_, args) => ended.TrySetResult(args);
        var run = await ConnectAndRunAsync(client);

        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        await NoiseTestSupport.Within(run);

        var args = await NoiseTestSupport.Within(ended.Task);
        Assert.Equal(ViewSessionEndReasons.PresentFailed, args.Reason);
        Assert.IsType<PresenterException>(args.Error);
        Assert.Equal(0, client.FramesPresented);
        await client.DisposeAsync();
    }

    [Fact]
    public async Task UnexpectedDecoderException_EndsTheSessionAsAFailure_NotSilently()
    {
        var session = new FakeViewSession();
        var decoder = new ScriptedDecoder { OnDecode = _ => throw new InvalidOperationException("未预期") };
        var log = new RecordingLog();
        var client = ViewerTestSupport.CreateHeadlessClient(session, decoder, MillisecondClock.Create(), log);
        var ended = new TaskCompletionSource<ViewSessionEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SessionEnded += (_, args) => ended.TrySetResult(args);
        var run = await ConnectAndRunAsync(client);

        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        await NoiseTestSupport.Within(run);

        var args = await NoiseTestSupport.Within(ended.Task);
        Assert.Equal(ViewSessionEndReasons.DecodeFailed, args.Reason);
        Assert.IsType<InvalidOperationException>(args.Error);
        Assert.True(log.ErrorCount >= 1);
        await client.DisposeAsync();
    }

    [Fact]
    public async Task FramePresentedHandlerThatThrows_DoesNotEndTheSession()
    {
        var session = new FakeViewSession();
        var log = new RecordingLog();
        var client = ViewerTestSupport.CreateHeadlessClient(session, new ScriptedDecoder(), MillisecondClock.Create(), log);
        client.FramePresented += (_, _) => throw new InvalidOperationException("界面线程的异常不应反噬会话");
        var run = await ConnectAndRunAsync(client);

        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        session.EnqueueFrame(1, 1033, payload: [1]);
        await ViewerTestSupport.UntilAsync(() => client.FramesPresented == 2, "事件处理器抛出后两帧照常呈现");
        Assert.Null(client.SessionEndReason);
        Assert.True(log.ErrorCount >= 2);

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }

    // ---------------------------------------------------------------- 计量:呈现段(查看端域)与发送端域帧间隔

    [Fact]
    public async Task PresentSegment_IsMeasuredOnTheViewerClock_FromDecodeStartToPresentDone()
    {
        var clock = MillisecondClock.Create();
        var session = new FakeViewSession();
        var decoder = new ScriptedDecoder { OnDecode = _ => clock.AdvanceMilliseconds(5) };
        var presenter = new FakePresenter { OnPresent = _ => clock.AdvanceMilliseconds(2) };
        var client = ViewerTestSupport.CreateWindowedClient(session, decoder, presenter, clock);
        var segments = new ConcurrentQueue<TimeSpan>();
        client.FramePresented += (_, args) => segments.Enqueue(args.DecodePresent);
        var run = await ConnectAndRunAsync(client);

        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        session.EnqueueFrame(1, 1033, payload: [1]);
        session.EnqueueFrame(2, 1066, payload: [2]);
        await ViewerTestSupport.UntilAsync(() => client.FramesPresented == 3, "3 帧呈现");
        Assert.Equal(new LatencyStats(7, 7, 7, 3), client.PresentSegmentSnapshot());
        Assert.All(segments, segment => Assert.Equal(TimeSpan.FromMilliseconds(7), segment));

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }

    [Fact]
    public async Task Headless_PresentSegment_CoversDecodeOnly()
    {
        var clock = MillisecondClock.Create();
        var session = new FakeViewSession();
        var decoder = new ScriptedDecoder { OnDecode = _ => clock.AdvanceMilliseconds(3) };
        var client = ViewerTestSupport.CreateHeadlessClient(session, decoder, clock);
        var run = await ConnectAndRunAsync(client);

        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        await ViewerTestSupport.UntilAsync(() => client.FramesPresented == 1, "1 帧无窗呈现");
        Assert.Equal(new LatencyStats(3, 3, 3, 1), client.PresentSegmentSnapshot());

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }

    [Fact]
    public async Task JitterMeter_IsFedWithSenderDomainTimestampsOfInOrderFrames()
    {
        var session = new FakeViewSession();
        var client = ViewerTestSupport.CreateHeadlessClient(session, new ScriptedDecoder(), MillisecondClock.Create());
        var run = await ConnectAndRunAsync(client);

        // 发送端域 captureTicks(10 MHz):相邻两帧后发先至,仍按帧序喂给计量器
        session.EnqueueFrame(1, 50_333_333);
        session.EnqueueFrame(0, 50_000_000, keyFrame: true);
        session.EnqueueFrame(2, 51_000_000);
        await ViewerTestSupport.UntilAsync(() => client.FramesPresented == 3, "3 帧呈现");

        // 间隔:333333 刻度 = 33.3333 ms、666667 刻度 = 66.6667 ms → 样本 [33.33, 66.67]:P50 = 第 1 个;P95 = 第 2 个
        var intervals = client.Jitter.Snapshot();
        Assert.Equal(2, intervals.Count);
        Assert.Equal(33.3333, intervals.P50Ms, 0.0001);
        Assert.Equal(66.6667, intervals.P95Ms, 0.0001);
        Assert.Equal(0, client.Jitter.NonMonotonicCount);
        Assert.Equal(3, client.Jitter.FrameCount);

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }

    // ---------------------------------------------------------------- 用法约束

    [Fact]
    public async Task Usage_RequiresConnectFirst_AndAllowsOnlyOneConnectionPerViewClient()
    {
        var client = ViewerTestSupport.CreateHeadlessClient(new FakeViewSession(), new ScriptedDecoder(), MillisecondClock.Create());

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync(CancellationToken.None)); // 未连接
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendInputAsync([new Wheel(1)], CancellationToken.None));

        await client.ConnectAsync(ViewerTestSupport.Remote, NoiseTestSupport.NewIdentity(), ViewerTestSupport.RemoteFingerprint, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(ViewerTestSupport.Remote, NoiseTestSupport.NewIdentity(), ViewerTestSupport.RemoteFingerprint, CancellationToken.None)); // 已连接
        Assert.True(client.IsConnected);

        var run = client.RunAsync(CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync(CancellationToken.None)); // 循环已在运行

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }

    [Fact]
    public async Task RunAfterTheSessionEnded_IsRejected_ReconnectNeedsANewViewClient()
    {
        var client = ViewerTestSupport.CreateHeadlessClient(new FakeViewSession(), new ScriptedDecoder(), MillisecondClock.Create());
        var run = await ConnectAndRunAsync(client);
        await client.DisposeAsync(); // 会话收场(一个 ViewClient 只承载一次会话)
        await NoiseTestSupport.Within(run);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.RunAsync(CancellationToken.None));
    }

    // ---------------------------------------------------------------- 真实回环 QUIC 一体化(无需提权)

    [Fact]
    public async Task RealQuicSession_FramesAndInputFlowThroughViewClient()
    {
        var viewerIdentity = NoiseTestSupport.NewIdentity();
        var serviceIdentity = NoiseTestSupport.NewIdentity();
        await using var server = new QuicSessionServer(new IPEndPoint(IPAddress.Loopback, 0), serviceIdentity, _ => true);
        var endpoint = await server.WaitForListenAsync();

        var decoder = new ScriptedDecoder();
        var presenter = new FakePresenter();
        var client = new ViewClient(new ViewClientParts(
            new QuicViewSessionConnector(), decoder, presenter, MonotonicClock.System, new RecordingLog(),
            FrameReorderBuffer.DefaultGapTimeout, FrameReorderBuffer.DefaultCapacity, OwnedGraphics: null));
        var presented = new ConcurrentQueue<ulong>();
        client.FramePresented += (_, args) => presented.Enqueue(args.FrameId);

        var accept = server.AcceptAsync(CancellationToken.None);
        await NoiseTestSupport.Within(client.ConnectAsync(endpoint, viewerIdentity, serviceIdentity.Fingerprint, CancellationToken.None));
        var service = await NoiseTestSupport.Within(accept);
        Assert.Equal(serviceIdentity.Fingerprint, client.RemoteFingerprint);
        Assert.Equal(viewerIdentity.Fingerprint, service.Crypto.RemoteFingerprint);
        Assert.True(client.IsConnected);

        var run = client.RunAsync(CancellationToken.None);
        for (ulong frameId = 0; frameId < 3; frameId++)
        {
            await service.SendVideoFrameAsync(
                new FrameHeader
                {
                    FrameId = frameId,
                    CaptureTimestampTicks = (long)frameId * 333_333,
                    Flags = frameId == 0 ? FrameHeader.FlagKeyFrame : (byte)0,
                },
                new byte[] { (byte)frameId, 0xAB },
                CancellationToken.None);
        }

        // 输入经真实 QUIC 输入流到达服务端,仍是 T8 可解析的信封
        await client.SendInputAsync([new KeyScan(0x1E, up: false)], CancellationToken.None);
        var batch = InputBatchEnvelope.Parse(await NoiseTestSupport.Within(service.ReceiveInputAsync(CancellationToken.None)));
        Assert.Equal((ushort)1, batch.Seq);
        Assert.Equal(new KeyScan(0x1E, up: false), Assert.Single(batch.Events));

        // 服务端原样转发的回执(形状同 T7 §5)在查看端计入输入 RTT
        await service.SendControlAsync(
            new ControlMessage { Type = "InputAck", Body = JsonSerializer.SerializeToElement(new { seq = 1, tick = batch.Tick }) },
            CancellationToken.None);
        await ViewerTestSupport.UntilAsync(() => presented.Count == 3 && client.Rtt.Snapshot().Count == 1, "3 帧呈现且输入 RTT 计入样本");
        Assert.Equal(new ulong[] { 0, 1, 2 }, presented.ToArray());
        Assert.Equal(new byte[] { 0, 1, 2 }, decoder.Seen.Select(frame => frame.Data[0]).ToArray());
        Assert.True(client.Rtt.Snapshot().P50Ms >= 0); // 只记录,不设阈值(M2-L)

        // 查看端释放 → 服务端读侧感知连接关闭
        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
        var closed = await NoiseTestSupport.Within(Assert.ThrowsAnyAsync<Exception>(() => service.ReceiveControlAsync(CancellationToken.None)));
        Assert.True(closed is QuicException or NoiseProtocolException or EndOfStreamException or ObjectDisposedException, closed.GetType().Name);
        Assert.Equal(1, decoder.DisposeCount);
        Assert.Equal(1, presenter.DisposeCount);
    }

    [Fact]
    public async Task DuplicateOfABufferedFrame_IsDropped_AndTheSessionContinues()
    {
        var session = new FakeViewSession();
        var decoder = new ScriptedDecoder();
        var presenter = new FakePresenter();
        var log = new RecordingLog();
        var client = ViewerTestSupport.CreateWindowedClient(session, decoder, presenter, MillisecondClock.Create(), log);
        var presented = new ConcurrentQueue<ulong>();
        client.FramePresented += (_, args) => presented.Enqueue(args.FrameId);
        var run = await ConnectAndRunAsync(client);

        // 缺口未补时同一帧重复到达:重排缓冲按契约丢弃,不是会话级故障
        session.EnqueueFrame(0, 1000, keyFrame: true, payload: [0]);
        session.EnqueueFrame(2, 1066, payload: [2]);
        session.EnqueueFrame(2, 1066, payload: [2]);
        session.EnqueueFrame(1, 1033, payload: [1]);
        await ViewerTestSupport.UntilAsync(() => presented.Count == 3, "3 帧呈现");

        Assert.Equal(new ulong[] { 0, 1, 2 }, presented.ToArray());
        Assert.Equal(new byte[] { 0, 1, 2 }, decoder.Seen.Select(frame => frame.Data[0]).ToArray()); // 解码器只见到一份帧 2
        Assert.Equal(1, client.FramesDropped);
        Assert.Null(client.SessionEndReason); // 不被误判成 connectionClosed
        Assert.Equal(0, log.ErrorCount);

        session.EnqueueFrame(3, 1099, payload: [3]); // 会话仍活着
        await ViewerTestSupport.UntilAsync(() => presented.Count == 4, "帧 3 照常呈现");

        await client.DisposeAsync();
        await NoiseTestSupport.Within(run);
    }
}
