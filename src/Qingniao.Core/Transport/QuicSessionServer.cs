using System.Buffers.Binary;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;

namespace Qingniao.Core.Transport;

/// <summary>
/// QUIC 会话载体服务端(M2-T4):监听指定端点,接受主控端(发起方)连接并产出 <see cref="AuthenticatedSession"/>。
/// <para>传输安全:自签传输证书(QUIC-R1 工厂)仅承载 QUIC 传输加密,节点鉴别在 Noise_XX 握手层——响应方按
/// <paramref name="acceptedFingerprints"/> 把关发起方指纹;拒绝时以连接级应用错误码 QNID 关闭连接并向上抛
/// <see cref="IdentityRejectedException"/>(发起方据此得知被拒)。SessionHello 协议版本不匹配即断开。</para>
/// <para><b>准入谓词构造(M2-T7 裁定 Option A)</b>:以 <c>Func&lt;string, bool&gt;</c> 构造时,响应方握手把「已验签的发起方
/// 指纹是否准入会话」交给该谓词——谓词返回 false 与列表成员判定同式(QNID 关闭 + <see cref="IdentityRejectedException"/>,
/// 无会话无通道);返回 true 即产出会话,信任决策(如 TOFU 询问)由调用方在会话确立后完成。既有列表构造的行为逐字不变。
/// 谓词抛出异常同样不留可用连接(异常原样上抛)。</para>
/// <para>构造即在后台启动监听(端口 0 = 临时端口,<see cref="WaitForListenAsync"/> 取实际端点);
/// <see cref="AcceptAsync"/> 每次接受一条连接并完成握手 + 协商,任何失败都不产出可用会话。幂等可释放。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class QuicSessionServer : IAsyncDisposable
{
    private readonly NodeIdentity _identity;
    private readonly string[] _acceptedFingerprints;

    /// <summary>准入谓词(与 <see cref="_acceptedFingerprints"/> 二者其一非空)。</summary>
    private readonly Func<string, bool>? _admissionPredicate;
    private readonly X509Certificate2 _transportCertificate;
    private readonly TimeSpan _handshakeTimeout;
    private readonly Task<QuicListener> _listenTask;
    private QuicListener? _listener;
    private int _disposed;

    /// <summary>单连接握手超时默认(M3A-T1):静默/慢对端不得无限占用接受流程。可用构造参数覆盖。</summary>
    public static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>构造:校验信任列表格式并在后台启动监听(构造失败仅为参数错误;监听失败经 AcceptAsync 暴露)。
    /// <paramref name="handshakeTimeout"/> 为 null 时取 <see cref="DefaultHandshakeTimeout"/>(TimeSpan 不能作可选参数
    /// 的编译时常量,故以可空形参承载默认;显式给出时必须为正)。</summary>
    public QuicSessionServer(
        IPEndPoint listenEndPoint,
        NodeIdentity identity,
        IReadOnlyCollection<string> acceptedFingerprints,
        TimeSpan? handshakeTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(listenEndPoint);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(acceptedFingerprints);
        _identity = identity;
        _acceptedFingerprints = [.. acceptedFingerprints.Select(
            fingerprint => NoiseFingerprint.Normalize(fingerprint, nameof(acceptedFingerprints)))];
        _handshakeTimeout = NormalizeHandshakeTimeout(handshakeTimeout);
        _transportCertificate = QuicSessionTransport.CreateTransportCertificate();
        _listenTask = ListenAsync(listenEndPoint);
    }

    /// <summary>
    /// 构造(M2-T7 裁定 Option A,准入谓词):响应方握手的信任判定交给 <paramref name="admissionPredicate"/>——
    /// 入参为已验签、已归一化的小写发起方指纹;返回 true 准入会话(信任决策由调用方随后完成),false 则与列表构造的
    /// 拒绝同式。谓词在握手流程内被调用,须轻量且不得抛出(抛出 = 该连接 fail-closed,异常上抛给 AcceptAsync 调用方)。
    /// 监听行为与列表构造完全一致;<paramref name="handshakeTimeout"/> 语义与列表构造相同。
    /// </summary>
    public QuicSessionServer(
        IPEndPoint listenEndPoint,
        NodeIdentity identity,
        Func<string, bool> admissionPredicate,
        TimeSpan? handshakeTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(listenEndPoint);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(admissionPredicate);
        _identity = identity;
        _acceptedFingerprints = [];
        _admissionPredicate = admissionPredicate;
        _handshakeTimeout = NormalizeHandshakeTimeout(handshakeTimeout);
        _transportCertificate = QuicSessionTransport.CreateTransportCertificate();
        _listenTask = ListenAsync(listenEndPoint);
    }

    /// <summary>握手超时归一:null = 默认;显式给出必须为正。</summary>
    private static TimeSpan NormalizeHandshakeTimeout(TimeSpan? handshakeTimeout)
    {
        var timeout = handshakeTimeout ?? DefaultHandshakeTimeout;
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(handshakeTimeout), timeout, "握手超时必须为正。");
        return timeout;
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
    /// 单连接的握手受构造时给定的 <see cref="_handshakeTimeout"/> 约束(M3A-T1):静默/慢对端超时后该连接被关闭、
    /// 其握手任务被放弃,本方法继续接受下一条连接(监听不被拖住);其余失败原样上抛,行为与既往一致。
    /// </summary>
    public async Task<AuthenticatedSession> AcceptAsync(CancellationToken cancellationToken)
    {
        var listener = await _listenTask.WaitAsync(cancellationToken);
        while (true)
        {
            var connection = await listener.AcceptConnectionAsync(cancellationToken);
            // 握手走单连接生命周期令牌:超时取消它即可收掉该连接的在途握手,不影响调用方令牌与监听器
            using var handshakeLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var handshake = HandshakeAsync(connection, handshakeLifetime.Token);
            try
            {
                return await handshake.WaitAsync(_handshakeTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                // M3A-T1:单连接握手超时——关该连接、收场被放弃的握手,循环继续接受下一条连接
                handshakeLifetime.Cancel();
                await QuicSessionTransport.DisposeConnectionQuietlyAsync(connection);
                await AbandonHandshakeAsync(handshake);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 接受循环被停止:同样收场在途握手(其结果/失败不外溢为未观察任务异常),随取消上抛
                handshakeLifetime.Cancel();
                await AbandonHandshakeAsync(handshake);
                throw;
            }
        }
    }

    /// <summary>
    /// 单条连接的握手与协商(自 <see cref="AcceptAsync"/> 提取):入站控制流上 Noise_XX 响应方握手 → SessionHello
    /// 协商 → 绑定输入流 → 产出会话。任何失败都不产出可用会话,失败路径自行关闭连接与流(与既往逐字一致)。
    /// </summary>
    private async Task<AuthenticatedSession> HandshakeAsync(QuicConnection connection, CancellationToken cancellationToken)
    {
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
            // 以非持有式包装交给握手:握手失败的 Dispose 不产生流级 FIN,拒绝信号经连接级错误码可靠送达(见 HandshakeOnlyStream)。
            // 准入判定取构造期给定的形态:冻结列表(既有语义)或准入谓词(M2-T7 裁定 Option A,信任决策前移到调用方)
            var handshakeStream = new HandshakeOnlyStream(controlStream);
            crypto = _admissionPredicate is { } admissionPredicate
                ? await NoiseHandshake.ResponderAsync(handshakeStream, _identity, admissionPredicate, cancellationToken)
                : await NoiseHandshake.ResponderAsync(handshakeStream, _identity, _acceptedFingerprints, cancellationToken);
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

        var session = new AuthenticatedSession(crypto, connection, controlStream);
        try
        {
            await session.NegotiateHelloAsync(isInitiator: false, cancellationToken);
            await session.BindResponderInputStreamAsync(cancellationToken); // 会话暴露前绑定输入流,I-2:AcceptAsync 返回时输入通道必然就绪
            session.StartReceivePump();
            return session;
        }
        catch
        {
            // 协商/绑定失败/取消:会话(连同连接)一并释放,不留可用会话
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// 收场被放弃的握手任务:竞速窗口边界上恰好完成的「孤儿会话」就地释放(连接已由超时路径关闭),
    /// 握手自身的失败同样消化在此,不外溢为未观察任务异常。
    /// </summary>
    private static async Task AbandonHandshakeAsync(Task<AuthenticatedSession> handshake)
    {
        AuthenticatedSession? orphan;
        try
        {
            orphan = await handshake;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return; // 握手以其自身的失败清理收场(连接已由超时路径关闭)
        }

        if (orphan is not null)
            await orphan.DisposeAsync();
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
/// <para><b>流分配(修订 M2-F + 审查裁定 I-5)</b>:每流密钥派生输入 (streamKind, senderStreamSeq) 不随记录
/// 传输,由 QUIC 流 ID 显式推导(协议保证每流唯一且按开启序分配,与交付/接受次序无关)——发起方开启的双向流
/// (ID % 4 == 0)依次为:控制流(ID 0,kind=0 / seq=0)、输入流(ID 4,kind=1 / seq=0,开启即写 0 字节声明记录)、
/// 视频帧流(ID = 4n,n≥2,kind=2 / seq=n−2);响应方开启的双向流(ID % 4 == 1)全部为视频帧流
/// (kind=2 / seq=ID/4,方向规范 M2-B:视频上行 = 被控端→主控端)。非帧流 ID(单向流,或首两条双向流被复用)
/// = 协议故障,整会话终止。输入流在会话暴露前内联绑定(Accept/Connect 返回时输入通道必然就绪,见 I-2)。</para>
/// <para><b>失败语义</b>:控制/输入流是会话关键流,其协议失败(含记录认证失败、流被对端提前关闭)即整会话
/// 终止并关闭连接(fail-closed);单条视频帧流的失败只丢弃该帧并计入 <see cref="DroppedFrameCount"/>,
/// 会话与其它帧流不受影响(实时视频容忍丢帧,下一帧获得全新流与全新密钥)。帧发送中途失败/取消一律
/// <c>Abort(Write)</c> 中止写侧再释放——绝不以「半帧 + 优雅 FIN」让对端把截断当完整帧(I-1)。
/// 任一端 <see cref="DisposeAsync"/> 即优雅关闭 QUIC 连接,对端读侧以 <see cref="QuicException"/> 感知连接关闭。
/// 多线程:同一流的发送/接收各自经闸串行化,帧流可并发(发送闸串行化开流,seq 由开流结果显式推导)。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AuthenticatedSession : IAsyncDisposable
{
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
    private long _droppedFrameCount; // 被拒收/失败的帧计数(观察信号,I-4)
    private int _disposed;

    internal AuthenticatedSession(SessionCrypto crypto, QuicConnection connection, QuicStream controlStream)
    {
        ArgumentNullException.ThrowIfNull(crypto);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(controlStream);
        _crypto = crypto;
        _connection = connection;
        _controlStream = controlStream;
        // 控制流两方向密钥各开一次,随会话存活(StreamCrypto 不得重复开钥)
        _controlSendKey = crypto.OpenStreamKey(QuicSessionTransport.StreamKindControl, 0, sending: true);
        _controlRecvKey = crypto.OpenStreamKey(QuicSessionTransport.StreamKindControl, 0, sending: false);
    }

    /// <summary>本会话的密码层(已认证对端指纹、每流密钥来源)。</summary>
    public SessionCrypto Crypto => _crypto;

    /// <summary>被拒收/失败的视频帧计数(单调递增;单帧流失败只丢帧并在此可见,见 I-4/I-1)。</summary>
    public long DroppedFrameCount => Interlocked.Read(ref _droppedFrameCount);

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

    /// <summary>发送一个输入批次(一记录一批次;方向规范 M2-B:主控端→被控端)。输入流在会话暴露前已绑定(I-2)。</summary>
    public async Task SendInputAsync(ReadOnlyMemory<byte> inputBatch, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (inputBatch.Length > StreamCrypto.MaxPlaintextLength)
            throw new ArgumentOutOfRangeException(nameof(inputBatch), inputBatch.Length, $"输入批次超过单条记录上限 {StreamCrypto.MaxPlaintextLength} 字节。");

        await _inputSendGate.WaitAsync(cancellationToken);
        try
        {
            var (stream, sendKey, _) = GetInputLane(); // 未绑定即协议失败 → 在下方 catch 中整会话终止(fail-closed)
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
        await _inputRecvGate.WaitAsync(cancellationToken);
        try
        {
            var (stream, _, recvKey) = GetInputLane(); // 未绑定即协议失败 → 在下方 catch 中整会话终止(fail-closed)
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
    /// 并发调用安全:发送闸串行化开流与帧头上线;senderStreamSeq 由开流得到的实际 QUIC 流 ID 推导
    /// (I-5:开流失败不消耗任何序号,不存在「序号已分配而流未上线」的失位)。载荷中途失败/取消
    /// 一律 <c>Abort(Write)</c> 中止写侧再释放——绝不以「半帧 + 优雅 FIN」让对端把截断当完整帧(I-1)。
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
            stream = await _connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
            var senderStreamSeq = RequireFrameStream(stream);
            sendKey = _crypto.OpenStreamKey(QuicSessionTransport.StreamKindVideo, senderStreamSeq, sending: true);
            await WriteRecordAsync(sendKey, stream, header.Serialize(), cancellationToken);
        }
        catch
        {
            if (stream is not null)
                AbortWriteQuietly(stream); // 头记录中途失败同样不得以 FIN 收场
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
        catch
        {
            AbortWriteQuietly(stream); // I-1:失败/取消必须中止写侧——对端见 QuicException,绝不提交截断帧
            throw;
        }
        finally
        {
            await stream.DisposeAsync(); // 实测:写毕 Dispose 为优雅关闭,数据与 FIN 送达对端
        }
    }

    /// <summary>中止流的写侧(帧发送失败路径专用);中止失败不掩盖原始失败。</summary>
    private static void AbortWriteQuietly(QuicStream stream)
    {
        try
        {
            stream.Abort(QuicAbortDirection.Write, QuicSessionTransport.FrameAbortedErrorCode);
        }
        catch (Exception exception) when (exception is QuicException or ObjectDisposedException)
        {
            // 流已不可中止:对端终将从连接关闭感知失败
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

    /// <summary>发起方:建立输入流(ID 4 双向流 + 0 字节声明记录),ConnectAsync 在会话暴露前等待绑定完成(I-2)。</summary>
    internal async Task InitializeInitiatorStreamsAsync(CancellationToken cancellationToken)
    {
        await InitiateInputStreamAsync(cancellationToken); // 失败即连接流程失败(经 ConnectAsync 失败路径清理)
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

    /// <summary>启动接收泵(协商与输入流绑定完成后调用):泵只处理视频帧流,流类别与 seq 由流 ID 推导(I-5)。</summary>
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
            // 0 字节声明记录:让输入流尽早对端可见,确立「ID 4 = 输入流、其后才是帧流」的次序
            await WriteRecordAsync(_inputSendKey, stream, ReadOnlyMemory<byte>.Empty, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not QuicException)
        {
            await DisposeAsync(); // 输入流是会话关键流:失败即整会话不可用(连接级 QuicException 原样上抛,由连接失败路径收口,I-3)
            throw;
        }
    }

    /// <summary>
    /// 响应方:在会话暴露前内联接受并绑定输入流(I-2)。诚实客户端的输入流(QUIC ID 4)先于一切帧流上线
    /// (声明记录先于 hello 发出);对端若违反次序,声明记录校验必然失败 → 会话终止(fail-closed)。
    /// </summary>
    internal async Task BindResponderInputStreamAsync(CancellationToken cancellationToken)
    {
        var stream = await _connection.AcceptInboundStreamAsync(cancellationToken);
        await BindInboundInputStreamAsync(stream, cancellationToken);
    }

    private async Task BindInboundInputStreamAsync(QuicStream stream, CancellationToken cancellationToken)
    {
        try
        {
            _inputStream = stream;
            _inputSendKey = _crypto.OpenStreamKey(QuicSessionTransport.StreamKindInput, 0, sending: true);
            _inputRecvKey = _crypto.OpenStreamKey(QuicSessionTransport.StreamKindInput, 0, sending: false);
            var announce = await ReadRecordAsync(_inputRecvKey, stream, cancellationToken);
            if (announce.Length != 0)
                throw new NoiseProtocolException($"输入流声明记录应为 0 字节,实际 {announce.Length} 字节。");
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not QuicException)
        {
            await DisposeAsync(); // 输入流是会话关键流:失败即整会话不可用(调用方 catch 再收口连接;QuicException 原样上抛,I-3)
            throw;
        }
    }

    /// <summary>取输入流车道;未绑定即协议失败(防御性,正常流程在会话暴露前必然已绑定,I-2)。</summary>
    private (QuicStream Stream, StreamCrypto SendKey, StreamCrypto RecvKey) GetInputLane() =>
        _inputStream is not null && _inputSendKey is not null && _inputRecvKey is not null
            ? (_inputStream, _inputSendKey, _inputRecvKey)
            : throw new NoiseProtocolException("输入流尚未绑定(实现缺陷:会话不应在绑定前暴露),按会话关键流失败终止。");

    /// <summary>
    /// 由 QUIC 流 ID 显式推导「视频帧流」的 senderStreamSeq(I-5 裁定):发起方开启的双向流(ID % 4 == 0):
    /// 0=控制、1=输入、n≥2 = 帧流 seq n−2;响应方开启的双向流(ID % 4 == 1):帧流 seq n。流 ID 由 QUIC 协议
    /// 保证唯一且按开启序分配,推导与流的交付/接受次序无关;非帧流(单向流或首两条双向流被复用)= 协议故障。
    /// </summary>
    private static ulong RequireFrameStream(QuicStream stream)
    {
        var id = (ulong)stream.Id;
        return (id & 0x3) switch
        {
            0 when id >= 8 => id / 4 - 2,
            1 => id / 4,
            _ => throw new NoiseProtocolException($"QUIC 流 {id} 不是合法的视频帧流(单向流或控制/输入流被复用),协议故障。"),
        };
    }

    private async Task RunReceivePumpAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var stream = await _connection.AcceptInboundStreamAsync(cancellationToken);
                var senderStreamSeq = RequireFrameStream(stream); // 非帧流 ID = 协议故障:随 catch 收口整会话
                _ = ReadFrameStreamAsync(stream, senderStreamSeq); // 帧读取自容错:失败仅丢该帧并计数(I-4)
            }
        }
        catch (OperationCanceledException)
        {
            _frames.Writer.TryComplete(); // 会话释放引发的取消:正常关闭路径
        }
        catch (Exception)
        {
            // 泵非正常退出(连接死亡/协议故障):完结帧通道并整会话终止——
            // 不留「控制仍可用而帧全部失败」的半死会话(fail-closed,I-4)
            _frames.Writer.TryComplete();
            await DisposeAsync();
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
                    break; // 对端优雅 FIN = 帧完整(发送方失败路径经 Abort 中止,I-1:不会出现「半帧 + FIN」)
                if (payload.Length + chunk.Length > QuicSessionTransport.MaxFramePayloadLength)
                    throw new NoiseProtocolException($"帧载荷累计超过上限 {QuicSessionTransport.MaxFramePayloadLength} 字节,该帧被拒收。");
                payload.Write(chunk);
            }
            _frames.Writer.TryWrite((header, payload.ToArray()));
        }
        catch (Exception exception) when (exception is QuicException or NoiseProtocolException or EndOfStreamException or IOException or FormatException or ObjectDisposedException)
        {
            // 流级失败语义:单帧流失败只丢弃该帧并计数(可观察,I-4)——会话与其它帧流不受影响。
            // 预期类别之外(编程缺陷/OOM 等)不在拦截之列,随任务失败外溢。
            Interlocked.Increment(ref _droppedFrameCount);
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
