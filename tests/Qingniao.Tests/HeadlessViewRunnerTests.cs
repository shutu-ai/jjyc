// HeadlessViewRunner(M2-T10)的单元测试:无窗会话的时长 / 帧计数 / 输入探测与回执计量 / 提前结束 / 脚本并发 / 连接有界重试,
// 全部走 ViewerCore 的内部缝(假会话 / 脚本化解码器 / 可控时钟),不碰网络与真实解码器。
// 等待一律带上限;不断言任何延迟阈值(M2-L)——RTT 的期望值来自夹具里显式推进的可控时钟,可手算。
using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Qingniao.Core.Crypto;
using Qingniao.Core.Input;
using Qingniao.ViewerCore;
using Qingniao.ViewerCore.Timing;

namespace Qingniao.Tests;

[SupportedOSPlatform("windows")]
public class HeadlessViewRunnerTests
{
    /// <summary>短会话时长(真实时间;假会话按 10 ms 供帧)。</summary>
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(400);

    /// <summary>系统定时器粒度带来的余量:Task.Delay 可能早不到一个粒度触发(Windows 默认 15.6 ms)。</summary>
    private static readonly TimeSpan TimerSlack = TimeSpan.FromMilliseconds(50);

    // ---------------------------------------------------------------- 选项与结果形状

    [Fact]
    public void Options_Default_ToThirtySecondsAndQuarterSecondProbes()
    {
        var options = new ViewerOptions
        {
            Remote = ViewerTestSupport.Remote,
            Identity = NoiseTestSupport.NewIdentity(),
            ExpectedRemoteFingerprint = ViewerTestSupport.RemoteFingerprint,
        };

        Assert.Equal(TimeSpan.FromSeconds(30), options.Duration);
        Assert.Equal(TimeSpan.FromMilliseconds(250), options.InputProbeInterval);
        Assert.Equal(ViewerOptions.DefaultConnectTimeout, options.ConnectTimeout);
    }

