// 主控端(M2-T9)单元测试的共用夹具:可控单调时钟、假会话 / 假连接器、脚本化解码器、记录型呈现器与有界等待。
// 假件全部走 ViewerCore 的内部缝(IViewSession / IVideoDecoder / IFramePresenter / MonotonicClock),不碰网络与真实解码器。
// 与 ViewerCoreTests / ViewClientTests / DecoderTests 共用;日志用 CaptureTestSupport 的 RecordingLog。
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading.Channels;
using Qingniao.Core.Crypto;
using Qingniao.Core.Encode;
using Qingniao.Core.Identity;
using Qingniao.Core.Transport;
using Qingniao.LinkManager;
using Qingniao.ViewerCore;
using Qingniao.ViewerCore.Present;
using Qingniao.ViewerCore.Timing;
using Vortice.Direct3D11;

namespace Qingniao.Tests;

/// <summary>
/// 可控的单调时钟:刻度频率由构造给定,读数由测试显式设置 / 推进(线程安全)。
/// 只在查看端域内使用(M2-G:查看端自己的时钟),与被测代码约定一致。
/// </summary>
internal sealed class ManualMonotonicClock(long ticksPerSecond) : MonotonicClock(ticksPerSecond)
{
    private long _now;

    public override long Timestamp() => Interlocked.Read(ref _now);

    /// <summary>直接设置当前读数。</summary>
    public void Set(long timestamp) => Interlocked.Exchange(ref _now, timestamp);

    /// <summary>推进若干刻度。</summary>
    public void Advance(long ticks) => Interlocked.Add(ref _now, ticks);

    /// <summary>按毫秒推进(按本时钟的刻度频率换算;毫秒时钟下即原值)。</summary>
    public void AdvanceMilliseconds(double milliseconds) => Interlocked.Add(ref _now, (long)(milliseconds * TicksPerSecond / 1000));
}

/// <summary>毫秒时钟的刻度频率:读数即毫秒数,断言里不需要任何换算。</summary>
internal static class MillisecondClock
{
    public const long TicksPerSecond = 1000;

    /// <summary>新建一个读数为 0 的毫秒时钟。</summary>
    public static ManualMonotonicClock Create() => new(TicksPerSecond);
}

/// <summary>
/// 假的已认证会话(<see cref="IViewSession"/>):帧与控制消息各走一条无界通道,按脚本入队 / 关闭;
/// 输入批次逐条记录供断言载荷。通道关闭(带或不带异常)模拟连接结束。
/// </summary>
internal sealed class FakeViewSession : IViewSession
{
    private readonly Channel<(FrameHeader Header, byte[] Payload)> _frames = Channel.CreateUnbounded<(FrameHeader, byte[])>();

    private readonly Channel<ControlMessage> _controls = Channel.CreateUnbounded<ControlMessage>();

    private int _disposeCount;

    /// <summary>对端指纹(与真实载体同形的小写 16 位十六进制)。</summary>
    public string RemoteFingerprint => "0123456789abcdef";

    /// <summary>已发出的输入批次记录(QUIC 输入流上的原始字节),按发送序。</summary>
    public ConcurrentQueue<byte[]> SentInputs { get; } = new();

    /// <summary>DisposeAsync 被调用的次数。</summary>
    public int DisposeCount => Volatile.Read(ref _disposeCount);

    /// <summary>入队一帧(帧标识、采集时间戳、是否关键帧;载荷默认为单字节帧标识)。</summary>
    public void EnqueueFrame(ulong frameId, long captureTimestampTicks, bool keyFrame = false, byte[]? payload = null) =>
        _frames.Writer.TryWrite((
            new FrameHeader
            {
                FrameId = frameId,
                CaptureTimestampTicks = captureTimestampTicks,
                Flags = keyFrame ? FrameHeader.FlagKeyFrame : (byte)0,
            },
            payload ?? [(byte)frameId]));

    /// <summary>入队一条控制消息。</summary>
    public void SendControl(ControlMessage message) => _controls.Writer.TryWrite(message);

    /// <summary>入队一条输入回执(形状同 T7 §5 / T8:<c>{"Type":"InputAck","Body":{"seq":…,"tick":…}}</c>)。</summary>
    public void SendInputAck(ushort seq, long tick = 1) =>
        SendControl(new ControlMessage
        {
            Type = "InputAck",
            Body = JsonSerializer.SerializeToElement(new { seq, tick }),
        });

    /// <summary>入队服务发来的会话结束消息。</summary>
    public void SendSessionEnded(string reason) =>
        SendControl(new ControlMessage { Type = "SessionEnded", Body = JsonSerializer.SerializeToElement(new { reason }) });

