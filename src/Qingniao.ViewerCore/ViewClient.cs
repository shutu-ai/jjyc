using System.Net;
using System.Runtime.Versioning;
using Qingniao.Core.Crypto;
using Qingniao.Core.Encode;
using Qingniao.Core.Identity;
using Qingniao.Core.Input;
using Qingniao.Core.Logging;
using Qingniao.Core.Transport;
using Qingniao.ViewerCore.Decode;
using Qingniao.ViewerCore.Present;
using Qingniao.ViewerCore.Timing;
using Vortice.Direct3D11;

namespace Qingniao.ViewerCore;

/// <summary>一帧已呈现(送交呈现器 / 无窗模式下解出即释放)。在帧泵线程上引发。</summary>
/// <param name="FrameId">帧标识(发送端单调递增,按序)。</param>
/// <param name="KeyFrame">是否关键帧。</param>
/// <param name="Width">画面宽度(像素)。</param>
/// <param name="Height">画面高度(像素)。</param>
/// <param name="DecodePresent">查看端呈现段:这一帧从开始解码到呈现返回的时长(查看端时钟,M2-L 的"查看端呈现段")。</param>
public sealed record FramePresentedEventArgs(ulong FrameId, bool KeyFrame, int Width, int Height, TimeSpan DecodePresent);

/// <summary>被控端正在向它的本机用户询问是否信任本查看端(T7 的 <c>TrustPrompt</c>):界面宜显示"等待对方批准"。在控制泵线程上引发。</summary>
/// <param name="DisplayName">对端给本查看端起的显示名。</param>
/// <param name="Timeout">询问的超时。</param>
public sealed record TrustPromptEventArgs(string DisplayName, TimeSpan Timeout);

/// <summary>查看端会话结束。在接收循环收场时引发(取消 / 连接关闭 / 远端告知 / 解码或呈现失败)。</summary>
public sealed class ViewSessionEndedEventArgs : EventArgs
{
    /// <summary>创建会话结束事件参数。</summary>
    public ViewSessionEndedEventArgs(string reason, ViewSessionEndOrigin origin, Exception? error, long framesPresented)
    {
        Reason = reason;
        Origin = origin;
        Error = error;
        FramesPresented = framesPresented;
    }

    /// <summary>结束原因:远端给出的原因原样透传(如 <c>resized</c>、<c>denied</c>),本端判定的见 <see cref="ViewSessionEndReasons"/>。</summary>
    public string Reason { get; }

    /// <summary>原因的来源。</summary>
    public ViewSessionEndOrigin Origin { get; }

    /// <summary>导致结束的异常(取消与远端告知为 null)。</summary>
    public Exception? Error { get; }

    /// <summary>会话期间已呈现的帧数。</summary>
    public long FramesPresented { get; }
}

/// <summary>ViewClient 的装配件(内部缝):生产由公共构造填真实件,测试注入假件。</summary>
/// <param name="Connector">会话连接缝。</param>
/// <param name="Decoder">解码器(随 ViewClient 释放)。</param>
/// <param name="Presenter">呈现器(随 ViewClient 释放);null = 无窗模式,解出的帧计数后即释放。</param>
/// <param name="Clock">查看端单调时钟(M2-G:查看端域一切时间差都在它上面求)。</param>
/// <param name="Log">日志。</param>
/// <param name="GapTimeout">重排缓冲的缺口超时。</param>
/// <param name="ReorderCapacity">重排缓冲容量。</param>
/// <param name="OwnedGraphics">ViewClient 自有、随之释放的图形对象(设备);测试 / 借用设备时为 null。</param>
internal sealed record ViewClientParts(
    IViewSessionConnector Connector,
    IVideoDecoder Decoder,
    IFramePresenter? Presenter,
    MonotonicClock Clock,
    ILog Log,
    TimeSpan GapTimeout,
    int ReorderCapacity,
    IDisposable? OwnedGraphics);

