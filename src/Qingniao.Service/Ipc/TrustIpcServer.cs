using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using Qingniao.Core.Ipc;
using Qingniao.Core.Logging;

namespace Qingniao.Service.Ipc;

/// <summary>托盘应答的解析结局(M3A-T6):按结局三分处置,不把「串线的应答」误判为协议违例。</summary>
public enum TrustAnswerMatch
{
    /// <summary>形状合法且 requestId 属于当前询问:approved 即裁决,采纳并落审计。</summary>
    Answer = 0,

    /// <summary>形状合法但 requestId 不是当前询问(迟到 / 串线的应答):忽略并继续等待,不算违例。</summary>
    WrongRequestId = 1,

    /// <summary>形状非法(类型 / 版本 / 字段不符,或收到的是帧消息):连接不可信,按协议违例处置(fail-closed)。</summary>
    Invalid = 2,
}

/// <summary>
/// 服务 ↔ 托盘的信任询问管道服务端(M3A-T6;管道名 <c>qingniao-tray-control</c>,固定):
/// 信任询问的首选呈现通道——询问从服务控制台路由到交互用户 GUI(托盘),控制台自此退居兜底。
/// <para><b>名称常驻,提示间隙不留空窗</b>(审查修复):常驻接受循环自构造起按 <see cref="ServiceIpcServer"/>
/// 的取走 / 重建先例持续「建实例 → 等连接 → 核验 → 交付 → 重建」,管道名自启动到 <see cref="DisposeAsync"/>
/// 始终注册——本机进程无法在询问间隙抢注同名管道冒充服务端(听端一侧的核验;客户端一侧对服务端 PID 的核验
/// 归托盘实现,不在本类)。就绪槽位容量 1、最新者胜:重连的托盘在询问间隙排入,陈旧连接就地释放不堆积。</para>
/// <para><b>管道 DACL</b>:SYSTEM + Administrators + Interactive 三条 FullControl 允许项,DACL 禁继承
/// (经 <see cref="HelperPipeSecurity.BuildPipeSecurity"/>)。Interactive(任意交互登录会话)只负责让托盘进程
/// 能在内核层打开管道;谁能「应答」由连接时的进程令牌用户 SID 核验收紧——两层解耦是刻意的:
/// DACL 宽、核验严,被 DACL 放进来但不该应答的连接在核验层被拒、计数、落日志(审计可追溯)。</para>
/// <para><b>连接时身份核验</b>(无 PID 钉扎——托盘是任意用户进程,不同于被钉死 PID 的会话助手):
/// <see cref="HelperPipeSecurity.TryVerifyTrustClient"/> 读客户端进程令牌的用户 SID,必须属于允许应答主体集合。
/// 集合<b>不随构造冻结</b>:按 HelperLaunch 先例每询问 / 每连接即时解析(<see cref="ResolveAllowedAnswererSids"/>,
/// 一次 WTS 查询的开销可忽略)——SCM 自启动的服务在用户尚未登录时启动、用户登录后无需重启即恢复应答能力;
/// 快速用户切换随下一次询问生效。解析结果仅在变更或为空时记 Warn(不逐条刷屏):合法授权主体 =
/// <b>本机交互登录用户</b>——服务形态取 WTS 活动控制台会话用户,同机其他用户会话的 SID 因此被拒;dev 控制台形态
/// 回落当前进程用户(且其令牌须含 Interactive 组,否则为空);SYSTEM 上无活动会话时为空集合——
/// <b>SYSTEM 不代答审批</b>,任何客户端都被拒,询问一律失败关闭。</para>
/// <para><b>首条消息后的模拟复核</b>:沿 <see cref="HelperConnection"/> 先例(M2-H)——读到第一条消息后立刻以管道
/// 模拟取客户端线程身份,与连接时核验的进程令牌用户不一致即终止连接(fail-closed),复核之前不交付任何消息。
/// 因此本类不复制该段安全关键逻辑,直接交付 <see cref="HelperConnection"/>(托盘客户端须以默认方式连接:
/// 不指定模拟级别、不用匿名 SQOS,与 <c>HelperChannel</c> 同一口径)。</para>
/// <para><b>取用复核</b>:询问方取用就绪连接时按<b>本次询问</b>解析的集合复核其用户 SID——挂机在询问间隙的
/// 连接即使核验于上一个用户的会话时代,也不得应答新用户的询问。</para>
/// <para><b>重入</b>:单会话闸保证同一时刻至多一个询问在途,<see cref="WaitForClientAsync"/> 由
/// <see cref="Qingniao.Service.Session.TrustBroker"/> 串行调用,本类不再加额外互斥;常驻接受循环是唯一的
/// 连接生产者。</para>
/// <para><b>消息协议</b>:JSON 行(与 <see cref="HelperPipeCodec"/> 的控制行同构信封,type 首位为既有线上约定):
/// 询问 <c>{"type":"trust-request","v":1,"requestId":"&lt;guid&gt;","fingerprint":"…","proposedName":"…","timeoutSeconds":60}</c>,
/// 应答 <c>{"type":"trust-answer","v":1,"requestId":"…","approved":true|false}</c>。</para>
/// <para><b>命令面多路复用</b>(M3A-T7):同一条管道承载两类流量,分辨机制 = <b>首帧意图嗅探</b>——常驻接受循环在
/// 核验后、停槽前先补位下一个监听实例(嗅探窗内名字仍常驻,不留可趁空窗),再以 <see cref="AttachIntentWindow"/> 嗅探
/// 首帧:命令客户端(trust-list / revoke / undeny / rename,客户端请求-响应)须在连接后<b>立即</b>发出首条命令,连接随即
/// 进入命令会话(<see cref="TrustCommandSession"/>:读一条命令 → 逐命令审计 → 执行 → 应答一条;不入槽、不参与询问交付);
/// 窗内静默的连接按<b>询问挂机</b>处置(照 T6 停槽,取用后由询问方独占读取——挂机连接没有服务端读者,交付与读取无竞争,
/// 挂机连接的交付至多顺延一个嗅探窗,远小于 attach 窗口)。嗅探以取消收场:连接是全新编解码器,取消发生在首个字节之前,
/// 管道与编解码器状态干净,后续读取不受影响。窗内送来的<b>非命令帧</b>(帧消息 / 未知类型 / 串线应答)按协议违例
/// fail-closed 终止——询问挂机连接绝不先开口,先开口的不是命令客户端就是冒名者(与 T6「形状非法按协议违例处置」同一口径)。
/// <b>授权口径</b>(审批修订):命令主体 = 管道允许的本机交互登录用户(连接时 SID 核验 + 首帧模拟复核),与控制台
/// Y/N 同级信任;每命令逐条审计(命令、指纹、结局、操作者 SID 与 pid),撤销记「撤销+会话终止」(R4)。</para>
/// <para>隐私:日志只含设备指纹、进程 PID、用户 SID、管道名这类公开标识,不含任何屏幕内容与密钥材料。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TrustIpcServer : IAsyncDisposable
{
    /// <summary>管道名(不含 <c>\\.\pipe\</c> 前缀;固定值,托盘按此连接)。</summary>
    public const string PipeName = "qingniao-tray-control";

    /// <summary>询问消息类型(服务 → 托盘,JSON 行的 type 字段)。</summary>
    public const string RequestMessageType = "trust-request";

    /// <summary>应答消息类型(托盘 → 服务)。</summary>
    public const string AnswerMessageType = "trust-answer";

    /// <summary>命令消息类型(托盘 → 服务,客户端请求-响应;M3A-T7):连接后立即发首条命令,同一连接可连续多条。
    /// M3A-T12 增补 <see cref="StatusCommandType"/>(R17:托盘状态的数据源,只读观察)。</summary>
    public const string ListCommandType = "trust-list";

    public const string RevokeCommandType = "revoke";

    public const string UndenyCommandType = "undeny";

    public const string RenameCommandType = "rename";

    /// <summary>状态观察命令(托盘 → 服务;M3A-T12 R17):应答 mesh 子系统状态(含 Degraded 的降级原因)与「会话进行中」布尔。</summary>
    public const string StatusCommandType = "status";

    /// <summary>命令应答消息类型(服务 → 托盘;M3A-T7):trust-list 成功以 trust-list-result 应答,status 成功以
    /// status-result 应答(M3A-T12 R17),其余成功以 ok 应答,失败一律 error。</summary>
    public const string ListResultMessageType = "trust-list-result";

    /// <summary>状态应答消息类型(服务 → 托盘;M3A-T12 R17):<c>{"state":"Active","reason":null,"sessionActive":false}</c>。</summary>
    public const string StatusResultMessageType = "status-result";

    public const string OkReplyType = "ok";

    public const string ErrorReplyType = "error";

    /// <summary>信任询问管道协议版本。</summary>
    public const int ProtocolVersion = 1;

    /// <summary>监听实例故障后的重建退避(防热循环;真实故障罕见)。</summary>
    private static readonly TimeSpan RebuildBackoff = TimeSpan.FromMilliseconds(500);

    /// <summary>首帧意图嗅探窗(M3A-T7):命令客户端须在连接后立即发出首条命令;窗内静默的连接按询问挂机处置。
    /// 250 毫秒远小于 attach 窗口(默认 2 秒)——挂机连接的交付至多顺延一个嗅探窗,不触托盘的重连节奏(T10 契约)。</summary>
    private static readonly TimeSpan AttachIntentWindow = TimeSpan.FromMilliseconds(250);

    /// <summary>管道 DACL 主体(恒定):SYSTEM、Administrators 与 Interactive(任意交互登录会话)。应答主体由连接时核验收紧。</summary>
    private static readonly IReadOnlyList<SecurityIdentifier> PipeDaclSids =
    [
        new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
        new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
    ];

    private readonly object _gate = new();

    private readonly ILog _log;

    private readonly string _pipeName;

    /// <summary>生产:原生 API 缝,应答主体每询问 / 每连接即时解析。测试注入固定集合时为 null。</summary>
    private readonly IHelperProcessApi? _processApi;

    /// <summary>测试注入的固定应答主体集合(跳过解析与变更日志);生产为 null。</summary>
    private readonly IReadOnlyList<SecurityIdentifier>? _fixedAllowedAnswererSids;

    /// <summary>应答主体解析覆盖缝(测试注入;生产恒 null):非 null 时每轮解析改为调用它——
    /// 可注入「抛出未预期异常」的解析行为,验证常驻循环对核验前处理段异常的容错(F1 修复回归)。
    /// 构造后、首个客户端连上之前设置即无竞态(解析只发生在等连接成功之后)。</summary>
    internal Func<(IReadOnlyList<SecurityIdentifier> Answerers, string Source)>? AnswererResolutionOverride { get; set; }

    /// <summary>信任管理命令的执行缝(命令面语义;M3A-T7)。null = 未接线:命令一律 error 应答。</summary>
    private volatile ITrustCommandExecutor? _commands;

    /// <summary>服务端生命周期令牌:释放时取消常驻接受循环与在途等待(只 Cancel 不 Dispose——在途任务可能仍持有其令牌)。</summary>
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>已通过核验、等待询问方取用的托盘连接(容量 1,最新者胜;常驻接受循环是唯一生产者)。</summary>
    private readonly Channel<HelperConnection> _ready = Channel.CreateBounded<HelperConnection>(1);

    /// <summary>在途的信任命令会话(M3A-T7):释放时逐一收尾;会话完成后自摘。</summary>
    private readonly List<Task> _commandSessions = [];

    /// <summary>常驻接受循环:名称常驻,提示间隙不留空窗;构造即启动,DisposeAsync 收尾。</summary>
    private readonly Task _acceptLoop;

    /// <summary>下一次待用的监听实例(无则循环内重建);null = 实例在循环手里或已交出。</summary>
    private NamedPipeServerStream? _listening;

    /// <summary>上次解析的应答主体键(去重日志:仅变更或为空时记 Warn)。</summary>
    private string? _lastAnswererKey;

    private int _rejectedClientCount;

    private bool _disposed;

    /// <summary>构造:常驻监听即刻可用;允许应答主体不在此冻结——每询问 / 每连接即时解析。</summary>
    public TrustIpcServer(ILog log)
        : this(PipeName, new WindowsHelperProcessApi(), null, log)
    {
    }

    /// <summary>构造(显式原生 API 缝):按 HelperLaunch 先例每询问 / 每连接即时解析允许应答主体。</summary>
    internal TrustIpcServer(string pipeName, IHelperProcessApi processApi, ILog log)
        : this(pipeName, processApi, null, log)
    {
    }

    /// <summary>构造并以显式的固定应答主体集合运行(测试注入;跳过解析与变更日志)。</summary>
    internal TrustIpcServer(string pipeName, IReadOnlyCollection<SecurityIdentifier> allowedAnswererSids, ILog log)
        : this(pipeName, null, allowedAnswererSids, log)
    {
    }

    /// <summary>构造并以显式的固定应答主体集合与命令执行缝运行(测试注入;M3A-T7 命令面)。</summary>
    internal TrustIpcServer(string pipeName, IReadOnlyCollection<SecurityIdentifier> allowedAnswererSids, ITrustCommandExecutor commands, ILog log)
        : this(pipeName, null, allowedAnswererSids, commands, log)
    {
    }

    private TrustIpcServer(string pipeName, IHelperProcessApi? processApi, IReadOnlyCollection<SecurityIdentifier>? fixedAllowedAnswererSids, ILog log)
        : this(pipeName, processApi, fixedAllowedAnswererSids, commands: null, log)
    {
    }

    private TrustIpcServer(string pipeName, IHelperProcessApi? processApi, IReadOnlyCollection<SecurityIdentifier>? fixedAllowedAnswererSids, ITrustCommandExecutor? commands, ILog log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentNullException.ThrowIfNull(log);
        _pipeName = pipeName;
        _processApi = processApi;
        _commands = commands;
        // 空的应答主体集合是合法状态(服务形态且无人登录:无人可应答,询问一律失败关闭),不抛、不阻断服务启动
        _fixedAllowedAnswererSids = fixedAllowedAnswererSids is null ? null : [.. fixedAllowedAnswererSids.DistinctBy(sid => sid.Value)];
        _log = log;
        _listening = CreateListeningPipe();
        _acceptLoop = Task.Run(RunAcceptLoopAsync);
    }

    /// <summary>被拒绝的客户端连接数(应答主体核验不通过,含取用复核;单调递增,观察信号)。</summary>
    public int RejectedClientCount => Volatile.Read(ref _rejectedClientCount);

    /// <summary>接线信任管理命令的执行缝(构造后、首个命令到达前调用;M3A-T7,Program 组合根在协调器建成后接线)。
    /// 未接线期间的命令一律 error 应答(消息注明未配置),不终止连接。</summary>
    internal void AttachCommandExecutor(ITrustCommandExecutor executor)
    {
        ArgumentNullException.ThrowIfNull(executor);
        _commands = executor;
    }

    /// <summary>信任管道的 DACL(恒定内容;构造与常驻循环重建实例共用同一份,测试据此断言)。</summary>
    internal static PipeSecurity CreatePipeDacl() => HelperPipeSecurity.BuildPipeSecurity(PipeDaclSids);

    /// <summary>实例上限 = 2:询问在途的连接(调用方持有)+ 一个待用监听实例并存,管道名始终有活动实例注册
    /// (提示间隙不留空窗);两个名额都在服务手里时第三方无法插建实例。空闲期只有监听实例占 1 个名额,
    /// 名额 2 是「名称常驻 + 取走/重建」机制的下限;空闲期的空余名额属残余风险,由托盘侧(T10)的服务端
    /// PID 核验兜底。</summary>
    private NamedPipeServerStream CreateListeningPipe() =>
        HelperPipeSecurity.CreateListeningPipe(_pipeName, CreatePipeDacl(), maxServerInstances: MaxServerInstances);

    /// <summary>信任管道的实例上限(见 <see cref="CreateListeningPipe"/>)。</summary>
    private const int MaxServerInstances = 2;

    /// <summary>
    /// 取用一条已通过核验的托盘客户端连接:常驻监听在询问间隙收下的就绪连接直接交付(按<b>本次询问</b>解析的
    /// 应答主体复核),否则等下一个连上并通过核验的客户端,直到超时。身份不吻合的连接由常驻循环关闭、计数并记
    /// Warn(SID 落日志),随后继续监听;冒名者消耗的是时限的一部分,无法借机延长(超时以调用起的总时限计)。
    /// </summary>
    /// <param name="timeout">attach 窗口:总等待时限(自调用起计)。</param>
    /// <exception cref="TimeoutException">时限内没有通过核验的客户端可用(TrustBroker 由此进入兜底)。</exception>
    /// <exception cref="ObjectDisposedException">服务端已释放。</exception>
    public async Task<HelperConnection> WaitForClientAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "等待时限必须为正。");
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        var answerers = ResolveAnswerersForNow(out _); // 每询问解析(变更 / 为空才记 Warn);取用复核按这份集合

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        deadline.CancelAfter(timeout);
        while (true)
        {
            HelperConnection ready;
            try
            {
                ready = await _ready.Reader.ReadAsync(deadline.Token);
            }
            // 超时:只有「截止令牌到点且调用方未取消、服务端未释放」才算;调用方取消与服务端释放引起的取消原样传播
            catch (OperationCanceledException exception) when (
                deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested && !Volatile.Read(ref _disposed))
            {
                throw new TimeoutException($"托盘客户端未在 {timeout.TotalSeconds:0.###} 秒内连上管道 {_pipeName}。", exception);
            }
            catch (ChannelClosedException)
            {
                throw new ObjectDisposedException(nameof(TrustIpcServer));
            }

            // 取用复核:快速用户切换后,旧用户时代挂机的连接不得应答新用户的询问
            if (!answerers.Contains(ready.ClientUserSid))
            {
                Interlocked.Increment(ref _rejectedClientCount);
                _log.Warn($"[trust-ipc] 已就绪的托盘用户 {ready.ClientUserSid.Value} 不在本次询问的允许应答主体内,断开(管道 {_pipeName})。");
                await ready.DisposeAsync();
                continue;
            }

            return ready;
        }
    }

    /// <summary>释放:停止常驻接受循环,关闭监听实例与挂机的连接(在途等待随之以取消结束)。幂等。</summary>
    public async ValueTask DisposeAsync()
    {
        NamedPipeServerStream? listening;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            listening = _listening;
            _listening = null;
        }

        _lifetime.Cancel(); // 先取消常驻循环与在途等待(被取走的监听实例由循环自己释放),再关仍挂在服务端上的实例
        if (listening is not null)
            DisposeQuietly(listening);

        var loop = _acceptLoop;
        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(RebuildBackoff * 10);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // 收尾超时或循环异常退出:目标状态(不再接受新连接)一致,如实留痕
                _log.Warn($"[trust-ipc] 常驻接受循环未能在时限内收尾:{exception.Message}。");
            }
        }

        // 挂机的连接就地释放(交付与释放都以 _gate 串行:此后常驻循环的交付会看到 _disposed 并自弃,不泄漏)
        List<HelperConnection> parked;
        lock (_gate)
        {
            parked = [];
            while (_ready.Reader.TryRead(out var connection))
                parked.Add(connection);
            _ready.Writer.TryComplete();
        }

        foreach (var connection in parked)
            await connection.DisposeAsync();

        // 在途命令会话随 _lifetime.Cancel 收尾(读取以取消结束,连接由会话自身释放),逐一等待、限时收口
        Task[] sessions;
        lock (_gate)
        {
            sessions = [.. _commandSessions];
        }

        foreach (var session in sessions)
        {
            try
            {
                await session.WaitAsync(RebuildBackoff * 10);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // 收尾超时或会话异常:目标状态(连接关闭、不再应答)一致,如实留痕
                _log.Warn($"[trust-ipc] 信任命令会话未能在时限内收尾:{exception.Message}。");
            }
        }
    }

    /// <summary>
    /// 常驻接受循环(唯一生产者):建实例 → 等连接 → 解析应答主体 → 核验 → <b>补位监听 + 首帧意图嗅探</b>(M3A-T7:
    /// 命令会话 / 询问挂机分辨)→ 交付 → 立即重建。管道名自启动到释放始终有活动实例注册(询问在途时交付中的连接
    /// 占一个名额、命令会话同理、重建中的失败退避不使名字注销),提示间隙不留空窗。<b>整轮主体(含核验后的
    /// 处理段——解析 / 核验 / 嗅探 / 交付)都在同一 try/catch 内</b>(M3A 终审 F1):任何一轮任何一段的未预期异常
    /// (实例名额暂时占满、监听故障、解析缝抛出等)都就地收拢实例与在手的连接、退避重试,<b>循环永不退出</b>,
    /// 只以取消收场。
    /// </summary>
    private async Task RunAcceptLoopAsync()
    {
        var lifetime = _lifetime.Token;
        var streakLogged = false; // 连续失败只记首条(如询问在途期间名额占满的预期性失败),恢复后复位
        while (!lifetime.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            HelperConnection? connection = null;
            var pastListen = false; // 本轮已过「等连接」:异常落在核验后的处理段(诊断措辞区分两段)
            try
            {
                lock (_gate)
                {
                    if (_disposed)
                        return;
                    pipe = _listening ?? CreateListeningPipe();
                    _listening = null; // 归本轮:成功交付或失败都由本轮释放
                }

                streakLogged = false;
                await pipe.WaitForConnectionAsync(lifetime);
                pastListen = true;

                var answerers = ResolveAnswerersForNow(out _); // 每连接解析(变更 / 为空才记 Warn)
                if (!HelperPipeSecurity.TryVerifyTrustClient(pipe.SafePipeHandle, answerers, out var identity, out var rejection))
                {
                    Interlocked.Increment(ref _rejectedClientCount);
                    _log.Warn($"[trust-ipc] {rejection}(管道 {_pipeName})");
                    DisposeQuietly(pipe);
                    pipe = null;
                    continue; // 立即重建:管道名不留空窗,真托盘仍可连上
                }

                connection = new HelperConnection(pipe, identity, _pipeName);
                pipe = null; // 所有权随连接移交(交付 / 竞态自弃 / 调用方用毕释放,各自负责关闭)
                _log.Info($"[trust-ipc] 托盘客户端已连上管道 {_pipeName}(pid={identity.ProcessId},用户 {identity.UserSid.Value})");

                // M3A-T7 命令面多路复用:先补位监听实例(嗅探窗内名字仍常驻),再嗅探首帧分辨意图(命令会话 / 询问挂机)
                RebuildListenerQuietly();
                var (intent, firstFrame) = await SniffAttachIntentAsync(connection);
                if (intent == AttachIntent.Rejected)
                    continue; // 连接已就地终止:立即重建,管道名不留空窗
                if (intent == AttachIntent.Command)
                {
                    TrackAndRunCommandSession(connection, firstFrame!, identity);
                    connection = null; // 所有权随命令会话移交(会话自释放)
                    continue; // 命令连接不入槽:不参与询问交付,循环顶端随即重建监听
                }

                await ParkAsync(connection); // 询问挂机(容量 1,最新者胜)后随即回到循环顶端重建监听:间隙仍无空窗
                connection = null; // 已入槽或释放竞态自弃:所有权已交出
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested || Volatile.Read(ref _disposed))
            {
                DisposeQuietly(pipe); // 释放竞态:实例就地关闭,循环退出
                if (connection is not null)
                    await connection.DisposeAsync(); // 在手连接(如嗅探被释放取消打断)就地关闭,不留孤儿
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // 创建失败(询问在途期间名额占满——预期性)、监听/等待故障,或核验后处理段的任何未预期异常
                // (F1:解析 / 核验 / 嗅探 / 交付一律不逃出循环):实例与在手的连接就地关闭,退避重建,不留半成品
                DisposeQuietly(pipe);
                if (connection is not null)
                    await connection.DisposeAsync();
                if (!streakLogged)
                {
                    _log.Warn(pastListen
                        ? $"[trust-ipc] 处理一轮连接失败({exception.GetType().Name}:{exception.Message}),退避重建(管道 {_pipeName})。"
                        : $"[trust-ipc] 监听一轮失败({exception.GetType().Name}:{exception.Message}),退避重建(管道 {_pipeName})。");
                    streakLogged = true;
                }

                try
                {
                    await Task.Delay(RebuildBackoff, lifetime);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }
        }
    }

    /// <summary>连接的 attach 意图(首帧嗅探的结局,M3A-T7)。</summary>
    private enum AttachIntent
    {
        /// <summary>窗内静默:询问挂机连接,照 T6 停槽。</summary>
        Prompt,

        /// <summary>窗内送来命令帧:进入命令会话(<paramref name="firstFrame"/> 为首条命令,不入槽)。</summary>
        Command,

        /// <summary>嗅探失败(EOF / 通道故障 / 协议违例 / 非命令首帧 / 模拟复核失败):连接已就地终止,不停槽。</summary>
        Rejected,
    }

    /// <summary>
    /// 首帧意图嗅探:核验后的连接上等首帧至 <see cref="AttachIntentWindow"/>。命令帧 → <see cref="AttachIntent.Command"/>;
    /// 静默 → <see cref="AttachIntent.Prompt"/>(询问挂机,T6 原样——挂机连接绝不先开口);其余一切(帧消息、非命令类型、
    /// EOF / 通道故障 / 协议违例 / 首帧模拟复核失败)→ <see cref="AttachIntent.Rejected">fail-closed,连接就地终止</see>
    /// (不计入连接时核验拒绝数,与 T6 同口径)。嗅探以取消收场:连接是全新编解码器,取消发生在首个字节之前,
    /// 管道与编解码器状态干净,后续读取不受影响。
    /// </summary>
    private async Task<(AttachIntent Intent, HelperControlLine? FirstFrame)> SniffAttachIntentAsync(HelperConnection connection)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        window.CancelAfter(AttachIntentWindow);
        HelperPipeMessage message;
        try
        {
            message = await connection.ReadAsync(window.Token);
        }
        catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
        {
            return (AttachIntent.Prompt, null); // 窗内静默:询问挂机连接
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Warn($"[trust-ipc] 嗅探首帧失败,连接终止:{exception.GetType().Name}:{exception.Message}(管道 {_pipeName})。");
            await connection.DisposeAsync();
            return (AttachIntent.Rejected, null);
        }

        if (message is not HelperControlLine line || !IsCommandFrame(line.Message))
        {
            // 询问挂机连接绝不先开口:先开口的不是命令客户端就是冒名者——fail-closed(与 T6 形状违例同一口径)
            _log.Warn(
                $"[trust-ipc] 嗅探窗内收到非命令首帧({(message is HelperControlLine stray ? stray.Message.Type : "帧消息")})," +
                $"连接终止(管道 {_pipeName})。");
            await connection.DisposeAsync();
            return (AttachIntent.Rejected, null);
        }

        return (AttachIntent.Command, line);
    }

    /// <summary>该控制行是否为信任管理命令(M3A-T7 命令面 + M3A-T12 R17 的 status 观察命令)。</summary>
    private static bool IsCommandFrame(HelperControlMessage message) =>
        message.Type is TrustIpcServer.ListCommandType
            or TrustIpcServer.RevokeCommandType
            or TrustIpcServer.UndenyCommandType
            or TrustIpcServer.RenameCommandType
            or TrustIpcServer.StatusCommandType;

    /// <summary>补位下一个监听实例(首帧嗅探前调用):嗅探窗内名字仍常驻——听端一侧的核验不留可趁空窗。
    /// 名额占满(询问在途 / 命令会话占用)时创建失败:名字仍由那些活动实例注册,循环顶端照既有退避再建。</summary>
    private void RebuildListenerQuietly()
    {
        lock (_gate)
        {
            if (_disposed || _listening is not null)
                return;
            try
            {
                _listening = CreateListeningPipe();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // 预期性(名额占满):名字由活动实例注册,不留空窗;循环顶端以既有退避重试
            }
        }
    }

    /// <summary>启动命令会话并登记(释放时收尾;完成后自摘)。命令会话以服务端生命周期令牌收尾。</summary>
    private void TrackAndRunCommandSession(HelperConnection connection, HelperControlLine firstFrame, HelperClientIdentity identity)
    {
        _log.Info(
            $"[trust-ipc] 命令连接进入命令会话(管道 {_pipeName},pid={identity.ProcessId},用户 {identity.UserSid.Value})。");
        var session = new TrustCommandSession(connection, firstFrame, _commands, _log, _pipeName, _lifetime.Token).RunAsync();
        lock (_gate)
        {
            _commandSessions.Add(session);
        }

        _ = session.ContinueWith(
            finished =>
            {
                lock (_gate)
                {
                    _commandSessions.Remove(finished);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>把已核验的连接放入就绪槽位。与 <see cref="DisposeAsync"/> 的排水同以 <c>_gate</c> 串行:
    /// 释放竞态下自弃,不让句柄泄漏;槽位满则旧的就地释放(陈旧连接不堆积)。</summary>
    private async Task ParkAsync(HelperConnection connection)
    {
        List<HelperConnection> doomed = [];
        lock (_gate)
        {
            if (_disposed)
            {
                doomed.Add(connection); // 释放竞态:连接立即关闭,不进槽位
            }
            else
            {
                while (_ready.Reader.TryRead(out var stale))
                    doomed.Add(stale); // 只保留最新就绪的托盘;重连的客户端在询问间隙以此「排队」
                if (!_ready.Writer.TryWrite(connection))
                    doomed.Add(connection); // 消费方恰在间隙取走:连接有主,不再滞留
            }
        }

        foreach (var stale in doomed)
            await stale.DisposeAsync();
    }

    /// <summary>本次询问 / 本次连接的允许应答主体:测试注入固定集合;生产即时解析(服务形态自启动即挂机、
    /// 用户登录后无需重启即恢复应答能力)。解析结果仅在变更或为空时记 Warn,不逐条刷屏。</summary>
    private IReadOnlyList<SecurityIdentifier> ResolveAnswerersForNow(out string source)
    {
        if (AnswererResolutionOverride is not null)
        {
            var (overrideAnswerers, overrideSource) = AnswererResolutionOverride();
            source = overrideSource;
            return overrideAnswerers;
        }

        if (_fixedAllowedAnswererSids is not null)
        {
            source = "测试注入的固定集合";
            return _fixedAllowedAnswererSids;
        }

        bool processTokenIsInteractive;
        SecurityIdentifier processUserSid;
        using (var processIdentity = WindowsIdentity.GetCurrent())
        {
            processUserSid = processIdentity.User!;
            processTokenIsInteractive = new WindowsPrincipal(processIdentity)
                .IsInRole(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null));
        }

        var answerers = ResolveAllowedAnswererSids(_processApi!, processUserSid, processTokenIsInteractive, out source);
        var key = string.Join(",", answerers.Select(sid => sid.Value));
        lock (_gate)
        {
            var changed = _lastAnswererKey != key;
            _lastAnswererKey = key;
            if (changed || answerers.Count == 0)
                _log.Warn(
                    $"[trust-ipc] 允许应答主体({answerers.Count}):{(answerers.Count == 0 ? "<空——无人可应答>" : key)};{source}。");
        }

        return answerers;
    }

    private static void DisposeQuietly(NamedPipeServerStream? pipe)
    {
        if (pipe is null)
            return; // 实例尚未创建(如名额占满的创建失败):目标状态一致
        try
        {
            pipe.Dispose();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // 实例已不可关:目标状态(不留半开实例)一致
        }
    }

    // ---------------------------------------------------------------- 协议(JSON 行,沿 HelperPipeCodec 行帧)

    /// <summary>构造一条询问消息(type 首位为 <see cref="HelperControlMessage"/> 既有线上约定;字段集合与协议文本一致)。
    /// 参数取自 <see cref="Qingniao.Service.Session.TrustPromptRequest"/>(协议层不依赖会话层类型,由调用方拆原语)。</summary>
    public static HelperControlMessage CreateRequestMessage(string fingerprint, string proposedName, int timeoutSeconds, string requestId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(proposedName);
        if (timeoutSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds), timeoutSeconds, "询问时限必须为正(秒)。");
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        return new HelperControlMessage
        {
            Type = RequestMessageType,
            Body = JsonSerializer.SerializeToElement(new
            {
                v = ProtocolVersion,
                requestId,
                fingerprint,
                proposedName,
                timeoutSeconds,
            }),
        };
    }

    /// <summary>
    /// 解析托盘的一条应答并按 <see cref="TrustAnswerMatch"/> 分类:<see cref="TrustAnswerMatch.Answer"/> 时
    /// <paramref name="approved"/> 为裁决;<see cref="TrustAnswerMatch.WrongRequestId"/> 的迟到 / 串线应答由调用方
    /// 忽略并继续等待;<see cref="TrustAnswerMatch.Invalid"/> 的形状非法由调用方按协议违例处置(fail-closed)。
    /// </summary>
    public static TrustAnswerMatch TryMatchAnswer(HelperPipeMessage message, string expectedRequestId, out bool approved)
    {
        ArgumentNullException.ThrowIfNull(message);
        approved = false;
        if (message is not HelperControlLine line || line.Message.Body.ValueKind != JsonValueKind.Object)
            return TrustAnswerMatch.Invalid; // 帧消息(信任协议上不允许)或非对象体

        var body = line.Message.Body;
        if (line.Message.Type != AnswerMessageType
            || !body.TryGetProperty("v", out var version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var protocolVersion)
            || protocolVersion != ProtocolVersion)
        {
            return TrustAnswerMatch.Invalid;
        }

        if (!body.TryGetProperty("requestId", out var requestIdElement)
            || requestIdElement.ValueKind != JsonValueKind.String
            || requestIdElement.GetString() is not { Length: > 0 } requestId)
        {
            return TrustAnswerMatch.Invalid;
        }

        if (!string.Equals(requestId, expectedRequestId, StringComparison.Ordinal))
            return TrustAnswerMatch.WrongRequestId; // 不属于本询问:忽略,继续等正确的

        if (!body.TryGetProperty("approved", out var approvedElement)
            || approvedElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return TrustAnswerMatch.Invalid;
        }

        approved = approvedElement.ValueKind == JsonValueKind.True;
        return TrustAnswerMatch.Answer;
    }

    // ---------------------------------------------------------------- 应答主体解析(审批修订)

    /// <summary>
    /// 解析允许应答信任询问的主体(审批修订:合法授权主体 = <b>本机交互登录用户</b>;不落日志——去重日志由
    /// <see cref="ResolveAnswerersForNow"/> 按「变更或为空」把关):
    /// <list type="number">
    /// <item>服务形态:WTS 活动控制台会话的用户令牌 → 其用户 SID(当前登录本机交互桌面的用户;同机其他用户会话不在内)。</item>
    /// <item>WTS 不可用且本进程即 SYSTEM(服务形态但无交互登录用户,如登录界面):空集合——SYSTEM 不代答,询问一律失败关闭。</item>
    /// <item>WTS 不可用且本进程令牌非交互登录(如服务会话里的普通用户):空集合——非「本机交互登录用户」,无人可应答。</item>
    /// <item>WTS 不可用且本进程令牌为交互登录(dev 控制台形态,无 SE_TCB 特权):当前进程用户即本机交互登录用户。</item>
    /// </list>
    /// </summary>
    internal static IReadOnlyList<SecurityIdentifier> ResolveAllowedAnswererSids(
        IHelperProcessApi api, SecurityIdentifier processUserSid, bool processTokenIsInteractive, out string source)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(processUserSid);

        var tokenReadFailure = string.Empty;
        if (api.TryGetActiveSessionToken(out var token, out var error))
        {
            try
            {
                using (token)
                using (var user = new WindowsIdentity(token.DangerousGetHandle()))
                {
                    var sessionUser = user.User!;
                    source = "活动控制台会话用户(WTS,服务形态)";
                    return [sessionUser];
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                tokenReadFailure = $"{exception.GetType().Name}:{exception.Message}"; // 按不可用回落,原因随回落口径可见
            }
        }

        var wtsUnavailable = $"WTS 不可用(Win32={error}){tokenReadFailure}";
        if (processUserSid.Equals(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)))
        {
            source = $"{wtsUnavailable},本进程为 SYSTEM:无交互登录用户,SYSTEM 不代答";
            return [];
        }

        if (!processTokenIsInteractive)
        {
            source = $"{wtsUnavailable},且当前进程令牌非交互登录(如服务会话):无人可应答";
            return [];
        }

        source = $"{wtsUnavailable};需 SE_TCB 特权,dev 控制台形态预期如此——以当前进程用户为应答主体";
        return [processUserSid];
    }
}
