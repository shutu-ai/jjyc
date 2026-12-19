using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using Qingniao.Core.Ipc;
using Qingniao.Core.Logging;

namespace Qingniao.Service.Ipc;

/// <summary>
/// 管道客户端在首条消息之后的身份复核失败(M2-T7):模拟得到的管道线程身份与连接时核验的进程令牌身份不一致,
/// 或客户端以不允许模拟的方式连接(如匿名 SQOS)。语义:该连接不可信,立即终止(fail-closed)。
/// </summary>
public sealed class HelperIdentityException : Exception
{
    public HelperIdentityException(string message)
        : base(message)
    {
    }

    public HelperIdentityException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// 服务 ↔ 会话助手命名管道服务端(M2-T7;管道名 <c>qingniao-helper-&lt;sessionId&gt;</c>)。
/// <para><b>安全(M2-H,绑定)</b>:管道的安全描述符仅允许 SYSTEM / Administrators / 服务账户(禁继承,见
/// <see cref="HelperPipeSecurity"/>);连接时核验客户端身份——客户端进程 PID 必须等于被拉起的助手进程,
/// 其进程令牌用户必须属于允许主体;冒名者被关闭并计数(<see cref="RejectedConnectionCount"/>),管道随即重新监听等真助手。
/// 首条消息读毕后再做一次模拟复核(模拟必须读过数据才可用)。</para>
/// <para><b>时序</b>:构造即创建首个管道实例并开始监听——必须先于拉起助手进程(助手启动即连管道);
/// <see cref="WaitForConnectionAsync"/> 等到身份吻合的连接后返回 <see cref="HelperConnection"/>;一条管道只服务一条连接。
/// 最多 1 个服务端实例:管道名已被占用时构造失败。</para>
/// <para><b>消息</b>:两个方向的控制消息都是 JSON 行;助手→服务的视频帧为长度前缀二进制——编解码见
/// <see cref="Qingniao.Core.Ipc.HelperPipeCodec"/>。<b>关停次序</b>(协议约定):服务结束会话须先写出 <c>SessionEnded</c>,
/// 等助手关闭其端(服务端读得 EOF)后再释放连接——服务端先关会丢弃管道缓冲内的未读数据,助手将只见 EOF。</para>
/// <para>隐私:日志只含进程 PID、用户 SID、管道名这类公开标识,不含任何屏幕内容与密钥材料。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ServiceIpcServer : IAsyncDisposable
{
    /// <summary>管道名前缀:完整管道名 = 前缀 + 会话标识。</summary>
    public const string PipeNamePrefix = "qingniao-helper-";

    private readonly ILog _log;
    private readonly IReadOnlyList<SecurityIdentifier> _allowedClientSids;
    private readonly object _gate = new();

    /// <summary>服务端生命周期令牌:释放时取消在途等待(只 Cancel 不 Dispose——在途任务可能仍持有其令牌)。</summary>
    private readonly CancellationTokenSource _lifetime = new();
    private NamedPipeServerStream? _listening;
    private HelperConnection? _connection;
    private int _rejectedConnectionCount;
    private bool _disposed;

    /// <summary>构造并以默认允许主体(SYSTEM、Administrators、服务进程自身用户)创建管道。</summary>
    public ServiceIpcServer(string pipeName, ILog log)
        : this(pipeName, HelperPipeSecurity.DefaultAllowedClientSids(), log)
    {
    }

    /// <summary>构造并以显式的允许主体集合创建管道(M3 服务形态须把交互用户的 SID 纳入;测试用以核验 ACL)。</summary>
    internal ServiceIpcServer(string pipeName, IReadOnlyCollection<SecurityIdentifier> allowedClientSids, ILog log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentNullException.ThrowIfNull(allowedClientSids);
        ArgumentNullException.ThrowIfNull(log);
        PipeName = pipeName;
        _allowedClientSids = [.. allowedClientSids.DistinctBy(sid => sid.Value)];
        _log = log;
        _listening = HelperPipeSecurity.CreateListeningPipe(pipeName, _allowedClientSids); // 先于拉起助手
    }

    /// <summary>管道名(不含 <c>\\.\pipe\</c> 前缀)。</summary>
    public string PipeName { get; }

    /// <summary>管道 DACL 与身份核验所允许的客户端主体(去重保序)。</summary>
    public IReadOnlyList<SecurityIdentifier> AllowedClientSids => _allowedClientSids;

    /// <summary>被拒绝的连接数(身份核验不通过;单调递增,观察信号)。</summary>
    public int RejectedConnectionCount => Volatile.Read(ref _rejectedConnectionCount);

    /// <summary>由会话标识得到管道名。</summary>
    public static string CreatePipeName(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return PipeNamePrefix + sessionId;
    }

    /// <summary>
    /// 等待被拉起的助手(<paramref name="expectedClientProcessId"/>)连上管道并通过身份核验,返回其连接。
    /// 身份不吻合的连接被关闭、计数并记 Warn,随后继续等待,直到超时或取消。
    /// </summary>
    /// <param name="expectedClientProcessId">期望的客户端进程 Id(被拉起的助手进程)。</param>
    /// <param name="timeout">总等待时限(自调用起计,含拒绝冒名者之后继续等待的时间)。</param>
    /// <exception cref="TimeoutException">时限内没有身份吻合的客户端连上。</exception>
    /// <exception cref="ObjectDisposedException">服务端已释放。</exception>
    public async Task<HelperConnection> WaitForConnectionAsync(int expectedClientProcessId, TimeSpan timeout, CancellationToken cancellationToken)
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
                throw new TimeoutException($"助手进程 {expectedClientProcessId} 未在 {timeout.TotalSeconds:0.###} 秒内连上管道 {PipeName}。", exception);
            }
            catch
            {
                DisposeQuietly(pipe); // 取消或管道故障:不留半开实例;下次调用重新建实例
                throw;
            }

