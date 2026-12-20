using System.Runtime.Versioning;
using Qingniao.Core.Ipc;
using Qingniao.Core.Logging;

namespace Qingniao.Service.Ipc;

/// <summary>
/// <see cref="IHelperEndpointFactory"/> 的生产实现(M2-T7):为一次会话建立到真实助手进程的管道通道。
/// 时序:先建管道(带 M2-H 的 ACL,必须先于拉起,否则助手启动即连会扑空)→ 拉起助手 → 等它连上并以进程 Id
/// 核验身份 → 等首条消息 <c>HelperReady</c> → 下发 <c>SessionStart</c>。任一步失败都把已拉起的进程与管道收干净,
/// 再以 <see cref="HelperStartException"/> 报告(不留孤儿进程)。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class LaunchedHelperEndpointFactory : IHelperEndpointFactory
{
    private readonly HelperEndpointOptions _options;
    private readonly IHelperLauncher _launcher;
    private readonly ILog _log;

    public LaunchedHelperEndpointFactory(HelperEndpointOptions options, IHelperLauncher launcher, ILog log)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(log);
        _options = options;
        _launcher = launcher;
        _log = log;
    }

    public async Task<IHelperEndpoint> StartAsync(HelperSessionStart start, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        var pipeName = ServiceIpcServer.CreatePipeName(start.SessionId);
        var server = new ServiceIpcServer(pipeName, _log); // 管道先于助手存在
        IHelperProcess? process = null;
        try
        {
            process = await _launcher.LaunchAsync(pipeName, cancellationToken);
            var connection = await server.WaitForConnectionAsync(process.Id, _options.ConnectTimeout, cancellationToken);
            var endpoint = new LaunchedHelperEndpoint(server, connection, process, _options, _log);
            try
            {
                await endpoint.WaitReadyAndStartAsync(start, cancellationToken);
                return endpoint;
            }
            catch
            {
                await endpoint.DisposeAsync(); // 已连上但未就绪 / 未启动:关管道并回收进程
                throw;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 建管道之后的任何失败都要收干净:助手可能已被拉起
            await ReapQuietlyAsync(process);
            await server.DisposeAsync();
            if (exception is HelperStartException or OperationCanceledException)
                throw;

            throw new HelperStartException($"助手通道建立失败:{exception.Message}", exception);
        }
    }

    private async Task ReapQuietlyAsync(IHelperProcess? process)
    {
        if (process is null)
            return;
        try
        {
            await process.StopAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Error("[helper-ipc] 助手通道建立失败后回收进程时出错。", exception);
        }

        await process.DisposeAsync();
    }
}