    /// <summary>入队信任询问(T7 §5 的形状)。</summary>
    public void SendTrustPrompt(string displayName, int timeoutSeconds) =>
        SendControl(new ControlMessage
        {
            Type = "TrustPrompt",
            Body = JsonSerializer.SerializeToElement(new { displayName, timeoutSeconds }),
        });

    /// <summary>结束帧通道(不带异常 = 干净关闭;带异常 = 连接故障)。</summary>
    public void CloseVideo(Exception? error = null) => _frames.Writer.TryComplete(error);

    /// <summary>结束控制通道(不带异常 = 干净关闭;带异常 = 连接故障)。</summary>
    public void CloseControl(Exception? error = null) => _controls.Writer.TryComplete(error);

    public Task<(FrameHeader Header, byte[] Payload)> ReceiveVideoFrameAsync(CancellationToken cancellationToken) =>
        _frames.Reader.ReadAsync(cancellationToken).AsTask();

    public Task SendInputAsync(ReadOnlyMemory<byte> inputBatch, CancellationToken cancellationToken)
    {
        SentInputs.Enqueue(inputBatch.ToArray());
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

/// <summary>假的会话连接器:总是交出预先配好的假会话,并记下连接参数。</summary>
internal sealed class FakeSessionConnector(FakeViewSession session) : IViewSessionConnector
{
    private int _connectCount;

    /// <summary>最近一次连接请求的远端点。</summary>
    public EndPoint? Remote { get; private set; }

    /// <summary>最近一次连接请求的期望指纹。</summary>
    public string? ExpectedFingerprint { get; private set; }

    /// <summary>ConnectAsync 被调用的次数。</summary>
    public int ConnectCount => Volatile.Read(ref _connectCount);

    public Task<IViewSession> ConnectAsync(
        EndPoint remote,
        NodeIdentity identity,
        string expectedRemoteFingerprint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        Remote = remote;
        ExpectedFingerprint = expectedRemoteFingerprint;
        Interlocked.Increment(ref _connectCount);
        return Task.FromResult<IViewSession>(session);
    }

    /// <summary>校验模式形(M3A-T9):精确钉扎记下期望指纹,免预置回调记为 null(本假件不做钉扎裁决)。</summary>
    public Task<IViewSession> ConnectAsync(
        EndPoint remote,
        NodeIdentity identity,
        NoiseInitiatorOptions initiator,
        CancellationToken cancellationToken) =>
        ConnectAsync(remote, identity, initiator.ExpectedFingerprint!, cancellationToken);
}

/// <summary>
/// 脚本化解码器(<see cref="IVideoDecoder"/>):记录每次输入,按脚本产出帧(默认:每输入一帧产出一幅 32x32 的 WARP NV12 纹理),
/// 可挂接钩子在解码时推进时钟 / 抛异常,用于验证查看端呈现段的计量与失败路径。不是真实的 H.264 解码。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ScriptedDecoder : IVideoDecoder
{
    private int _disposeCount;

    /// <summary>每次 DecodeAsync 被调用时先执行(可推进时钟、注入异常)。</summary>
    public Action<EncodedFrame>? OnDecode { get; set; }

    /// <summary>产帧函数(参数为输入帧);返回 null = 本帧暂无输出。默认每输入产出一帧。</summary>
    public Func<EncodedFrame, DecodedFrame?> Produce { get; set; } = frame => CreateFrame(frame);

    /// <summary>收到的输入帧,按调用序。</summary>
    public ConcurrentQueue<EncodedFrame> Seen { get; } = new();

    /// <summary>DisposeAsync 被调用的次数。</summary>
    public int DisposeCount => Volatile.Read(ref _disposeCount);

    /// <summary>产出过的解码帧,按产出序。</summary>
    public ConcurrentQueue<DecodedFrame> Produced { get; } = new();

    /// <summary>产出过的解码帧快照。</summary>
    public DecodedFrame[] ProducedFrames => Produced.ToArray();

    /// <summary>新建一幅解码帧(32x32 或指定边长的 WARP NV12 纹理),元数据取自 <paramref name="source"/>。</summary>
    public static DecodedFrame CreateFrame(EncodedFrame source, int size = 32) =>
        new(
            EncoderTestGpu.CreateNv12Texture(EncoderTestGpu.WarpDevice, size, size, (int)(source.CaptureTimestampTicks & 0x7F)),
            size,
            size,
            source.CaptureTimestampTicks,
            arraySlice: 0,
            isKeyFrame: source.KeyFrame);

    public async ValueTask<DecodedFrame?> DecodeAsync(EncodedFrame frame, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Seen.Enqueue(frame);
        OnDecode?.Invoke(frame);
        await Task.Yield();
        var produced = Produce(frame);
        if (produced is not null)
        {
            Produced.Enqueue(produced);
        }

        return produced;
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCount);
        return ValueTask.CompletedTask;
    }
}

/// <summary>一幅已呈现帧的记录(呈现器视角)。</summary>
internal readonly record struct PresentedFrame(
    int Width, int Height, long CaptureTimestampTicks, bool KeyFrame, int ArraySlice, bool WasDisposedOnEntry);

/// <summary>
/// 记录型呈现器(<see cref="IFramePresenter"/>):记下每次 EnsureSize 与每幅帧的元数据,
/// Present 取走帧所有权后立即释放(与真实呈现器同契约),并记录进入时帧尚未被释放。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FakePresenter : IFramePresenter
{
    private readonly object _gate = new();

    private long _presentedCount;

    private int _disposeCount;

    /// <summary>每次 Present 时执行(可推进时钟)。</summary>
    public Action<DecodedFrame>? OnPresent { get; set; }

    /// <summary>EnsureSize 收到的尺寸,按调用序。</summary>
    public List<(int Width, int Height)> Sizes { get; } = [];

    /// <summary>每幅已呈现帧的元数据,按呈现序。</summary>
    public List<PresentedFrame> Frames { get; } = [];

    /// <summary>已呈现的帧数。</summary>
    public long PresentedCount => Interlocked.Read(ref _presentedCount);

    /// <summary>Dispose 被调用的次数。</summary>
    public int DisposeCount => Volatile.Read(ref _disposeCount);

    public void EnsureSize(int width, int height)
    {
        lock (_gate)
        {
            Sizes.Add((width, height));
        }
    }

    public void Present(DecodedFrame frame)
    {
        PresentedFrame record;
        lock (_gate)
        {
            record = new PresentedFrame(
                frame.Width, frame.Height, frame.CaptureTimestampTicks, frame.KeyFrame, frame.ArraySlice, frame.IsDisposed);
            Frames.Add(record);
        }

        try
        {
            OnPresent?.Invoke(frame);
        }
        finally
        {
            frame.Dispose(); // 与真实呈现器同契约:抛出也释放
        }

        Interlocked.Increment(ref _presentedCount);
    }

    public void Dispose() => Interlocked.Increment(ref _disposeCount);
}

/// <summary>主控端测试的装配与等待。</summary>
[SupportedOSPlatform("windows")]
internal static class ViewerTestSupport
{
    /// <summary>条件等待的轮询间隔。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);

