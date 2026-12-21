using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Time.Testing;
using Qingniao.Core;
using Qingniao.LinkManager;
using Qingniao.Mesh;
using Qingniao.Service;

namespace Qingniao.Mesh.Tests;

/// <summary>
/// MeshRuntime 组装语义(全部依赖为注入假件,R15):
/// (a) StartAsync 后假 discovery 触发 PeerFound → 假 orchestrator 收到 Source=="mdns" 的候选,
///     非 IPv4 候选在接线处丢弃(R17);
/// (b) RunVpnScanCycleAsync:假 scanner 一开一关 → 仅开的进 orchestrator 且 Source=="vpn";
/// (c) M3A-T5 降级语义:ygg 起不来转 Degraded(不上抛)、后台退避重试(假时钟驱动)、成功即 Active,
///     Degraded 期扫描跳过、Stop 幂等且状态如实落 Stopped。
/// </summary>
public class MeshRuntimeTests
{
    [Fact]
    public async Task StartAsync_StartsHostAdvertiserAndDiscovery()
    {
        MeshRuntimeFixture fixture = new();
        using CancellationTokenSource cts = new();
        List<MeshStateChangedEventArgs> changes = [];
        fixture.Runtime.StateChanged += (_, e) => changes.Add(e);

        await fixture.Runtime.StartAsync(cts.Token);

        Assert.Equal(1, fixture.Host.StartCount);
        Assert.Equal(1, fixture.Advertiser.StartCount);
        Assert.Equal(1, fixture.Discovery.StartCount);
        Assert.Equal(MeshState.Active, fixture.Runtime.State);
        var change = Assert.Single(changes);
        Assert.Equal(MeshState.Starting, change.Previous);
        Assert.Equal(MeshState.Active, change.Current);
        Assert.Null(change.Reason);
    }

    [Fact]
    public async Task StartAsync_HostSelfAddress_PushedToAdvertiserBeforeItsStart()
    {
        // M3A-T3:yggdrasil 就绪(overlay 地址已知)后、通告器启动前推送 SetOverlayAddress,
        // 使初始通告即含 ov(免重建 profile 的重通告)。
        MeshRuntimeFixture fixture = new();
        fixture.Host.SelfAddress = "200:db8::a";
        using CancellationTokenSource cts = new();

        await fixture.Runtime.StartAsync(cts.Token);

        Assert.Equal(new string?[] { "200:db8::a" }, fixture.Advertiser.OverlayAddresses);
        Assert.Equal(new[] { "overlay", "start" }, fixture.Advertiser.Events);
    }

    [Fact]
    public async Task StartAsync_HostWithoutSelfAddress_DoesNotTouchAdvertiserOverlay()
    {
        // overlay 未就绪(SelfAddress=null)时不触碰通告:后续 T5 降级/重试路径再推送。
        MeshRuntimeFixture fixture = new(); // FakeHost.SelfAddress 默认 null
        using CancellationTokenSource cts = new();

        await fixture.Runtime.StartAsync(cts.Token);

        Assert.Empty(fixture.Advertiser.OverlayAddresses);
        Assert.Equal(new[] { "start" }, fixture.Advertiser.Events);
    }

