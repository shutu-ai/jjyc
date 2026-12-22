using System.Net;
using System.Runtime.Versioning;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;
using Qingniao.Core.Transport;

namespace Qingniao.ViewerCore;

/// <summary>
/// 一条已认证的查看端会话(<see cref="ViewClient"/> 面向的传输缝):与 T4 <c>AuthenticatedSession</c> 同形的最小面。
/// 生产实现 <see cref="QuicViewSession"/> 包装 T4 载体;测试以假件注入(重排 / 解码 / 呈现 / 计量逻辑不碰网络)。
/// <para>线程约定:帧流与控制流各自只允许一个读者在任一时刻读(<see cref="ViewClient"/> 的两条泵各占其一);
/// 对端关闭时读以异常失败;<see cref="SendInputAsync"/> 可从任意线程调用。</para>
/// </summary>
internal interface IViewSession : IAsyncDisposable
{
    /// <summary>已认证的被控端节点指纹(小写 16 位十六进制)。</summary>
    string RemoteFingerprint { get; }

    /// <summary>接收下一帧(按载体交付序,可能后发先至;由重排缓冲归位)。会话结束时以异常失败。</summary>
    Task<(FrameHeader Header, byte[] Payload)> ReceiveVideoFrameAsync(CancellationToken cancellationToken);

    /// <summary>发送一个输入批次(QUIC 输入流上的一条记录:查看端输入信封)。</summary>
    Task SendInputAsync(ReadOnlyMemory<byte> inputBatch, CancellationToken cancellationToken);

    /// <summary>接收一条控制消息(回执 / 会话结束 / 信任询问等)。会话结束时以异常失败。</summary>
    Task<ControlMessage> ReceiveControlAsync(CancellationToken cancellationToken);
}

/// <summary>会话连接缝:把端点 + 身份 + 对端校验模式变成一条 <see cref="IViewSession"/>。</summary>
internal interface IViewSessionConnector
{
    /// <summary>连接被控端并完成握手与协商(精确钉扎形:期望指纹逐字比对)。</summary>
    Task<IViewSession> ConnectAsync(
        EndPoint remote,
        NodeIdentity identity,
        string expectedRemoteFingerprint,
        CancellationToken cancellationToken);

    /// <summary>连接被控端并完成握手与协商(M3A-T9 校验模式形:精确钉扎 / 免预置回调恰给其一,T8)。</summary>
    Task<IViewSession> ConnectAsync(
        EndPoint remote,
        NodeIdentity identity,
        NoiseInitiatorOptions initiator,
        CancellationToken cancellationToken);
}

/// <summary><see cref="IViewSessionConnector"/> 的生产实现(M2-T9):包装 T4 的 <see cref="QuicSessionClient"/>。</summary>
[SupportedOSPlatform("windows")]
internal sealed class QuicViewSessionConnector : IViewSessionConnector
{
    public async Task<IViewSession> ConnectAsync(
        EndPoint remote,
        NodeIdentity identity,
        string expectedRemoteFingerprint,
        CancellationToken cancellationToken) =>
        new QuicViewSession(await QuicSessionClient.ConnectAsync(remote, identity, expectedRemoteFingerprint, cancellationToken));

    public async Task<IViewSession> ConnectAsync(
        EndPoint remote,
        NodeIdentity identity,
        NoiseInitiatorOptions initiator,
        CancellationToken cancellationToken) =>
        new QuicViewSession(await QuicSessionClient.ConnectAsync(remote, identity, initiator, cancellationToken));
}

/// <summary><see cref="AuthenticatedSession"/> 到 <see cref="IViewSession"/> 的直通适配,不改变载体的任何失败语义;释放即释放底层会话。</summary>
[SupportedOSPlatform("windows")]
internal sealed class QuicViewSession(AuthenticatedSession session) : IViewSession
{
    private AuthenticatedSession? _session = session ?? throw new ArgumentNullException(nameof(session));

    /// <summary>底层会话(供 Live / 端到端测试查询载体统计)。</summary>
    public AuthenticatedSession Session => _session ?? throw new ObjectDisposedException(nameof(QuicViewSession));

    public string RemoteFingerprint => Session.Crypto.RemoteFingerprint;

    public Task<(FrameHeader Header, byte[] Payload)> ReceiveVideoFrameAsync(CancellationToken cancellationToken) =>
        Session.ReceiveVideoFrameAsync(cancellationToken);

    public Task SendInputAsync(ReadOnlyMemory<byte> inputBatch, CancellationToken cancellationToken) =>
        Session.SendInputAsync(inputBatch, cancellationToken);

    public Task<ControlMessage> ReceiveControlAsync(CancellationToken cancellationToken) =>
        Session.ReceiveControlAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        var current = Interlocked.Exchange(ref _session, null);
        if (current is not null)
        {
            await current.DisposeAsync();
        }
    }
}
