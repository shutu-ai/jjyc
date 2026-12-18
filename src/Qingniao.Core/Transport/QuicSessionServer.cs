using System.Buffers.Binary;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;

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

    /// <summary>连接被对端以「身份被拒」错误码关闭:发起方据此把连接级拒绝映射为身份拒绝。</summary>
    internal static bool IsIdentityRejection(Exception exception) =>
        exception is QuicException quicException && quicException.ApplicationErrorCode == IdentityRejectedErrorCode;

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

/// <summary>
/// QUIC 会话载体服务端(M2-T4):监听指定端点,接受主控端(发起方)连接并产出 <see cref="AuthenticatedSession"/>。
/// <para>传输安全:自签传输证书(QUIC-R1 工厂)仅承载 QUIC 传输加密,节点鉴别在 Noise_XX 握手层——响应方按
/// <paramref name="acceptedFingerprints"/> 把关发起方指纹;拒绝时以连接级应用错误码 QNID 关闭连接并向上抛
/// <see cref="IdentityRejectedException"/>(发起方据此得知被拒)。SessionHello 协议版本不匹配即断开。</para>
/// <para>构造即在后台启动监听(端口 0 = 临时端口,<see cref="WaitForListenAsync"/> 取实际端点);
/// <see cref="AcceptAsync"/> 每次接受一条连接并完成握手 + 协商,任何失败都不产出可用会话。幂等可释放。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class QuicSessionServer : IAsyncDisposable
{
    private readonly NodeIdentity _identity;
    private readonly string[] _acceptedFingerprints;
    private readonly X509Certificate2 _transportCertificate;
    private readonly Task<QuicListener> _listenTask;
    private QuicListener? _listener;
    private int _disposed;

    /// <summary>构造:校验信任列表格式并在后台启动监听(构造失败仅为参数错误;监听失败经 AcceptAsync 暴露)。</summary>
    public QuicSessionServer(IPEndPoint listenEndPoint, NodeIdentity identity, IReadOnlyCollection<string> acceptedFingerprints)
    {
        ArgumentNullException.ThrowIfNull(listenEndPoint);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(acceptedFingerprints);
        _identity = identity;
        _acceptedFingerprints = [.. acceptedFingerprints.Select(
            fingerprint => NoiseFingerprint.Normalize(fingerprint, nameof(acceptedFingerprints)))];
        _transportCertificate = QuicSessionTransport.CreateTransportCertificate();
        _listenTask = ListenAsync(listenEndPoint);
    }

    private async Task<QuicListener> ListenAsync(IPEndPoint listenEndPoint)
    {
        var listener = await QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = listenEndPoint,
            ApplicationProtocols = [new SslApplicationProtocol(QuicSessionTransport.AlpnProtocol)], // QUIC-R2:监听器级
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                // QUIC-R3:net10 服务端 TLS 选项走 ConnectionOptionsCallback → QuicServerConnectionOptions
                DefaultStreamErrorCode = QuicSessionTransport.DefaultStreamErrorCode,
                DefaultCloseErrorCode = QuicSessionTransport.GracefulCloseErrorCode,
                MaxInboundBidirectionalStreams = QuicSessionTransport.MaxInboundBidirectionalStreams,
                MaxInboundUnidirectionalStreams = QuicSessionTransport.MaxInboundUnidirectionalStreams,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ApplicationProtocols = [new SslApplicationProtocol(QuicSessionTransport.AlpnProtocol)], // QUIC-R2:连接级
                    ServerCertificate = _transportCertificate,
                },
            }),
        });
        _listener = listener;
        return listener;
    }

    /// <summary>等待监听就绪并返回实际监听端点(端口 0 时即临时端口,供客户端连接)。</summary>
    public async Task<IPEndPoint> WaitForListenAsync(CancellationToken cancellationToken = default)
    {
        var listener = await _listenTask.WaitAsync(cancellationToken);
        return listener.LocalEndPoint;
    }

    /// <summary>
    /// 接受一条连接:入站控制流上跑 Noise_XX 响应方握手 → SessionHello 协议协商 → 产出会话。
    /// 身份被拒以连接错误码 QNID 通知对端后原样上抛;其余失败一律不留可用连接。
    /// </summary>
    public async Task<AuthenticatedSession> AcceptAsync(CancellationToken cancellationToken)
    {
        var listener = await _listenTask.WaitAsync(cancellationToken);
        var connection = await listener.AcceptConnectionAsync(cancellationToken);

        QuicStream controlStream;
        try
        {
            controlStream = await connection.AcceptInboundStreamAsync(cancellationToken);
        }
        catch
        {
            await QuicSessionTransport.DisposeConnectionQuietlyAsync(connection);
            throw;
        }

        SessionCrypto crypto;
        try
        {
            // 以非持有式包装交给握手:握手失败的 Dispose 不产生流级 FIN,拒绝信号经连接级错误码可靠送达(见 HandshakeOnlyStream)
            crypto = await NoiseHandshake.ResponderAsync(new HandshakeOnlyStream(controlStream), _identity, _acceptedFingerprints, cancellationToken);
        }
        catch (IdentityRejectedException)
        {
            // 握手失败(包装的 Dispose 为 no-op);先关连接——连接级错误码 QNID 是对端感知「身份被拒」的唯一渠道,
            // 流级 FIN 若先发会让对端只看到 EOF;连接关闭后再安静释放控制流
            await QuicSessionTransport.DisposeConnectionQuietlyAsync(connection, QuicSessionTransport.IdentityRejectedErrorCode);
            await QuicSessionTransport.DisposeStreamQuietlyAsync(controlStream);
            throw;
        }
        catch
        {
            await QuicSessionTransport.DisposeConnectionQuietlyAsync(connection);
            await QuicSessionTransport.DisposeStreamQuietlyAsync(controlStream);
            throw;
        }

        var session = new AuthenticatedSession(isInitiator: false, crypto, connection, controlStream);
        try
        {
            await session.NegotiateHelloAsync(isInitiator: false, cancellationToken);
            session.StartReceivePump();
            return session;
        }
        catch
        {
            // 协商失败/取消:会话(连同连接)一并释放,不留可用会话
            await session.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _transportCertificate.Dispose(); // 导入时创建的私钥随之清理
        var listener = _listener;
        if (listener is not null)
        {
            await listener.DisposeAsync();
            return;
        }
        try
        {
            listener = await _listenTask.WaitAsync(TimeSpan.FromSeconds(5));
            await listener.DisposeAsync();
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException or QuicException)
        {
            // 监听从未就绪或已失败:无事可释放
        }
    }
}

