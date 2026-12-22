using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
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
/// <para><b>管道 DACL</b>:SYSTEM + Administrators + Interactive 三条 FullControl 允许项,DACL 禁继承
/// (经 <see cref="HelperPipeSecurity.BuildPipeSecurity"/>)。Interactive(任意交互登录会话)只负责让托盘进程
/// 能在内核层打开管道;谁能「应答」由连接时的进程令牌用户 SID 核验收紧——两层解耦是刻意的:
/// DACL 宽、核验严,被 DACL 放进来但不该应答的连接在核验层被拒、计数、落日志(审计可追溯)。</para>
/// <para><b>连接时身份核验</b>(无 PID 钉扎——托盘是任意用户进程,不同于被钉死 PID 的会话助手):
/// <see cref="HelperPipeSecurity.TryVerifyTrustClient"/> 读客户端进程令牌的用户 SID,必须属于允许应答主体集合。
/// 集合按审批修订解析(<see cref="ResolveAllowedAnswererSids"/>):合法授权主体 = <b>本机交互登录用户</b>——
/// 服务形态取 WTS 活动控制台会话用户,同机其他用户会话的 SID 因此被拒;dev 控制台形态回落当前进程用户;
/// SYSTEM 上无活动会话时为空集合——<b>SYSTEM 不代答审批</b>,任何客户端都被拒,询问一律失败关闭。</para>
/// <para><b>首条消息后的模拟复核</b>:沿 <see cref="HelperConnection"/> 先例(M2-H)——读到第一条消息后立刻以管道
/// 模拟取客户端线程身份,与连接时核验的进程令牌用户不一致即终止连接(fail-closed),复核之前不交付任何消息。
/// 因此本类不复制该段安全关键逻辑,直接交付 <see cref="HelperConnection"/>(托盘客户端须以默认方式连接:
/// 不指定模拟级别、不用匿名 SQOS,与 <c>HelperChannel</c> 同一口径)。</para>
/// <para><b>多客户端串行</b>:沿 <see cref="ServiceIpcServer"/> 的取走 / 重建模式——每次
/// <see cref="WaitForClientAsync"/> 取走当前监听实例(无则重建),询问在途期间新客户端在管道层排队
/// (无监听实例可服务,客户端的 Connect 挂起或重试),一次只有一个询问占用一条连接。</para>
/// <para><b>消息协议</b>:JSON 行(与 <see cref="HelperPipeCodec"/> 的控制行同构信封,type 首位为既有线上约定):
/// 询问 <c>{"type":"trust-request","v":1,"requestId":"&lt;guid&gt;","fingerprint":"…","proposedName":"…","timeoutSeconds":60}</c>,
/// 应答 <c>{"type":"trust-answer","v":1,"requestId":"…","approved":true|false}</c>。</para>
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

    /// <summary>信任询问管道协议版本。</summary>
    public const int ProtocolVersion = 1;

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

    private readonly IReadOnlyList<SecurityIdentifier> _allowedAnswererSids;

    /// <summary>服务端生命周期令牌:释放时取消在途等待(只 Cancel 不 Dispose——在途任务可能仍持有其令牌)。</summary>
    private readonly CancellationTokenSource _lifetime = new();

    private NamedPipeServerStream? _listening;

    /// <summary>最近一次交付的连接(询问在途时即其连接):释放时兜底关闭,不依赖调用方先收尾。</summary>
    private HelperConnection? _delivered;

    private int _rejectedClientCount;

    private bool _disposed;

    /// <summary>构造:管道 DACL 恒为 SYSTEM + Administrators + Interactive;允许应答主体按审批修订解析
    /// (WTS 活动会话用户,dev 形态回落当前进程用户;SYSTEM 上为空集合)。</summary>
    public TrustIpcServer(ILog log)
        : this(PipeName, ResolveAllowedAnswererSids(new WindowsHelperProcessApi(), CurrentProcessUserSid(), log), log)
    {
    }

    /// <summary>构造并以显式的允许应答主体集合创建管道(测试注入;核验集合可与 DACL 解耦)。</summary>
    internal TrustIpcServer(string pipeName, IReadOnlyCollection<SecurityIdentifier> allowedAnswererSids, ILog log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentNullException.ThrowIfNull(allowedAnswererSids);
        ArgumentNullException.ThrowIfNull(log);
        _pipeName = pipeName;
        // 空的应答主体集合是合法状态(服务形态且无人登录:无人可应答,询问一律失败关闭),不抛、不阻断服务启动
        _allowedAnswererSids = [.. allowedAnswererSids.DistinctBy(sid => sid.Value)];
        _log = log;
        _listening = HelperPipeSecurity.CreateListeningPipe(pipeName, HelperPipeSecurity.BuildPipeSecurity(PipeDaclSids));
    }

    /// <summary>允许应答信任询问的主体(去重保序;合法授权主体 = 本机交互登录用户,可为空 = 无人可应答)。</summary>
    public IReadOnlyList<SecurityIdentifier> AllowedAnswererSids => _allowedAnswererSids;

    /// <summary>被拒绝的客户端连接数(应答主体核验不通过;单调递增,观察信号)。</summary>
    public int RejectedClientCount => Volatile.Read(ref _rejectedClientCount);

    /// <summary>测试观察缝:当前监听实例的句柄(仅供 DACL 断言;实例被在途等待取走时为 null)。</summary>
    internal SafePipeHandle? ListeningHandleForTests
    {
        get
        {
            lock (_gate)
            {
                return _listening?.SafePipeHandle;
            }
        }
    }

    /// <summary>
    /// 等待一个托盘客户端连上管道并通过应答主体核验,返回其连接。身份不吻合的连接被关闭、计数并记 Warn(SID 落日志),
    /// 随后继续等待:冒名者消耗的是时限的一部分,无法借机延长(超时以调用起的总时限计)。
    /// </summary>
    /// <param name="timeout">attach 窗口:总等待时限(自调用起计)。</param>
    /// <exception cref="TimeoutException">时限内没有通过核验的客户端连上(TrustBroker 由此进入兜底)。</exception>
    /// <exception cref="ObjectDisposedException">服务端已释放。</exception>
    public async Task<HelperConnection> WaitForClientAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "等待时限必须为正。");
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        deadline.CancelAfter(timeout);
        while (true)
        {
            var pipe = TakeOrRecreateListeningPipe();
            try
            {
                await pipe.WaitForConnectionAsync(deadline.Token);
            }
            // 超时:只有「截止令牌到点且调用方未取消、服务端未释放」才算;调用方取消与服务端释放引起的取消原样传播
            catch (OperationCanceledException exception) when (
                deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested && !Volatile.Read(ref _disposed))
            {
                DisposeQuietly(pipe);
                throw new TimeoutException($"托盘客户端未在 {timeout.TotalSeconds:0.###} 秒内连上管道 {_pipeName}。", exception);
            }
            catch
            {
                DisposeQuietly(pipe); // 取消或管道故障:不留半开实例;下次调用重新建实例
                throw;
            }

            if (!HelperPipeSecurity.TryVerifyTrustClient(pipe.SafePipeHandle, _allowedAnswererSids, out var identity, out var rejection))
            {
                Interlocked.Increment(ref _rejectedClientCount);
                _log.Warn($"[trust-ipc] {rejection}(管道 {_pipeName})");
                DisposeQuietly(pipe);
                continue; // 新实例随之重建:身份吻合的真托盘仍可连上
            }

            var connection = new HelperConnection(pipe, identity, _pipeName);
            lock (_gate)
            {
                _delivered = connection;
            }

            _log.Info($"[trust-ipc] 托盘客户端已连上管道 {_pipeName}(pid={identity.ProcessId},用户 {identity.UserSid.Value})");
            return connection;
        }
    }

    /// <summary>释放:关闭待连接的管道实例与已交付的连接(在途等待随之以取消结束)。幂等。</summary>
    public async ValueTask DisposeAsync()
    {
        NamedPipeServerStream? listening;
        HelperConnection? connection;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            listening = _listening;
            _listening = null;
            connection = _delivered;
            _delivered = null;
        }

        _lifetime.Cancel(); // 先取消在途等待(被取走的监听实例由等待方自己释放),再关仍挂在服务端上的实例
        if (listening is not null)
            DisposeQuietly(listening);
        if (connection is not null)
            await connection.DisposeAsync();
    }

    /// <summary>取走当前监听实例(无则重建);已释放则抛。</summary>
    private NamedPipeServerStream TakeOrRecreateListeningPipe()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var pipe = _listening ?? HelperPipeSecurity.CreateListeningPipe(_pipeName, HelperPipeSecurity.BuildPipeSecurity(PipeDaclSids));
            _listening = null; // 归调用方:用毕(成功交付或失败)由调用方释放
            return pipe;
        }
    }

    private static void DisposeQuietly(NamedPipeServerStream pipe)
    {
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
    /// 解析允许应答信任询问的主体(审批修订:合法授权主体 = <b>本机交互登录用户</b>):
    /// <list type="number">
    /// <item>服务形态:WTS 活动控制台会话的用户令牌 → 其用户 SID(当前登录本机交互桌面的用户;同机其他用户会话不在内)。</item>
    /// <item>WTS 不可用且本进程即 SYSTEM(服务形态但无交互登录用户,如登录界面):空集合——SYSTEM 不代答,询问一律失败关闭。</item>
    /// <item>WTS 不可用且本进程为普通用户(dev 控制台形态,无 SE_TCB 特权):当前进程用户即本机交互登录用户。</item>
    /// </list>
    /// </summary>
    internal static IReadOnlyList<SecurityIdentifier> ResolveAllowedAnswererSids(
        IHelperProcessApi api, SecurityIdentifier processUserSid, ILog log)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(processUserSid);
        ArgumentNullException.ThrowIfNull(log);

        if (api.TryGetActiveSessionToken(out var token, out var error))
        {
            try
            {
                using (token)
                using (var user = new WindowsIdentity(token.DangerousGetHandle()))
                {
                    var sessionUser = user.User!;
                    log.Info($"[trust-ipc] 允许应答主体 = 活动控制台会话用户 {sessionUser.Value}(服务形态,WTS)。");
                    return [sessionUser];
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                log.Warn($"[trust-ipc] 活动会话令牌的身份读取失败({exception.GetType().Name}:{exception.Message}),按 WTS 不可用回落。");
            }
        }

        if (processUserSid.Equals(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)))
        {
            log.Warn($"[trust-ipc] 无活动会话令牌(Win32={error})且本进程为 SYSTEM:无交互登录用户,无人可应答信任询问(SYSTEM 不代答)。");
            return [];
        }

        log.Warn($"[trust-ipc] WTS 活动会话令牌不可用(Win32={error};需 SE_TCB 特权,dev 控制台形态预期如此),以当前进程用户 {processUserSid.Value} 为允许应答主体。");
        return [processUserSid];
    }

    private static SecurityIdentifier CurrentProcessUserSid()
    {
        using var self = WindowsIdentity.GetCurrent();
        return self.User!;
    }
}