    [Fact]
    public async Task StartAsync_Twice_Throws_MdnsInstancesMustNotRestart()
    {
        MeshRuntimeFixture fixture = new();
        using CancellationTokenSource cts = new();
        await fixture.Runtime.StartAsync(cts.Token);

        // T12 mDNS 红线:Stop→Start 会静默失效,StartAsync 必须拒绝二次启动
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Runtime.StartAsync(cts.Token));
    }

    [Fact]
    public async Task StartAsync_PeerFound_IPv4_DrivesMdnsCandidateIntoOrchestrator()
    {
        MeshRuntimeFixture fixture = new();
        using CancellationTokenSource cts = new();
        TaskCompletionSource<PeerCandidate> arrived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Orchestrator.OnCandidate = candidate => arrived.TrySetResult(candidate);

        await fixture.Runtime.StartAsync(cts.Token);
        fixture.Discovery.Fire(
            new PeerDiscovered("machine-b", IPAddress.Parse("192.168.1.20"), MeshPort));

        PeerCandidate candidate = await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("mdns", candidate.Source);
        Assert.Equal(IPAddress.Parse("192.168.1.20"), candidate.Address);
        Assert.Equal(MeshPort, candidate.Port);
    }

    [Fact]
    public async Task StartAsync_PeerFound_IPv6_IsDroppedBeforeOrchestrator()
    {
        MeshRuntimeFixture fixture = new();
        using CancellationTokenSource cts = new();
        TaskCompletionSource<PeerCandidate> arrived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Orchestrator.OnCandidate = candidate => arrived.TrySetResult(candidate);

        await fixture.Runtime.StartAsync(cts.Token);

        // R17:IPv6 候选在接线处丢弃;丢弃路径无 await,Fire 返回时已同步完成
        fixture.Discovery.Fire(
            new PeerDiscovered("machine-v6", IPAddress.Parse("fe80::1"), MeshPort));
        Assert.Empty(fixture.Orchestrator.Candidates);

        // 用 v4 到达证明处理管线活着,且此前 v6 未混入
        fixture.Discovery.Fire(
            new PeerDiscovered("machine-v4", IPAddress.Parse("192.168.1.20"), MeshPort));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        PeerCandidate candidate = Assert.Single(fixture.Orchestrator.Candidates);
        Assert.Equal("mdns", candidate.Source);
        Assert.Equal(IPAddress.Parse("192.168.1.20"), candidate.Address);
    }

    [Fact]
    public async Task StartAsync_PeerFound_OwnNodeName_IsDroppedBeforeOrchestrator()
    {
        // I1:本机自己的 mDNS 通告会回流,不过滤会 addPeer 自己(yggdrasil ErrLinkToSelf 僵尸连接)。
        // 按节点名在接线处丢弃,OrdinalIgnoreCase(Windows 主机名不区分大小写)。
        MeshRuntimeFixture fixture = new();
        using CancellationTokenSource cts = new();
        TaskCompletionSource<PeerCandidate> arrived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Orchestrator.OnCandidate = candidate => arrived.TrySetResult(candidate);

        await fixture.Runtime.StartAsync(cts.Token);

        fixture.Discovery.Fire(
            new PeerDiscovered(MeshRuntimeFixture.OwnNodeName, IPAddress.Parse("192.168.1.10"), MeshPort));
        fixture.Discovery.Fire(
            new PeerDiscovered(MeshRuntimeFixture.OwnNodeName.ToUpperInvariant(), IPAddress.Parse("192.168.1.11"), MeshPort));
        Assert.Empty(fixture.Orchestrator.Candidates);

        // 他机发现仍流转(证明管线活着,且此前自身候选未混入)
        fixture.Discovery.Fire(
            new PeerDiscovered("machine-b", IPAddress.Parse("192.168.1.20"), MeshPort));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        PeerCandidate candidate = Assert.Single(fixture.Orchestrator.Candidates);
        Assert.Equal(IPAddress.Parse("192.168.1.20"), candidate.Address);
    }

    [Fact]
    public async Task RunVpnScanCycleAsync_OnlyOpenResultsReachOrchestratorAsVpnCandidates()
    {
        MeshRuntimeFixture fixture = new(["10.66.0.0/24"]);
        using CancellationTokenSource cts = new();
        // M3A-T5:扫描仅 Active 期执行——先成功启动(ygg 假件默认成功 → Active)再扫描
        await fixture.Runtime.StartAsync(cts.Token);
        fixture.Scanner.Results =
        [
            new ProbeResult(IPAddress.Parse("10.66.0.2"), IsOpen: true, LatencyMs: 1),
            new ProbeResult(IPAddress.Parse("10.66.0.3"), IsOpen: false, LatencyMs: 500),
            new ProbeResult(IPAddress.Parse("10.66.0.4"), IsOpen: true, LatencyMs: 2),
        ];

        await fixture.Runtime.RunVpnScanCycleAsync(cts.Token);

        Assert.Equal(["10.66.0.0/24"], fixture.Scanner.LastCidrs);
        Assert.Equal(MeshPort, fixture.Scanner.LastPort);
        Assert.Equal(2, fixture.Orchestrator.Candidates.Count);
        Assert.All(fixture.Orchestrator.Candidates, c => Assert.Equal("vpn", c.Source));
        Assert.All(fixture.Orchestrator.Candidates, c => Assert.Equal(MeshPort, c.Port));
        Assert.Equal(
            [IPAddress.Parse("10.66.0.2"), IPAddress.Parse("10.66.0.4")],
            fixture.Orchestrator.Candidates.Select(c => c.Address).ToArray());
    }

    [Fact]
    public async Task StopAsync_StopsAllCollaborators_AndUnwiresPeerFound()
    {
        MeshRuntimeFixture fixture = new();
        using CancellationTokenSource cts = new();
        await fixture.Runtime.StartAsync(cts.Token);
        List<MeshStateChangedEventArgs> changes = [];
        fixture.Runtime.StateChanged += (_, e) => changes.Add(e);

        await fixture.Runtime.StopAsync();
        await fixture.Runtime.StopAsync(); // 幂等

        Assert.Equal(MeshState.Stopped, fixture.Runtime.State);
        Assert.Equal(1, fixture.Discovery.StopCount);
        Assert.Equal(1, fixture.Advertiser.StopCount);
        Assert.Equal(1, fixture.Host.StopCount);
        // 幂等:Stopped 跃迁恰好一次(Active → Stopped),重复 Stop 不再发事件
        var change = Assert.Single(changes);
        Assert.Equal(MeshState.Active, change.Previous);
        Assert.Equal(MeshState.Stopped, change.Current);

        // 停止后 PeerFound 已退订:再触发不产生候选(同步断言,无轮询)
        fixture.Discovery.Fire(
            new PeerDiscovered("late-peer", IPAddress.Parse("192.168.1.20"), MeshPort));
        Assert.Empty(fixture.Orchestrator.Candidates);
    }

    // ---------------------------------------------------------------- M3A-T5 服务可降级运行

    [Fact]
    public async Task StartAsync_WhenHostAlwaysFails_ReturnsAndEntersDegraded_WithRetryScheduled()
    {
        // (a) ygg 恒失败:StartAsync 不上抛;LAN 侧照常(通告/发现仍启动);重试已排程(假时钟驱动)
        MeshRuntimeFixture fixture = new();
        using CancellationTokenSource cts = new();
        fixture.Host.StartFailures = int.MaxValue;
        List<MeshStateChangedEventArgs> changes = [];
        fixture.Runtime.StateChanged += (_, e) => changes.Add(e);

        await fixture.Runtime.StartAsync(cts.Token); // 不抛

        Assert.Equal(MeshState.Degraded, fixture.Runtime.State);
        Assert.Equal(1, fixture.Host.StartCount);
        Assert.Equal(1, fixture.Advertiser.StartCount); // 降级不阻发现:通告照常
        Assert.Equal(1, fixture.Discovery.StartCount);  // 发现照常
        var change = Assert.Single(changes);
        Assert.Equal(MeshState.Starting, change.Previous);
        Assert.Equal(MeshState.Degraded, change.Current);
        Assert.Contains("ygg 启动失败 #1", change.Reason);

        // 重试已排程:首轮退避已挂上假时钟(确定断言,不靠轮询)
        Assert.Equal(1, fixture.Runtime.RetryWaitsForTesting);

        // 首枚退避 1s(假时钟前进后第二次尝试发生,状态仍 Degraded);
        // 等到第 2 轮退避已排程再继续,推进-排程之间无竞态
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => fixture.Host.StartCount == 2);
        await WaitUntilAsync(() => fixture.Runtime.RetryWaitsForTesting == 2);
        Assert.Equal(MeshState.Degraded, fixture.Runtime.State);
    }

    [Fact]
    public async Task StartAsync_ThirdHostAttemptSucceeds_ReachesActive_WithEventsAndOverlayAnnounced()
    {
        // (b) 前两次失败、第 3 次成功:事件序列 Starting→Degraded→Active;退避 1s/2s(RestartBackoff 复用);
        //     成功重试后通告 ov 更新(T3 SetOverlayAddress)
        MeshRuntimeFixture fixture = new();
        using CancellationTokenSource cts = new();
        fixture.Host.StartFailures = 2;
        fixture.Host.SelfAddress = "200:db8::5"; // 第 3 次尝试成功时宿主就绪
        List<MeshStateChangedEventArgs> changes = [];
        fixture.Runtime.StateChanged += (_, e) => changes.Add(e);

        await fixture.Runtime.StartAsync(cts.Token);
        Assert.Equal(MeshState.Degraded, fixture.Runtime.State);
        Assert.Equal(1, fixture.Runtime.RetryWaitsForTesting); // 首轮退避已排程

        fixture.Time.Advance(TimeSpan.FromSeconds(1)); // 第 2 次尝试(失败)
        await WaitUntilAsync(() => fixture.Host.StartCount == 2);
        await WaitUntilAsync(() => fixture.Runtime.RetryWaitsForTesting == 2); // 第 2 轮退避已排程
        Assert.Equal(MeshState.Degraded, fixture.Runtime.State);

        fixture.Time.Advance(TimeSpan.FromSeconds(2)); // 第 3 次尝试(成功)
        await WaitUntilAsync(() => fixture.Runtime.State == MeshState.Active);

        Assert.Equal(3, fixture.Host.StartCount); // 共 3 次尝试
        Assert.Equal(
            new[] { (MeshState.Starting, MeshState.Degraded), (MeshState.Degraded, MeshState.Active) },
            changes.Select(e => (e.Previous, e.Current)).ToArray());
        Assert.Contains("ygg 启动失败 #1", changes[0].Reason);
        Assert.Null(changes[1].Reason); // Active 跃迁不带原因
        // 初始失败未推 ov;成功重试恰好更新一次(T3 SetOverlayAddress)
        Assert.Equal(new string?[] { "200:db8::5" }, fixture.Advertiser.OverlayAddresses);
    }

    [Fact]
    public async Task RunVpnScanCycleAsync_InDegraded_IsSkippedSilently()
    {
        // (c) Degraded 期扫描静默跳过:scanner 不被触碰,orchestrator 无候选
        MeshRuntimeFixture fixture = new(["10.66.0.0/24"]);
        using CancellationTokenSource cts = new();
        fixture.Host.StartFailures = int.MaxValue;
        fixture.Scanner.Results =
        [
            new ProbeResult(IPAddress.Parse("10.66.0.2"), IsOpen: true, LatencyMs: 1),
        ];

        await fixture.Runtime.StartAsync(cts.Token);
        Assert.Equal(MeshState.Degraded, fixture.Runtime.State);
        await fixture.Runtime.RunVpnScanCycleAsync(cts.Token); // 静默返回

        Assert.Null(fixture.Scanner.LastCidrs);
        Assert.Empty(fixture.Orchestrator.Candidates);
    }

    [Fact]
    public async Task StopAsync_InDegraded_CancelsRetryLoop_Idempotent_ToStopped()
    {
        // (e) Degraded 态 Stop 幂等:状态落 Stopped、子系统各停一次、重试循环收停(假时钟推进不再重试)
        MeshRuntimeFixture fixture = new();
        using CancellationTokenSource cts = new();
        fixture.Host.StartFailures = int.MaxValue;
        List<MeshStateChangedEventArgs> changes = [];
        fixture.Runtime.StateChanged += (_, e) => changes.Add(e);

        await fixture.Runtime.StartAsync(cts.Token);
        Assert.Equal(MeshState.Degraded, fixture.Runtime.State);

        await fixture.Runtime.StopAsync();
        await fixture.Runtime.StopAsync(); // 幂等

        Assert.Equal(MeshState.Stopped, fixture.Runtime.State);
        Assert.Equal(1, fixture.Host.StopCount);
        Assert.Equal(1, fixture.Advertiser.StopCount);
        Assert.Equal(1, fixture.Discovery.StopCount);
        Assert.Equal(2, changes.Count); // Starting→Degraded(订阅先于启动)+ Degraded→Stopped
        Assert.Equal(MeshState.Starting, changes[0].Previous);
        Assert.Equal(MeshState.Degraded, changes[0].Current);
        Assert.Equal(MeshState.Degraded, changes[1].Previous);
        Assert.Equal(MeshState.Stopped, changes[1].Current);

        // 重试循环已收停:假时钟推进 10 分钟不产生新的 ygg 尝试(负空间:短暂等待后计数不变)
        fixture.Time.Advance(TimeSpan.FromMinutes(10));
        await Task.Delay(50);
        Assert.Equal(1, fixture.Host.StartCount);
    }

    /// <summary>带上限的条件等待(负空间断言/异步到达统一入口);超时抛 TimeoutException。</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("条件未在时限内满足。");
            await Task.Delay(10);
        }
    }

    private const int MeshPort = 13371;

    /// <summary>组装一套全假件运行时;每测试独立实例,可注入配置的 VPN 网段;假时钟驱动退避重试。</summary>
    private sealed class MeshRuntimeFixture
    {
        public const string OwnNodeName = "machine-a";

        public FakeHost Host { get; } = new();
        public FakeAdvertiser Advertiser { get; } = new();
        public FakeDiscovery Discovery { get; } = new();
        public FakeScanner Scanner { get; } = new();
        public FakeOrchestrator Orchestrator { get; } = new();
        public FakeTimeProvider Time { get; } = new();

        public MeshRuntime Runtime { get; }

        public MeshRuntimeFixture(IReadOnlyList<string>? vpnCidrs = null)
        {
            Runtime = new MeshRuntime(
                new MeshConfig { MeshPort = MeshPort, VpnCidrs = vpnCidrs ?? [] },
                OwnNodeName,
                Host,
                Advertiser,
                Discovery,
                Scanner,
                Orchestrator,
                Time);
        }
    }

    private sealed class FakeHost : IYggdrasilHost
    {
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }

        public string? SelfAddress { get; set; }

        /// <summary>前 N 次 StartAsync 抛错(模拟 ygg 起不来);默认 0 = 恒成功,int.MaxValue = 恒失败。</summary>
        public int StartFailures { get; set; }

        public Task StartAsync(CancellationToken ct)
        {
            StartCount++;
            if (StartCount <= StartFailures)
                throw new InvalidOperationException($"ygg 启动失败 #{StartCount}");
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            StopCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeAdvertiser : IMdnsAdvertiser
    {
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }

        /// <summary>SetOverlayAddress 收到的地址序列(含 null);空 = 从未被推送。</summary>
        public List<string?> OverlayAddresses { get; } = [];

        /// <summary>调用顺序痕迹:overlay=SetOverlayAddress,start=StartAsync。</summary>
        public List<string> Events { get; } = [];

        public void SetOverlayAddress(string? address)
        {
            OverlayAddresses.Add(address);
            Events.Add("overlay");
        }

        public Task StartAsync(CancellationToken ct)
        {
            StartCount++;
            Events.Add("start");
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            StopCount++;
            return Task.CompletedTask;
        }
    }

    /// <summary>假发现器:Fire 在调用线程上同步触发 PeerFound,与真库语义一致。</summary>
    private sealed class FakeDiscovery : IMdnsDiscovery
    {
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }

        public event EventHandler<PeerDiscovered>? PeerFound;

        public void Fire(PeerDiscovered discovered) => PeerFound?.Invoke(this, discovered);

        public Task StartAsync(CancellationToken ct)
        {
            StartCount++;
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            StopCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeScanner : IVpnCidrScanner
    {
        public IReadOnlyList<ProbeResult> Results { get; set; } = [];
        public IReadOnlyList<string>? LastCidrs { get; private set; }
        public int LastPort { get; private set; }

        public async IAsyncEnumerable<ProbeResult> ScanAsync(
            IReadOnlyList<string> cidrs,
            int port,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            LastCidrs = cidrs;
            LastPort = port;
            foreach (ProbeResult result in Results)
            {
                await Task.Yield();
                yield return result;
            }
        }
    }

    private sealed class FakeOrchestrator : ILinkOrchestrator
    {
        public List<PeerCandidate> Candidates { get; } = [];

        public Action<PeerCandidate>? OnCandidate { get; set; }

        public event EventHandler<LinkInfo>? PeerAdded
        {
            add { }
            remove { }
        }

        public Task<bool> TryAddPeerAsync(PeerCandidate candidate, CancellationToken ct = default)
        {
            Candidates.Add(candidate);
            OnCandidate?.Invoke(candidate);
            return Task.FromResult(true);
        }
    }
}
