using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;
using Qingniao.Core.Transport;

namespace Qingniao.Tests;

/// <summary>
/// QUIC 会话载体(M2-T4 Step 1):真实回环 QUIC(无需提权)上验证 (a) 握手互得指纹、(b) 控制消息逐字段往返、
/// (c) 三种尺寸视频帧往返保序、(d) 输入批次往返、(e) 指纹不匹配双方拒绝、(f) Dispose 后对端读抛、
/// (h) 并发帧流与控制流互不串扰、(i) 协议版本不匹配即断开,以及审查修复波的 (I-1) 帧中止不提交截断帧、
/// (I-2) 输入通道在会话暴露前就绪。所有等待都带上限,回归时快速失败不挂死。
/// </summary>
[SupportedOSPlatform("windows")]
public class QuicCarrierTests
{
    /// <summary>确定性测试载荷:按 (种子, 偏移) 生成的字节模式,任何串流/串密钥都会造成内容失配或认证失败。</summary>
    private static byte[] Fill(int size, int seed) =>
        Enumerable.Range(0, size).Select(i => (byte)((i * 31 + seed) % 256)).ToArray();

    /// <summary>裸客户端写一条载体记录(StreamCrypto 记录格式),与载体内实现同式但独立成码。</summary>
    private static async Task WriteRogueRecordAsync(StreamCrypto key, QuicStream stream, byte[] plaintext) =>
        await stream.WriteAsync(key.Protect(plaintext), CancellationToken.None);

    /// <summary>裸客户端读一条载体记录(4 字节小端长度前缀 + 密文 + tag)。</summary>
    private static async Task<byte[]> ReadRogueRecordAsync(StreamCrypto key, QuicStream stream)
    {
        var prefix = new byte[StreamCrypto.LengthPrefixLength];
        await stream.ReadExactlyAsync(prefix, CancellationToken.None);
        var plainLength = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        var record = new byte[StreamCrypto.LengthPrefixLength + (int)plainLength + NoisePrimitives.TagLength];
        prefix.CopyTo(record, 0);
        await stream.ReadExactlyAsync(record.AsMemory(StreamCrypto.LengthPrefixLength), CancellationToken.None);
        return key.Unprotect(record);
    }

    [Fact]
    public async Task AcceptAndConnect_ProduceSessionsWithMutualFingerprints()
    {
        await using var pair = await CarrierPair.ConnectAsync();

        Assert.Equal(pair.ServerIdentity.Fingerprint, pair.Client.Crypto.RemoteFingerprint);
        Assert.Equal(pair.ClientIdentity.Fingerprint, pair.Server.Crypto.RemoteFingerprint);
    }

    [Fact]
    public async Task ControlMessage_RoundTrips_BothDirections_FieldByField()
    {
        await using var pair = await CarrierPair.ConnectAsync();

        var body = JsonSerializer.SerializeToElement(new
        {
            sequence = 7,
            text = "青鸟控制消息",
            nested = new { ok = true, items = new[] { 1, 2, 3 } },
        });
        await NoiseTestSupport.Within(pair.Client.SendControlAsync(new ControlMessage { Type = "test.ping", Body = body }, CancellationToken.None));
        var received = await NoiseTestSupport.Within(pair.Server.ReceiveControlAsync(CancellationToken.None));
        Assert.Equal("test.ping", received.Type);
        Assert.True(JsonElement.DeepEquals(received.Body, body));

        // 控制流是双向流:被控端→主控端方向同样逐字段还原
        var replyBody = JsonSerializer.SerializeToElement(new { sequence = 8, ok = true });
        await NoiseTestSupport.Within(pair.Server.SendControlAsync(new ControlMessage { Type = "test.pong", Body = replyBody }, CancellationToken.None));
        var reply = await NoiseTestSupport.Within(pair.Client.ReceiveControlAsync(CancellationToken.None));
        Assert.Equal("test.pong", reply.Type);
        Assert.True(JsonElement.DeepEquals(reply.Body, replyBody));
    }

