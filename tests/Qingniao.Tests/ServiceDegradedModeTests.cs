using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Qingniao.Core;
using Qingniao.Core.Transport;
using Qingniao.LinkManager;
using Qingniao.Mesh;
using Qingniao.Service;
using Qingniao.Service.Session;
using static Qingniao.Tests.NoiseTestSupport;

namespace Qingniao.Tests;

/// <summary>
/// 服务级降级集成(M3A-T5):mesh 子系统整体 Degraded(ygg 假件恒失败)时,真实 QUIC 会话仍可端到端建立——
/// 「降级态不阻会话」的钉子。mesh 侧全部用假件(不依赖 yggdrasil exe),会话侧用生产 QUIC + Noise 链路,
/// 与 SessionCoordinatorTransportTests 的真实链路装配同款。
/// </summary>
[SupportedOSPlatform("windows")]
public class ServiceDegradedModeTests
{
    [Fact]
    public async Task DegradedMeshRuntime_DoesNotBlockRealQuicSessionEstablishment()
    {
        var clientIdentity = NewIdentity();
        var serverIdentity = NewIdentity();
        var directory = Directory.CreateTempSubdirectory("qingniao-degraded-test-");
        try
        {
            var trustListPath = Path.Combine(directory.FullName, "trust-list.json");
            var trustList = new TrustList(trustListPath);
            trustList.Trust(clientIdentity.Fingerprint, "pc");
            await using var server = new QuicSessionServer(
                new IPEndPoint(IPAddress.Loopback, 0), serverIdentity,
                fingerprint => trustList.Classify(fingerprint) != TrustState.Denied);
            var endPoint = await server.WaitForListenAsync();
            await using var harness = CoordinatorHarness.Start(
                trustListPath: trustListPath, acceptor: new QuicSessionAcceptor(server));

            // mesh 子系统进入 Degraded(ygg 恒失败;PausedTimeProvider 使重试退避永不流逝,后台零动作)
            var runtime = BuildDegradedRuntime();
            await runtime.StartAsync(CancellationToken.None);
            Assert.Equal(MeshState.Degraded, runtime.State);

            // 降级态下真实 QUIC + Noise 会话照常建立(受信查看端直达 Active)
            await using var client = await QuicSessionClient.ConnectAsync(
                endPoint, clientIdentity, serverIdentity.Fingerprint, CancellationToken.None);
            await harness.NextStateAsync(SessionState.Active);

            // 全程 Degraded:降级未被会话活动改变,会话也未受降级影响
            Assert.Equal(MeshState.Degraded, runtime.State);

            await runtime.StopAsync();
            await client.DisposeAsync();
            await harness.NextStateAsync(SessionState.Idle);
        }
        finally
        {
            try
            {
                directory.Delete(recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
                // 协调器收尾已把信任列表所在目录一并清走(CoordinatorHarness.DeleteTempDirectoryQuietly)
            }
        }
    }

    /// <summary>组装一台 Degraded 的 MeshRuntime:ygg 假件恒失败,LAN 侧(mDNS/扫描/编排)全假件空转。</summary>
    private static MeshRuntime BuildDegradedRuntime() => new(
        new MeshConfig { MeshPort = 13371, VpnCidrs = [] },
        ownNodeName: "degraded-node",
        host: new AlwaysFailingHost(),
        advertiser: new NullAdvertiser(),
        discovery: new NullDiscovery(),
        scanner: new NullScanner(),
        orchestrator: new NullOrchestrator(),
        time: new PausedTimeProvider());

    /// <summary>恒失败的 ygg 假件(模拟公司策略/无 wintun 等起不来)。</summary>
    private sealed class AlwaysFailingHost : IYggdrasilHost
    {
        public string? SelfAddress => null;

        public Task StartAsync(CancellationToken ct) =>
            throw new InvalidOperationException("yggdrasil 起不来(测试注入)");

        public Task StopAsync() => Task.CompletedTask;
    }

    /// <summary>空转通告假件:只记录启停,ov 更新不做任何事。</summary>
    private sealed class NullAdvertiser : IMdnsAdvertiser
    {
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public void SetOverlayAddress(string? address) { }
    }

    /// <summary>空转发现假件:无候选产生。</summary>
    private sealed class NullDiscovery : IMdnsDiscovery
    {
        public event EventHandler<PeerDiscovered>? PeerFound
        {
            add { }
            remove { }
        }

        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;
    }

    /// <summary>空转扫描假件:永远扫不出候选。</summary>
    private sealed class NullScanner : IVpnCidrScanner
    {
        public async IAsyncEnumerable<ProbeResult> ScanAsync(
            IReadOnlyList<string> cidrs,
            int port,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield break;
        }
    }

    /// <summary>空转编排假件:候选注入恒成功(不会被调用到)。</summary>
    private sealed class NullOrchestrator : ILinkOrchestrator
    {
        public event EventHandler<LinkInfo>? PeerAdded
        {
            add { }
            remove { }
        }

        public Task<bool> TryAddPeerAsync(PeerCandidate candidate, CancellationToken ct = default) =>
            Task.FromResult(true);
    }

    /// <summary>
    /// 时间冻结假件:CreateTimer 返回永不触发的计时器 → 退避等待永不流逝,重试循环停在首轮等待上
    /// (仍可经取消令牌打断,StopAsync 正常收停)。使集成测试期后台零重试动作、零日志噪音。
    /// </summary>
    private sealed class PausedTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new Timer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }
}
