using System.Net;
using System.Runtime.Versioning;
using Qingniao.Core.Crypto;
using Qingniao.Core.Encode;
using Qingniao.Core.Identity;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;
using Qingniao.Service.Session;
using static Qingniao.Tests.NoiseTestSupport;

namespace Qingniao.Tests;

/// <summary>
/// 会话协调器在真实链路上的测试(M2-T7):
/// <list type="bullet">
/// <item><b>查看端断开 → 助手侧资源全链路释放</b>(简报 Review Focus 3):真实命名管道上的进程内假助手按 T8 的循环用
/// FakeCaptureSource 出帧、FakeEncoder 编码上行;查看端断开后服务回 Idle,助手收到 SessionEnded 后释放两者,
/// DisposeAsync 各恰好一次。</item>
/// <item><b>真实 QUIC + Noise 握手</b>(生产适配器 + 准入谓词,裁定 Option A):受信查看端进会话;视频沿 M2-B 生产方向
/// (被控端 → 主控端)到达查看端、输入沿主控端 → 被控端到达助手(T4 台账遗留的方向回归缺口在此补上);
/// 未知查看端在真实控制流上收到 TrustPrompt,批准后进会话;拒绝名单中的指纹在握手期即被拒;活动会话期间第二个查看端
/// 在真实控制流上收到 SessionBusy。</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public class SessionCoordinatorTransportTests
{
    private const string FingerprintB = "fedcba9876543210";

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    private static async Task<InProcessFakeHelper> SingleHelperAsync(CoordinatorHarness harness) =>
        await harness.WaitUntilAsync(() => harness.HelperLauncher.Helpers.SingleOrDefault());

    private static string NewTrustListPath(Action<TrustList> seed)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("qingniao-coordinator-real-test-").FullName, "trust-list.json");
        seed(new TrustList(path));
        return path;
    }

    // ---------------------------------------------------------------- 助手侧资源随会话结束释放

    [Fact]
    public async Task ViewerDisconnect_HelperReleasesFakeCaptureAndEncoder_OverRealPipe()
    {
        var capture = new FakeCaptureSource()
            .EnqueueFrame(320, 240, keyframe: true)
            .EnqueueFrame(320, 240)
            .EnqueueFrame(320, 240)
            .EnqueueFrame(320, 240);
        var encoder = new FakeEncoder();
        var launcher = new InProcessFakeHelperLauncher(
            onStarted: async (start, helper, cancellationToken) =>
            {
                // 镜像 T8 的 worker 循环:采集 → 编码 → 上行(经真实管道)
                await capture.StartAsync(cancellationToken);
                await encoder.ConfigureAsync(new EncodeConfig(320, 240, start.Fps, start.BitrateKbps), cancellationToken);
                for (var index = 0; index < 4; index++)
                {
                    var frame = await capture.WaitFrameAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    var encoded = await encoder.EncodeAsync(frame!, cancellationToken);
                    if (encoded is null)
                        continue;

                    await helper.SendFrameAsync(
                        new FrameHeader
                        {
                            FrameId = (ulong)index,
                            CaptureTimestampTicks = encoded.CaptureTimestampTicks,
                            Flags = encoded.KeyFrame ? FrameHeader.FlagKeyFrame : (byte)0,
                        },
                        encoded.Data);
                }
            },
            onEnded: async () =>
            {
                await encoder.DisposeAsync(); // 收到 SessionEnded / EOF 后的全链路收尾
                await capture.DisposeAsync();
            });
        await using var harness = CoordinatorHarness.Start(
            seed: trust => trust.Trust("0123456789abcdef", "pc"), launcher: launcher);
        var viewer = harness.Connect("0123456789abcdef");
        await harness.NextStateAsync(SessionState.Active);

        await harness.WaitUntilAsync(() => viewer.SentFrames.Count == 4 ? viewer : null); // 四帧经真实管道中继到查看端
        Assert.Equal(4, encoder.InputCount);
        Assert.True(viewer.SentFrames.First().Header.IsKeyFrame); // FakeEncoder 首帧关键帧,标记随帧头透传
        Assert.False(viewer.SentFrames.Last().Header.IsKeyFrame);

        viewer.Disconnect();

        await harness.NextStateAsync(SessionState.Idle);
        var helper = Assert.Single(launcher.Helpers);
        await helper.Ended.Task.WaitAsync(Short);
        Assert.Equal(SessionEndReasons.ViewerDisconnected, helper.EndReason);
        Assert.Equal(1, capture.DisposeCount); // FakeCapture.DisposeAsync 被调用,且只一次
        Assert.Equal(1, encoder.DisposeCount); // FakeEncoder.DisposeAsync 被调用,且只一次
        Assert.Equal(1, capture.StartCount);   // 采集确实启动过(整条 worker 链路走过)
    }

    // ---------------------------------------------------------------- 真实 QUIC + Noise 握手

    [Fact]
    public async Task TrustedViewer_OverRealQuic_ReceivesFramesAndSendsInput()
    {
        var clientIdentity = NewIdentity();
        var serverIdentity = NewIdentity();
        var trustListPath = NewTrustListPath(trust => trust.Trust(clientIdentity.Fingerprint, "pc"));
        var trustList = new TrustList(trustListPath);
        await using var server = new QuicSessionServer(
            new IPEndPoint(IPAddress.Loopback, 0), serverIdentity, fingerprint => trustList.Classify(fingerprint) != TrustState.Denied);
        var endPoint = await server.WaitForListenAsync();
        await using var harness = CoordinatorHarness.Start(
            trustListPath: trustListPath, acceptor: new QuicSessionAcceptor(server));
        await using var client = await QuicSessionClient.ConnectAsync(endPoint, clientIdentity, serverIdentity.Fingerprint, CancellationToken.None);

        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        // M2-B 生产方向:被控端(服务)→ 主控端(查看端)的视频,经真实 QUIC 帧流到达
        var header0 = new FrameHeader { FrameId = 0, CaptureTimestampTicks = 500, Flags = FrameHeader.FlagKeyFrame };
        var header1 = new FrameHeader { FrameId = 1, CaptureTimestampTicks = 533, Flags = 0 };
        var payload0 = Enumerable.Range(0, 40_000).Select(index => (byte)(index * 13)).ToArray(); // 跨 16KB 分块
        var payload1 = new byte[] { 0, 0, 0, 1, 0x41, 7 };
        await helper.SendFrameAsync(header0, payload0);
        await helper.SendFrameAsync(header1, payload1);
        // T4 载体按「帧流读取完成」的次序交付帧:服务虽逐帧顺序发送,40KB 的帧要分三块读、6 字节的帧一次读完,
        // 查看端一侧两条流并发读取时偶发后发先至(本测试实测到)——查看端须按 FrameId 重排,这是 T4 文档既有的接收端义务。
        var received = new[]
        {
            await Within(client.ReceiveVideoFrameAsync(CancellationToken.None)),
            await Within(client.ReceiveVideoFrameAsync(CancellationToken.None)),
        }.OrderBy(frame => frame.Header.FrameId).ToArray();
        Assert.Equal(header0, received[0].Header);
        Assert.Equal(payload0, received[0].Payload);
        Assert.Equal(header1, received[1].Header);
        Assert.Equal(payload1, received[1].Payload);

        // 主控端 → 被控端的输入:经真实 QUIC 输入流到服务,再经管道到助手
        await client.SendInputAsync("""{"seq":7,"tick":1,"events":[{"k":"key"}]}"""u8.ToArray(), CancellationToken.None);
        var batch = await harness.WaitUntilAsync(() => helper.Received.FirstOrDefault(message => message.Type == HelperMessageTypes.InputBatch));
        Assert.Equal("""{"seq":7,"tick":1,"events":[{"k":"key"}]}""", batch.Body.GetRawText());

        await client.DisposeAsync(); // 查看端断开

        await harness.NextStateAsync(SessionState.Idle);
        await helper.Ended.Task.WaitAsync(Short);
        Assert.Equal(SessionEndReasons.ViewerDisconnected, helper.EndReason);
    }

    [Fact]
    public async Task UnknownViewer_OverRealQuic_ReceivesTrustPrompt_OnControlStream_ApprovalMakesSessionActive()
    {
        var clientIdentity = NewIdentity();
        var serverIdentity = NewIdentity();
        var trustListPath = NewTrustListPath(_ => { });
        var trustList = new TrustList(trustListPath);
        await using var server = new QuicSessionServer(
            new IPEndPoint(IPAddress.Loopback, 0), serverIdentity, fingerprint => trustList.Classify(fingerprint) != TrustState.Denied);
        var endPoint = await server.WaitForListenAsync();
        await using var harness = CoordinatorHarness.Start(
            trustListPath: trustListPath, acceptor: new QuicSessionAcceptor(server));

        // 未知设备完成握手(准入谓词放行),在真实控制流上等来 TrustPrompt
        await using var client = await QuicSessionClient.ConnectAsync(endPoint, clientIdentity, serverIdentity.Fingerprint, CancellationToken.None);
        var prompt = await harness.Prompt.NextRequestAsync().WaitAsync(Short);
        Assert.Equal(clientIdentity.Fingerprint, prompt.Fingerprint);
        var promptMessage = await Within(client.ReceiveControlAsync(CancellationToken.None));
        Assert.Equal(SessionControlMessages.TrustPromptType, promptMessage.Type);

        Assert.Equal(SessionState.Authenticating, harness.State);
        Assert.Equal(0, harness.HelperLauncher.LaunchCount); // 决定之前休眠

        harness.Prompt.Pending.Single().SetResult(true); // 控制台答 Y

        await harness.NextStateAsync(SessionState.Active);
        Assert.Equal(TrustState.Trusted, new TrustList(trustListPath).Classify(clientIdentity.Fingerprint));
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);
        await helper.SendFrameAsync(new FrameHeader { FrameId = 0, CaptureTimestampTicks = 1, Flags = FrameHeader.FlagKeyFrame }, [0, 0, 0, 1, 0x65]);
        var (header, _) = await Within(client.ReceiveVideoFrameAsync(CancellationToken.None));
        Assert.Equal(0UL, header.FrameId);

        await client.DisposeAsync();
        await harness.NextStateAsync(SessionState.Idle);
    }

    [Fact]
    public async Task DeniedFingerprint_IsRejectedAtHandshake_ServiceStaysIdle_AndTrustedStillWorks()
    {
        var deniedIdentity = NewIdentity();
        var trustedIdentity = NewIdentity();
        var serverIdentity = NewIdentity();
        var trustListPath = NewTrustListPath(trust =>
        {
            trust.Deny(deniedIdentity.Fingerprint);
            trust.Trust(trustedIdentity.Fingerprint, "pc");
        });
        var trustList = new TrustList(trustListPath);
        await using var server = new QuicSessionServer(
            new IPEndPoint(IPAddress.Loopback, 0), serverIdentity, fingerprint => trustList.Classify(fingerprint) != TrustState.Denied);
        var endPoint = await server.WaitForListenAsync();
        await using var harness = CoordinatorHarness.Start(
            trustListPath: trustListPath, acceptor: new QuicSessionAcceptor(server));

        // 拒绝名单:握手期即被拒(无会话、无通道、无询问),协调器只记日志
        var rejected = await Assert.ThrowsAsync<IdentityRejectedException>(
            () => QuicSessionClient.ConnectAsync(endPoint, deniedIdentity, serverIdentity.Fingerprint, CancellationToken.None));
        Assert.Equal(serverIdentity.Fingerprint, rejected.Fingerprint);
        await harness.WaitUntilAsync(() => harness.Log.Warnings.FirstOrDefault(line => line.Contains(deniedIdentity.Fingerprint, StringComparison.Ordinal))!);
        Assert.Equal(SessionState.Idle, harness.State);
        Assert.Empty(harness.Prompt.Requests);

        // 受信设备随后照常进会话
        await using var trusted = await QuicSessionClient.ConnectAsync(endPoint, trustedIdentity, serverIdentity.Fingerprint, CancellationToken.None);
        await harness.NextStateAsync(SessionState.Active);
        await trusted.DisposeAsync();
        await harness.NextStateAsync(SessionState.Idle);
    }

    [Fact]
    public async Task SecondViewerWhileActive_OverRealQuic_ReceivesSessionBusy()
    {
        var firstIdentity = NewIdentity();
        var secondIdentity = NewIdentity();
        var serverIdentity = NewIdentity();
        var trustListPath = NewTrustListPath(trust =>
        {
            trust.Trust(firstIdentity.Fingerprint, "pc-1");
            trust.Trust(secondIdentity.Fingerprint, "pc-2");
        });
        var trustList = new TrustList(trustListPath);
        await using var server = new QuicSessionServer(
            new IPEndPoint(IPAddress.Loopback, 0), serverIdentity, fingerprint => trustList.Classify(fingerprint) != TrustState.Denied);
        var endPoint = await server.WaitForListenAsync();
        await using var harness = CoordinatorHarness.Start(
            trustListPath: trustListPath, acceptor: new QuicSessionAcceptor(server));

        await using var first = await QuicSessionClient.ConnectAsync(endPoint, firstIdentity, serverIdentity.Fingerprint, CancellationToken.None);
        await harness.NextStateAsync(SessionState.Active);

        await using var second = await QuicSessionClient.ConnectAsync(endPoint, secondIdentity, serverIdentity.Fingerprint, CancellationToken.None);
        var busy = await Within(second.ReceiveControlAsync(CancellationToken.None));
        Assert.Equal(SessionControlMessages.SessionBusyType, busy.Type);
        Assert.Equal(SessionState.Active, harness.State); // 活动会话不受第二个连接影响
        Assert.Equal(1, harness.HelperLauncher.LaunchCount);

        await first.DisposeAsync();
        await harness.NextStateAsync(SessionState.Idle);
    }
}