    /// <summary>(c) 1KB / 16KB(恰在分块边界)/ 48KB(>16KB 多块)三帧往返:字节相等、FrameId 保序、头部逐字段一致。</summary>
    [Fact]
    public async Task VideoFrames_ThreeSizes_RoundTripBytesAndOrder()
    {
        await using var pair = await CarrierPair.ConnectAsync();
        var sizes = new[] { 1024, 16 * 1024, 48 * 1024 };

        var sent = sizes.Select((size, index) => (
            Header: new FrameHeader
            {
                FrameId = (ulong)(index + 1),
                CaptureTimestampTicks = Stopwatch.GetTimestamp(),
                Flags = (byte)(index == 1 ? FrameHeader.FlagKeyFrame : 0x00),
            },
            Payload: Fill(size, seed: index))).ToArray();

        foreach (var (header, payload) in sent) // 顺序发送 → 接收必须按 FrameId 保序
            await NoiseTestSupport.Within(pair.Client.SendVideoFrameAsync(header, payload, CancellationToken.None));

        for (var index = 0; index < sent.Length; index++)
        {
            var (header, payload) = await NoiseTestSupport.Within(pair.Server.ReceiveVideoFrameAsync(CancellationToken.None));
            Assert.Equal(sent[index].Header, header);
            Assert.Equal(sent[index].Payload, payload);
        }
    }

    [Fact]
    public async Task InputBatch_RoundTrips_InOrder()
    {
        await using var pair = await CarrierPair.ConnectAsync();

        var first = Fill(1024, seed: 0xAB);
        await NoiseTestSupport.Within(pair.Client.SendInputAsync(first, CancellationToken.None));
        Assert.Equal(first, await NoiseTestSupport.Within(pair.Server.ReceiveInputAsync(CancellationToken.None)));

        var second = Fill(64, seed: 0xCD);
        await NoiseTestSupport.Within(pair.Client.SendInputAsync(second, CancellationToken.None));
        Assert.Equal(second, await NoiseTestSupport.Within(pair.Server.ReceiveInputAsync(CancellationToken.None)));
    }

    /// <summary>
    /// (I-2) AcceptAsync 返回后立即挂起 ReceiveInputAsync:输入通道必然已绑定——
    /// 绝不允许立即以「未绑定」失败;对端发送后按序原样返回。
    /// </summary>
    [Fact]
    public async Task InputReceiveStartedBeforeSend_PendsThenRoundTrips()
    {
        await using var pair = await CarrierPair.ConnectAsync();

        var receive = NoiseTestSupport.Within(pair.Server.ReceiveInputAsync(CancellationToken.None));
        await Task.Delay(50); // 给「未绑定即失败」的回归窗口以暴露机会
        Assert.False(receive.IsCompleted);

        var batch = Fill(256, seed: 0x11);
        await NoiseTestSupport.Within(pair.Client.SendInputAsync(batch, CancellationToken.None));
        Assert.Equal(batch, await receive);
    }

