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
/// (h) 并发帧流与控制流互不串扰、(i) 协议版本不匹配即断开。所有等待都带上限,回归时快速失败不挂死。
/// </summary>
[SupportedOSPlatform("windows")]
public class QuicCarrierTests
{
    /// <summary>确定性测试载荷:按 (种子, 偏移) 生成的字节模式,任何串流/串密钥都会造成内容失配或认证失败。</summary>
    private static byte[] Fill(int size, int seed) =>
        Enumerable.Range(0, size).Select(i => (byte)((i * 31 + seed) % 256)).ToArray();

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

    /// <summary>(f) 客户端 Dispose 后,服务端 ReceiveControlAsync 抛 QuicException(连接关闭)。</summary>
    [Fact]
    public async Task ClientDispose_ServerReceiveControl_ThrowsQuicException()
    {
        var pair = await CarrierPair.ConnectAsync();
        await pair.Client.DisposeAsync();

        await NoiseTestSupport.Within(Assert.ThrowsAsync<QuicException>(
            () => pair.Server.ReceiveControlAsync(CancellationToken.None)));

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

    /// <summary>会话对夹具:临时身份 + 回环端口 0(临时端口),测试结束统一释放。</summary>
    private sealed class CarrierPair : IAsyncDisposable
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
