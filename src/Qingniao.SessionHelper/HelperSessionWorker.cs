using System.Runtime.Versioning;
using System.Text.Json;
using Qingniao.Core.Capture;
using Qingniao.Core.Encode;
using Qingniao.Core.Input;
using Qingniao.Core.Ipc;
using Qingniao.Core.Logging;
using Qingniao.Core.Transport;

namespace Qingniao.SessionHelper;

/// <summary>
/// 会话助手(M2-T8):一次受控会话的 worker——连接服务建出的管道,按 T7 §5 的协议握手,起采集与编码循环,
/// 把编码出的视频帧上行发给服务,把服务下发的输入批次注入本机交互桌面。<see cref="HelperChannel"/> 管字节流,
/// 本类管会话。<b>不接触任何私钥与加密</b>(M2-H):屏幕内容与输入事件在这里已是明文,端到端加密是服务与查看端的事。
/// </summary>
/// <remarks>
/// <para><b>流程</b>:连管道 → 上行 <c>HelperReady</c>(首条消息)→ 等服务的 <c>SessionStart</c> → 启动采集 →
/// 取首帧得到桌面尺寸(<c>SessionStart.width/height = 0</c> 即桌面原生)→ 配置编码器 → 循环:取帧 → 编码 →
/// 有输出则按二进制帧消息上行(帧标识自 0 递增,采集时间戳与关键帧标记随帧头透传)。与此并行,下行泵读取服务的控制行:
/// <c>InputBatch</c> 解码后注入并回执 <c>InputAck</c>;<c>SessionEnded</c> 或 EOF 即结束。</para>
/// <para><b>结束</b>:任何一方都能结束会话。服务下发 <c>SessionEnded</c> 或关闭管道 → 助手直接收尾;助手侧的原因
/// (桌面分辨率变化 <c>resized</c> / 采集启动失败 / 编码失败 / 尺寸不符 / 协议违例 / 输入信封非法 / 宿主取消)→
/// 先上行 <c>SessionEnded{reason}</c>(尽力而为、带上限),再收尾。<b>不中途换挡</b>:分辨率变化直接结束会话(MVP)。</para>
/// <para><b>收尾次序</b>(全路径同一条,各资源恰好释放一次):停循环 → 关管道端(服务随即读到 EOF,不必等慢资源,
/// T7 的 3 秒关停宽限用不上)→ 释放编码器(持有采集设备的引用)→ 释放采集。帧写入<b>不随会话流程取消</b>——半截帧会
/// 毁掉服务读到的字节流;只在收尾的最后一刻才取消在途写入。</para>
/// <para><b>运行契约</b>:<see cref="RunAsync"/> 只能调用一次;会话级失败不抛出,一律以 <see cref="HelperSessionResult"/>
/// 返回,返回前资源已全部释放。<see cref="DisposeAsync"/> 幂等:没有运行过时直接释放;会话在途时先停后放。</para>
/// <para><b>隐私</b>:日志只含会话标识、尺寸、计数与原因,不含任何屏幕内容和输入事件内容。</para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class HelperSessionWorker : IAsyncDisposable
{
    /// <summary>日志组件名。</summary>
    public const string ComponentName = "helper";

    /// <summary>连接管道的时限(与服务的 <c>HelperEndpointOptions.ConnectTimeout</c> 同值)。</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    /// <summary>写出会话结束报告的时限:服务不读时写入会阻塞,不让收尾无限期挂起。</summary>
    public static readonly TimeSpan ReportWriteTimeout = TimeSpan.FromSeconds(2);

    /// <summary>硬停止在途会话后等它收尾的时限。</summary>
    public static readonly TimeSpan DisposeWaitTimeout = TimeSpan.FromSeconds(10);

    /// <summary>取帧等待:一直等到出帧或取消(采集内部把等待切成 ≤50ms 的切片,取消至多延迟一个切片)。</summary>
    private static readonly TimeSpan FrameWait = Timeout.InfiniteTimeSpan;

    /// <summary>采集立即返回 null 之后、再次取帧前的退避:采集在重建冷却期内会立即返回 null,不退避就是空转。</summary>
    internal static readonly TimeSpan NoFrameBackoff = TimeSpan.FromMilliseconds(100);

    private readonly HelperChannel _channel;

    private readonly IDesktopCapture _capture;

    private readonly IVideoEncoder _encoder;

    private readonly IInputInjector _injector;

    private readonly ILog _log;

    private readonly HelperEndSignal _end = new();

    private readonly object _teardownGate = new();

    // 以下取消源只 Cancel 不 Dispose:在途的采集 / 编码 / 管道调用可能仍持有其令牌(与 T7 的 ViewerPumps 同口径)
    private CancellationTokenSource? _lifetime;

    // 写入令牌不与任何会话流程联动:写一半被打断就是服务读到的半截帧 / 半截行。只有收尾的最后一刻(或硬停止)才取消它
    private CancellationTokenSource? _write;

    private CancellationTokenSource? _uplink;

    private CancellationTokenSource? _downlink;

    private CancellationTokenRegistration _cancellationRegistration;

    private Task<HelperSessionResult>? _runTask;

    private Task? _teardownTask;

    private volatile bool _sessionStarted;

    private volatile bool _hardStop;

    private int _runStarted;

    private long _nextFrameId;

    private long _framesSent;

    private long _bytesSent;

    /// <summary>创建 worker。本实例自此持有 <paramref name="capture"/>、<paramref name="encoder"/> 与
    /// <paramref name="channel"/>:会话结束(或 <see cref="DisposeAsync"/>)时各释放恰好一次;<paramref name="injector"/> 无资源,不归本类。</summary>
    public HelperSessionWorker(
        HelperChannel channel,
        IDesktopCapture capture,
        IVideoEncoder encoder,
        IInputInjector injector,
        ILog log)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(encoder);
        ArgumentNullException.ThrowIfNull(injector);
        ArgumentNullException.ThrowIfNull(log);
        _channel = channel;
        _capture = capture;
        _encoder = encoder;
        _injector = injector;
        _log = log;
    }

    /// <summary>运行一次会话直到结束并完成全部收尾。会话级失败不抛出(以结果的 <see cref="HelperSessionResult.End"/> 表达)。</summary>
    /// <param name="cancellationToken">宿主取消(Ctrl+C / 进程停止):助手报告 <c>shutdown</c> 后优雅收尾,不抛。</param>
    /// <exception cref="InvalidOperationException">本实例已经运行过。</exception>
    public Task<HelperSessionResult> RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _runStarted, 1) != 0)
            throw new InvalidOperationException($"{nameof(HelperSessionWorker)} 只能运行一次。");

        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _uplink = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _downlink = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _write = new CancellationTokenSource();
        _cancellationRegistration = _lifetime.Token.Register(static state => ((HelperSessionWorker)state!).OnHostCancelled(), this);
        _runTask = RunCoreAsync();
        return _runTask;
    }

    /// <summary>
    /// 释放本实例持有的全部资源,幂等。会话在途时等同于硬停止:取消在途调用、等运行任务收尾(至多
    /// <see cref="DisposeWaitTimeout"/>),然后释放;此时不再向服务报告结束原因(进程正在退出,服务读到 EOF 即知)。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _hardStop = true;
        var run = _runTask;
        if (run is not null)
        {
            try
            {
                _lifetime?.Cancel();
                CancelQuietly(_write); // 硬停止:进程正在退出,半截消息无所谓,先把堵着的写入放出来
                await run.WaitAsync(DisposeWaitTimeout);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // 被硬停止的会话以取消收场;超时说明有不理会取消的环节——收尾照常进行,不让释放半途而废
            }
        }

        await TeardownAsync(null);
    }

    // ---------------------------------------------------------------- 运行

    private async Task<HelperSessionResult> RunCoreAsync()
    {
        Task pump = Task.CompletedTask;
        try
        {
            await _channel.ConnectAsync(ConnectTimeout, _lifetime!.Token);
            _log.Info($"已连上服务管道 {_channel.PipeName}。");

            await _channel.WriteControlAsync(HelperReadyMessage.ToMessage(), _lifetime.Token); // 首条消息:启动即就绪
            _log.Debug("HelperReady 已发出,等待服务的 SessionStart。");
            var start = await ReadSessionStartAsync();
            if (start is null)
                return await FinishAsync();

            _sessionStarted = true;
            _log.Info($"会话开始:{start.SessionId};桌面 {(start.Width == HelperSessionStart.NativeSize ? "原生尺寸" : $"{start.Width}x{start.Height}")},{start.Fps} fps,{start.BitrateKbps} kbps。");

            var uplinkToken = _uplink!.Token;
            pump = RunDownlinkAsync(_downlink!.Token); // 自此管道读侧归下行泵独占
            _capture.Resized += OnCaptureResized;
            await StartCaptureAsync();
            await RunUplinkAsync(start, uplinkToken);
            return await FinishAsync();
        }
        catch (OperationCanceledException) when (_uplink?.IsCancellationRequested == true)
        {
            return await FinishAsync(); // 宿主取消,或会话在采集启动期间被别处结束:结束原因都已先于取消记录
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 连接 / 首读阶段的失败(采集尚未启动、下行泵未起)
            var (kind, reason) = _channel.IsConnected ? ClassifyPipe(exception) : (HelperSessionEnd.ConnectFailed, null);
            RequestEnd(kind, reason, "连接或等待 SessionStart 失败", exception: exception);
            return await FinishAsync();
        }
        finally
        {
            await TeardownAsync(pump);
        }
    }

    /// <summary>启动采集:失败(桌面复制不可用等)记为 captureFailed;会话在启动期间被别处结束则静默返回,由上行循环收场。</summary>
    private async Task StartCaptureAsync()
    {
        try
        {
            await _capture.StartAsync(_uplink!.Token);
        }
        catch (OperationCanceledException) when (_uplink!.Token.IsCancellationRequested)
        {
            // 会话已被别处结束(服务下发 SessionEnded / 管道 EOF / 宿主取消)
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var (kind, reason) = ClassifyUplink(exception);
            RequestEnd(kind, reason, "采集启动失败", exception: exception);
        }
    }

    /// <summary>读首条下行消息:应为 SessionStart。返回 null 表示会话在开始之前就已结束(原因已记录)。</summary>
    private async Task<HelperSessionStart?> ReadSessionStartAsync()
    {
        HelperPipeMessage first;
        try
        {
            first = await _channel.ReadAsync(_lifetime!.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            var (kind, reason) = ClassifyPipe(exception);
            RequestEnd(kind, reason, "等待 SessionStart 时管道读失败", exception: exception);
            return null;
        }

        switch (first)
        {
            case HelperControlLine { Message.Type: HelperMessageTypes.SessionStart } line:
                HelperSessionStart start;
                try
                {
                    start = HelperSessionStart.FromMessage(line.Message);
                }
                catch (FormatException exception)
                {
                    RequestEnd(HelperSessionEnd.ProtocolError, HelperEndReasons.ProtocolError, "SessionStart 非法", exception: exception);
                    return null;
                }

                // 宽高须同时为 0(桌面原生)或同时非 0:只给一半无从配置编码器
                if ((start.Width == HelperSessionStart.NativeSize) != (start.Height == HelperSessionStart.NativeSize))
                {
                    RequestEnd(HelperSessionEnd.ProtocolError, HelperEndReasons.ProtocolError, $"SessionStart 的宽高须同时为 0 或同时非 0,实际 {start.Width}x{start.Height}");
                    return null;
                }

                return start;

            case HelperControlLine { Message.Type: HelperMessageTypes.SessionEnded } line:
                // 查看端在助手就绪与会话开始之间就断了:没有会话可结束,不必报告
                RequestEnd(HelperSessionEnd.ServiceEnded, null, "服务在 SessionStart 之前结束会话", peerReason: ReadPeerEndReason(line.Message));
                return null;

            case HelperVideoFrame:
                RequestEnd(HelperSessionEnd.ProtocolError, HelperEndReasons.ProtocolError, "首条下行消息应是 SessionStart,实际是视频帧");
                return null;

            case HelperControlLine line:
                RequestEnd(HelperSessionEnd.ProtocolError, HelperEndReasons.ProtocolError, $"首条下行消息应是 SessionStart,实际是 {line.Message.Type}");
                return null;

            default:
                return null;
        }
    }

    // ---------------------------------------------------------------- 上行:采集 → 编码 → 帧

    /// <summary>采集编码循环,直到会话被别处结束或自身失败。帧的所有权:取到即归本方法,交给编码器那一刻起归编码器。</summary>
    private async Task RunUplinkAsync(HelperSessionStart start, CancellationToken cancellationToken)
    {
        CaptureFrame? held = null;
        try
        {
            if (cancellationToken.IsCancellationRequested || _end.IsSet)
                return; // 采集未能启动,或会话在启动期间结束

            held = await NextFrameAsync(cancellationToken);
            if (held is null || cancellationToken.IsCancellationRequested || _end.IsSet)
                return;

            var size = ResolveSize(start, held);
            if (size is null)
                return;

            var config = new EncodeConfig(size.Value.Width, size.Value.Height, start.Fps, start.BitrateKbps);
            await _encoder.ConfigureAsync(config, cancellationToken);
            _log.Info($"编码器已按 {config.Width}x{config.Height} 配置。");

            var bound = false;
            while (held is not null)
            {
                if (cancellationToken.IsCancellationRequested || _end.IsSet)
                    return; // finally 释放手里这一帧

                var toEncode = held;
                held = null; // 所有权移交编码器:成功、无输出、抛出(含取消)都由它释放
                var output = await _encoder.EncodeAsync(toEncode, cancellationToken);
                if (!bound)
                {
                    bound = true;
                    LogEncoderBound();
                }

                if (output is not null)
                    await UploadFrameAsync(output);

                held = await NextFrameAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 会话被别处结束(服务下发 SessionEnded / 管道 EOF / 分辨率变化 / 宿主取消):结束原因已先于取消记录
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var (kind, reason) = ClassifyUplink(exception);
            RequestEnd(kind, reason, "采集或编码循环失败", exception: exception);
        }
        finally
        {
            held?.Dispose(); // 仍由本方法持有的帧(会话在配置期间结束、配置失败、分辨率变化与取帧同时到达):就地释放
        }
    }

    /// <summary>取下一帧。null = 会话在等待期间结束(调用方不再继续),或采集返回空帧后已退避重试。</summary>
    private async Task<CaptureFrame?> NextFrameAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var frame = await _capture.WaitFrameAsync(FrameWait, cancellationToken);
            if (frame is null)
            {
                // 超时 / 重建冷却不是错误(T5):退避后再取。画面静止时采集会一直等下去,不会走到这里
                await Task.Delay(NoFrameBackoff, cancellationToken);
                continue;
            }

            return frame;
        }
    }

    private (int Width, int Height)? ResolveSize(HelperSessionStart start, CaptureFrame firstFrame)
    {
        if (start.Width == HelperSessionStart.NativeSize && start.Height == HelperSessionStart.NativeSize)
            return (firstFrame.Width, firstFrame.Height); // 桌面原生尺寸:以首帧为准
        if (start.Width == firstFrame.Width && start.Height == firstFrame.Height)
            return (start.Width, start.Height);

        RequestEnd(
            HelperSessionEnd.SizeMismatch,
            HelperEndReasons.SizeMismatch,
            $"SessionStart 指定 {start.Width}x{start.Height},桌面实际 {firstFrame.Width}x{firstFrame.Height}(M2 不做缩放)");
        return null;
    }

    private async Task UploadFrameAsync(EncodedFrame output)
    {
        var header = new FrameHeader
        {
            FrameId = (ulong)Interlocked.Increment(ref _nextFrameId) - 1, // 自 0 起单调递增,查看端按它保序
            CaptureTimestampTicks = output.CaptureTimestampTicks,          // 原样透传(发送端域,M2-G)
            Flags = output.KeyFrame ? FrameHeader.FlagKeyFrame : (byte)0,
        };

        // 用不随会话流程取消的令牌(含宿主取消):写一半被打断就是服务读到的半截帧。对端关闭会让写入失败;
        // 收尾的最后一刻才取消它
        await _channel.WriteFrameAsync(header, output.Data, _write!.Token);
        _framesSent++;
        _bytesSent += output.Data.Length;
    }

    private void LogEncoderBound()
    {
        if (_encoder is MediaFoundationH264Encoder encoder)
        {
            _log.Info($"编码器已绑定:{(encoder.IsHardwareEncoder ? "硬件" : "软件")}「{encoder.ActiveCandidate?.Name ?? "<未知>"}」。");
        }
    }

    private void OnCaptureResized(object? sender, CaptureResizedEventArgs args)
    {
        try
        {
            _log.Info($"桌面分辨率变化为 {args.Width}x{args.Height}:MVP 不做中途重配,结束会话。");
            RequestEnd(HelperSessionEnd.Resized, HelperEndReasons.Resized, $"桌面分辨率变化为 {args.Width}x{args.Height}");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 处理器不得抛出:T5 的采集在返回帧之前于调用线程派发本事件,处理器抛出会让采集就地丢弃那一帧并把异常上抛。
            // 真正要记的原因已在 RequestEnd 里(first-wins),这里只剩日志故障一类的意外。
        }
    }

    // ---------------------------------------------------------------- 下行:控制消息与输入

    /// <summary>下行泵(管道读侧的唯一读者)。泵不向调用方抛异常:一切收场都转成结束信号。</summary>
    private async Task RunDownlinkAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var message = await _channel.ReadAsync(cancellationToken);
                switch (message)
                {
                    case HelperVideoFrame:
                        RequestEnd(HelperSessionEnd.ProtocolError, HelperEndReasons.ProtocolError, "服务向助手下行了视频帧(帧只上行)");
                        return; // 字节流已不可信:不再读
                    case HelperControlLine line:
                        if (!await HandleDownlinkAsync(line.Message))
                            return;
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 收尾时的最后一招
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var (kind, reason) = ClassifyPipe(exception);
            RequestEnd(kind, reason, "下行读取结束", exception: exception);
        }
    }

    /// <summary>处理一条下行控制消息;返回 false = 泵退出。</summary>
    private async Task<bool> HandleDownlinkAsync(HelperControlMessage message)
    {
        switch (message.Type)
        {
            case HelperMessageTypes.SessionStart:
                RequestEnd(HelperSessionEnd.ProtocolError, HelperEndReasons.ProtocolError, "会话已开始后又收到 SessionStart");
                return false;

            case HelperMessageTypes.SessionEnded:
                RequestEnd(HelperSessionEnd.ServiceEnded, null, "服务下发 SessionEnded", peerReason: ReadPeerEndReason(message));
                return false;

            case HelperMessageTypes.InputBatch:
                await HandleInputAsync(message);
                return !_end.IsSet;

            default:
                // 服务是受信对端,但类型是外来的:未知类型只告警(将来的协议扩展不应杀死进行中的会话)
                _log.Warn($"忽略未知类型的管道控制消息「{message.Type}」。");
                return true;
        }
    }

    private string? ReadPeerEndReason(HelperControlMessage message)
    {
        try
        {
            return HelperSessionEnded.FromMessage(message).Reason;
        }
        catch (FormatException)
        {
            // 服务要结束会话这一事实先于 reason 的形状:照常结束,只是原因不可知
            _log.Warn("服务下发的 SessionEnded 缺少合法的 reason,仍按会话结束处理。");
            return null;
        }
    }

    private async Task HandleInputAsync(HelperControlMessage message)
    {
        InputBatch batch;
        try
        {
            batch = InputBatchEnvelope.Decode(message.Body);
        }
        catch (FormatException)
        {
            // 不记录信封内容:输入事件可能含敏感按键。与 T7 服务侧对「非 JSON 信封」的处置同词同向:fail-closed
            _log.Warn("输入批次不是约定的信封(seq / tick / events[{k,p}]):拒绝该批并结束会话。");
            RequestEnd(HelperSessionEnd.InputRejected, HelperEndReasons.InputRejected, "输入批次信封非法");
            return;
        }

        if (_end.IsSet)
            return; // 会话已在结束中:结束之后到达的输入不再注入

        try
        {
            _injector.Inject(batch.Events as InputEvent[] ?? batch.Events.ToArray());
        }
        catch (InputInjectionException exception)
        {
            // 系统层的拒绝(如前台是更高完整性的窗口):降级而不是会话级错误;不回执,查看端的 RTT 计量不拿到假样本
            _log.Warn($"输入批次(seq={batch.Seq})注入失败:{exception.Message}");
            return;
        }

        var ack = new HelperControlMessage
        {
            Type = HelperUplinkMessageTypes.InputAck,
            Body = JsonSerializer.SerializeToElement(new { seq = batch.Seq, tick = batch.Tick }), // 原样带回:查看端据此测输入响应 RTT(M2-G)
        };

        // 回执与帧同策略:不被下行泵的取消从中间截断
        await _channel.WriteControlAsync(ack, _write!.Token);
    }

    // ---------------------------------------------------------------- 结束

    private void OnHostCancelled() =>
        RequestEnd(
            HelperSessionEnd.Cancelled,
            _sessionStarted ? HelperEndReasons.Shutdown : null,
            "助手被宿主取消");

    /// <summary>记录会话结束(先到者胜出)并停上行循环——先记原因再取消,上行循环看到取消时原因已就位。</summary>
    private void RequestEnd(HelperSessionEnd kind, string? reason, string detail, string? peerReason = null, Exception? exception = null)
    {
        if (_end.TrySet(new HelperSessionEndSignal(kind, reason, peerReason, detail, exception)))
            _uplink?.Cancel();
    }

    private async Task<HelperSessionResult> FinishAsync()
    {
        if (!_end.IsSet)
            RequestEnd(HelperSessionEnd.Failed, HelperEndReasons.HelperFailed, "会话循环在没有记录结束原因的情况下返回");

        var end = _end.Value;
        var reported = false;
        if (!_hardStop && end.Reason is not null && (_sessionStarted || end.Kind == HelperSessionEnd.ProtocolError))
            reported = await ReportEndAsync(end.Reason);

        LogEnd(end, reported);
        return new HelperSessionResult(end.Kind, end.PeerReason, reported ? end.Reason : null, end.Exception, _framesSent, _bytesSent);
    }

    /// <summary>尽力把结束原因送达服务:写入只受时限约束。失败只记日志(对端多半已经不在)。</summary>
    private async Task<bool> ReportEndAsync(string reason)
    {
        try
        {
            // 刻意不与 _lifetime 联动:宿主取消正是经它取消的,若联动则 shutdown 这条报告永远写不出去
            using var deadline = new CancellationTokenSource(ReportWriteTimeout);
            await _channel.WriteControlAsync(new HelperSessionEnded(reason).ToMessage(), deadline.Token);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Warn($"向服务报告会话结束({reason})未送达:{exception.GetType().Name}:{exception.Message}");
            return false;
        }
    }

    private void LogEnd(HelperSessionEndSignal end, bool reported)
    {
        var detail = end.Detail;
        var stats = $"已上行帧 {_framesSent}({_bytesSent / 1024} KiB)";
        var summary = end.Kind switch
        {
            HelperSessionEnd.ServiceEnded => $"服务结束会话({end.PeerReason ?? "未给出原因"});{stats}。{detail}",
            HelperSessionEnd.PipeClosed => $"服务关闭了管道;{stats}。{detail}",
            HelperSessionEnd.Cancelled => $"助手被宿主取消;{stats}。{detail}",
            HelperSessionEnd.Resized => $"桌面分辨率变化,结束会话;{stats}。{detail}",
            _ => $"会话异常结束({end.Kind}{(reported ? $"，已向服务报告 {end.Reason}" : string.Empty)});{stats}。{detail}",
        };

        if (end.Exception is not null && end.Kind is not (HelperSessionEnd.ServiceEnded or HelperSessionEnd.PipeClosed or HelperSessionEnd.Cancelled))
            _log.Error(summary, end.Exception);
        else if (end.Kind is HelperSessionEnd.ServiceEnded or HelperSessionEnd.PipeClosed or HelperSessionEnd.Cancelled or HelperSessionEnd.Resized)
            _log.Info(summary);
        else
            _log.Warn(summary);
    }

    // ---------------------------------------------------------------- 收尾(全路径同一条,各资源恰好一次)

    private Task TeardownAsync(Task? pump)
    {
        lock (_teardownGate)
        {
            // 收尾任务只启动一次:先到者执行(RunCore 的 finally / DisposeAsync),其余调用方等同这一次收尾完成
            return _teardownTask ??= TeardownCoreAsync(pump);
        }
    }

    private async Task TeardownCoreAsync(Task? pump)
    {
        _capture.Resized -= OnCaptureResized; // 先退订:之后的 Resized 不再触碰 worker 的状态
        _cancellationRegistration.Dispose();

        // 1) 停下行泵与上行循环的在途等待(取消至多一个采集切片内生效)
        CancelQuietly(_downlink);
        CancelQuietly(_uplink);
        CancelQuietly(_lifetime);

        // 2) 最后一招:放出不随会话流程取消的在途写入(帧 / 回执)。此刻离关管道只差一步,半截消息无所谓
        CancelQuietly(_write);
        if (pump is not null)
        {
            try
            {
                await pump.WaitAsync(DisposeWaitTimeout);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // 泵不抛异常:走到这里只会是它不理会取消而超时——管道随后关闭,在途读自然结束
            }
        }

        // 2) 关管道端:服务随即读到 EOF。放在慢资源之前:不让 T7 的 3 秒关停宽限耗在采集 / 编码器的收尾上
        try
        {
            await _channel.DisposeAsync();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 已断开:目标状态一致
        }

        // 3) 编码器(持有采集设备的引用)先于采集释放;4) 采集。各恰好一次
        await DisposeQuietlyAsync(_encoder, "编码器");
        await DisposeQuietlyAsync(_capture, "采集");
    }

    private static void CancelQuietly(CancellationTokenSource? source)
    {
        try
        {
            source?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 本类不释放这些取消源,仅供防御
        }
    }

    private async Task DisposeQuietlyAsync(IAsyncDisposable resource, string name)
    {
        try
        {
            await resource.DisposeAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 一个资源释放失败不跳过其余:释放路径必须走完
            _log.Error($"释放{name}时出错。", exception);
        }
    }

    /// <summary>上行循环里的异常 → 结束方式与要报告的原因(编码器的 InvalidOperationException = 未配置 / 帧尺寸不符 / 配置非法)。</summary>
    private static (HelperSessionEnd Kind, string? Reason) ClassifyUplink(Exception exception) => exception switch
    {
        DesktopCaptureException => (HelperSessionEnd.CaptureFailed, HelperEndReasons.CaptureFailed),
        EncoderException => (HelperSessionEnd.EncodeFailed, HelperEndReasons.EncodeFailed),
        ObjectDisposedException => ClassifyPipe(exception), // 通道被释放:按管道故障处理,不是编码失败(ObjectDisposedException 派生自 InvalidOperationException,须排在前面)
        InvalidOperationException or ArgumentOutOfRangeException => (HelperSessionEnd.EncodeFailed, HelperEndReasons.EncodeFailed),
        _ => ClassifyPipe(exception),
    };

    /// <summary>管道读写的异常 → 结束方式。对端已不在(EOF / 断开)无从报告;协议违例与未知失败要报告。</summary>
    private static (HelperSessionEnd Kind, string? Reason) ClassifyPipe(Exception exception) => exception switch
    {
        EndOfStreamException => (HelperSessionEnd.PipeClosed, null),
        HelperPipeProtocolException or FormatException => (HelperSessionEnd.ProtocolError, HelperEndReasons.ProtocolError),
        IOException or ObjectDisposedException => (HelperSessionEnd.PipeFailed, null),
        _ => (HelperSessionEnd.Failed, HelperEndReasons.HelperFailed),
    };
}
