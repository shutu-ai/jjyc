using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Qingniao.Core.Ipc;
using Qingniao.Core.Logging;

namespace Qingniao.Viewer.Tray;

/// <summary>一次信任询问(服务 → 托盘,T6 协议 trust-request 帧的解出结果;UI 消费即 <see cref="ApprovalWindow"/>)。</summary>
/// <param name="RequestId">询问标识;应答(<see cref="TrustPromptClient.SendAnswerAsync"/>)须带回同值。</param>
/// <param name="Fingerprint">请求连接的设备指纹全串(16 个十六进制字符)。</param>
/// <param name="ProposedName">批准后服务端将记下的显示名。</param>
/// <param name="TimeoutSeconds">协调器时限(生产 60s);逾期未应答服务端按拒绝处理。</param>
public sealed record TrustPromptRequestEventArgs(string RequestId, string Fingerprint, string ProposedName, int TimeoutSeconds);

/// <summary>托盘 ↔ 服务询问通道的可达状态(托盘图标 Offline / 其余态的输入之一)。</summary>
public enum TrustChannelState
{
    /// <summary>通道未建立(服务不可达 / 服务端核验未过 / 断线重连退避中)。</summary>
    Offline = 0,

    /// <summary>已连上且通过服务端身份核验的挂机连接在位。</summary>
    Connected = 1,
}

/// <param name="State">跃迁后的通道状态。</param>
public sealed record TrustChannelStateEventArgs(TrustChannelState State);