    [Fact]
    public void Options_RejectInvalidValues()
    {
        var valid = HeadlessHarness.Options(Short, TimeSpan.FromMilliseconds(20));
        valid.Validate();

        Assert.Throws<ArgumentNullException>(() => (valid with { Remote = null! }).Validate());
        Assert.Throws<ArgumentNullException>(() => (valid with { Identity = null! }).Validate());
        Assert.Throws<ArgumentException>(() => (valid with { ExpectedRemoteFingerprint = " " }).Validate());
        Assert.Throws<ArgumentException>(() => (valid with { Remote = new DnsEndPoint("host.example", 1) }).Validate()); // QUIC 只认 IPEndPoint
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { Duration = TimeSpan.Zero }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { InputProbeInterval = TimeSpan.Zero }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { ConnectTimeout = TimeSpan.Zero }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { ConnectRetryDelay = TimeSpan.FromMilliseconds(-1) }).Validate());
        (valid with { InputProbeInterval = null }).Validate(); // null = 不探测,合法
    }

    [Fact]
    public void Result_FramesPerSecond_UsesTheMeasuredDuration_AndCompletionFollowsTheEndReason()
    {
        var ranOut = new HeadlessResult(new LatencyStats(1, 2, 3, 10), 60, TimeSpan.FromSeconds(2)) with
        {
            SessionEndReason = ViewSessionEndReasons.Cancelled,
        };

        Assert.Equal(30, ranOut.FramesPerSecond);
        Assert.True(ranOut.CompletedDuration); // 调用方在时长到了之后收场
        Assert.False((ranOut with { SessionEndReason = ViewSessionEndReasons.ConnectionClosed }).CompletedDuration);
        Assert.False(default(HeadlessResult).CompletedDuration); // 没有原因:不算跑满
        Assert.Equal(0, (ranOut with { Duration = TimeSpan.Zero }).FramesPerSecond); // 零时长不除零
        Assert.Equal(new LatencyStats(1, 2, 3, 10), ranOut.Latency); // 简报的三个成员逐字
        Assert.Equal(60, ranOut.FramesPresented);
        Assert.Equal(TimeSpan.FromSeconds(2), ranOut.Duration);
    }

    // ---------------------------------------------------------------- 会话:时长 / 帧 / 探测

    [Fact]
    public async Task RunsForTheRequestedDuration_CountsFrames_AndProbesInputUntilTheEnd()
    {
        var (clock, session) = StartStreaming(out var feed, out var streaming);
        var result = await HeadlessViewRunner.RunAsync(
            HeadlessHarness.Options(Short, TimeSpan.FromMilliseconds(20)),
            () => HeadlessHarness.CreateClient(new FlakyConnector(session), new ScriptedDecoder(), clock),
            during: null,
            CancellationToken.None);
        await StopStreamingAsync(feed, streaming);

        // Task.Delay 受系统定时器粒度影响,可能比要求的时长早不到一个粒度(Windows 默认 15.6 ms)触发;
        // 量到的会话时长只要求「没有提前收场」:不早于要求的时长减去这一余量
        Assert.True(
            result.Duration >= Short - TimerSlack,
            $"实际会话时长 {result.Duration.TotalMilliseconds:F0} ms,要求的 {Short.TotalMilliseconds} ms(允许早 {TimerSlack.TotalMilliseconds:0} ms)");
        Assert.Equal(ViewSessionEndReasons.Cancelled, result.SessionEndReason); // 没有故障、由调用方收场
        Assert.True(result.CompletedDuration);
        Assert.True(result.FramesPresented >= 5, $"仅呈现 {result.FramesPresented} 帧(假会话按 10 ms 供帧,{Short.TotalMilliseconds} ms 内应远多于 5)");
        Assert.Equal(result.FramesPresented, result.PresentSegment.Count); // 无窗:每个解出的帧记一段呈现段
        // 发送端域:相邻两帧一个间隔;收场那一瞬可能有「已收到、已计间隔、没来得及解出呈现」的一帧
        Assert.InRange(result.FrameIntervals.Count, result.FramesPresented - 1, result.FramesPresented);
        Assert.True(result.FramesPerSecond > 0);

        // 探测:时长内按间隔发出空批次;回执计入 RTT(收场瞬间在途的最后一批可能来不及计入,所以样本数 ≤ 发出数)
        Assert.True(session.SentInputs.Count >= 5, $"仅发出 {session.SentInputs.Count} 个探测批次");
        Assert.All(session.SentInputs, record => Assert.Empty(InputBatchEnvelope.Parse(record).Events));
        Assert.InRange(result.Latency.Count, 1, session.SentInputs.Count);
        Assert.True(result.Latency.P50Ms >= AutoAckViewSession.DefaultAckDelayMilliseconds, $"输入响应 RTT P50 = {result.Latency.P50Ms} ms,小于夹具的回执推进量");
        Assert.Equal(1, session.DisposeCount); // RunAsync 返回前会话已释放
    }

    [Fact]
    public async Task NoProbeInterval_SendsNoInput_AndRecordsNoRoundTrips()
    {
        var (clock, session) = StartStreaming(out var feed, out var streaming);
        var result = await HeadlessViewRunner.RunAsync(
            HeadlessHarness.Options(Short, probeInterval: null),
            () => HeadlessHarness.CreateClient(new FlakyConnector(session), new ScriptedDecoder(), clock),
            during: null,
            CancellationToken.None);
        await StopStreamingAsync(feed, streaming);

        Assert.Empty(session.SentInputs);
        Assert.Equal(0, result.Latency.Count);
        Assert.True(result.CompletedDuration);
    }

    [Fact]
    public async Task SequentialInputFromTheScript_RecordsOneExactRoundTripPerBatch()
    {
        // 脚本逐批发送并等上一批的回执计入后再发下一批:时钟只在这条路径上推进,每批 RTT 恰等于夹具的回执推进量(5 ms)
        var (clock, session) = StartStreaming(out var feed, out var streaming);
        var acknowledged = new List<(int Sent, int Acked)>();
        var result = await HeadlessViewRunner.RunAsync(
            HeadlessHarness.Options(TimeSpan.FromSeconds(20), probeInterval: null),
            () => HeadlessHarness.CreateClient(new FlakyConnector(session), new ScriptedDecoder(), clock),
            async (client, cancellationToken) =>
            {
                for (var round = 0; round < 3; round++)
                {
                    var scanCode = (ushort)(0x64 + round);
                    await client.SendInputAsync([new KeyScan(scanCode, up: false), new KeyScan(scanCode, up: true)], cancellationToken);
                    var sent = InputBatchEnvelope.Parse(session.SentInputs.Last());
                    while (client.Rtt.Snapshot().Count < round + 1)
                    {
                        await Task.Delay(5, cancellationToken);
                    }

                    acknowledged.Add((sent.Seq, sent.Events.Count));
                }

                session.EndSession("captureFailed"); // 脚本完成即收场,不必等满 20 秒
            },
            CancellationToken.None);
        await StopStreamingAsync(feed, streaming);

        Assert.Equal(new[] { (1, 2), (2, 2), (3, 2) }, acknowledged); // 批次序号从 1 起逐批递增;每次按键 = 按下 + 抬起
        Assert.Equal(new LatencyStats(5, 5, 5, 3), result.Latency);
        Assert.Equal("captureFailed", result.SessionEndReason);
        Assert.False(result.CompletedDuration);
    }

    // ---------------------------------------------------------------- 会话提前结束与脚本失败

    [Fact]
    public async Task RemoteEndsTheSessionEarly_ReportsTheReason_AndReturnsBeforeTheDuration()
    {
        var (clock, session) = StartStreaming(out var feed, out var streaming);
        var watch = Stopwatch.StartNew();
        var result = await NoiseTestSupport.Within(HeadlessViewRunner.RunAsync(
            HeadlessHarness.Options(TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(50)),
            () => HeadlessHarness.CreateClient(new FlakyConnector(session), new ScriptedDecoder(), clock),
            async (client, cancellationToken) =>
            {
                while (client.FramesPresented == 0)
                {
                    await Task.Delay(10, cancellationToken);
                }

                session.EndSession("captureFailed");
            },
            CancellationToken.None));
        await StopStreamingAsync(feed, streaming);

        Assert.Equal("captureFailed", result.SessionEndReason); // 远端原因原样交出
        Assert.False(result.CompletedDuration);
        Assert.True(result.FramesPresented >= 1);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"远端已结束会话,运行仍耗时 {watch.Elapsed.TotalSeconds:F1} s");
        Assert.True(result.Duration < TimeSpan.FromSeconds(10));
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task ScriptFailureWhileTheSessionIsAlive_FailsTheRun_AndReleasesTheSession()
    {
        var (clock, session) = StartStreaming(out var feed, out var streaming);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HeadlessViewRunner.RunAsync(
                HeadlessHarness.Options(Short, probeInterval: null),
                () => HeadlessHarness.CreateClient(new FlakyConnector(session), new ScriptedDecoder(), clock),
                (_, _) => throw new InvalidOperationException("脚本故障"),
                CancellationToken.None));
        await StopStreamingAsync(feed, streaming);

        Assert.Equal("脚本故障", exception.Message);
        Assert.Equal(1, session.DisposeCount);
    }

    // ---------------------------------------------------------------- 连接:有界重试

    [Fact]
    public async Task TransientConnectFailures_AreRetriedUntilTheDeadline()
    {
        var clock = MillisecondClock.Create();
        var session = HeadlessHarness.CreateSession(clock);
        var connector = new FlakyConnector(session);
        connector.FailNext(
            new QuicException(QuicError.TransportError, applicationErrorCode: null, "网络不可达"),
            new SocketException((int)SocketError.ConnectionRefused));
        var log = new RecordingLog();

        var result = await HeadlessViewRunner.RunAsync(
            HeadlessHarness.Options(Short, probeInterval: null, connectTimeout: TimeSpan.FromSeconds(5)) with { Log = log },
            () => HeadlessHarness.CreateClient(connector, new ScriptedDecoder(), clock, log),
            during: null,
            CancellationToken.None);

        Assert.Equal(3, connector.ConnectCount);
        Assert.True(result.CompletedDuration);
        Assert.Equal(2, log.WarnCount); // 每次失败各记一条重试告警
        Assert.Equal(0, log.ErrorCount);
    }

    [Fact]
    public async Task ConnectThatNeverSucceeds_TimesOutCarryingTheLastFailure()
    {
        var clock = MillisecondClock.Create();
        var session = HeadlessHarness.CreateSession(clock);
        var connector = new FlakyConnector(session);
        connector.FailNext(Enumerable.Range(0, 1000).Select(_ => new SocketException((int)SocketError.ConnectionRefused)).ToArray());
        var decoder = new ScriptedDecoder();
        var options = HeadlessHarness.Options(Short, probeInterval: null, connectTimeout: TimeSpan.FromMilliseconds(300)) with
        {
            ConnectRetryDelay = TimeSpan.FromMilliseconds(20),
        };

        var exception = await Assert.ThrowsAsync<TimeoutException>(() =>
            HeadlessViewRunner.RunAsync(
                options,
                () => HeadlessHarness.CreateClient(connector, decoder, clock),
                during: null,
                CancellationToken.None));

        Assert.IsType<SocketException>(exception.InnerException);
        Assert.Contains("13381", exception.Message, StringComparison.Ordinal); // 超时消息指出连的是谁
        Assert.True(connector.ConnectCount >= 2);
        Assert.Equal(0, session.DisposeCount); // 从未连上:会话没被建立,也就无从释放
        Assert.Equal(1, decoder.DisposeCount); // 但 ViewClient 自己的资源照常释放
    }

    [Fact]
    public async Task IdentityRejection_IsNotRetried()
    {
        var clock = MillisecondClock.Create();
        var session = HeadlessHarness.CreateSession(clock);
        var connector = new FlakyConnector(session);
        connector.FailNext(new IdentityRejectedException("对端以身份拒绝错误码关闭连接", "0123456789abcdef"));

        var exception = await Assert.ThrowsAsync<IdentityRejectedException>(() =>
            HeadlessViewRunner.RunAsync(
                HeadlessHarness.Options(Short, probeInterval: null, connectTimeout: TimeSpan.FromSeconds(5)),
                () => HeadlessHarness.CreateClient(connector, new ScriptedDecoder(), clock),
                during: null,
                CancellationToken.None));

        Assert.Equal("0123456789abcdef", exception.Fingerprint);
        Assert.Equal(1, connector.ConnectCount); // 指纹被拒是配置错误,重试无济于事
    }

    [Fact]
    public async Task CallerCancellation_DuringConnect_CancelsTheRun()
    {
        var clock = MillisecondClock.Create();
        var session = HeadlessHarness.CreateSession(clock);
        var connector = new FlakyConnector(session) { HoldUntilCancelled = true };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            HeadlessViewRunner.RunAsync(
                HeadlessHarness.Options(Short, probeInterval: null, connectTimeout: TimeSpan.FromSeconds(10)),
                () => HeadlessHarness.CreateClient(connector, new ScriptedDecoder(), clock),
                during: null,
                cancellation.Token));

        Assert.Equal(1, connector.ConnectCount);
    }

    [Fact]
    public async Task CallerCancellation_MidSession_WithoutAScript_CancelsTheRun_InsteadOfReportingAFullDuration()
    {
        // 命令行复测跑到一半按 Ctrl+C(没有输入脚本,与 HeadlessMode 同形):连接已建立、帧在流动,调用方取消——
        // ViewClient 的 RunAsync 在取消时同样正常返回、原因记 Cancelled,不得因此被当成「时长跑满」交出一份完整的测量
        var (clock, session) = StartStreaming(out var feed, out var streaming);
        var client = HeadlessHarness.CreateClient(new FlakyConnector(session), new ScriptedDecoder(), clock);
        using var cancellation = new CancellationTokenSource();
        var watch = Stopwatch.StartNew();
        var run = HeadlessViewRunner.RunAsync(
            HeadlessHarness.Options(TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(20)),
            () => client,
            during: null,
            cancellation.Token);

        while (client.FramesPresented < 3)
        {
            await Task.Delay(10);
        }

        cancellation.Cancel(); // 会话中途:已连接、已出帧

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        Assert.Equal(cancellation.Token, exception.CancellationToken); // 按调用方的令牌交出
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"调用方已取消,运行仍耗时 {watch.Elapsed.TotalSeconds:F1} s");
        Assert.Equal(1, session.DisposeCount); // 取消同样不留会话
        await StopStreamingAsync(feed, streaming);
    }

    [Fact]
    public async Task CallerCancellation_MidSession_WithAScript_IsReportedWithTheCallersToken()
    {
        // 带输入脚本时,调用方的取消经链接令牌先打断了脚本:交出的仍是调用方的取消,不是「脚本出错」
        var (clock, session) = StartStreaming(out var feed, out var streaming);
        using var cancellation = new CancellationTokenSource();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            HeadlessViewRunner.RunAsync(
                HeadlessHarness.Options(TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(20)),
                () => HeadlessHarness.CreateClient(new FlakyConnector(session), new ScriptedDecoder(), clock),
                async (client, token) =>
                {
                    while (client.FramesPresented < 3)
                    {
                        await Task.Delay(10, token);
                    }

                    cancellation.Cancel(); // 会话中途:已连接、已出帧
                },
                cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Equal(1, session.DisposeCount);
        await StopStreamingAsync(feed, streaming);
    }

    // ---------------------------------------------------------------- 夹具

    /// <summary>建一个按 10 ms 供帧的假会话(后台供帧;测试结束由 <see cref="StopStreamingAsync"/> 收尾)。</summary>
    private static (ManualMonotonicClock Clock, AutoAckViewSession Session) StartStreaming(
        out CancellationTokenSource feed,
        out Task streaming)
    {
        var clock = MillisecondClock.Create();
        var session = HeadlessHarness.CreateSession(clock);
        feed = new CancellationTokenSource();
        streaming = session.StreamFramesAsync(feed.Token);
        return (clock, session);
    }

    private static async Task StopStreamingAsync(CancellationTokenSource feed, Task streaming)
    {
        feed.Cancel();
        await streaming;
        feed.Dispose();
    }
}