    /// <summary>
    /// (I-1) 裸客户端在帧载荷中途 Abort(Write) 写侧:接收端把该帧计入丢弃统计、绝不提交截断帧
    /// (「半帧 + 优雅 FIN」与完整帧不可分辨,发送方失败路径必须中止而非优雅收场),且会话仍然存活——
    /// 中止后发出的控制消息原样抵达。
    /// <para>**夹具纪律(抖动追查实证)**:裸客户端的每条 QuicStream 都必须「显式释放或全程持有」——
    /// 未持有也未释放的 QuicStream 对象一旦被 GC 清理,其底层流即被对端以 Reset 终止(实测错误码 0),
    /// 在途记录随之被丢弃,接收端的挂起读会以 QuicException 失败,污染被测语义。</para>
    /// </summary>
    [Fact]
    public async Task AbortedMidFrame_IsDroppedNotCommitted_SessionStaysAlive()
    {
        var rogueIdentity = NoiseTestSupport.NewIdentity();
        var serverIdentity = NoiseTestSupport.NewIdentity();
        await using var server = new QuicSessionServer(
            new IPEndPoint(IPAddress.Loopback, 0), serverIdentity, [rogueIdentity.Fingerprint]);
        var endPoint = await NoiseTestSupport.Within(server.WaitForListenAsync());

        var serverAccept = NoiseTestSupport.Within(server.AcceptAsync(CancellationToken.None));
        var (connection, rogueControl) =
            await SendAbortedFrameThenControlAsync(endPoint, rogueIdentity, serverIdentity.Fingerprint);
        try
        {
            var session = await serverAccept;

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (session.DroppedFrameCount == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            Assert.True(session.DroppedFrameCount >= 1, "中止的帧应被接收端拒收并计数(可观察信号)。");

            // 截断帧绝不作为完整帧交付
            await Assert.ThrowsAsync<TimeoutException>(
                () => session.ReceiveVideoFrameAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1)));

            // 中止后的控制消息原样抵达:会话未受该帧流失败牵连
            var control = await NoiseTestSupport.Within(session.ReceiveControlAsync(CancellationToken.None));
            Assert.Equal("alive.check", control.Type);
        }
        finally
        {
            await rogueControl.DisposeAsync(); // 先于连接释放(测试全程持有,杜绝 GC 半途 Reset,见类注释)
            await connection.DisposeAsync();
        }
    }

    /// <summary>
    /// 裸 QUIC 客户端:合规握手与协商 → 输入流声明记录(随即优雅收尾)→ 开帧流写「帧头 + 部分载荷」后
    /// Abort(Write) → 控制流再发 alive.check。控制流由调用方持有并在结束时释放(全程可达,见测试注释);
    /// 输入流与帧流在写毕后于本助手内显式释放。
    /// </summary>
    private static async Task<(QuicConnection Connection, QuicStream Control)> SendAbortedFrameThenControlAsync(
        IPEndPoint endPoint, NodeIdentity rogueIdentity, string serverFingerprint)
    {
        var connection = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
        {
            RemoteEndPoint = endPoint,
            DefaultStreamErrorCode = 0x0A,
            DefaultCloseErrorCode = 0x0B,
            MaxInboundBidirectionalStreams = 64,
            MaxInboundUnidirectionalStreams = 16,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                ApplicationProtocols = [new SslApplicationProtocol(QuicSessionTransport.AlpnProtocol)],
                RemoteCertificateValidationCallback = (_, _, _, _) => true, // 节点鉴别在 Noise 层,传输证书不鉴别
                TargetHost = "qingniao-rogue-frame-test",
            },
        });

        // 控制流:合规握手 + SessionHello,等待回执
        var control = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, CancellationToken.None);
        var crypto = await NoiseTestSupport.Within(NoiseHandshake.InitiatorAsync(
            control, rogueIdentity, serverFingerprint, CancellationToken.None));
        var controlSend = crypto.OpenStreamKey(streamKind: 0, senderStreamSeq: 0, sending: true);
        var controlRecv = crypto.OpenStreamKey(streamKind: 0, senderStreamSeq: 0, sending: false);
        await WriteRogueRecordAsync(controlSend, control, ControlProtocol.CreateSessionHello().ToUtf8());
        await ReadRogueRecordAsync(controlRecv, control);

        // 输入流:0 字节声明记录(合规次序:先于一切帧流);写毕即优雅收尾并释放
        var input = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, CancellationToken.None);
        var inputSend = crypto.OpenStreamKey(streamKind: 1, senderStreamSeq: 0, sending: true);
        await WriteRogueRecordAsync(inputSend, input, []);
        input.CompleteWrites();
        await input.DisposeAsync();

        // 帧流:帧头 + 8 字节部分载荷,然后中止写侧(I-1 场景);已中止的流随即释放
        var frame = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, CancellationToken.None);
        var frameSeq = (ulong)frame.Id / 4 - 2; // 与载体同式:由流 ID 推导 senderStreamSeq
        var frameSend = crypto.OpenStreamKey(streamKind: 2, senderStreamSeq: frameSeq, sending: true);
        await WriteRogueRecordAsync(frameSend, frame, new FrameHeader
        {
            FrameId = 900,
            CaptureTimestampTicks = 1,
            Flags = FrameHeader.FlagKeyFrame,
        }.Serialize());
        await WriteRogueRecordAsync(frameSend, frame, Fill(8, seed: 7));
        frame.Abort(QuicAbortDirection.Write, 0x514E_4652);
        await frame.DisposeAsync();

        // 中止后再发控制消息:证明会话仍然存活
        await WriteRogueRecordAsync(controlSend, control, new ControlMessage
        {
            Type = "alive.check",
            Body = JsonSerializer.SerializeToElement(new { ok = true }),
        }.ToUtf8());
        return (connection, control);
    }

    /// <summary>
    /// (e) 指纹不匹配连接被拒,双方都抛 IdentityRejectedException。裁定场景(见任务报告):被控端信任列表不含
    /// 发起方 → 响应方在握手第 3 条消息后拒绝,并以 QUIC 连接级应用错误码(0x514E4944 "QNID")关闭连接;
    /// 发起方在协商阶段读到该错误码映射为 IdentityRejectedException(携带对端实际指纹)。
    /// </summary>
    [Fact]
    public async Task ServerRejectsUnknownFingerprint_BothSidesThrowIdentityRejected()
    {
        var clientIdentity = NoiseTestSupport.NewIdentity();
        var serverIdentity = NoiseTestSupport.NewIdentity();
        var unrelated = NoiseTestSupport.NewIdentity();
        await using var server = new QuicSessionServer(
            new IPEndPoint(IPAddress.Loopback, 0), serverIdentity, [unrelated.Fingerprint]);
        var endPoint = await NoiseTestSupport.Within(server.WaitForListenAsync());

        var serverAccept = NoiseTestSupport.Within(server.AcceptAsync(CancellationToken.None));
        var clientConnect = NoiseTestSupport.Within(QuicSessionClient.ConnectAsync(
            endPoint, clientIdentity, serverIdentity.Fingerprint, CancellationToken.None));

        var clientException = await Assert.ThrowsAsync<IdentityRejectedException>(() => clientConnect);
        var serverException = await Assert.ThrowsAsync<IdentityRejectedException>(() => serverAccept);

        // 服务端拒的是发起方(客户端),客户端知道是哪个对端拒绝了自己
        Assert.Equal(clientIdentity.Fingerprint, serverException.Fingerprint);
        Assert.Equal(serverIdentity.Fingerprint, clientException.Fingerprint);
    }

    /// <summary>
    /// (e 补充)发起方期望指纹不符:发起方在读毕握手第 2 条消息后即自行拒绝(不再发第 3 条,XX 模式无确认回执),
    /// 随后关闭连接——响应方对「对端为何中途关闭」无从分辨,只能看到连接级传输失败(QuicException)。
    /// 两端各自的指纹把关路径(发起方期望值 / 响应方信任列表)都真实生效。
    /// </summary>
    [Fact]
    public async Task ClientRejectsUnexpectedServerFingerprint_BothSidesFailHandshake()
    {
        var clientIdentity = NoiseTestSupport.NewIdentity();
        var serverIdentity = NoiseTestSupport.NewIdentity();
        var stranger = NoiseTestSupport.NewIdentity();
        await using var server = new QuicSessionServer(
            new IPEndPoint(IPAddress.Loopback, 0), serverIdentity, [clientIdentity.Fingerprint]);
        var endPoint = await NoiseTestSupport.Within(server.WaitForListenAsync());

        var serverAccept = NoiseTestSupport.Within(server.AcceptAsync(CancellationToken.None));
        var clientConnect = NoiseTestSupport.Within(QuicSessionClient.ConnectAsync(
            endPoint, clientIdentity, stranger.Fingerprint, CancellationToken.None));

        var clientException = await Assert.ThrowsAsync<IdentityRejectedException>(() => clientConnect);
        Assert.Equal(serverIdentity.Fingerprint, clientException.Fingerprint);
        await Assert.ThrowsAsync<QuicException>(() => serverAccept); // 响应方只见「连接被发起方关闭」

        await server.DisposeAsync();
    }

    /// <summary>(f) 客户端 Dispose 时,服务端在途的 ReceiveControlAsync(真实使用形态:接收循环挂起中)以
    /// QuicException 感知连接关闭——MsQuic 的流级关停先于连接级接受失败,挂起读必然先拿到关闭异常。</summary>
    [Fact]
    public async Task ClientDispose_ServerReceiveControl_ThrowsQuicException()
    {
        var pair = await CarrierPair.ConnectAsync();

        var receiveTask = pair.Server.ReceiveControlAsync(CancellationToken.None);
        await Task.Delay(50); // 让读进入挂起(对端关闭时在途失败的真实形态)
        await pair.Client.DisposeAsync();

        await NoiseTestSupport.Within(Assert.ThrowsAsync<QuicException>(() => receiveTask));

        await pair.DisposeAsync();
    }

    /// <summary>
    /// (h) 并发 3 条视频帧流 + 控制流交错收发:三个帧各自独立 QUIC 流独立每流密钥,内容与密钥互不串扰——
    /// 任何串流(同密钥不同流)都会认证失败,任何串密钥(同流不同密钥)同样认证失败,内容错位则字节不等。
    /// </summary>
    [Fact]
    public async Task ConcurrentFrameStreamsAndControl_NoCrosstalk()
    {
        await using var pair = await CarrierPair.ConnectAsync();

        var sent = Enumerable.Range(0, 3).Select(index => (
            Header: new FrameHeader
            {
                FrameId = (ulong)(100 + index),
                CaptureTimestampTicks = Stopwatch.GetTimestamp(),
                Flags = (byte)(index == 0 ? FrameHeader.FlagKeyFrame : 0x00),
            },
            Payload: Fill(new[] { 8 * 1024, 40 * 1024, 1024 }[index], seed: 50 + index))).ToArray();

        // 服务端先挂起 3 个帧接收与 1 个控制接收,再由客户端并发发送 → 真实交错
        var serverReceives = sent.Select(_ => Task.Run(
            () => NoiseTestSupport.Within(pair.Server.ReceiveVideoFrameAsync(CancellationToken.None)))).ToArray();
        var serverControl = Task.Run(
            () => NoiseTestSupport.Within(pair.Server.ReceiveControlAsync(CancellationToken.None)));

        var clientSends = sent.Select(frame => Task.Run(
            () => NoiseTestSupport.Within(pair.Client.SendVideoFrameAsync(frame.Header, frame.Payload, CancellationToken.None)))).ToArray();
        await NoiseTestSupport.Within(pair.Client.SendControlAsync(
            new ControlMessage
            {
                Type = "concurrent.control",
                Body = JsonSerializer.SerializeToElement(new { note = "帧流并发期间的控制消息" }),
            }, CancellationToken.None));

        await NoiseTestSupport.Within(Task.WhenAll(clientSends));
        var received = await NoiseTestSupport.Within(Task.WhenAll(serverReceives));
        var control = await serverControl;

        Assert.Equal("concurrent.control", control.Type); // 控制消息在帧流并发期间原样抵达
        Assert.Equal(3, received.Length);
        foreach (var (header, payload) in received)
        {
            var expected = sent.Single(frame => frame.Header.FrameId == header.FrameId);
            Assert.Equal(expected.Header, header); // 头部逐字段一致(密钥与流都未被串扰)
            Assert.Equal(expected.Payload, payload); // 内容逐字节一致
        }
    }

    /// <summary>(i) 协议版本不匹配即断开:裸 QUIC 客户端走真握手、在控制流上发错误版本 SessionHello,服务端拒绝。</summary>
    [Fact]
    public async Task ProtocolVersionMismatch_DropsBothSides()
    {
        var rogueIdentity = NoiseTestSupport.NewIdentity();
        var serverIdentity = NoiseTestSupport.NewIdentity();
        await using var server = new QuicSessionServer(
            new IPEndPoint(IPAddress.Loopback, 0), serverIdentity, [rogueIdentity.Fingerprint]);
        var endPoint = await NoiseTestSupport.Within(server.WaitForListenAsync());

        var serverAccept = NoiseTestSupport.Within(server.AcceptAsync(CancellationToken.None));
        await RogueHelloAsync(endPoint, rogueIdentity, serverIdentity.Fingerprint, ControlProtocol.CurrentVersion + 1);

        var serverException = await Assert.ThrowsAsync<NoiseProtocolException>(() => serverAccept);
        Assert.Contains("协议版本", serverException.Message);

        await server.DisposeAsync();
    }

    /// <summary>
    /// (M3A-T1)握手超时:慢对端连上 QUIC、开出控制流、只写半条记录就停住——响应方握手的读取永远凑不齐。
    /// 服务端须在超时后关闭<b>该条连接</b>(慢对端的挂起读以 QuicException 失败),监听不被拖住:随后的诚实客户端
    /// 经<b>同一次</b> AcceptAsync 被照常接受。默认超时 10 秒不在测试窗口内,这里以构造参数取 1 秒。
    /// </summary>
    [Fact]
    public async Task HandshakeTimeout_ClosesStalledConnection_ListenerContinuesAccepting()
    {
        var clientIdentity = NoiseTestSupport.NewIdentity();
        var serverIdentity = NoiseTestSupport.NewIdentity();
        await using var server = new QuicSessionServer(
            new IPEndPoint(IPAddress.Loopback, 0), serverIdentity, [clientIdentity.Fingerprint],
            handshakeTimeout: TimeSpan.FromSeconds(1));
        var endPoint = await NoiseTestSupport.Within(server.WaitForListenAsync());

        var serverAccept = NoiseTestSupport.Within(server.AcceptAsync(CancellationToken.None));
        var (stalledConnection, stalledStream) = await ConnectStalledPeerAsync(endPoint);
        var stalledRead = stalledStream.ReadAsync(new byte[64]).AsTask(); // 挂起读:服务端关连接时以此失败

        // 握手超时(1 秒):该连接被服务端关闭,慢对端立即感知
        await NoiseTestSupport.Within(Assert.ThrowsAsync<QuicException>(() => stalledRead));

        // 监听继续:诚实客户端照常握手、照常被接受(不因慢对端而少了一条会话)
        var client = await NoiseTestSupport.Within(QuicSessionClient.ConnectAsync(
            endPoint, clientIdentity, serverIdentity.Fingerprint, CancellationToken.None));
        var session = await serverAccept;
        Assert.Equal(clientIdentity.Fingerprint, session.Crypto.RemoteFingerprint);

        await stalledStream.DisposeAsync();
        await stalledConnection.DisposeAsync();
        await client.DisposeAsync();
        await session.DisposeAsync();
        await server.DisposeAsync();
    }

    /// <summary>
    /// 慢对端夹具:真实 QUIC 连接 + 一条双向流,写出 2 字节(4 字节记录长度前缀的一半)后停住——
    /// 服务端 AcceptInboundStream 拿到流,响应方握手的读凑不齐长度前缀,只能等握手超时。
    /// 连接与流由调用方持有并释放(夹具纪律,见 AbortedMidFrame 的注释)。
    /// </summary>
    private static async Task<(QuicConnection Connection, QuicStream Stream)> ConnectStalledPeerAsync(IPEndPoint endPoint)
    {
        var connection = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
        {
            RemoteEndPoint = endPoint,
            DefaultStreamErrorCode = 0x0A,
            DefaultCloseErrorCode = 0x0B,
            MaxInboundBidirectionalStreams = 64,
            MaxInboundUnidirectionalStreams = 16,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                ApplicationProtocols = [new SslApplicationProtocol(QuicSessionTransport.AlpnProtocol)],
                RemoteCertificateValidationCallback = (_, _, _, _) => true, // 节点鉴别在 Noise 层,传输证书不鉴别
                TargetHost = "qingniao-stalled-handshake-test",
            },
        });
        var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, CancellationToken.None);
        await stream.WriteAsync(new byte[] { 0x02, 0x00 }, CancellationToken.None); // 半条记录:握手的读取永远凑不齐
        return (connection, stream);
    }

    /// <summary>裸 QUIC 客户端(不经 QuicSessionClient):真握手后按载体记录格式发送指定版本的 SessionHello。</summary>
    private static async Task RogueHelloAsync(
        IPEndPoint endPoint, NodeIdentity rogueIdentity, string serverFingerprint, int protocolVersion)
    {
        var connection = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
        {
            RemoteEndPoint = endPoint,
            DefaultStreamErrorCode = 0x0A,
            DefaultCloseErrorCode = 0x0B,
            MaxInboundBidirectionalStreams = 64,
            MaxInboundUnidirectionalStreams = 16,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                ApplicationProtocols = [new SslApplicationProtocol(QuicSessionTransport.AlpnProtocol)],
                RemoteCertificateValidationCallback = (_, _, _, _) => true, // 节点鉴别在 Noise 层,传输证书不鉴别
                TargetHost = "qingniao-rogue-test",
            },
        });
        try
        {
            var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, CancellationToken.None);
            var crypto = await NoiseTestSupport.Within(NoiseHandshake.InitiatorAsync(
                stream, rogueIdentity, serverFingerprint, CancellationToken.None));
            var sendKey = crypto.OpenStreamKey(streamKind: 0, senderStreamSeq: 0, sending: true);
            var hello = new ControlMessage
            {
                Type = ControlProtocol.HelloType,
                Body = JsonSerializer.SerializeToElement(new { protocolVersion }),
            };
            await stream.WriteAsync(sendKey.Protect(hello.ToUtf8()), CancellationToken.None);

            // 服务端应以「协议版本不匹配」断开连接:读侧等到连接被关闭
            await Assert.ThrowsAsync<QuicException>(
                () => NoiseTestSupport.Within(stream.ReadAsync(new byte[64]).AsTask()));
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    // ---------------------------------------------------------------- (M3A-T8)发起方免预置指纹(真实回环 QUIC)

    /// <summary>
    /// M3A 终审 F6:发起方校验模式恰给其一在本入口即复查——<c>with</c> 表达式造出的错配形态
    /// (二者同时给出 / 都不给)在任何 I/O(QUIC 连接、流建立)之前同步抛 ArgumentException。
    /// </summary>
    [Fact]
    public async Task ConnectAsync_OptionsOverload_RejectsMisconfiguredMode_BeforeAnyIo()
    {
        var identity = NoiseTestSupport.NewIdentity();
        var both = new NoiseInitiatorOptions(identity.Fingerprint, null) with { VerifyFingerprint = _ => true };
        var neither = new NoiseInitiatorOptions(identity.Fingerprint, null) with { ExpectedFingerprint = null };

        // 错配在入口同步抛(连接任何 I/O 之前);ThrowsAsync 按 xUnit 纪律 await(异常实际同步发生)
        await Assert.ThrowsAsync<ArgumentException>(() => QuicSessionClient.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, 49150), identity, both, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => QuicSessionClient.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, 49150), identity, neither, CancellationToken.None));
    }

    /// <summary>
    /// (a) 发起方校验模式(verifier true):真实回环 QUIC 上,免预置指纹连接确立会话——verifier 恰收到被控端
    /// 实测指纹一次,会话可用(握手 + Hello 已走完),双方 RemoteFingerprint 各自一致。
    /// </summary>
    [Fact]
    public async Task InitiatorVerifyFingerprint_True_OverRealQuic_EstablishesSession()
    {
        var clientIdentity = NoiseTestSupport.NewIdentity();
        var serverIdentity = NoiseTestSupport.NewIdentity();
        await using var server = new QuicSessionServer(
            new IPEndPoint(IPAddress.Loopback, 0), serverIdentity, [clientIdentity.Fingerprint]);
        var endPoint = await NoiseTestSupport.Within(server.WaitForListenAsync());
        var serverAccept = NoiseTestSupport.Within(server.AcceptAsync(CancellationToken.None));

        var verifiedFingerprints = new List<string>();
        var client = await NoiseTestSupport.Within(QuicSessionClient.ConnectAsync(
            endPoint,
            clientIdentity,
            new NoiseInitiatorOptions(null, fingerprint =>
            {
                verifiedFingerprints.Add(fingerprint);
                return true;
            }),
            CancellationToken.None));
        var serverSession = await serverAccept;

        Assert.Equal([serverIdentity.Fingerprint], verifiedFingerprints); // 恰一次、实为被控端实测指纹
        Assert.Equal(serverIdentity.Fingerprint, client.Crypto.RemoteFingerprint);
        Assert.Equal(clientIdentity.Fingerprint, serverSession.Crypto.RemoteFingerprint);

        await client.DisposeAsync();
        await serverSession.DisposeAsync();
        await server.DisposeAsync();
    }

    /// <summary>
    /// (b) 发起方校验模式(verifier false):NoiseFingerprintMismatchException 上抛(携带实测指纹,不重试);
    /// 客户端连接被关闭(校验点在第 3 条消息之前,自身身份未泄露),被控端握手读到连接关闭而失败、
    /// 连接自行收口——任何一侧都不产出可用会话(无半成品)。
    /// </summary>
    [Fact]
    public async Task InitiatorVerifyFingerprint_False_OverRealQuic_BothSidesClean_NoSession()
    {
        var clientIdentity = NoiseTestSupport.NewIdentity();
        var serverIdentity = NoiseTestSupport.NewIdentity();
        await using var server = new QuicSessionServer(
            new IPEndPoint(IPAddress.Loopback, 0), serverIdentity, [clientIdentity.Fingerprint]);
        var endPoint = await NoiseTestSupport.Within(server.WaitForListenAsync());
        var serverAccept = NoiseTestSupport.Within(server.AcceptAsync(CancellationToken.None));

        var clientFailure = await Assert.ThrowsAsync<NoiseFingerprintMismatchException>(() =>
            NoiseTestSupport.Within(QuicSessionClient.ConnectAsync(
                endPoint, clientIdentity, new NoiseInitiatorOptions(null, _ => false), CancellationToken.None)));
        Assert.Equal(serverIdentity.Fingerprint, clientFailure.Fingerprint);

        await Assert.ThrowsAsync<QuicException>(() => serverAccept); // 被控端:连接被发起方关闭,握手失败且无会话产出

        await server.DisposeAsync();
    }

    /// <summary>
    /// 会话对夹具(与 CarrierReverseDirectionTests 共用):临时身份 + 回环端口 0(临时端口),测试结束统一释放。
    /// </summary>
    internal sealed class CarrierPair : IAsyncDisposable
    {
        private CarrierPair(
            QuicSessionServer carrierServer,
            NodeIdentity clientIdentity,
            NodeIdentity serverIdentity,
            AuthenticatedSession client,
            AuthenticatedSession serverSession)
        {
            CarrierServer = carrierServer;
            ClientIdentity = clientIdentity;
            ServerIdentity = serverIdentity;
            Client = client;
            Server = serverSession;
        }

        internal QuicSessionServer CarrierServer { get; }

        internal NodeIdentity ClientIdentity { get; }

        internal NodeIdentity ServerIdentity { get; }

        internal AuthenticatedSession Client { get; }

        internal AuthenticatedSession Server { get; }

        public static async Task<CarrierPair> ConnectAsync()
        {
            var clientIdentity = NoiseTestSupport.NewIdentity();
            var serverIdentity = NoiseTestSupport.NewIdentity();
            var server = new QuicSessionServer(
                new IPEndPoint(IPAddress.Loopback, 0), serverIdentity, [clientIdentity.Fingerprint]);
            try
            {
                var endPoint = await NoiseTestSupport.Within(server.WaitForListenAsync());
                // 先挂起 AcceptAsync 再连接:发起方的 SessionHello 回执须等响应方完成握手才能抵达
                var serverAccept = NoiseTestSupport.Within(server.AcceptAsync(CancellationToken.None));
                var client = await NoiseTestSupport.Within(QuicSessionClient.ConnectAsync(
                    endPoint, clientIdentity, serverIdentity.Fingerprint, CancellationToken.None));
                var serverSession = await serverAccept;
                return new CarrierPair(server, clientIdentity, serverIdentity, client, serverSession);
            }
            catch
            {
                await server.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Server.DisposeAsync();
            await CarrierServer.DisposeAsync();
        }
    }
}