/// <summary>
/// 托盘侧信任询问管道客户端(M3A-T10):连接服务端 T6 管道(<see cref="PipeName"/>,与 Qingniao.Service 的
/// <c>TrustIpcServer</c> 同名契约)后<b>静默挂机</b>(绝不先开口——服务端按 250ms 意图嗅探窗把静默连接判为询问挂机),
/// 收 <c>trust-request</c> 行转成 <see cref="PromptReceived"/> 事件,<see cref="SendAnswerAsync"/> 送回
/// <c>trust-answer</c> 行(应答载荷与 TrustIpcServer.TryMatchAnswer 的解析契约一致)。
/// <para><b>断线自动重连</b>(T6/R10 契约):已核验连接上的干净 EOF = 服务端「连接用毕即断」的每询问收尾——
/// 记 Info、不掉 Offline、不退避,立即重挂机;其余失败(服务未装、协议违例、核验未过等)按 <see cref="ReconnectBackoff"/>
/// (1 秒,远小于服务端 2s attach 窗口)退避重连;ERROR_PIPE_BUSY 由 <see cref="NamedPipeClientStream.ConnectAsync"/>
/// 内部等待吸收,循环永不退出,只以 <see cref="DisposeAsync"/> 收场。</para>
/// <para><b>R9 残余裁定(服务端身份核验,fail-closed)</b>:连接后即刻取管道服务端 PID
/// (<c>GetNamedPipeServerProcessId</c>)并经 <see cref="ServerProcessVerifier"/> 核验「这就是本机服务进程」——
/// 生产默认策略(<see cref="DefaultServerPolicy"/>)= 进程令牌为 SYSTEM,或镜像路径与已安装服务
/// (<see cref="ServiceName"/>,SCM ImagePath)一致;核验不通过(含查询失败)<b>不显示其喂来的任何询问</b>,
/// 断开并记 Warn,退避后重连。空闲期服务端第 2 实例槽可被本机交互用户占位冒充听端——此核验即该残余风险的兜底。</para>
/// <para><b>线程与 WPF</b>:读取在管道后台线程上;<see cref="PromptReceived"/> / <see cref="ChannelStateChanged"/>
/// 经构造时捕获的 <see cref="SynchronizationContext"/>(WPF UI 线程 = Dispatcher)投递,无上下文(测试 / 控制台)
/// 时在管道线程直接引发;订阅者异常被记录,不杀伤重连循环。</para>
/// <para><b>信任管理命令</b>(M3A-T12,<see cref="ITrustCommandClient"/>;R13 裁定):命令与询问挂机是两种连接,
/// 互不复用——每个命令方法开一条<b>短命命令连接</b>:连接 → 服务端 PID 核验(与挂机连接同一道门)→ <b>立即</b>发首条
/// 命令(服务端 250ms 首帧意图嗅探窗内)→ 读一条应答 → 就地断开(服务端命令会话读到 EOF 随即收摊)。绝不走挂机
/// 连接发命令(挂机连接没有服务端读者,发了也无人应答),也绝不驻留命令连接(服务端实例上限 2,命令连接驻留会把
/// 询问挂机挤出名额)。命令彼此经内部信号量串行(一次至多一条命令连接,与实例上限的设计口径一致);
/// 「无应答然后 EOF」、error 应答、应答形状非法、核验未过一律 <see cref="TrustCommandFailedException"/> 上抛,
/// 绝不静默当作成功。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TrustPromptClient : IAsyncDisposable, ITrustCommandClient
{
    /// <summary>管道名(不含 <c>\\.\pipe\</c> 前缀;与 Qingniao.Service.Ipc.TrustIpcServer.PipeName 逐字一致)。</summary>
    public const string PipeName = "qingniao-tray-control";

    /// <summary>信任询问管道协议版本(与服务端 ProtocolVersion 一致)。</summary>
    public const int ProtocolVersion = 1;

    /// <summary>询问消息类型(服务 → 托盘)。</summary>
    internal const string RequestMessageType = "trust-request";

    /// <summary>应答消息类型(托盘 → 服务)。</summary>
    internal const string AnswerMessageType = "trust-answer";

    /// <summary>命令消息类型(托盘 → 服务;M3A-T12,与 Qingniao.Service.Ipc.TrustIpcServer 同名常量逐字一致,
    /// TrustPromptClientTests 钉住两侧相等)。</summary>
    internal const string ListCommandType = "trust-list";

    internal const string RevokeCommandType = "revoke";

    internal const string UndenyCommandType = "undeny";

    internal const string RenameCommandType = "rename";

    /// <summary>状态观察命令(M3A-T12 R17):应答 mesh 状态与会话进行中布尔。</summary>
    internal const string StatusCommandType = "status";

    /// <summary>命令应答消息类型(服务 → 托盘;与 TrustIpcServer 同名常量逐字一致)。</summary>
    internal const string ListResultMessageType = "trust-list-result";

    internal const string StatusResultMessageType = "status-result";

    internal const string OkReplyType = "ok";

    internal const string ErrorReplyType = "error";

    /// <summary>已安装服务(本机被控端)的 SCM 服务名(T13 安装口径:sc create jjyc …)。</summary>
    public const string ServiceName = "jjyc";

    /// <summary>已安装服务的注册表键(SYSTEM\CurrentControlSet\Services\&lt;服务名&gt;),ImagePath 即服务镜像。</summary>
    internal const string ServiceRegistryKeyPath = @"SYSTEM\CurrentControlSet\Services\" + ServiceName;

    /// <summary>断线重连退避(1s;远小于服务端 attach 窗口 2s——R10:不触托盘重连节奏契约)。</summary>
    internal static readonly TimeSpan ReconnectBackoff = TimeSpan.FromSeconds(1);

    /// <summary>单次连接尝试的上限(管道名不存在时 ConnectAsync 到点失败,进入退避)。</summary>
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>命令应答等待上限(M3A-T12):命令连接短命,应答超时按失败收场(连接就地关闭),界面不得无限挂起。</summary>
    internal static readonly TimeSpan CommandReplyTimeout = TimeSpan.FromSeconds(5);

    /// <summary>服务端 PID 核验缝:给定管道服务端进程 PID,返回「这是本机服务进程」判定;false = fail-closed。</summary>
    public delegate bool ServerProcessVerifier(int serverProcessId);

    private const int ProcessQueryLimitedInformation = 0x1000;

    private const uint TokenQuery = 0x0008;

    private static readonly SecurityIdentifier LocalSystemSid = new(WellKnownSidType.LocalSystemSid, null);

    private readonly string _pipeName;

    private readonly ILog _log;

    private readonly ServerProcessVerifier _verifyServer;

    /// <summary>构造时捕获的 UI 上下文(WPF);事件经它投递到 Dispatcher,null = 管道线程直接引发。</summary>
    private readonly SynchronizationContext? _uiContext;

    private readonly object _gate = new();

    private readonly object _lifecycleGate = new();

    private Connection? _current;

    private string? _pendingRequestId;

    /// <summary>命令连接闸(M3A-T12):命令彼此串行,同一时刻至多一条命令连接(服务端实例上限 2 的设计口径:
    /// 挂机连接 + 一条命令连接并存,命令连接驻留会挤掉询问挂机的名额)。</summary>
    private readonly SemaphoreSlim _commandGate = new(1, 1);

    private CancellationTokenSource? _lifetime;

    private Task? _loop;

    private TrustChannelState _publishedState = TrustChannelState.Offline;

    private bool _disposed;

    /// <summary>构造(生产):管道名取 <see cref="PipeName"/>,服务端核验取生产默认策略。</summary>
    public TrustPromptClient(ILog log, ServerProcessVerifier? verifyServerPid = null)
        : this(PipeName, log, verifyServerPid)
    {
    }

    /// <summary>构造(显式管道名与核验缝;测试注入)。</summary>
    internal TrustPromptClient(string pipeName, ILog log, ServerProcessVerifier? verifyServerPid = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentNullException.ThrowIfNull(log);
        _pipeName = pipeName;
        _log = log;
        _verifyServer = verifyServerPid ?? DefaultServerPolicy;
        _uiContext = SynchronizationContext.Current;
    }

    /// <summary>服务端核验通过的挂机连接送来询问时触发(已按构造线程的 SynchronizationContext 投递)。</summary>
    public event EventHandler<TrustPromptRequestEventArgs>? PromptReceived;

    /// <summary>通道可达状态跃迁时触发(仅状态变化时;同上投递)。托盘图标状态映射据此感知服务可达性。</summary>
    public event EventHandler<TrustChannelStateEventArgs>? ChannelStateChanged;

    /// <summary>生产默认核验策略:服务端进程为 SYSTEM,或其镜像与已安装服务(<see cref="ServiceName"/>)一致。</summary>
    internal static bool DefaultServerPolicy(int serverProcessId) =>
        IsLocalSystemProcess(serverProcessId) || MatchesInstalledServiceImage(serverProcessId);

    /// <summary>进程令牌用户是否为 LocalSystem(服务形态的 SCM 托管进程);查询失败一律 false(fail-closed)。</summary>
    internal static bool IsLocalSystemProcess(int processId)
    {
        try
        {
            using var process = OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, (uint)processId);
            if (process.IsInvalid || !OpenProcessToken(process, TokenQuery, out var token))
                return false;

            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                return identity.User?.Equals(LocalSystemSid) == true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false; // 身份无法证实即不证实(fail-closed)
        }
    }

    /// <summary>进程镜像路径与已安装服务 ImagePath 是否一致(dev 控制台形态的兜底核验分支)。</summary>
    internal static bool MatchesInstalledServiceImage(int processId) =>
        ImagePathsEqual(TryGetProcessImagePath(processId), TryGetInstalledServiceImagePath());

    /// <summary>读进程镜像路径(QueryFullProcessImageName,受限查询权);失败返回 null。</summary>
    internal static string? TryGetProcessImagePath(int processId)
    {
        const int bufferChars = 1024;
        try
        {
            using var process = OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, (uint)processId);
            if (process.IsInvalid)
                return null;

            var buffer = new char[bufferChars];
            uint length = (uint)buffer.Length; // in/out:size 先入缓冲容量,返回为实际长度
            if (!QueryFullProcessImageName(process, 0, buffer, ref length) || length == 0)
                return null;

            return new string(buffer, 0, (int)length);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>读已安装服务的 SCM ImagePath(HKLM,缺服务 / 无权限返回 null)。</summary>
    internal static string? TryGetInstalledServiceImagePath()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(ServiceRegistryKeyPath);
            return NormalizeImagePath(key?.GetValue("ImagePath") as string);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>把命令行形态的镜像(<c>"C:\x\s.exe" --service</c> / 裸路径带参 / 裸路径)归一为纯路径;空白返回 null。</summary>
    internal static string? NormalizeImagePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var value = raw.Trim();
        if (value.StartsWith('"'))
        {
            var close = value.IndexOf('"', 1);
            return close > 1 ? value[1..close] : value.Trim('"');
        }

        var exeIndex = value.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exeIndex >= 0 ? value[..(exeIndex + ".exe".Length)] : value;
    }

    /// <summary>镜像路径相等:两侧都非空且忽略大小写。</summary>
    internal static bool ImagePathsEqual(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left)
        && !string.IsNullOrWhiteSpace(right)
        && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>启动:后台循环连接 → 核验 → 挂机收询问;断线 1s 退避重连。只允许调用一次。</summary>
    /// <exception cref="InvalidOperationException">已启动过。</exception>
    /// <exception cref="ObjectDisposedException">已释放。</exception>
    public void Start()
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_lifetime is not null)
                throw new InvalidOperationException("TrustPromptClient 已启动,不可重复 Start。");

            _lifetime = new CancellationTokenSource();
            _loop = Task.Run(() => RunAsync(_lifetime!.Token));
        }
    }

    /// <summary>
    /// 对当前挂机连接送出一条应答(<c>trust-answer</c>,requestId 原样带回)。仅当该 requestId 正是
    /// 当前连接上在途的询问时才写管道——通道已断开、连接已被新询问取代的陈旧 requestId 一律拒绝
    /// (<see cref="InvalidOperationException"/>;服务端对迟到 / 串线应答本就按忽略处置)。
    /// </summary>
    public async Task SendAnswerAsync(string requestId, bool approved, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        Connection connection;
        lock (_gate)
        {
            if (_current is null || _pendingRequestId != requestId)
            {
                throw new InvalidOperationException(
                    $"询问 {requestId} 已失效(通道断开或已被新询问取代),不送应答。");
            }

            connection = _current;
        }

        await connection.Codec.WriteControlAsync(
            new HelperControlMessage
            {
                Type = AnswerMessageType,
                Body = JsonSerializer.SerializeToElement(new { v = ProtocolVersion, requestId, approved }),
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>释放:停止重连循环、关闭在挂连接;在途读取经取消与关闭收场。幂等。</summary>
    public async ValueTask DisposeAsync()
    {
        Task? loop;
        lock (_lifecycleGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _lifetime?.Cancel();
            loop = _loop;
        }

        Connection? connection;
        lock (_gate)
        {
            connection = _current;
            _current = null;
            _pendingRequestId = null;
        }

        if (connection is not null)
            await connection.Pipe.DisposeAsync().ConfigureAwait(false);

        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
                _log.Warn("[trust-tray] 重连循环未能在 3s 限内收口(管道读取僵持);资源随进程退出回收。");
            }
        }

        _lifetime?.Dispose();
    }

    // ------------------------------------------------------------ 信任管理命令(M3A-T12;R13 短命命令连接)

    /// <inheritdoc/>
    public async Task<IReadOnlyList<TrustEntryDto>> ListAsync(CancellationToken cancellationToken = default)
    {
        var reply = await SendCommandAsync(Command(ListCommandType, new { v = ProtocolVersion }), cancellationToken)
            .ConfigureAwait(false);
        return reply.Message.Type switch
        {
            ListResultMessageType => ParseTrustList(reply.Message.Body),
            ErrorReplyType => throw ErrorReply(reply),
            _ => throw UnexpectedReply(reply, ListResultMessageType),
        };
    }

    /// <inheritdoc/>
    public Task RevokeAsync(string fingerprint, CancellationToken cancellationToken = default) =>
        SendFingerprintCommandAsync(RevokeCommandType, fingerprint, cancellationToken);

    /// <inheritdoc/>
    public Task UndenyAsync(string fingerprint, CancellationToken cancellationToken = default) =>
        SendFingerprintCommandAsync(UndenyCommandType, fingerprint, cancellationToken);

    /// <inheritdoc/>
    public async Task RenameAsync(string fingerprint, string displayName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName); // 服务端同拒空白名;客户端先拒一次(边界校验)
        await SendOkCommandAsync(
            Command(RenameCommandType, new { v = ProtocolVersion, fingerprint, displayName }),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<ServiceStatusDto> QueryStatusAsync(CancellationToken cancellationToken = default)
    {
        var reply = await SendCommandAsync(Command(StatusCommandType, new { v = ProtocolVersion }), cancellationToken)
            .ConfigureAwait(false);
        return reply.Message.Type switch
        {
            StatusResultMessageType => ParseStatus(reply.Message.Body),
            ErrorReplyType => throw ErrorReply(reply),
            _ => throw UnexpectedReply(reply, StatusResultMessageType),
        };
    }

    /// <summary>发一条指纹命令(revoke / undeny):ok 即成功,error 的 message 原样进异常,不静默。</summary>
    private Task SendFingerprintCommandAsync(string commandType, string fingerprint, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        return SendOkCommandAsync(
            Command(commandType, new { v = ProtocolVersion, fingerprint }), cancellationToken);
    }

    /// <summary>发一条以 ok / error 应答的命令;error 的 message 原样保留,其余应答类型 fail-closed。</summary>
    private async Task SendOkCommandAsync(HelperControlMessage command, CancellationToken cancellationToken)
    {
        var reply = await SendCommandAsync(command, cancellationToken).ConfigureAwait(false);
        switch (reply.Message.Type)
        {
            case OkReplyType:
                return;
            case ErrorReplyType:
                throw ErrorReply(reply);
            default:
                throw UnexpectedReply(reply, OkReplyType);
        }
    }

    /// <summary>
    /// 一条命令的完整短命连接(R13 裁定的命令连接形态):连接 → 服务端 PID 核验(与询问挂机同一道门)→
    /// <b>立即</b>发首条命令(服务端 250ms 首帧意图嗅探窗内可辨)→ 读一条应答 → 就地断开(服务端命令会话读到
    /// EOF 随即收摊)。命令彼此经 <see cref="_commandGate"/> 串行(服务端实例上限 2 的设计口径:挂机连接 +
    /// 一条命令连接并存)。任何失败——连不上、核验未过、「无应答然后 EOF」、应答超时、应答形状非法——一律
    /// <see cref="TrustCommandFailedException"/> 上抛(绝不静默当作成功),连接一律就地关闭,不留半开实例。
    /// </summary>
    private async Task<HelperControlLine> SendCommandAsync(HelperControlMessage command, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        NamedPipeClientStream? pipe = null;
        var connected = false; // 连接建立且核验通过后置位:此后任何失败 = 命令可能已在途,结局未知(不得谎报「连不上」)
        try
        {
            pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync((int)ConnectTimeout.TotalMilliseconds, cancellationToken).ConfigureAwait(false);
            if (!TryVerifyServerIdentity(pipe, out var serverPid, channel: "命令连接"))
            {
                // R9 门对命令连接同样有效:身份证实不了就当不是服务——命令绝不发出,断开(fail-closed)
                throw new TrustCommandFailedException(
                    $"命令连接的服务端核验未通过(pid={serverPid} 不是本机服务进程),命令未发出(fail-closed)。");
            }

            connected = true;
            var codec = new HelperPipeCodec(pipe);
            await codec.WriteControlAsync(command, cancellationToken).ConfigureAwait(false); // 核验通过后立即发

            using var replyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            replyDeadline.CancelAfter(CommandReplyTimeout);
            HelperPipeMessage message;
            try
            {
                message = await codec.ReadAsync(replyDeadline.Token).ConfigureAwait(false);
            }
            catch (EndOfStreamException exception)
            {
                // R13:「无应答然后 EOF」= 失败——命令结局无法确认,绝不当作成功
                throw new TrustCommandFailedException("服务端未应答命令即断开,命令结局无法确认,不当作成功。", exception);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TrustCommandFailedException($"服务未在 {CommandReplyTimeout.TotalSeconds:0} 秒内应答命令。");
            }

            return message is HelperControlLine line
                ? line
                : throw new TrustCommandFailedException("命令应答收到帧消息(协议违例),fail-closed。");
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not TrustCommandFailedException)
        {
            // 连不上(服务未装 / 名额占满到点)与通道故障:统一包成命令失败,调用方如实呈现;
            // 连接已建立后的失败(写出中断 / 应答读取故障 / 应答形状非法)命令可能已在途——结局未知,
            // 不得谎报「连不上」(对 revoke 而言「连不上」暗示未执行,是危险的谎话)
            throw connected
                ? new TrustCommandFailedException(
                    $"命令连接已建立,但命令交付 / 应答失败({exception.GetType().Name}:{exception.Message})," +
                    "命令结局无法确认,不当作成功。",
                    exception)
                : new TrustCommandFailedException($"无法连接信任服务(管道 {_pipeName}):{exception.Message}", exception);
        }
        finally
        {
            if (pipe is not null)
            {
                // 应答到手(或失败):命令连接就地断开,不驻留。释放异常不得吞掉闸的放开——
                // 否则后续所有命令(含计时的 status 轮询等待)永久卡死
                try
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _log.Warn($"[trust-tray] 命令连接释放异常(已忽略,闸照常放开):{exception.Message}。");
                }
            }

            _commandGate.Release();
        }
    }

    /// <summary>解 trust-list-result 体:trusted[] + denied[] 各条 {fingerprint, displayName};任一不符即 fail-closed。</summary>
    private static IReadOnlyList<TrustEntryDto> ParseTrustList(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("trusted", out var trusted)
            || !body.TryGetProperty("denied", out var denied)
            || trusted.ValueKind != JsonValueKind.Array
            || denied.ValueKind != JsonValueKind.Array)
        {
            throw new TrustCommandFailedException("trust-list-result 的形状非法(缺 trusted / denied 数组),fail-closed。");
        }

        var entries = new List<TrustEntryDto>();
        AppendEntries(trusted, isDenied: false, entries);
        AppendEntries(denied, isDenied: true, entries);
        return entries;
    }

    private static void AppendEntries(JsonElement array, bool isDenied, List<TrustEntryDto> into)
    {
        foreach (var entry in array.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("fingerprint", out var fingerprint)
                || fingerprint.ValueKind != JsonValueKind.String
                || fingerprint.GetString() is not { Length: > 0 } value
                || !entry.TryGetProperty("displayName", out var displayName)
                || displayName.ValueKind != JsonValueKind.String)
            {
                throw new TrustCommandFailedException("trust-list-result 的条目形状非法(fail-closed)。");
            }

            into.Add(new TrustEntryDto(value, displayName.GetString()!, isDenied));
        }
    }

    /// <summary>解 status-result 体:sessionActive(布尔,必须)+ state / reason(字符串或 null);任一不符即 fail-closed。</summary>
    private static ServiceStatusDto ParseStatus(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("sessionActive", out var sessionActive)
            || sessionActive.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new TrustCommandFailedException("status-result 的形状非法(缺 sessionActive 布尔),fail-closed。");
        }

        return new ServiceStatusDto(
            OptionalString(body, "state"),
            OptionalString(body, "reason"),
            sessionActive.ValueKind == JsonValueKind.True);
    }

    /// <summary>可选字符串字段:缺省或 JSON null(如「mesh 运行时未接线」)如实为 null,消费方按未知呈现。</summary>
    private static string? OptionalString(JsonElement body, string name) =>
        body.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static HelperControlMessage Command(string type, object body) => new()
    {
        Type = type,
        Body = JsonSerializer.SerializeToElement(body),
    };

    /// <summary>把服务端 error 应答转成命令失败:message 原样保留(服务端语义错误可修复重试,如实呈现)。</summary>
    private static TrustCommandFailedException ErrorReply(HelperControlLine reply)
    {
        var message = reply.Message.Body.ValueKind == JsonValueKind.Object
            && reply.Message.Body.TryGetProperty("message", out var element)
            && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;
        return new TrustCommandFailedException(
            message is { Length: > 0 } text ? $"服务端拒绝:{text}" : "服务端以 error 应答,但未附原因。");
    }

    private static TrustCommandFailedException UnexpectedReply(HelperControlLine reply, string expectedType) =>
        new($"命令应答类型不符(期望 {expectedType},收到 {reply.Message.Type}),fail-closed。");

    // ------------------------------------------------------------ 连接循环

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Connection? connection = null;
            var wasConnected = false;
            var expectedClose = false;
            try
            {
                var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await pipe.ConnectAsync((int)ConnectTimeout.TotalMilliseconds, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                if (!TryVerifyServerIdentity(pipe, out var serverPid))
                {
                    // R9:身份证实不了就当不是服务——断开、不显示任何询问、照常退避重试
                    await pipe.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    connection = new Connection(pipe, new HelperPipeCodec(pipe));
                    PublishConnection(connection);
                    ReportState(TrustChannelState.Connected, serverPid);
                    wasConnected = true;
                    await ReadLoopAsync(connection, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (EndOfStreamException) when (wasConnected)
            {
                // 服务端 T6 契约「连接用毕即断」:每轮询问(应答送达或协调器放弃)都以服务端干净断开收尾——
                // 属预期收尾,不记 Warn、不掉 Offline(服务明明在跑)、不退避,立即重挂机(服务端取用前已补位监听)
                expectedClose = true;
                _log.Info("[trust-tray] 询问通道被服务端用毕关闭(T6 每询问一次 attach 契约),立即重挂机。");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // 服务未装(管道名不存在)、核验失败重试、协议违例、连接被并发展开替换……一律退避重连
                _log.Warn($"[trust-tray] 询问通道一轮失败({exception.GetType().Name}:{exception.Message}),{ReconnectBackoff.TotalSeconds:0.#} 秒后重连。");
            }
            finally
            {
                if (connection is not null)
                {
                    DiscardConnection(connection);
                    await connection.Pipe.DisposeAsync().ConfigureAwait(false); // EOF / 违例 / 取消:管道一律就地关闭,不留半开实例
                }
            }

            if (expectedClose)
                continue; // 干净收尾:跳过 Offline 与退避,马上重挂机

            ReportState(TrustChannelState.Offline, null);
            try
            {
                await Task.Delay(ReconnectBackoff, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>取管道服务端 PID 并核验「这就是本机服务进程」;查询失败同样视为未通过(fail-closed)。
    /// <paramref name="channel"/> 仅用于日志措辞(询问挂机 / 命令连接同走这道门)。</summary>
    private bool TryVerifyServerIdentity(NamedPipeClientStream pipe, out int serverPid, string channel = "询问通道")
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid))
        {
            serverPid = 0;
            _log.Warn($"[trust-tray] {channel}服务端 PID 查询失败(Win32={Marshal.GetLastWin32Error()}),核验未通过,断开(fail-closed)。");
            return false;
        }

        serverPid = (int)pid;
        if (_verifyServer(serverPid))
            return true;

        _log.Warn($"[trust-tray] {channel}服务端核验未通过(pid={serverPid} 不是本机服务进程),断开(fail-closed)。");
        return false;
    }

    private async Task ReadLoopAsync(Connection connection, CancellationToken cancellationToken)
    {
        while (true)
        {
            var message = await connection.Codec.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (message is not HelperControlLine line
                || line.Message.Type != RequestMessageType
                || !TryParseRequest(line.Message.Body, out var request))
            {
                // 挂机连接上只允许出现合法 trust-request;其余一切(命令应答、帧消息、坏形状)按协议违例断开
                throw new HelperPipeProtocolException(
                    $"询问通道收到非询问帧({Describe(message)}),连接终止(fail-closed)。");
            }

            SetPendingRequest(connection, request.RequestId);
            RaisePrompt(request);
        }
    }

    /// <summary>解 trust-request 体:v / requestId / fingerprint / proposedName / timeoutSeconds,任一不符即 false(fail-closed)。</summary>
    private static bool TryParseRequest(JsonElement body, out TrustPromptRequestEventArgs request)
    {
        request = new TrustPromptRequestEventArgs(string.Empty, string.Empty, string.Empty, 0);
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("v", out var version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var protocolVersion)
            || protocolVersion != ProtocolVersion
            || !body.TryGetProperty("requestId", out var requestIdElement)
            || requestIdElement.ValueKind != JsonValueKind.String
            || requestIdElement.GetString() is not { Length: > 0 } requestId
            || !body.TryGetProperty("fingerprint", out var fingerprintElement)
            || fingerprintElement.ValueKind != JsonValueKind.String
            || fingerprintElement.GetString() is not { Length: > 0 } fingerprint
            || !body.TryGetProperty("proposedName", out var proposedNameElement)
            || proposedNameElement.ValueKind != JsonValueKind.String
            || proposedNameElement.GetString() is not { Length: > 0 } proposedName
            || !body.TryGetProperty("timeoutSeconds", out var timeoutElement)
            || timeoutElement.ValueKind != JsonValueKind.Number
            || !timeoutElement.TryGetInt32(out var timeoutSeconds)
            || timeoutSeconds <= 0)
        {
            return false;
        }

        request = new TrustPromptRequestEventArgs(requestId, fingerprint, proposedName, timeoutSeconds);
        return true;
    }

    private static string Describe(HelperPipeMessage message) => message switch
    {
        HelperControlLine line => $"type={line.Message.Type}",
        HelperVideoFrame => "帧消息",
        _ => message.GetType().Name,
    };

    // ------------------------------------------------------------ 连接与事件投递

    private sealed record Connection(NamedPipeClientStream Pipe, HelperPipeCodec Codec);

    private void PublishConnection(Connection connection)
    {
        lock (_gate)
        {
            _current = connection;
            _pendingRequestId = null;
        }
    }

    private void SetPendingRequest(Connection connection, string requestId)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_current, connection))
                _pendingRequestId = requestId;
        }
    }

    private void DiscardConnection(Connection connection)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_current, connection))
            {
                _current = null;
                _pendingRequestId = null;
            }
        }
    }

    private void RaisePrompt(TrustPromptRequestEventArgs eventArgs) =>
        Dispatch(() => PromptReceived?.Invoke(this, eventArgs));

    private void ReportState(TrustChannelState state, int? serverPid)
    {
        lock (_gate)
        {
            if (_publishedState == state)
                return;
            _publishedState = state;
        }

        if (state == TrustChannelState.Connected)
            _log.Info($"[trust-tray] 询问通道已连上并核验通过(pid={serverPid}),挂机等待询问。");
        else
            _log.Info("[trust-tray] 询问通道离线(服务不可达或核验未过);退避重连中。");
        Dispatch(() => ChannelStateChanged?.Invoke(this, new TrustChannelStateEventArgs(state)));
    }

    /// <summary>事件投递:UI 上下文存在时 Post 到 Dispatcher,否则就地引发;订阅者异常只记日志,不杀伤重连循环。</summary>
    private void Dispatch(Action dispatch)
    {
        void Guarded()
        {
            try
            {
                dispatch();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _log.Error("[trust-tray] 事件订阅者处理失败(不杀伤客户端循环)。", exception);
            }
        }

        if (_uiContext is { } context)
            context.Post(_ => Guarded(), null);
        else
            Guarded();
    }

    // ------------------------------------------------------------ 原生(服务端 PID / 进程身份;in-box kernel32 + advapi32)

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    // 原生签名恰 4 参(HANDLE, DWORD, LPWSTR, PDWORD):早期声明曾多带一个 bufferSize 出参,
    // x64 上靠调用约定巧合无害、x86 StdCall 会错位栈(审查裁定 R2,已去);lpdwSize 即 in/out 字符数。
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(
        SafeProcessHandle process, uint flags, [Out] char[] text, ref uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint desiredAccess, out SafeAccessTokenHandle token);
}
