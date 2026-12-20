using System.Runtime.Versioning;
using Qingniao.Core.Transport;

namespace Qingniao.Service.Session;

/// <summary>
/// <see cref="ISessionAcceptor"/> 的生产实现(M2-T7):包装 T4 的 <see cref="QuicSessionServer"/>,把每条
/// <see cref="AuthenticatedSession"/> 适配为 <see cref="ISessionConnection"/>。不改变载体的任何失败语义,
/// 释放即释放底层服务端。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class QuicSessionAcceptor : ISessionAcceptor
{
    private readonly QuicSessionServer _server;

    public QuicSessionAcceptor(QuicSessionServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        _server = server;
    }

    /// <summary>底层 QUIC 会话服务端(供组合根查询监听端点)。</summary>
    public QuicSessionServer Server => _server;

    public async Task WaitForListenAsync(CancellationToken cancellationToken)
    {
        await _server.WaitForListenAsync(cancellationToken);
    }

    public async Task<ISessionConnection> AcceptAsync(CancellationToken cancellationToken) =>
        new QuicSessionConnection(await _server.AcceptAsync(cancellationToken));

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}

/// <summary><see cref="AuthenticatedSession"/> 到 <see cref="ISessionConnection"/> 的直通适配。</summary>
[SupportedOSPlatform("windows")]
internal sealed class QuicSessionConnection(AuthenticatedSession session) : ISessionConnection
{
    public string RemoteFingerprint => session.Crypto.RemoteFingerprint;

    public Task SendControlAsync(ControlMessage message, CancellationToken cancellationToken) =>
        session.SendControlAsync(message, cancellationToken);

    public Task<ControlMessage> ReceiveControlAsync(CancellationToken cancellationToken) =>
        session.ReceiveControlAsync(cancellationToken);

    public Task SendVideoFrameAsync(FrameHeader header, ReadOnlyMemory<byte> h264Nals, CancellationToken cancellationToken) =>
        session.SendVideoFrameAsync(header, h264Nals, cancellationToken);

    public Task<byte[]> ReceiveInputAsync(CancellationToken cancellationToken) =>
        session.ReceiveInputAsync(cancellationToken);

    public ValueTask DisposeAsync() => session.DisposeAsync();
}