/// <summary>
/// 查看客户端(M2-T9):连接被控端 → 接收帧 → 按 FrameId 重排 → 解码(NV12 纹理)→ 呈现,并在查看端计量延迟(M2-G / M2-L)。
/// <para><b>用法</b>:<see cref="ConnectAsync"/> 一次,随后 <see cref="RunAsync"/>(接收循环,直到取消、连接关闭或远端结束会话);
/// 输入随时经 <see cref="SendInputAsync"/> 发送。一个 ViewClient 只承载<b>一次会话</b>(M2:一会话一连接,新会话的首帧即关键帧,
/// 没有中途请求关键帧的机制)——重连请新建。</para>
/// <para><b>重排</b>:T4 载体按帧流完成序交付,T7 实测相邻帧后发先至;<see cref="FrameReorderBuffer"/> 按 FrameId 归位后才喂解码器,
/// 有界且不会卡死泵(缺口超时 / 溢出即重新同步)。</para>
/// <para><b>计量</b>(M2-G,不做任何跨机 tick 求差):<see cref="Rtt"/> 在查看端时钟上计输入响应 RTT(发出 → InputAck 回执)与网络 RTT
/// (M2 的协议没有 ping,数字留空);<see cref="Jitter"/> 只在发送端域内对 captureTicks 求差(帧间隔与抖动);
/// <see cref="PresentSegmentSnapshot"/> 是查看端时钟上的呈现段(开始解码 → 呈现返回)。M2 只测得并记录 P50 / P95 / P99,不设阈值(M2-L)。</para>
/// <para><b>线程</b>:两条泵跑在线程池上;事件在泵线程引发(界面须自行切回 UI 线程);<see cref="SendInputAsync"/> 可从任意线程调用。
/// 循环里的任何会话级失败都不向调用方抛:<see cref="RunAsync"/> 正常返回,原因与异常经 <see cref="SessionEnded"/> 事件与
/// <see cref="SessionEndReason"/> 交出。日志不含屏幕内容与按键内容(硬约束 #3)。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ViewClient : IAsyncDisposable
{
    /// <summary>日志组件名。</summary>
    public const string ComponentName = "viewer";

    private const int StateIdle = 0;
    private const int StateRunning = 1;

    private static readonly TimeSpan DisposeGrace = TimeSpan.FromSeconds(10);

    private readonly IViewSessionConnector _connector;
    private readonly IVideoDecoder _decoder;
    private readonly IFramePresenter? _presenter;
    private readonly MonotonicClock _clock;
    private readonly ILog _log;
    private readonly TimeSpan _gapTimeout;
    private readonly int _reorderCapacity;
    private readonly IDisposable? _ownedGraphics;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _endGate = new();
    private readonly LatencyWindow _presentSegment = new(LatencyWindow.DefaultCapacity);

    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private IViewSession? _session;
    private string? _endReason;
    private Exception? _endError;
    private ViewSessionEndOrigin _endOrigin;
    private int _runState;
    private int _nextInputSequence;
    private int _disposed;

    /// <summary>用给定的装配件创建(内部缝:测试注入假件,或宿主自带解码器 / 呈现器)。</summary>
    internal ViewClient(ViewClientParts parts)
    {
        ArgumentNullException.ThrowIfNull(parts.Connector);
        ArgumentNullException.ThrowIfNull(parts.Decoder);
        ArgumentNullException.ThrowIfNull(parts.Clock);
        ArgumentNullException.ThrowIfNull(parts.Log);
        _connector = parts.Connector;
        _decoder = parts.Decoder;
        _presenter = parts.Presenter;
        _clock = parts.Clock;
        _log = parts.Log;
        _gapTimeout = parts.GapTimeout;
        _reorderCapacity = parts.ReorderCapacity;
        _ownedGraphics = parts.OwnedGraphics;
        Rtt = new RttMeter(_clock);
        Jitter = new JitterMeter();
    }

    /// <summary>创建无窗的查看客户端(供命令行 / 端到端测试无界面运行):解码照常,解出的帧计数后即释放,不呈现。</summary>
    public ViewClient()
        : this(IntPtr.Zero)
    {
    }

    /// <summary>
    /// 创建查看客户端:自建 D3D11 设备(解码器与呈现器共用),<paramref name="windowHandle"/> 非 0 时创建呈现器。
    /// 没有视频能力的设备(仅软件渲染)上呈现器不可用,抛 <see cref="NotSupportedException"/>(解码器仍可软件解码)。
    /// </summary>
    /// <param name="windowHandle">渲染区的窗口句柄(WPF 的 HwndHost);0 = 无窗。</param>
    /// <param name="log">日志;null 时用 <see cref="Log.ForComponent"/>(组件名 <see cref="ComponentName"/>)。</param>
    public ViewClient(IntPtr windowHandle, ILog? log = null)
        : this(CreateParts(windowHandle, log))
    {
    }

    private static ViewClientParts CreateParts(IntPtr windowHandle, ILog? log)
    {
        var componentLog = log ?? Log.ForComponent(ComponentName);
        var device = ViewerGraphicsDevice.Create(componentLog);
        try
        {
            var presenter = windowHandle == IntPtr.Zero ? null : new SwapchainPresenter(windowHandle, device, componentLog);
            try
            {
                return new ViewClientParts(
                    new QuicViewSessionConnector(),
                    new MediaFoundationH264Decoder(device, componentLog),
                    presenter,
                    MonotonicClock.System,
                    componentLog,
                    FrameReorderBuffer.DefaultGapTimeout,
                    FrameReorderBuffer.DefaultCapacity,
                    OwnedGraphics: device);
            }
            catch
            {
                presenter?.Dispose(); // 解码器建不出来:已建好的呈现器一并回收
                throw;
            }
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    /// <summary>输入响应 RTT 与网络 RTT 的计量(查看端时钟)。</summary>
    public RttMeter Rtt { get; }

    /// <summary>发送端域帧间隔与抖动的计量。</summary>
    public JitterMeter Jitter { get; }

    /// <summary>呈现器;无窗模式为 null(宿主用它的 EnsureSize 跟随渲染区尺寸)。</summary>
    public IFramePresenter? Presenter => _presenter;

    /// <summary>已认证的被控端指纹;未连接 / 会话已收场为 null。</summary>
    public string? RemoteFingerprint => Volatile.Read(ref _session)?.RemoteFingerprint;

    /// <summary>是否已连接且会话尚未收场。</summary>
    public bool IsConnected => Volatile.Read(ref _session) is not null;

    /// <summary>已解出的帧数。</summary>
    public long FramesDecoded => Interlocked.Read(ref _framesDecoded);

    /// <summary>已呈现的帧数(无窗模式 = 解出并释放的帧数)。</summary>
    public long FramesPresented => Interlocked.Read(ref _framesPresented);

    /// <summary>重排时丢弃的帧数(重复 / 陈旧 / 等不到起点的缓冲帧)。</summary>
    public long FramesDropped => Interlocked.Read(ref _framesDropped);

    /// <summary>收到的帧载荷字节数。</summary>
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);

    /// <summary>已发出的输入批次数。</summary>
    public long InputsSent => Interlocked.Read(ref _inputsSent);

    /// <summary>会话结束的原因;运行中为 null。</summary>
    public string? SessionEndReason => Volatile.Read(ref _sessionEndReason);

    private long _framesDecoded;
    private long _framesPresented;
    private long _framesDropped;
    private long _bytesReceived;
    private long _inputsSent;
    private string? _sessionEndReason;

    /// <summary>一帧已呈现。在帧泵线程上引发;处理器抛出的异常只记日志,不影响会话。</summary>
    public event EventHandler<FramePresentedEventArgs>? FramePresented;

    /// <summary>会话结束(原因、来源、异常)。在接收循环收场时引发。</summary>
    public event EventHandler<ViewSessionEndedEventArgs>? SessionEnded;

    /// <summary>被控端正在询问它的用户是否信任本查看端。在控制泵线程上引发。</summary>
    public event EventHandler<TrustPromptEventArgs>? TrustPrompt;

    /// <summary>
    /// 连接被控端(QUIC + Noise_XX 握手 + 协议协商,由 T4 载体完成)。一个 ViewClient 只能连接一次。
    /// 精确钉扎形:期望的被控端指纹逐字比对,不符即握手失败。
    /// </summary>
    /// <param name="remote">被控端会话端点。</param>
    /// <param name="identity">本机节点身份。</param>
    /// <param name="expectedRemoteFingerprint">期望的被控端指纹(16 位十六进制)。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public Task ConnectAsync(EndPoint remote, NodeIdentity identity, string expectedRemoteFingerprint, CancellationToken cancellationToken) =>
        ConnectAsync(remote, identity, new NoiseInitiatorOptions(expectedRemoteFingerprint, null), cancellationToken);

    /// <summary>
    /// 连接被控端(M3A-T9 发起方校验模式形):<paramref name="initiator"/> 恰给其一——精确钉扎的期望指纹
    /// (经上形)或免预置的实测指纹校验回调(T8;被拒即 <see cref="NoiseFingerprintMismatchException"/>,握手失败、
    /// 会话不确立)。其余语义(单会话纪律、失败不留半成品)与上形一致。一个 ViewClient 只能连接一次。
    /// </summary>
    /// <param name="remote">被控端会话端点。</param>
    /// <param name="identity">本机节点身份。</param>
    /// <param name="initiator">发起方校验模式(恰给其一)。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task ConnectAsync(EndPoint remote, NodeIdentity identity, NoiseInitiatorOptions initiator, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(initiator);
        if (Volatile.Read(ref _session) is not null)
        {
            throw new InvalidOperationException("已连接:一个 ViewClient 只承载一次会话,重连须新建。");
        }

        var session = await _connector.ConnectAsync(remote, identity, initiator, cancellationToken).ConfigureAwait(false);
        _session = session;
        _log.Info($"查看端已连接被控端,对端指纹 {session.RemoteFingerprint}");
    }

    /// <summary>
    /// 发送一批输入事件:查看端分配批次序号(ushort,逐批递增、回绕)与查看端单调 tick,用与助手端同一份
    /// <see cref="InputBatchEnvelope"/> 编码后在输入流上发出;助手注入成功后回 <c>InputAck{seq,tick}</c>,查看端据此在
    /// <see cref="Rtt"/> 上计输入响应 RTT(M2-G)。空批次也发送(助手同样回执)。
    /// </summary>
    public Task SendInputAsync(ReadOnlySpan<InputEvent> events, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var session = Volatile.Read(ref _session)
            ?? throw new InvalidOperationException("尚未连接:须先调用 ConnectAsync。");

        var sequence = unchecked((ushort)Interlocked.Increment(ref _nextInputSequence)); // 从 1 起,65535 后回绕
        Rtt.OnInputSent(sequence); // 发出时刻(查看端时钟):RTT 从这里起算
        var record = InputBatchEnvelope.Encode(sequence, _clock.Timestamp(), events); // ReadOnlySpan 只在同步段使用
        return SendInputRecordAsync(session, record, sequence, cancellationToken);
    }

    private async Task SendInputRecordAsync(IViewSession session, byte[] record, ushort sequence, CancellationToken cancellationToken)
    {
        try
        {
            await session.SendInputAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _log.Warn($"输入批次(seq={sequence})发送失败"); // 不记录事件内容
            throw;
        }

        Interlocked.Increment(ref _inputsSent);
    }

    /// <summary>
    /// 运行接收循环(接收帧 → 重排 → 解码 → 呈现;并行接收控制消息),直到取消、连接关闭、远端结束会话或解码 / 呈现失败。
    /// 返回前会话已释放,原因经 <see cref="SessionEnded"/> 事件与 <see cref="SessionEndReason"/> 交出;会话级失败不向调用方抛。
    /// 只能调用一次。
    /// </summary>
    public Task RunAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var session = Volatile.Read(ref _session)
            ?? throw new InvalidOperationException("尚未连接:须先调用 ConnectAsync。");
        if (Interlocked.CompareExchange(ref _runState, StateRunning, StateIdle) != StateIdle)
        {
            throw new InvalidOperationException("接收循环已在运行或已收场:RunAsync 只能调用一次,重连须新建 ViewClient。");
        }

        _runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        _runTask = RunCoreAsync(session, _runCts.Token);
        return _runTask;
    }

    /// <summary>查看端呈现段(开始解码 → 呈现返回,查看端时钟)的分位数快照(M2-L:只测得并记录)。</summary>
    public LatencyStats PresentSegmentSnapshot() => _presentSegment.Snapshot();

    /// <summary>
    /// 释放:停止在途的接收循环(至多等 10 秒),释放会话、解码器、呈现器与自有的图形对象。幂等;释放后任何调用抛
    /// <see cref="ObjectDisposedException"/>。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _lifetime.Cancel(); // 泵可能仍持有其令牌,故不释放 _lifetime(仅托管资源)
        var run = _runTask;
        if (run is not null)
        {
            try
            {
                await run.WaitAsync(DisposeGrace).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
                _log.Warn("释放时接收循环未在期限内收场,继续释放资源");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _log.Error("接收循环异常结束", exception); // 泵契约不抛;留痕后照常释放
            }
        }

        var session = Interlocked.Exchange(ref _session, null);
        if (session is not null)
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _log.Warn($"释放会话时出错:{exception.GetType().Name}:{exception.Message}");
            }
        }

        try
        {
            await _decoder.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Warn($"释放解码器时出错:{exception.GetType().Name}:{exception.Message}");
        }

        TryRelease(_presenter, static presenter => presenter.Dispose(), "呈现器");
        TryRelease(_ownedGraphics, static graphics => graphics.Dispose(), "图形设备");
    }

    // ---------------------------------------------------------------- 接收循环

    private async Task RunCoreAsync(IViewSession session, CancellationToken cancellationToken)
    {
        var framePump = RunFramePumpAsync(session, cancellationToken);
        var controlPump = RunControlPumpAsync(session, cancellationToken);
        await Task.WhenAll(framePump, controlPump).ConfigureAwait(false);

        Volatile.Write(ref _session, null); // 会话收场:之后不再可发送 / 重连
        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Warn($"释放会话时出错:{exception.GetType().Name}:{exception.Message}");
        }

        string reason;
        Exception? error;
        ViewSessionEndOrigin origin;
        lock (_endGate)
        {
            reason = _endReason ?? ViewSessionEndReasons.Cancelled; // 没有故障记录而两条泵都退了 = 调用方取消 / 释放
            error = _endError;
            origin = _endReason is null ? ViewSessionEndOrigin.Local : _endOrigin;
        }

        Volatile.Write(ref _sessionEndReason, reason);
        var presented = FramesPresented;
        if (error is not null)
        {
            _log.Error($"查看端会话结束({reason}),已呈现 {presented} 帧", error);
        }
        else if (origin == ViewSessionEndOrigin.Remote && reason != ViewSessionEndReasons.SessionBusy)
        {
            _log.Info($"被控端结束会话({reason}),已呈现 {presented} 帧");
        }
        else
        {
            _log.Info($"查看端会话结束({reason}),已呈现 {presented} 帧");
        }

        Raise(SessionEnded, new ViewSessionEndedEventArgs(reason, origin, error, presented), nameof(SessionEnded));
    }

    /// <summary>帧泵:接收 → 重排 → 解码 → 呈现。泵契约:不向调用方抛,一切失败都转成结束原因。</summary>
    private async Task RunFramePumpAsync(IViewSession session, CancellationToken cancellationToken)
    {
        var reorder = new FrameReorderBuffer(_clock, _gapTimeout, _reorderCapacity);
        Task<(FrameHeader Header, byte[] Payload)>? pending = null;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pending ??= session.ReceiveVideoFrameAsync(cancellationToken);
                if (reorder.HasPending)
                {
                    // 有乱序帧在等缺口:同一笔接收跨多轮等待,另挂一个到期提醒;到期即重新同步,泵不会被一个永不到来的帧卡死。
                    // 提醒不挂取消令牌:取消时那笔接收(带令牌)自己会以取消收场,不留下被取消的定时任务
                    var reminder = Task.Delay(reorder.TimeUntilFlush());
                    if (await Task.WhenAny(pending, reminder).ConfigureAwait(false) != pending)
                    {
                        var droppedBefore = reorder.DroppedCount;
                        var resynced = reorder.FlushExpired();
                        Interlocked.Add(ref _framesDropped, reorder.DroppedCount - droppedBefore);
                        await PresentFramesAsync(resynced, cancellationToken).ConfigureAwait(false);
                        continue; // 那笔接收仍在途,下一轮继续等它
                    }
                }

                var (header, payload) = await pending.ConfigureAwait(false); // 会话结束时抛出
                pending = null;
                Interlocked.Add(ref _bytesReceived, payload.Length);
                var droppedBeforePush = reorder.DroppedCount;
                var released = reorder.Push(header, payload);
                Interlocked.Add(ref _framesDropped, reorder.DroppedCount - droppedBeforePush);
                await PresentFramesAsync(released, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 调用方取消 / 另一条泵已记录结束原因:正常收场
        }
        catch (DecoderException exception)
        {
            EndSession(ViewSessionEndReasons.DecodeFailed, exception);
        }
        catch (PresenterException exception)
        {
            EndSession(ViewSessionEndReasons.PresentFailed, exception);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            EndSession(ViewSessionEndReasons.ConnectionClosed, exception);
        }
        finally
        {
            if (pending is not null)
            {
                // 在途的接收留到了泵退出之后(取消 / 另一条泵先行收场):观察它的结果,不让迟到的故障成为无人观察的异常
                _ = pending.ContinueWith(
                    task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
            }
        }
    }

    /// <summary>
    /// 解码并呈现一批按序帧;呈现段在查看端时钟上计量。解码器 / 呈现器的任何失败都按来源记成结束原因
    /// (decodeFailed / presentFailed,原始异常随事件交出)并停止,不再继续喂帧。
    /// </summary>
    private async Task PresentFramesAsync(IReadOnlyList<(FrameHeader Header, byte[] Payload)> frames, CancellationToken cancellationToken)
    {
        foreach (var (header, payload) in frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Jitter.OnFrame(header.CaptureTimestampTicks); // 发送端域:按帧序喂计量器(只在域内求差)
            var started = _clock.Timestamp(); // 呈现段起点(查看端时钟)

            // 帧头不带尺寸(24 字节定长):解码器从码流的 SPS 取画面尺寸
            var encoded = new EncodedFrame(payload, header.IsKeyFrame, header.CaptureTimestampTicks, 0, 0);
            DecodedFrame? decoded;
            try
            {
                decoded = await _decoder.DecodeAsync(encoded, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw; // 取消:交给帧泵按取消收场
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EndSession(ViewSessionEndReasons.DecodeFailed, exception); // DecoderException 与未预期的异常同样响亮
                return;
            }

            if (decoded is null)
            {
                continue; // 这一帧暂无输出(无效 / 无参考帧):不是错误
            }

            Interlocked.Increment(ref _framesDecoded);
            var width = decoded.Width;
            var height = decoded.Height;
            var keyFrame = decoded.KeyFrame;
            if (_presenter is not null)
            {
                try
                {
                    _presenter.Present(decoded); // 取走所有权并在返回前释放
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    EndSession(ViewSessionEndReasons.PresentFailed, exception); // PresenterException 与未预期的异常同样响亮
                    return;
                }
            }
            else
            {
                decoded.Dispose(); // 无窗:解完即还
            }

            var segmentTicks = _clock.Timestamp() - started;
            _presentSegment.Add(_clock.ToMilliseconds(segmentTicks));
            Interlocked.Increment(ref _framesPresented);
            Raise(FramePresented, new FramePresentedEventArgs(header.FrameId, keyFrame, width, height, _clock.ToTimeSpan(segmentTicks)), nameof(FramePresented));
        }
    }

    /// <summary>控制泵:回执 → RTT;会话结束 / 占用 → 结束;信任询问 → 事件;未知类型 → 只告警。泵契约:不向调用方抛。</summary>
    private async Task RunControlPumpAsync(IViewSession session, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var message = await session.ReceiveControlAsync(cancellationToken).ConfigureAwait(false);
                if (HandleControlMessage(message))
                {
                    return; // 远端结束了会话
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            EndSession(ViewSessionEndReasons.ConnectionClosed, exception);
        }
    }

    /// <summary>处理一条控制消息;返回 true 表示会话已被远端结束。</summary>
    private bool HandleControlMessage(ControlMessage message)
    {
        switch (message.Type)
        {
            case InputAckMessage.MessageType:
                try
                {
                    var (sequence, _) = InputAckMessage.Read(message.Body);
                    Rtt.OnInputAck(sequence);
                }
                catch (FormatException exception)
                {
                    _log.Warn($"输入回执形状非法,忽略:{exception.Message}");
                }

                return false;

            case ViewControlMessages.SessionEndedType:
                try
                {
                    var reason = ViewControlMessages.ReadEndReason(message);
                    EndSession(reason, null, ViewSessionEndOrigin.Remote);
                }
                catch (FormatException exception)
                {
                    _log.Warn($"会话结束消息缺少合法的 reason,按会话结束处理:{exception.Message}");
                    EndSession(ViewSessionEndReasons.InvalidControlMessage, exception);
                }

                return true;

            case ViewControlMessages.SessionBusyType:
                _log.Warn("被控端已有会话在进行(SessionBusy)");
                EndSession(ViewSessionEndReasons.SessionBusy, null, ViewSessionEndOrigin.Remote);
                return true;

            case ViewControlMessages.TrustPromptType:
                try
                {
                    var (displayName, timeout) = ViewControlMessages.ReadTrustPrompt(message);
                    _log.Info($"被控端正在询问其用户是否信任本机({displayName},{timeout.TotalSeconds:F0} 秒)");
                    Raise(TrustPrompt, new TrustPromptEventArgs(displayName, timeout), nameof(TrustPrompt));
                }
                catch (FormatException exception)
                {
                    _log.Warn($"信任询问消息形状非法,忽略:{exception.Message}");
                }

                return false;

            default:
                _log.Warn($"收到未知类型的控制消息 {message.Type},忽略(将来的协议扩展不应结束会话)");
                return false;
        }
    }

    // ---------------------------------------------------------------- 结束与事件

    /// <summary>记录结束原因(先到者胜出)并取消两条泵,让在途的等待立即返回。</summary>
    private void EndSession(string reason, Exception? error, ViewSessionEndOrigin origin = ViewSessionEndOrigin.Local)
    {
        lock (_endGate)
        {
            if (_endReason is not null)
            {
                return;
            }

            _endReason = reason;
            _endError = error;
            _endOrigin = origin;
        }

        try
        {
            _runCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 循环已收场
        }
    }

    private void Raise<T>(EventHandler<T>? handlers, T args, string what)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (EventHandler<T> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, args);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _log.Error($"{what} 的事件处理器抛出异常(会话继续)", exception); // 界面的异常不反噬会话
            }
        }
    }

    private void TryRelease<T>(T? target, Action<T> dispose, string what)
        where T : class
    {
        if (target is null)
        {
            return;
        }

        try
        {
            dispose(target);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Warn($"释放{what}时出错:{exception.GetType().Name}:{exception.Message}");
        }
    }
}