    /// <summary>重排缓冲的缺口超时(与生产默认值相同;假时钟下由测试显式推进)。</summary>
    public static readonly TimeSpan GapTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>测试用的远端点与指纹(假连接器不看它们,真实连接器才用)。</summary>
    public static readonly IPEndPoint Remote = new(System.Net.IPAddress.Loopback, 13381);

    public const string RemoteFingerprint = "0123456789abcdef";

    /// <summary>用假件装配一个 ViewClient(无呈现器 = 无窗模式)。</summary>
    public static ViewClient CreateHeadlessClient(
        FakeViewSession session,
        ScriptedDecoder decoder,
        ManualMonotonicClock clock,
        RecordingLog? log = null,
        TimeSpan? gapTimeout = null,
        int reorderCapacity = FrameReorderBuffer.DefaultCapacity) =>
        new(new ViewClientParts(
            new FakeSessionConnector(session),
            decoder,
            Presenter: null,
            clock,
            log ?? new RecordingLog(),
            gapTimeout ?? GapTimeout,
            reorderCapacity,
            OwnedGraphics: null));

    /// <summary>用假件装配一个带呈现器的 ViewClient。</summary>
    public static ViewClient CreateWindowedClient(
        FakeViewSession session,
        ScriptedDecoder decoder,
        IFramePresenter presenter,
        ManualMonotonicClock clock,
        RecordingLog? log = null,
        TimeSpan? gapTimeout = null,
        int reorderCapacity = FrameReorderBuffer.DefaultCapacity) =>
        new(new ViewClientParts(
            new FakeSessionConnector(session),
            decoder,
            presenter,
            clock,
            log ?? new RecordingLog(),
            gapTimeout ?? GapTimeout,
            reorderCapacity,
            OwnedGraphics: null));

