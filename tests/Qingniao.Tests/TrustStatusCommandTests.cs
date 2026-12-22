// T7 命令面的 status 命令(M3A-T12 R17:托盘 Active(会话中)/ Degraded(mesh 降级)状态的数据源):
// ① Degraded mesh 的服务经管道如实报「Degraded + 降级原因 + 无活动会话」(Review Focus 3:降级不得谎报为正常);
// ② 未接线执行件:与既有命令同口径 error 应答;③ Active mesh + 真实 QUIC 会话(受信查看端直达 Active):
// MeshState=Active / Reason=null / SessionActive=true,会话结束与运行时停止后如实回落。
// 管道形状复用 TrustIpcTests 的同款手法(真实 TrustIpcServer + HelperPipeTestClient)。
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using Qingniao.Core;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;
using Qingniao.LinkManager;
using Qingniao.Mesh;
using Qingniao.Service;
using Qingniao.Service.Ipc;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

[SupportedOSPlatform("windows")]
public sealed class TrustStatusCommandTests : IDisposable
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    /// <summary>命令族测试的信任列表临时目录;测试结束时统一删除,不向 %TEMP% 泄漏。</summary>
    private readonly List<string> _tempDirectories = [];

    public void Dispose()
    {
        foreach (var directory in _tempDirectories)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 删除失败不影响测试结论
            }
        }
    }

    private static string NewPipeName() => $"{TrustIpcServer.PipeName}-status-test-{Guid.NewGuid():N}";

    private static async Task<T> Within<T>(Task<T> task) => await task.WaitAsync(Short);

    private static SecurityIdentifier CurrentUserSid()
    {
        using var self = System.Security.Principal.WindowsIdentity.GetCurrent();
        return self.User!;
    }

    [Fact]
    public async Task StatusCommand_ReportsDegradedMeshWithReason_AndIdleSession()
    {
        var pipeName = NewPipeName();
        var (list, directory) = NewTempTrustList();
        _tempDirectories.Add(directory);
        var runtime = StatusFixture.BuildDegradedRuntime();
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            Assert.Equal(MeshState.Degraded, runtime.State);
            Assert.False(string.IsNullOrWhiteSpace(runtime.DegradedReason)); // 原因存储本尊(新增的只读暴露)

            await using var server = new TrustIpcServer(
                pipeName, [CurrentUserSid()], new TrustCommandProcessor(list, coordinator: null, runtime), new CapturingLog());
            await using var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short);

            var reply = await RoundTripCommandAsync(client, Command(TrustIpcServer.StatusCommandType));

            Assert.Equal(TrustIpcServer.StatusResultMessageType, reply.Type);
            Assert.Equal("Degraded", reply.Body.GetProperty("state").GetString());
            Assert.False(
                string.IsNullOrWhiteSpace(reply.Body.GetProperty("reason").GetString()),
                $"降级原因须随 status 应答如实上报(诚实呈现),实测:{reply.Body.GetRawText()}");
            Assert.False(reply.Body.GetProperty("sessionActive").GetBoolean());
        }
        finally
        {
            await runtime.StopAsync();
        }
    }

    [Fact]
    public async Task StatusCommand_WithoutExecutor_RepliesError_ConfigurationVisible()
    {
        var pipeName = NewPipeName();
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new CapturingLog()); // 未接线命令执行件
        await using var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short);

        var reply = await RoundTripCommandAsync(client, Command(TrustIpcServer.StatusCommandType));

        Assert.Equal(TrustIpcServer.ErrorReplyType, reply.Type);
        Assert.Contains("配置", reply.Body.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StatusProcessor_ReportsMeshLifecycleAndActiveSessionHonestly()
    {
        // R17 端到端诚实性(会话中是安全攸关事实,须与协调器状态一致,不多报也不漏报):
        // 受信查看端经真实 QUIC 链路直达 Active → SessionActive=true、MeshState=Active、Reason=null;
        // 查看端断开 → Idle → SessionActive=false;运行时停止 → Stopped 且降级原因不残留。
        var clientIdentity = NoiseTestSupport.NewIdentity();
        var serverIdentity = NoiseTestSupport.NewIdentity();
        var directory = Directory.CreateTempSubdirectory("qingniao-status-test-");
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
            var runtime = StatusFixture.BuildActiveRuntime();
            await runtime.StartAsync(CancellationToken.None);
            try
            {
                await using var client = await QuicSessionClient.ConnectAsync(
                    endPoint, clientIdentity, serverIdentity.Fingerprint, CancellationToken.None);
                await harness.NextStateAsync(SessionState.Active);

                var processor = new TrustCommandProcessor(harness.TrustList, harness.Coordinator, runtime);
                var active = processor.Status();
                Assert.Equal(MeshState.Active, active.MeshState);
                Assert.Null(active.Reason);
                Assert.True(active.SessionActive);

                await client.DisposeAsync();
                await harness.NextStateAsync(SessionState.Idle);
                Assert.False(processor.Status().SessionActive); // 会话结束:布尔如实回落

                await runtime.StopAsync();
                var stopped = processor.Status();
                Assert.Equal(MeshState.Stopped, stopped.MeshState);
                Assert.Null(stopped.Reason); // Stopped 不是 Degraded:降级原因不残留
                Assert.False(stopped.SessionActive);
            }
            finally
            {
                await runtime.StopAsync(); // 幂等:测试异常路径也收停
            }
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

    // ---------------------------------------------------------------- 装配与假件

    private static (TrustList List, string Directory) NewTempTrustList()
    {
        var directory = Directory.CreateTempSubdirectory("qingniao-status-test-").FullName;
        return (new TrustList(Path.Combine(directory, "trust-list.json")), directory);
    }

    private static HelperControlMessage Command(string type)
    {
        var fields = new Dictionary<string, object?>();
        return new HelperControlMessage { Type = type, Body = JsonSerializer.SerializeToElement(fields) };
    }

    private static async Task<HelperControlMessage> RoundTripCommandAsync(HelperPipeTestClient client, HelperControlMessage command)
    {
        await client.WriteControlAsync(command, CancellationToken.None);
        var line = Assert.IsType<HelperControlLine>(await client.ReadAsync(CancellationToken.None).WaitAsync(Short));
        return line.Message;
    }

    /// <summary>status 测试的 mesh 运行时夹具:LAN 侧(mDNS / 扫描 / 编排)全假件空转,ygg 假件决定 Active / Degraded;
    /// PausedTimeProvider 冻结退避,后台零动作(与 ServiceDegradedModeTests 的装配同法)。</summary>
    private static class StatusFixture
    {
        public static MeshRuntime BuildDegradedRuntime() => Build(new ScriptedHost(succeeds: false));

        public static MeshRuntime BuildActiveRuntime() => Build(new ScriptedHost(succeeds: true));

        private static MeshRuntime Build(IYggdrasilHost host) => new(
            new MeshConfig { MeshPort = 13371, VpnCidrs = [] },
            ownNodeName: "status-node",
            host: host,
            advertiser: new NullAdvertiser(),
            discovery: new NullDiscovery(),
            scanner: new NullScanner(),
            orchestrator: new NullOrchestrator(),
            time: new PausedTimeProvider());

        /// <summary>ygg 假件:按 succeeds 决定 StartAsync 成败(Active / Degraded 的分岔)。</summary>
        private sealed class ScriptedHost(bool succeeds) : IYggdrasilHost
        {
            public string? SelfAddress => succeeds ? "2001:db8::1" : null;

            public Task StartAsync(CancellationToken ct) => succeeds
                ? Task.CompletedTask
                : Task.FromException(new InvalidOperationException("yggdrasil 起不来(测试注入)"));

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

        /// <summary>时间冻结假件:计时器永不触发 → 重试/稳定计时零动作(与 ServiceDegradedModeTests 同法)。</summary>
        private sealed class PausedTimeProvider : TimeProvider
        {
            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
                new Timer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }
}
