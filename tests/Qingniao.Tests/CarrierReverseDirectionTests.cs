using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using Qingniao.Core.Identity;
using Qingniao.Core.Transport;

namespace Qingniao.Tests;

/// <summary>
/// 载体级 server→client 方向回归(M3A-T1,M2 终审积压「载体级 M2-B 回归」):既有 QuicCarrierTests 只钉死了
/// client→server 的视频帧流,而生产的帧方向(M2-B)是被控端 → 主控端——服务端 <see cref="AuthenticatedSession.SendVideoFrameAsync"/>
/// 开出的响应方流(QUIC ID ≡ 1 mod 4)经客户端接收泵按序解出。沿 <c>QuicCarrierTests.CarrierPair</c> 的会话对形态
/// (临时身份 + 回环临时端口,真实回环 QUIC),服务端发三帧(1KB / 16KB 恰在分块边界 / 48KB 多块),客户端按序收齐、
/// 字节相等、头部逐字段一致。所有等待带上限,回归时快速失败不挂死。
/// </summary>
[SupportedOSPlatform("windows")]
public class CarrierReverseDirectionTests
{
    /// <summary>确定性测试载荷:按 (种子, 偏移) 生成的字节模式,任何串流/串密钥都会造成内容失配或认证失败。</summary>
    private static byte[] Fill(int size, int seed) =>
        Enumerable.Range(0, size).Select(i => (byte)((i * 31 + seed) % 256)).ToArray();

    [Fact]
    public async Task ServerToClientVideoFrames_ThreeSizes_InOrderAndByteEqual()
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
            await NoiseTestSupport.Within(pair.Server.SendVideoFrameAsync(header, payload, CancellationToken.None));

        for (var index = 0; index < sent.Length; index++)
        {
            var (header, payload) = await NoiseTestSupport.Within(pair.Client.ReceiveVideoFrameAsync(CancellationToken.None));
            Assert.Equal(sent[index].Header, header);
            Assert.Equal(sent[index].Payload, payload);
        }
    }

    /// <summary>会话对夹具(与 QuicCarrierTests.CarrierPair 同形态):临时身份 + 回环端口 0,测试结束统一释放。</summary>
    private sealed class CarrierPair : IAsyncDisposable
    {
        private CarrierPair(
            QuicSessionServer carrierServer,
            AuthenticatedSession client,
            AuthenticatedSession serverSession)
        {
            CarrierServer = carrierServer;
            Client = client;
            Server = serverSession;
        }

        internal QuicSessionServer CarrierServer { get; }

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
                return new CarrierPair(server, client, serverSession);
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