    /// <summary>有界地等待条件成立;超时抛出带上下文的异常,不让回归挂死。</summary>
    public static async Task UntilAsync(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var limit = timeout ?? NoiseTestSupport.TestTimeout;
        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(started) > limit)
            {
                throw new TimeoutException($"等待超时:{what}");
            }

            await Task.Delay(PollInterval);
        }
    }
}

/// <summary>
/// 重连测试专用的虚拟时钟(T15):在 FakeTimeProvider 形态上加「在途定时器」可见性(<see cref="HasPendingTimers"/>)。
/// 重拨循环跑在线程池续体上——先等「退避定时器已挂起」再推进时间,消除「宿主续体还没挂表、测试已把时间推过格子」
/// 的调度竞态(挂表晚于推进时,下一格要到再下一次推进才到期,循环即假死)。
/// </summary>
internal sealed class SupervisedClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ParkedTimer> _timers = [];
    private DateTimeOffset _utcNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>是否存在尚未触发的定时器(循环已停在退避等待里,此刻推进时间必到期)。</summary>
    public bool HasPendingTimers
    {
        get { lock (_gate) { return _timers.Count > 0; } }
    }

    public override DateTimeOffset GetUtcNow() => _utcNow;

    /// <summary>推进虚拟时间,并按注册顺序同步触发所有到期定时器(一次性:触发即移除)。</summary>
    public void Advance(TimeSpan delta)
    {
        ParkedTimer[] due;
        lock (_gate)
        {
            _utcNow += delta;
            due = _timers.Where(timer => timer.DueTime <= _utcNow).ToArray();
        }

        foreach (var timer in due)
        {
            timer.Fire(_utcNow);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ParkedTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private void Add(ParkedTimer timer)
    {
        lock (_gate)
        {
            _timers.Add(timer);
        }
    }

    private void Remove(ParkedTimer timer)
    {
        lock (_gate)
        {
            _timers.Remove(timer);
        }
    }

    /// <summary>虚拟定时器:到期的判定由 <see cref="SupervisedClock.Advance"/> 驱动(单发:触发后自动移除)。</summary>
    private sealed class ParkedTimer(SupervisedClock owner, TimerCallback? callback, object? state) : ITimer
    {
        private readonly object _gate = new();
        private DateTimeOffset _dueTime;
        private bool _disposed;

        public DateTimeOffset DueTime
        {
            get { lock (_gate) { return _dueTime; } }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    owner.Remove(this);
                    return true;
                }

                _dueTime = owner.GetUtcNow() + dueTime;
                owner.Add(this);
                return true;
            }
        }

        internal void Fire(DateTimeOffset now)
        {
            bool fire;
            lock (_gate)
            {
                fire = !_disposed && now >= _dueTime;
                if (fire)
                {
                    owner.Remove(this);
                }
            }

            if (fire)
            {
                callback?.Invoke(state);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
            }

            owner.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>逐候选拨号假件(T15):按脚本交出 / 抛出,记录每次调用的候选、单候选预算与发起方校验模式供断言;
/// 脚本耗尽后的多余拨号即测试失败(防叠发 / 防多余重试的显式守卫)。</summary>
internal sealed class CandidateScriptedDialer
{
    private readonly object _gate = new();
    private readonly Queue<Func<NoiseInitiatorOptions, CancellationToken, Task<ViewClient>>> _script = [];

    public List<(EndpointCandidate Candidate, TimeSpan Budget, NoiseInitiatorOptions Initiator)> Calls { get; } = [];

    public void Enqueue(Func<NoiseInitiatorOptions, CancellationToken, Task<ViewClient>> step)
    {
        lock (_gate)
        {
            _script.Enqueue(step);
        }
    }

    public CandidateDialAsync Dial => (candidate, identity, initiator, budget, cancellationToken) =>
    {
        Func<NoiseInitiatorOptions, CancellationToken, Task<ViewClient>> step;
        lock (_gate)
        {
            Calls.Add((candidate, budget, initiator));
            Assert.True(_script.Count > 0, $"拨号脚本耗尽:候选 {candidate.EndPoint} 不应有第 {Calls.Count} 次拨号。");
            step = _script.Dequeue();
        }

        return step(initiator, cancellationToken);
    };
}

/// <summary>假发现器(T15):Fire 在调用线程上同步触发 PeerFound,与真库语义一致(与 DeviceDirectoryTests 同法)。</summary>
internal sealed class FakePeerDiscovery : IMdnsDiscovery
{
    public event EventHandler<PeerDiscovered>? PeerFound;

    public void Fire(PeerDiscovered discovered) => PeerFound?.Invoke(this, discovered);

    public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task StopAsync() => Task.CompletedTask;
}