/// <summary>
/// 服务端持有的助手通道(M2-T7):一条已核验身份的管道连接 + 被拉起的助手进程。
/// <para><b>关停次序</b>(<see cref="EndAsync"/>,协议约定,源自实测):写出 SessionEnded → <b>自己</b>把管道读到 EOF
/// (助手收到通知后关闭其端)→ 关管道 → 回收进程树。服务端先关管道会丢弃缓冲内的未读数据,助手就只见 EOF 不见
/// SessionEnded;而「等 EOF」必须有人在读——会话期的读者是上行泵,关停期由本方法接管(调用方须先停泵),
/// 否则若上行泵恰好在发送帧的路上,无人读到 EOF 就只能等宽限期到期再强杀(实测踩到)。</para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class LaunchedHelperEndpoint(
    ServiceIpcServer server,
    HelperConnection connection,
    IHelperProcess process,
    HelperEndpointOptions options,
    ILog log) : IHelperEndpoint
{
    /// <summary>助手进程 Id 的留底:进程对象在回收后被释放,之后不能再向它取 Id。</summary>
    private readonly int _processId = process.Id;

    private readonly object _closeGate = new();

    private Task? _closeTask;

    private int _ended;

    public int? HelperProcessId => _processId;

    /// <summary>已核验的管道客户端进程 Id(= 助手进程)。</summary>
    public int ClientProcessId => connection.ClientProcessId;

    /// <summary>等首条消息为 HelperReady,随后下发 SessionStart。</summary>
    internal async Task WaitReadyAndStartAsync(HelperSessionStart start, CancellationToken cancellationToken)
    {
        using var readyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readyDeadline.CancelAfter(options.ReadyTimeout);
        HelperPipeMessage first;
        try
        {
            first = await connection.ReadAsync(readyDeadline.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HelperStartException($"助手未在 {options.ReadyTimeout.TotalSeconds:0.###} 秒内发出 HelperReady。", exception);
        }

        if (first is not HelperControlLine line || !HelperReadyMessage.Is(line.Message))
        {
            var actual = first is HelperVideoFrame ? "视频帧" : ((HelperControlLine)first).Message.Type;
            throw new HelperStartException($"助手首条消息应为 HelperReady,实际为 {actual}。");
        }

        await connection.WriteControlAsync(start.ToMessage(), cancellationToken);
    }

    public Task<HelperPipeMessage> ReadAsync(CancellationToken cancellationToken) => connection.ReadAsync(cancellationToken);

    public Task WriteControlAsync(HelperControlMessage message, CancellationToken cancellationToken) =>
        connection.WriteControlAsync(message, cancellationToken);

    public async Task EndAsync(string reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
            return;

        try
        {
            // 1) 关停通知:尽力而为(助手可能已退出)
            try
            {
                using var writeDeadline = new CancellationTokenSource(options.GracefulCloseTimeout);
                await connection.WriteControlAsync(new HelperSessionEnded(reason).ToMessage(), writeDeadline.Token);
            }
            catch (Exception exception) when (
                exception is not OutOfMemoryException and not HelperLaunchException and not ArgumentException)
            {
                log.Debug($"[helper-ipc] 向助手下发 SessionEnded 未送达({exception.GetType().Name}),按强制回收处理。");
            }

            // 2) 等助手关闭其端:本方法此刻是管道的唯一读者,读到 EOF 为止(宽限内);期间到达的尾帧 / 尾行一律丢弃
            if (!await WaitPeerClosedAsync(options.GracefulCloseTimeout))
            {
                log.Warn(
                    $"[helper-ipc] 助手(pid={_processId})未在 {options.GracefulCloseTimeout.TotalSeconds:0.###} 秒内关闭管道,强制回收。");
            }
        }
        finally
        {
            // 关停途中抛出任何异常也必须走到收尾:不留管道与进程。`_ended` 此前已置位,DisposeAsync 不会再做这件事
            // (审查修复波 I-1:排空时读到非法行曾让 EndAsync 半途抛出,助手进程因此从未被回收)。
            await CloseAsync();
        }
    }

    /// <summary>强制收尾(不发通知、不排空):与 <see cref="EndAsync"/> 的收尾共用同一任务,幂等。</summary>
    public async ValueTask DisposeAsync() => await CloseAsync();

    private async Task<bool> WaitPeerClosedAsync(TimeSpan grace)
    {
        using var deadline = new CancellationTokenSource(grace);
        try
        {
            while (true)
                _ = await connection.ReadAsync(deadline.Token);
        }
        catch (Exception exception) when (
            exception is EndOfStreamException
                or HelperPipeProtocolException
                or HelperIdentityException
                or IOException
                or FormatException // 排空期间读到非法的控制行:同样是「助手已不再正常说话」,不必再等
                or ObjectDisposedException)
        {
            return true;
        }
        catch (OperationCanceledException)
        {
            return false; // 宽限到期
        }
    }

    /// <summary>收尾任务只启动一次:先到者执行,其余调用方(含并发的 DisposeAsync)等同一次收尾完成,不会提前返回。</summary>
    private Task CloseAsync()
    {
        lock (_closeGate)
        {
            return _closeTask ??= CloseCoreAsync();
        }
    }

    private async Task CloseCoreAsync()
    {
        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 已断开:目标状态一致
        }

        await server.DisposeAsync();
        try
        {
            await process.StopAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            log.Error($"[helper-ipc] 助手进程(pid={_processId})回收失败。", exception);
        }

        await process.DisposeAsync();
    }
}
