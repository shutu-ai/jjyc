using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Runtime.Versioning;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;

namespace Qingniao.Core.Transport;

/// <summary>
/// QUIC 会话载体客户端(M2-T4):连接被控端(响应方),产出 <see cref="AuthenticatedSession"/>。
/// <para>流程:建立 QUIC 连接 → 开首条双向流(控制流)并在其上跑 Noise_XX 发起方握手 → 建立输入流
/// (第二条双向流)→ 控制流上 SessionHello 协议协商 → 会话确立。任何失败都不产出可用会话。</para>
/// <para>失败语义:传输证书不鉴别节点(自签,校验恒过,节点鉴别在 Noise 层按 expectedRemoteFingerprint 把关);
/// 对端以「身份被拒」连接错误码(QNID)关闭时映射为 <see cref="IdentityRejectedException"/>(携带对端实际指纹);
/// 其余失败原样上抛并关闭连接。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public static class QuicSessionClient
{
    /// <summary>连接被控端并完成握手 + 协商,返回已认证会话(精确钉扎形:期望指纹逐字比对)。</summary>
    public static Task<AuthenticatedSession> ConnectAsync(
        EndPoint remoteEndPoint,
        NodeIdentity identity,
        string expectedRemoteFingerprint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        ArgumentNullException.ThrowIfNull(identity);
        var expected = NoiseFingerprint.Normalize(expectedRemoteFingerprint, nameof(expectedRemoteFingerprint));
        return ConnectAsyncCore(ToIPEndPoint(remoteEndPoint), identity, new NoiseInitiatorOptions(expected, null), cancellationToken);
    }

    /// <summary>
    /// 连接被控端并完成握手 + 协商(M3A-T8 校验模式形):<paramref name="options"/> 携带
    /// <see cref="NoiseInitiatorOptions.ExpectedFingerprint"/>(精确钉扎)或
    /// <see cref="NoiseInitiatorOptions.VerifyFingerprint"/>(免预置指纹:握手尾段以对端实测指纹调用回调,
    /// false = 握手失败并断链)。会话确立路径与精确钉扎形完全一致(握手 → 流建立 → Hello),仅校验点替换;
    /// 失败语义亦一致:任何失败都不产出可用会话(握手失败沿既有链关闭连接,无半成品)。
    /// <para>恰给其一(<see cref="NoiseInitiatorOptions.ValidateExactlyOne"/>)在<b>本入口</b>即复查
    /// (M3A 终审 F6):错配模式(<c>with</c> 表达式可造出)在任何 I/O——QUIC 连接与流建立——之前同步抛出。</para>
    /// </summary>
    public static Task<AuthenticatedSession> ConnectAsync(
        EndPoint remoteEndPoint,
        NodeIdentity identity,
        NoiseInitiatorOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(options);
        NoiseInitiatorOptions.ValidateExactlyOne(options.ExpectedFingerprint, options.VerifyFingerprint); // 错配在任何 I/O 之前即拒(F6)
        return ConnectAsyncCore(ToIPEndPoint(remoteEndPoint), identity, options, cancellationToken);
    }

    /// <summary>QUIC 远端点种类校验(System.Net.Quic 不支持 DnsEndPoint)。</summary>
    private static IPEndPoint ToIPEndPoint(EndPoint remoteEndPoint) =>
        remoteEndPoint as IPEndPoint
        ?? throw new ArgumentException("QUIC 远端点须为 IPEndPoint(System.Net.Quic 不支持 DnsEndPoint)。", nameof(remoteEndPoint));

    private static async Task<AuthenticatedSession> ConnectAsyncCore(
        IPEndPoint endPoint,
        NodeIdentity identity,
        NoiseInitiatorOptions options,
        CancellationToken cancellationToken)
    {
        QuicConnection? connection = null;
        QuicStream? controlStream = null;
        SessionCrypto? crypto = null;
        AuthenticatedSession? session = null;
        try
        {
            connection = await QuicConnection.ConnectAsync(CreateClientOptions(endPoint), cancellationToken);
            controlStream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
            // 以不落盘的包装交给握手:本端指纹不匹配时握手自行拒绝,Dispose 不产生流级 FIN,对端经连接级关闭感知(见载体侧 HandshakeOnlyStream)
            crypto = await NoiseHandshake.InitiatorAsync(new HandshakeOnlyStream(controlStream), identity, options, cancellationToken);

            session = new AuthenticatedSession(crypto, connection, controlStream);
            await session.InitializeInitiatorStreamsAsync(cancellationToken);
            await session.NegotiateHelloAsync(isInitiator: true, cancellationToken);
            session.StartReceivePump();
            return session;
        }
        catch (Exception exception)
        {
            var remoteFingerprint = crypto?.RemoteFingerprint;
            if (session is not null)
            {
                await session.DisposeAsync(); // 含控制流、连接关闭与密钥清零
            }
            else
            {
                // 先关连接(拒绝/失败经连接级关闭送达),再安静释放流与会话密钥
                await QuicSessionTransport.DisposeConnectionQuietlyAsync(connection);
                await QuicSessionTransport.DisposeStreamQuietlyAsync(controlStream);
                if (crypto is not null)
                    await crypto.DisposeAsync();
            }

            if (crypto is not null && QuicSessionTransport.IsIdentityRejection(exception))
                throw new IdentityRejectedException(
                    "对端以身份拒绝错误码关闭连接(本端指纹不在对端信任列表),会话未确立。",
                    remoteFingerprint!,
                    exception);
            throw;
        }
    }

    private static QuicClientConnectionOptions CreateClientOptions(IPEndPoint endPoint) => new()
    {
        RemoteEndPoint = endPoint,
        DefaultStreamErrorCode = QuicSessionTransport.DefaultStreamErrorCode,
        DefaultCloseErrorCode = QuicSessionTransport.GracefulCloseErrorCode,
        MaxInboundBidirectionalStreams = QuicSessionTransport.MaxInboundBidirectionalStreams,
        MaxInboundUnidirectionalStreams = QuicSessionTransport.MaxInboundUnidirectionalStreams,
        ClientAuthenticationOptions = new SslClientAuthenticationOptions
        {
            ApplicationProtocols = [new SslApplicationProtocol(QuicSessionTransport.AlpnProtocol)],
            // 自签传输证书仅承载传输加密;节点鉴别在 Noise 握手层完成,故证书校验恒过(见类文档)
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
            TargetHost = endPoint.Address.ToString(),
        },
    };
}