            if (!HelperPipeSecurity.TryVerifyClient(pipe.SafePipeHandle, expectedClientProcessId, _allowedClientSids, out var identity, out var rejection))
            {
                Interlocked.Increment(ref _rejectedConnectionCount);
                _log.Warn($"[helper-ipc] {rejection}(管道 {PipeName})");
                DisposeQuietly(pipe);
                continue; // 新实例随之重建:身份吻合的真助手仍可连上
            }

            var connection = new HelperConnection(pipe, identity, PipeName);
            lock (_gate)
            {
                _connection = connection;
            }

            _log.Info($"[helper-ipc] 助手已连上管道 {PipeName}(pid={identity.ProcessId},用户 {identity.UserSid.Value})");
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
            connection = _connection;
            _connection = null;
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
            var pipe = _listening ?? HelperPipeSecurity.CreateListeningPipe(PipeName, _allowedClientSids);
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
}

/// <summary>
/// 服务端持有的、已通过身份核验的一条助手连接(M2-T7):单读者,多写者经编解码器闸串行化。
/// <para><b>首条消息后的模拟复核</b>:读到第一条消息后立刻以管道模拟取客户端线程身份,必须与连接时核验的进程令牌用户一致,
/// 否则抛 <see cref="HelperIdentityException"/> 且连接终止(fail-closed)。复核之前不向调用方交付任何消息。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HelperConnection : IAsyncDisposable
{
    private readonly NamedPipeServerStream _pipe;
    private readonly HelperPipeCodec _codec;
    private readonly HelperClientIdentity _identity;
    private readonly string _pipeName;
    private int _identityRechecked;
    private int _disposed;

    internal HelperConnection(NamedPipeServerStream pipe, HelperClientIdentity identity, string pipeName)
    {
        _pipe = pipe;
        _codec = new HelperPipeCodec(pipe);
        _identity = identity;
        _pipeName = pipeName;
    }

    /// <summary>已核验的客户端进程 Id(= 被拉起的助手进程)。</summary>
    public int ClientProcessId => _identity.ProcessId;

    /// <summary>已核验的客户端进程令牌用户 SID。</summary>
    public SecurityIdentifier ClientUserSid => _identity.UserSid;

    /// <summary>读下一条消息(控制行或视频帧)。对端关闭:干净 EOF 抛 <see cref="EndOfStreamException"/>;
    /// 协议违例抛 <see cref="HelperPipeProtocolException"/>;首条消息后的身份复核失败抛 <see cref="HelperIdentityException"/>。</summary>
    public async Task<HelperPipeMessage> ReadAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var message = await _codec.ReadAsync(cancellationToken);
        if (Interlocked.Exchange(ref _identityRechecked, 1) == 0)
            RecheckIdentityByImpersonation(); // 读过数据后模拟才可用(尖刺实证);复核不过则本方法抛出,消息不交付
        return message;
    }

    /// <summary>向助手写出一条控制消息(JSON 行)。</summary>
    public Task WriteControlAsync(HelperControlMessage message, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _codec.WriteControlAsync(message, cancellationToken);
    }

    /// <summary>释放:断开并关闭管道实例(对端读到 EOF)。幂等。</summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;
        try
        {
            if (_pipe.IsConnected)
                _pipe.Disconnect();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 已断开:目标状态一致
        }

        _pipe.Dispose();
        return ValueTask.CompletedTask;
    }

    private void RecheckIdentityByImpersonation()
    {
        SecurityIdentifier? impersonated = null;
        try
        {
            _pipe.RunAsClient(() =>
            {
                using var client = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                impersonated = client.User;
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new HelperIdentityException(
                $"管道 {_pipeName} 的客户端(pid={_identity.ProcessId})首条消息后无法模拟以复核身份,连接终止。", exception);
        }

        if (impersonated is null || !impersonated.Equals(_identity.UserSid))
        {
            var shown = impersonated?.Value ?? "<空>";
            throw new HelperIdentityException(
                $"管道 {_pipeName} 的客户端(pid={_identity.ProcessId})模拟得到的身份 {shown}" +
                $" 与连接时核验的进程令牌用户 {_identity.UserSid.Value} 不一致,连接终止。");
        }
    }
}