/// <summary>
/// 已认证会话(M2-T4):Noise_XX 握手与 SessionHello 协商完成后的 QUIC 多路复用载体,由
/// <see cref="QuicSessionServer.AcceptAsync"/> / <see cref="QuicSessionClient.ConnectAsync"/> 产出。
/// <para><b>流分配(修订 M2-F)</b>:每流密钥派生输入 (streamKind, senderStreamSeq) 不随记录传输,双方按流的
/// 开启次序唯一确定——控制流 = 连接第一条双向流(发起方开启,kind=0 / seq=0);输入流 = 第二条(发起方开启,
/// kind=1 / seq=0,开启即写 0 字节声明记录使对端可见);视频帧流 = 其后每帧一条双向流(kind=2,senderStreamSeq
/// 发端自 0 单调递增,方向规范 M2-B:视频上行 = 被控端→主控端)。发送侧在全局闸内完成「开流 + 帧头记录上线」,
/// 保证首字节上线顺序 = seq 分配顺序 = 对端接受次序(MsQuic 实测按启动序交付入站流),接收侧按接受序推 seq,
/// 两端 (kind, seq) 因此无歧义。</para>
/// <para><b>失败语义</b>:控制/输入流是会话关键流,其协议失败(含记录认证失败、流被对端提前关闭)即整会话
/// 终止并关闭连接(fail-closed);单条视频帧流的失败只丢弃该帧,会话与其它帧流不受影响(实时视频容忍丢帧,
/// 下一帧获得全新流与全新密钥)。任一端 <see cref="DisposeAsync"/> 即优雅关闭 QUIC 连接,对端读侧以
/// <see cref="QuicException"/> 感知连接关闭。多线程:同一流的发送/接收各自经闸串行化,帧流可并发。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AuthenticatedSession : IAsyncDisposable
{
    private readonly bool _isInitiator;
    private readonly SessionCrypto _crypto;
    private readonly QuicConnection _connection;
    private readonly QuicStream _controlStream;
    private readonly StreamCrypto _controlSendKey;
    private readonly StreamCrypto _controlRecvKey;
    private readonly SemaphoreSlim _controlSendGate = new(1, 1);
    private readonly SemaphoreSlim _controlRecvGate = new(1, 1);
    private readonly SemaphoreSlim _inputSendGate = new(1, 1);
    private readonly SemaphoreSlim _inputRecvGate = new(1, 1);
    private readonly SemaphoreSlim _frameSendGate = new(1, 1);
    private readonly Channel<(FrameHeader Header, byte[] Payload)> _frames = Channel.CreateUnbounded<(FrameHeader, byte[])>();
    private readonly CancellationTokenSource _pumpCts = new();
    private QuicStream? _inputStream;
    private StreamCrypto? _inputSendKey;
    private StreamCrypto? _inputRecvKey;
    private Task _inputReadyTask = Task.CompletedTask;
    private ulong _nextOutboundFrameSeq; // 仅在 _frameSendGate 内推进
    private int _disposed;

    internal AuthenticatedSession(bool isInitiator, SessionCrypto crypto, QuicConnection connection, QuicStream controlStream)
    {
        ArgumentNullException.ThrowIfNull(crypto);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(controlStream);
        _isInitiator = isInitiator;
        _crypto = crypto;
        _connection = connection;
        _controlStream = controlStream;
        // 控制流两方向密钥各开一次,随会话存活(StreamCrypto 不得重复开钥)
        _controlSendKey = crypto.OpenStreamKey(QuicSessionTransport.StreamKindControl, 0, sending: true);
        _controlRecvKey = crypto.OpenStreamKey(QuicSessionTransport.StreamKindControl, 0, sending: false);
    }

    /// <summary>本会话的密码层(已认证对端指纹、每流密钥来源)。</summary>
    public SessionCrypto Crypto => _crypto;

    // ---------------------------------------------------------------- 控制流

    /// <summary>在控制流上发送一条控制消息(一信封一记录)。</summary>
    public async Task SendControlAsync(ControlMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();
        var plaintext = message.ToUtf8();
        if (plaintext.Length > StreamCrypto.MaxPlaintextLength)
            throw new ArgumentOutOfRangeException(nameof(message), plaintext.Length, $"控制消息超过单条记录上限 {StreamCrypto.MaxPlaintextLength} 字节。");

        await _controlSendGate.WaitAsync(cancellationToken);
        try
        {
            await WriteRecordAsync(_controlSendKey, _controlStream, plaintext, cancellationToken);
        }
        catch (Exception exception) when (exception is NoiseProtocolException or EndOfStreamException)
        {
            await DisposeAsync(); // 控制流协议失败 = 会话关键流失败:整会话终止
            throw;
        }
        finally
        {
            _controlSendGate.Release();
        }
    }

    /// <summary>从控制流接收一条控制消息;对端关闭连接时以 <see cref="QuicException"/> 失败(连接级故障原样上抛)。</summary>
    public async Task<ControlMessage> ReceiveControlAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _controlRecvGate.WaitAsync(cancellationToken);
        try
        {
            var plaintext = await ReadRecordAsync(_controlRecvKey, _controlStream, cancellationToken);
            return ControlMessage.Parse(plaintext);
        }
        catch (Exception exception) when (exception is EndOfStreamException or FormatException or JsonException)
        {
            await DisposeAsync(); // 控制流被提前关闭 / 信封非法:会话关键流失败,整会话终止
            throw new NoiseProtocolException("控制流失败:对端提前关闭或控制信封非法,会话已终止。", exception);
        }
        catch (NoiseProtocolException)
        {
            await DisposeAsync();
            throw;
        }
        finally
        {
            _controlRecvGate.Release();
        }
    }

    // ---------------------------------------------------------------- 输入流

    /// <summary>发送一个输入批次(一记录一批次;方向规范 M2-B:主控端→被控端)。</summary>
    public async Task SendInputAsync(ReadOnlyMemory<byte> inputBatch, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (inputBatch.Length > StreamCrypto.MaxPlaintextLength)
            throw new ArgumentOutOfRangeException(nameof(inputBatch), inputBatch.Length, $"输入批次超过单条记录上限 {StreamCrypto.MaxPlaintextLength} 字节。");

        await _inputReadyTask.WaitAsync(cancellationToken);
        var (stream, sendKey, _) = GetInputLane();
        await _inputSendGate.WaitAsync(cancellationToken);
        try
        {
            await WriteRecordAsync(sendKey, stream, inputBatch, cancellationToken);
        }
        catch (Exception exception) when (exception is NoiseProtocolException or EndOfStreamException)
        {
            await DisposeAsync(); // 输入流协议失败 = 会话关键流失败:整会话终止
            throw;
        }
        finally
        {
            _inputSendGate.Release();
        }
    }

    /// <summary>接收一个输入批次(按发送序返回)。</summary>
    public async Task<byte[]> ReceiveInputAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _inputReadyTask.WaitAsync(cancellationToken);
        var (stream, _, recvKey) = GetInputLane();
        await _inputRecvGate.WaitAsync(cancellationToken);
        try
        {
            return await ReadRecordAsync(recvKey, stream, cancellationToken);
        }
        catch (EndOfStreamException exception)
        {
            await DisposeAsync(); // 输入流被对端提前关闭:批次不完整,会话终止
            throw new NoiseProtocolException("输入流被对端提前关闭,输入批次不完整,会话已终止。", exception);
        }
        catch (NoiseProtocolException)
        {
            await DisposeAsync();
            throw;
        }
        finally
        {
            _inputRecvGate.Release();
        }
    }

    // ---------------------------------------------------------------- 视频帧流

    /// <summary>
    /// 发送一帧:新开一条双向流(帧头记录 + 载荷按 16KB 分块,流尾优雅 FIN 即帧边界)。
    /// 并发调用安全:闸内完成「seq 分配 + 开流 + 帧头上线」,保证对端接受序与 seq 一致。
    /// </summary>
    public async Task SendVideoFrameAsync(FrameHeader header, ReadOnlyMemory<byte> h264Nals, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (h264Nals.Length > QuicSessionTransport.MaxFramePayloadLength)
            throw new ArgumentOutOfRangeException(nameof(h264Nals), h264Nals.Length, $"单帧载荷超过上限 {QuicSessionTransport.MaxFramePayloadLength} 字节。");

        QuicStream? stream = null;
        StreamCrypto sendKey;
        await _frameSendGate.WaitAsync(cancellationToken);
        try
        {
            var senderStreamSeq = _nextOutboundFrameSeq++;
            stream = await _connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
            sendKey = _crypto.OpenStreamKey(QuicSessionTransport.StreamKindVideo, senderStreamSeq, sending: true);
            await WriteRecordAsync(sendKey, stream, header.Serialize(), cancellationToken);
        }
        catch
        {
            if (stream is not null)
                await stream.DisposeAsync();
            throw;
        }
        finally
        {
            _frameSendGate.Release();
        }

        try
        {
            for (var offset = 0; offset < h264Nals.Length; offset += QuicSessionTransport.FrameChunkSize)
            {
                var chunkLength = Math.Min(QuicSessionTransport.FrameChunkSize, h264Nals.Length - offset);
                await WriteRecordAsync(sendKey, stream, h264Nals.Slice(offset, chunkLength), cancellationToken);
            }
            stream.CompleteWrites(); // 优雅 FIN:帧边界 = 流边界
        }
        finally
        {
            await stream.DisposeAsync(); // 实测:写毕 Dispose 为优雅关闭,数据与 FIN 送达对端
        }
    }

    /// <summary>接收下一帧(帧完整后返回;连接关闭后以协议失败返回)。</summary>
    public async Task<(FrameHeader Header, byte[] Payload)> ReceiveVideoFrameAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        try
        {
            return await _frames.Reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException exception)
        {
            throw new NoiseProtocolException("连接已关闭,不再有视频帧可接收。", exception);
        }
    }

    // ---------------------------------------------------------------- 生命周期与协商

    /// <summary>发起方:建立输入流(第二条双向流 + 0 字节声明记录);由 <see cref="QuicSessionClient.ConnectAsync"/> 调用。</summary>
    internal async Task InitializeInitiatorStreamsAsync(CancellationToken cancellationToken)
    {
        _inputReadyTask = InitiateInputStreamAsync(cancellationToken);
        await _inputReadyTask; // 失败即连接流程失败
    }

    /// <summary>会话协商:发起方先发 SessionHello、校验回执;响应方先校验来件、再回执。不匹配即断开。</summary>
    internal async Task NegotiateHelloAsync(bool isInitiator, CancellationToken cancellationToken)
    {
        if (isInitiator)
        {
            await SendControlAsync(ControlProtocol.CreateSessionHello(), cancellationToken);
            await RequireMatchingProtocolVersionAsync(await ReceiveControlAsync(cancellationToken));
        }
        else
        {
            await RequireMatchingProtocolVersionAsync(await ReceiveControlAsync(cancellationToken));
            await SendControlAsync(ControlProtocol.CreateSessionHello(), cancellationToken);
        }
    }

    /// <summary>启动接收泵(协商完成后调用):响应方首条入站流为输入流,其后(以及发起方的全部入站流)按帧流处理。</summary>
    internal void StartReceivePump()
    {
        _ = RunReceivePumpAsync(_pumpCts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _pumpCts.Cancel(); // 泵任务可能仍持有其 token,故不释放 _pumpCts(仅托管资源,无句柄泄漏)
        try
        {
            await _connection.CloseAsync(QuicSessionTransport.GracefulCloseErrorCode);
        }
        catch (Exception exception) when (exception is QuicException or IOException or ObjectDisposedException)
        {
            // 连接已不可关:目标状态一致
        }
        _controlStream.Dispose();
        var input = _inputStream;
        input?.Dispose();
        _frames.Writer.TryComplete(); // 等待帧的调用以协议失败返回
        await _crypto.DisposeAsync();
        try
        {
            await _connection.DisposeAsync();
        }
        catch (Exception exception) when (exception is QuicException or IOException or ObjectDisposedException)
        {
            // 同上
        }
    }

    private async Task RequireMatchingProtocolVersionAsync(ControlMessage hello)
    {
        if (hello.Type != ControlProtocol.HelloType)
        {
            await DisposeAsync();
            throw new NoiseProtocolException($"会话协商收到非 {ControlProtocol.HelloType} 消息(Type={hello.Type}),会话终止。");
        }

        int version;
        try
        {
            version = ControlProtocol.ReadProtocolVersion(hello);
        }
        catch (FormatException exception)
        {
            await DisposeAsync();
            throw new NoiseProtocolException("SessionHello 缺少合法 protocolVersion,会话终止。", exception);
        }

        if (version != ControlProtocol.CurrentVersion)
        {
            await DisposeAsync(); // 不匹配即断开:对端读侧感知连接关闭
            throw new NoiseProtocolException($"协议版本不匹配:对端 {version},本端 {ControlProtocol.CurrentVersion},会话终止。");
        }
    }

    private async Task InitiateInputStreamAsync(CancellationToken cancellationToken)
    {
        try
        {
            var stream = await _connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
            _inputStream = stream;
            _inputSendKey = _crypto.OpenStreamKey(QuicSessionTransport.StreamKindInput, 0, sending: true);
            _inputRecvKey = _crypto.OpenStreamKey(QuicSessionTransport.StreamKindInput, 0, sending: false);
            // 0 字节声明记录:让输入流尽早对端可见,固定「第二条双向流」的接受次序(此后帧流才可按接受序推 seq)
            await WriteRecordAsync(_inputSendKey, stream, ReadOnlyMemory<byte>.Empty, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await DisposeAsync(); // 输入流是会话关键流:失败即整会话不可用
            throw new NoiseProtocolException("输入流建立失败,会话未确立。", exception);
        }
    }

    /// <summary>响应方:绑定泵收到的首条入站流为输入流(校验 0 字节声明记录)。</summary>
    private async Task BindInboundInputStreamAsync(QuicStream stream)
    {
        try
        {
            _inputStream = stream;
            _inputSendKey = _crypto.OpenStreamKey(QuicSessionTransport.StreamKindInput, 0, sending: true);
            _inputRecvKey = _crypto.OpenStreamKey(QuicSessionTransport.StreamKindInput, 0, sending: false);
            var announce = await ReadRecordAsync(_inputRecvKey, stream, CancellationToken.None);
            if (announce.Length != 0)
                throw new NoiseProtocolException($"输入流声明记录应为 0 字节,实际 {announce.Length} 字节。");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await DisposeAsync(); // 输入流是会话关键流:失败即整会话不可用
            throw new NoiseProtocolException("输入流建立失败,会话已终止。", exception);
        }
    }

    private (QuicStream Stream, StreamCrypto SendKey, StreamCrypto RecvKey) GetInputLane() =>
        _inputStream is not null && _inputSendKey is not null && _inputRecvKey is not null
            ? (_inputStream, _inputSendKey, _inputRecvKey)
            : throw new InvalidOperationException("输入流尚未就绪(实现缺陷:就绪任务应先行完成)。");

    private async Task RunReceivePumpAsync(CancellationToken cancellationToken)
    {
        var inputBound = _isInitiator; // 发起方在连接流程中自开输入流,泵只处理帧流
        ulong nextFrameSeq = 0;
        try
        {
            while (true)
            {
                var stream = await _connection.AcceptInboundStreamAsync(cancellationToken);
                if (!inputBound)
                {
                    inputBound = true;
                    var bound = BindInboundInputStreamAsync(stream);
                    // 观察失败避免 UnobservedTaskException(等待输入的调用方经 _inputReadyTask 得到同一异常)
                    _ = bound.ContinueWith(static faulted => _ = faulted.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    _inputReadyTask = bound;
                }
                else
                {
                    var senderStreamSeq = nextFrameSeq++;
                    _ = ReadFrameStreamAsync(stream, senderStreamSeq); // 帧读取自容错:失败仅丢该帧
                }
            }
        }
        catch (Exception)
        {
            // 连接断开/会话释放:帧通道完结,等待中的 ReceiveVideoFrameAsync 以协议失败返回
            _frames.Writer.TryComplete();
        }
    }

    /// <summary>读取一条帧流:帧头记录(24 字节)+ 载荷记录若干,FIN 即帧完整;完成帧入通道。</summary>
    private async Task ReadFrameStreamAsync(QuicStream stream, ulong senderStreamSeq)
    {
        try
        {
            var recvKey = _crypto.OpenStreamKey(QuicSessionTransport.StreamKindVideo, senderStreamSeq, sending: false);
            var headerBytes = await ReadRecordAsync(recvKey, stream, CancellationToken.None);
            if (headerBytes.Length != FrameHeader.ByteLength)
                throw new NoiseProtocolException($"帧头记录应为 {FrameHeader.ByteLength} 字节,实际 {headerBytes.Length} 字节,该帧被拒收。");
            var header = FrameHeader.Parse(headerBytes);
            using var payload = new MemoryStream();
            while (true)
            {
                var chunk = await TryReadRecordAsync(recvKey, stream, CancellationToken.None);
                if (chunk is null)
                    break; // 对端优雅 FIN = 帧完整
                if (payload.Length + chunk.Length > QuicSessionTransport.MaxFramePayloadLength)
                    throw new NoiseProtocolException($"帧载荷累计超过上限 {QuicSessionTransport.MaxFramePayloadLength} 字节,该帧被拒收。");
                payload.Write(chunk);
            }
            _frames.Writer.TryWrite((header, payload.ToArray()));
        }
        catch (Exception)
        {
            // 流级失败语义:单帧流失败只丢弃该帧(认证失败/截断/超限),会话与其它帧流不受影响
        }
        finally
        {
            await stream.DisposeAsync();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    // ---------------------------------------------------------------- 记录层(载体内部共享)

    /// <summary>加密并写出一条记录:[4 字节小端明文长度][密文 + tag](StreamCrypto 记录格式)。</summary>
    private static async Task WriteRecordAsync(StreamCrypto key, Stream stream, ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(key.Protect(plaintext), cancellationToken);
    }

    /// <summary>读取并解密一条记录;对端在记录边界外优雅关闭抛 EndOfStreamException。</summary>
    private static async Task<byte[]> ReadRecordAsync(StreamCrypto key, Stream stream, CancellationToken cancellationToken)
    {
        var prefix = new byte[StreamCrypto.LengthPrefixLength];
        await stream.ReadExactlyAsync(prefix, cancellationToken);
        return await FinishRecordAsync(key, stream, prefix, cancellationToken);
    }

    /// <summary>FIN 容忍读取:干净 FIN(记录边界处)返回 null(帧完整);记录中途截断按协议失败抛出。</summary>
    private static async Task<byte[]?> TryReadRecordAsync(StreamCrypto key, Stream stream, CancellationToken cancellationToken)
    {
        var prefix = new byte[StreamCrypto.LengthPrefixLength];
        var read = await stream.ReadAtLeastAsync(prefix, prefix.Length, throwOnEndOfStream: false, cancellationToken);
        if (read == 0)
            return null;
        if (read < prefix.Length)
            throw new NoiseProtocolException("记录头被对端截断,流已异常结束。");
        return await FinishRecordAsync(key, stream, prefix, cancellationToken);
    }

    /// <summary>按已读的 4 字节长度前缀完成一条记录:校验长度 → 读余下密文+tag → 解密。</summary>
    private static async Task<byte[]> FinishRecordAsync(StreamCrypto key, Stream stream, byte[] prefix, CancellationToken cancellationToken)
    {
        var plainLength = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        if (plainLength > StreamCrypto.MaxPlaintextLength)
            throw new NoiseProtocolException($"记录声明明文长度 {plainLength} 超过单条上限 {StreamCrypto.MaxPlaintextLength} 字节。");
        var record = new byte[StreamCrypto.LengthPrefixLength + (int)plainLength + NoisePrimitives.TagLength];
        prefix.CopyTo(record, 0);
        await stream.ReadExactlyAsync(record.AsMemory(StreamCrypto.LengthPrefixLength), cancellationToken);
        return key.Unprotect(record);
    }
}
