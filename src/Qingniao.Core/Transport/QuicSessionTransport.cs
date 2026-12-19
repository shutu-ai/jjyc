using System.Net.Quic;
using System.Net.Security;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Qingniao.Core.Transport;

/// <summary>
/// QUIC 会话载体的内部共享常量与构件(M2-T4):ALPN、连接级应用错误码、流类型编号、帧分块常量、
/// 传输证书工厂(QUIC-R1)与连接清理助手。仅本载体与测试(经 InternalsVisibleTo)使用。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class QuicSessionTransport
{
    /// <summary>QUIC-R2:ALPN 须同时设在监听器级与 QuicServerConnectionOptions.ServerAuthenticationOptions。</summary>
    internal const string AlpnProtocol = "qingniao-m2";

    /// <summary>连接级应用错误码「身份被拒」(ASCII "QNID"):对端指纹未过信任把关时关闭连接所用。</summary>
    internal const long IdentityRejectedErrorCode = 0x514E_4944;

    /// <summary>用户主动关闭(DisposeAsync)与协议版本不匹配断开所用的正常关闭码。</summary>
    internal const long GracefulCloseErrorCode = 0;

    /// <summary>载体自身不再使用流级错误码(流内失败以协议失败终结),连接选项仍需显式给定。</summary>
    internal const long DefaultStreamErrorCode = 0;

    /// <summary>流级应用错误码「帧发送中止」(ASCII "QNFR"):帧载荷中途失败/取消时中止写侧所用,
    /// 确保对端以 QuicException(StreamAborted) 失败而非把「半帧 + 优雅 FIN」当作完整帧(I-1)。</summary>
    internal const long FrameAbortedErrorCode = 0x514E_4652;

    /// <summary>入站双向流上限(控制 1 + 输入 1 + 并发帧流余量)。</summary>
    internal const int MaxInboundBidirectionalStreams = 64;

    /// <summary>入站单向流上限(载体不使用单向流,仅防 0 上限阻断对端)。</summary>
    internal const int MaxInboundUnidirectionalStreams = 16;

    /// <summary>streamKind:控制流(连接第一条双向流,senderStreamSeq = 0)。</summary>
    internal const byte StreamKindControl = 0;

    /// <summary>streamKind:输入流(连接第二条双向流,senderStreamSeq = 0)。</summary>
    internal const byte StreamKindInput = 1;

    /// <summary>streamKind:视频帧流(每帧一条,senderStreamSeq 发端自 0 单调递增)。</summary>
    internal const byte StreamKindVideo = 2;

    /// <summary>帧分块:单帧 &gt;16KB 按 16KB 分多条记录写于同一流(不换流)。</summary>
    internal const int FrameChunkSize = 16 * 1024;

    /// <summary>单帧载荷上限(接收侧累计校验,防被控端内存被拖垮)。</summary>
    internal const int MaxFramePayloadLength = 16 * 1024 * 1024;

    /// <summary>一次性自签传输证书的容器口令:证书不承载任何身份(节点鉴别在 Noise 层),口令非秘密。</summary>
    private const string TransportPfxPassword = "qingniao-m2-transport";

    /// <summary>
    /// QUIC-R1(2026-12 实测):内存 CreateSelfSigned 的私钥 schannel 服务端不可用——
    /// 须 PFX 导出后经 <see cref="X509CertificateLoader.LoadPkcs12"/> 重导入;
    /// 另实测 EphemeralKeySet 同样使 schannel 握手失败,须用 DefaultKeySet。
    /// </summary>
    internal static X509Certificate2 CreateTransportCertificate()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=qingniao-m2-transport", signingKey, HashAlgorithmName.SHA256);
        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        using var created = request.CreateSelfSigned(notBefore, notBefore.AddYears(5));
        var pfx = created.Export(X509ContentType.Pkcs12, TransportPfxPassword);
        return X509CertificateLoader.LoadPkcs12(pfx, TransportPfxPassword, X509KeyStorageFlags.DefaultKeySet);
    }

    /// <summary>
    /// 连接被对端以「身份被拒」错误码关闭:发起方据此把连接级拒绝映射为身份拒绝。
    /// 沿内层异常链查找,避免包装路径(如输入流建立失败)把 QNID 掩埋在 InnerException 里(I-3)。
    /// </summary>
    internal static bool IsIdentityRejection(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is QuicException quicException && quicException.ApplicationErrorCode == IdentityRejectedErrorCode)
                return true;
        }

        return false;
    }

    /// <summary>安静地关闭并释放连接:关闭/释放失败(连接已死等)不掩盖原始失败。</summary>
    internal static async Task DisposeConnectionQuietlyAsync(QuicConnection? connection, long errorCode = GracefulCloseErrorCode)
    {
        if (connection is null)
            return;
        try
        {
            await connection.CloseAsync(errorCode);
        }
        catch (Exception exception) when (exception is QuicException or IOException or ObjectDisposedException)
        {
            // 连接已不可关:目标状态(对端无可用连接)一致
        }
        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception exception) when (exception is QuicException or IOException or ObjectDisposedException)
        {
            // 同上
        }
    }

    /// <summary>安静地释放一条流:释放失败(流已随连接死亡等)不掩盖原始失败。</summary>
    internal static async Task DisposeStreamQuietlyAsync(Stream? stream)
    {
        if (stream is null)
            return;
        try
        {
            await stream.DisposeAsync();
        }
        catch (Exception exception) when (exception is QuicException or IOException or ObjectDisposedException)
        {
            // 同上
        }
    }
}

/// <summary>
/// 握手专用传输包装:<see cref="Dispose"/> 为 no-op,不下传到底层 <see cref="QuicStream"/>。
/// <para>动机:NoiseHandshake 的失败语义是「任何失败先 Dispose 传输再抛出」;若直接把 QuicStream 交给握手,
/// 服务端拒绝时流级 FIN 会先于连接级错误码抵达对端,对端只能看到 EOF 而丢失「身份被拒」的错误码信号。
/// 以本包装交给握手后,失败不产生流级 FIN,连接级关闭(带 QNID 错误码)成为对端感知的唯一渠道;
/// 「握手失败不留可用连接」的保证由会话收口——Accept/Connect 的所有失败路径都会关闭整个连接。</para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class HandshakeOnlyStream(Stream inner) : Stream
{
    public override bool CanRead => inner.CanRead;

    public override bool CanWrite => inner.CanWrite;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.ReadAsync(buffer, cancellationToken);

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.WriteAsync(buffer, cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>刻意 no-op:握手失败的「关闭传输」在此不下传,连接生命周期由会话失败路径收口(见类文档)。</summary>
    protected override void Dispose(bool disposing)
    {
    }
}
