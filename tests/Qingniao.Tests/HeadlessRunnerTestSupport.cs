// HeadlessViewRunner(M2-T10)单元测试的夹具:自动回执的假会话、可脚本失败的连接器。全部走 ViewerCore 的内部缝
// (IViewSession / IViewSessionConnector / IVideoDecoder / MonotonicClock),不碰网络与真实解码器;
// 日志与可控时钟沿用 ViewerTestSupport / CaptureTestSupport 的现成件。
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading.Channels;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;
using Qingniao.Core.Input;
using Qingniao.Core.Transport;
using Qingniao.ViewerCore;

namespace Qingniao.Tests;

/// <summary>
/// 自动回执的假会话:每收到一个输入批次,先把可控时钟推进 <see cref="AckDelayMilliseconds"/> 再入队一条 <c>InputAck</c>。
/// 时钟只在这里推进——只要两次发送之间没有别的发送插进来,每个批次的输入响应 RTT 就恰好是这一段推进量(可手算)。
/// 帧与控制消息各走一条单读者通道(与 <see cref="ViewClient"/> 两条泵各占其一的约定一致)。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class AutoAckViewSession(ManualMonotonicClock clock, double ackDelayMilliseconds) : IViewSession
{
    /// <summary>默认的回执推进量(毫秒):输入响应 RTT 的期望值。</summary>
    public const double DefaultAckDelayMilliseconds = 5;

    private readonly Channel<(FrameHeader Header, byte[] Payload)> _frames = Channel.CreateUnbounded<(FrameHeader, byte[])>(
        new UnboundedChannelOptions { SingleReader = true });

    private readonly Channel<ControlMessage> _controls = Channel.CreateUnbounded<ControlMessage>(
        new UnboundedChannelOptions { SingleReader = true });

    private int _disposeCount;

    public AutoAckViewSession(ManualMonotonicClock clock)
        : this(clock, DefaultAckDelayMilliseconds)
    {
    }

    public string RemoteFingerprint => ViewerTestSupport.RemoteFingerprint;

    /// <summary>已收到的输入批次(QUIC 输入流上的原始字节),按到达序。</summary>
    public ConcurrentQueue<byte[]> SentInputs { get; } = new();

    /// <summary>已回执的批次序号,按回执序。</summary>
    public ConcurrentQueue<ushort> AckedSequences { get; } = new();

    /// <summary>DisposeAsync 被调用的次数。</summary>
    public int DisposeCount => Volatile.Read(ref _disposeCount);

    /// <summary>入队一帧(载荷为单字节帧标识)。</summary>
    public void EnqueueFrame(ulong frameId, long captureTimestampTicks, bool keyFrame = false) =>
        _frames.Writer.TryWrite((
            new FrameHeader
            {
                FrameId = frameId,
                CaptureTimestampTicks = captureTimestampTicks,
                Flags = keyFrame ? FrameHeader.FlagKeyFrame : (byte)0,
            },
            [(byte)frameId]));

    /// <summary>按约 10 ms 的节奏持续供帧(发送端域时间戳同步前进),直到 <paramref name="cancellationToken"/> 取消。</summary>
    public async Task StreamFramesAsync(CancellationToken cancellationToken)
    {
        ulong frameId = 0;
        long captureTicks = 1_000_000;
        try
        {
            while (true)
            {
                EnqueueFrame(frameId, captureTicks, keyFrame: frameId == 0);
                frameId++;
                captureTicks += 100_000; // 10 ms(10 MHz 刻度)
                await Task.Delay(10, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 测试结束:停止供帧
        }
    }

    /// <summary>入队服务发来的会话结束消息(远端原因原样)。</summary>
    public void EndSession(string reason) =>
        _controls.Writer.TryWrite(new ControlMessage { Type = "SessionEnded", Body = JsonSerializer.SerializeToElement(new { reason }) });

    /// <summary>结束帧与控制通道(不带异常 = 干净关闭)。</summary>
    public void Close(Exception? error = null)
    {
        _frames.Writer.TryComplete(error);
        _controls.Writer.TryComplete(error);
    }

    public Task<(FrameHeader Header, byte[] Payload)> ReceiveVideoFrameAsync(CancellationToken cancellationToken) =>
        _frames.Reader.ReadAsync(cancellationToken).AsTask();

    public Task SendInputAsync(ReadOnlyMemory<byte> inputBatch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SentInputs.Enqueue(inputBatch.ToArray());
        var batch = InputBatchEnvelope.Parse(inputBatch);
        clock.AdvanceMilliseconds(ackDelayMilliseconds); // 回执到达时刻(查看端时钟):每个批次推进一次
        AckedSequences.Enqueue(batch.Seq);
        _controls.Writer.TryWrite(new ControlMessage
        {
            Type = "InputAck",
            Body = JsonSerializer.SerializeToElement(new { seq = batch.Seq, tick = batch.Tick }),
        });
        return Task.CompletedTask;
    }

    public Task<ControlMessage> ReceiveControlAsync(CancellationToken cancellationToken) =>
        _controls.Reader.ReadAsync(cancellationToken).AsTask();

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCount);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// 可脚本失败的假连接器:按脚本先抛出给定的异常,脚本耗尽后交出预配置的会话;
/// <see cref="HoldUntilCancelled"/> 为 true 时挂起到令牌取消(模拟一直连不上的对端)。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FlakyConnector(IViewSession session) : IViewSessionConnector
{
    private readonly Queue<Exception> _failures = new();

    /// <summary>连接请求挂起到取消(不响应)。</summary>
    public bool HoldUntilCancelled { get; set; }

    /// <summary>ConnectAsync 被调用的次数。</summary>
    public int ConnectCount => Volatile.Read(ref _connectCount);

    private int _connectCount;

    /// <summary>让接下来的若干次连接分别以给定异常失败。</summary>
    public void FailNext(params Exception[] exceptions)
    {
        lock (_failures)
        {
            foreach (var exception in exceptions)
            {
                _failures.Enqueue(exception);
            }
        }
    }

    public async Task<IViewSession> ConnectAsync(
        EndPoint remote,
        NodeIdentity identity,
        string expectedRemoteFingerprint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        Interlocked.Increment(ref _connectCount);
        if (HoldUntilCancelled)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        Exception? next;
        lock (_failures)
        {
            next = _failures.Count > 0 ? _failures.Dequeue() : null;
        }

        if (next is not null)
        {
            throw next;
        }

        return session;
    }

    /// <summary>校验模式形(M3A-T9):精确钉扎按期望指纹走既有脚本,免预置回调以 null 记录(本假件不做钉扎裁决)。</summary>
    public Task<IViewSession> ConnectAsync(
        EndPoint remote,
        NodeIdentity identity,
        NoiseInitiatorOptions initiator,
        CancellationToken cancellationToken) =>
        ConnectAsync(remote, identity, initiator.ExpectedFingerprint!, cancellationToken);
}

/// <summary>HeadlessViewRunner 测试的装配。</summary>
[SupportedOSPlatform("windows")]
internal static class HeadlessHarness
{
    /// <summary>固定回执延迟 5 ms 的毫秒时钟会话。</summary>
    public static AutoAckViewSession CreateSession(ManualMonotonicClock clock) => new(clock, AutoAckViewSession.DefaultAckDelayMilliseconds);

    /// <summary>用假会话与脚本化解码器装配无窗 ViewClient(连接器可换成会失败的)。</summary>
    public static ViewClient CreateClient(
        IViewSessionConnector connector,
        ScriptedDecoder decoder,
        ManualMonotonicClock clock,
        RecordingLog? log = null) =>
        new(new ViewClientParts(
            connector,
            decoder,
            Presenter: null,
            clock,
            log ?? new RecordingLog(),
            ViewerTestSupport.GapTimeout,
            FrameReorderBuffer.DefaultCapacity,
            OwnedGraphics: null));

    /// <summary>默认选项:回环端点、新身份、假指纹、指定时长与探测间隔,连接重试间隔取零(测试不靠睡眠)。</summary>
    public static ViewerOptions Options(TimeSpan duration, TimeSpan? probeInterval, TimeSpan? connectTimeout = null) => new()
    {
        Remote = ViewerTestSupport.Remote,
        Identity = NoiseTestSupport.NewIdentity(),
        ExpectedRemoteFingerprint = ViewerTestSupport.RemoteFingerprint,
        Duration = duration,
        InputProbeInterval = probeInterval,
        ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(2),
        ConnectRetryDelay = TimeSpan.Zero,
    };
}
