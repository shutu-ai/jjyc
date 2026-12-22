// 连接策略引擎(M3A-T9)的单元测试:候选顺序 / 逐候选预算 / 诚实失败分类 / 会话交付(R2①)/ 首连预算抬升(R2②),
// 全部经注入的假拨号 Func 驱动,不碰网络与真实解码器;时间相关断言只设上限不设下限精度(系统定时器粒度)。
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;
using Qingniao.ViewerCore;
using Qingniao.ViewerCore.Directory;
using Qingniao.ViewerCore.Timing;

namespace Qingniao.Tests;

[SupportedOSPlatform("windows")]
public class ConnectPlannerTests
{
    /// <summary>测试用的被控端会话端口(候选端点统一带它;0 = 目录缺键,规划须整条过滤)。</summary>
    private const int SessionPort = 49731;

    /// <summary>系统定时器粒度带来的宽限:预算断言只要求「不显著超出」,不卡毫秒精度。</summary>
    private static readonly TimeSpan BudgetSlack = TimeSpan.FromSeconds(2);

    private static DeviceEntry Device(IPEndPoint[]? lan = null, string? overlay = "2001:db8::1") => new(
        ViewerTestSupport.RemoteFingerprint,
        "对端设备",
        SessionPort,
        lan ?? [],
        overlay,
        DateTimeOffset.UtcNow,
        DevicePresence.Online);

    private static IPEndPoint V4(int lastOctet) => new(IPAddress.Parse($"192.168.1.{lastOctet}"), SessionPort);

    private static IPEndPoint V6(string address = "fe80::1") => new(IPAddress.Parse(address), SessionPort);

    /// <summary>造一个<b>已确立会话</b>的查看客户端(假会话,不碰网络):连接策略引擎交付的就是这种句柄(R2①)。</summary>
    private static async Task<(ViewClient Client, FakeViewSession Session)> ConnectedClientAsync()
    {
        var session = new FakeViewSession();
        var client = ViewerTestSupport.CreateHeadlessClient(session, new ScriptedDecoder(), MillisecondClock.Create());
        await client.ConnectAsync(
            ViewerTestSupport.Remote,
            NoiseTestSupport.NewIdentity(),
            ViewerTestSupport.RemoteFingerprint,
            CancellationToken.None);
        return (client, session);
    }

    /// <summary>
    /// 假拨号器(被注入 <see cref="ConnectPlanner"/> 的 Func 缝):按脚本逐候选交出「已连客户端」或抛出给定异常,
    /// 挂起步骤响应取消令牌;记录每次调用的候选 / 单候选预算 / 发起方校验模式供断言。
    /// </summary>
    private sealed class ScriptedDialer
    {
        private readonly Queue<Func<CancellationToken, Task<ViewClient>>> _script = new();

        public List<(EndpointCandidate Candidate, TimeSpan Budget, NoiseInitiatorOptions Initiator)> Calls { get; } = [];

        /// <summary>追加一步:按给定函数应答(可挂起、可抛异常、可交出已连客户端)。</summary>
        public void Enqueue(Func<CancellationToken, Task<ViewClient>> step) => _script.Enqueue(step);

        /// <summary>追加若干步:立即以给定异常失败(脚本耗尽后的多余拨号即测试失败)。</summary>
        public void EnqueueFails(params Exception[] exceptions)
        {
            foreach (var exception in exceptions)
            {
                Enqueue(_ => Task.FromException<ViewClient>(exception));
            }
        }

        public CandidateDialAsync Dial => (candidate, identity, initiator, budget, cancellationToken) =>
        {
            Calls.Add((candidate, budget, initiator));
            Func<CancellationToken, Task<ViewClient>> step;
            lock (_script)
            {
                if (_script.Count == 0)
                {
                    throw new InvalidOperationException($"拨号脚本耗尽:候选 {candidate.EndPoint} 不应有第 {Calls.Count} 次拨号。");
                }

                step = _script.Dequeue();
            }

            return step(cancellationToken);
        };
    }

    // ---------------------------------------------------------------- 候选规划:顺序与过滤

    [Fact]
    public void PlanCandidates_OrdersLanV4BeforeLanV6ThenOverlay()
    {
        var device = Device([V6("fe80::2"), V4(20), V4(21)], overlay: "fd00::1");

        var candidates = ConnectPlanner.PlanCandidates(device);

        Assert.Equal(
            new[]
            {
                (V4(20), ConnectPathKind.LanV4),
                (V4(21), ConnectPathKind.LanV4),
                (V6("fe80::2"), ConnectPathKind.LanV6),
                (new IPEndPoint(IPAddress.Parse("fd00::1"), SessionPort), ConnectPathKind.Overlay),
            },
            candidates.Select(candidate => (candidate.EndPoint, candidate.Path)).ToArray());
    }

    [Fact]
    public void PlanCandidates_SkipsMissingCandidates()
    {
        // 会话端口未知(目录缺键,T4 约定记 0):整条规划为空,没有可连的候选
        var unknownPort = new DeviceEntry(
            ViewerTestSupport.RemoteFingerprint, "对端设备", 0, [V4(20)], "fd00::1", DateTimeOffset.UtcNow, DevicePresence.Online);
        Assert.Empty(ConnectPlanner.PlanCandidates(unknownPort));

        // overlay 缺键:只剩 LAN 候选
        Assert.Equal(
            new[] { (V4(20), ConnectPathKind.LanV4) },
            ConnectPlanner.PlanCandidates(Device([V4(20)], overlay: null)).Select(candidate => (candidate.EndPoint, candidate.Path)).ToArray());

        // LAN 缺失:只剩 overlay
        Assert.Equal(
            new[] { (new IPEndPoint(IPAddress.Parse("fd00::1"), SessionPort), ConnectPathKind.Overlay) },
            ConnectPlanner.PlanCandidates(Device(lan: [], overlay: "fd00::1")).Select(candidate => (candidate.EndPoint, candidate.Path)).ToArray());

        // overlay 不是合法 IP 地址(目录数据不可信):跳过,不抛
        Assert.Equal(
            new[] { (V4(20), ConnectPathKind.LanV4) },
            ConnectPlanner.PlanCandidates(Device([V4(20)], overlay: "not-an-address")).Select(candidate => (candidate.EndPoint, candidate.Path)).ToArray());
    }

    // ---------------------------------------------------------------- 逐候选试连顺序与预算

    [Fact]
    public async Task DialAsync_DialsCandidatesInPlanOrder_OnceEach()
    {
        var dialer = new ScriptedDialer();
        dialer.EnqueueFails(new TimeoutException("c1"), new TimeoutException("c2"), new TimeoutException("c3"), new TimeoutException("c4"));
        var planner = new ConnectPlanner(dialer.Dial);

        var outcome = await planner.DialAsync(
            Device([V4(20), V4(21), V6("fe80::2")], overlay: "fd00::1"),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromSeconds(15),
            CancellationToken.None);

        var unreachable = Assert.IsType<PlanOutcome.Unreachable>(outcome);
        Assert.True(unreachable.Attempts.Count == 4, $"逐候选结果 {unreachable.Attempts.Count} 条,应恰为 4");
        Assert.True(dialer.Calls.Count == 4, $"拨号 {dialer.Calls.Count} 次:每候选恰一次,候选内重试是拨号缝的事");
        Assert.Equal(
            new[] { V4(20), V4(21), V6("fe80::2"), new IPEndPoint(IPAddress.Parse("fd00::1"), SessionPort) },
            dialer.Calls.Select(call => call.Candidate.EndPoint).ToArray());
        Assert.Equal(
            new[] { ConnectPathKind.LanV4, ConnectPathKind.LanV4, ConnectPathKind.LanV6, ConnectPathKind.Overlay },
            dialer.Calls.Select(call => call.Candidate.Path).ToArray());
    }

    [Fact]
    public async Task DialAsync_SplitsBudgetAcrossCandidates()
    {
        var dialer = new ScriptedDialer();
        dialer.EnqueueFails(new TimeoutException("c1"), new TimeoutException("c2"), new TimeoutException("c3"));
        var planner = new ConnectPlanner(dialer.Dial);

        var outcome = await planner.DialAsync(
            Device([V4(20), V4(21), V6("fe80::2")], overlay: null), // 只看 LAN 候选:预算均分不受 overlay 干扰
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromSeconds(15),
            CancellationToken.None);

        Assert.IsType<PlanOutcome.Unreachable>(outcome);
        // 均分:15s ÷ 3 = 5s 起步(秒表起走后到首次拨号的一点耗时计入已用,取 4.9s 下限容差);
        // 前候选即时失败后余量增大(后两个断言只设下限,容忍调度误差)
        Assert.True(
            dialer.Calls[0].Budget >= TimeSpan.FromSeconds(4.9) && dialer.Calls[0].Budget <= TimeSpan.FromSeconds(5),
            $"第 1 候选预算 {dialer.Calls[0].Budget.TotalSeconds:0.###}s,应 ≈ 5s(15s ÷ 3)");
        Assert.True(dialer.Calls[1].Budget >= TimeSpan.FromSeconds(7), $"第 2 候选预算 {dialer.Calls[1].Budget.TotalSeconds:0.#}s,应接近 7.5s");
        Assert.True(dialer.Calls[2].Budget >= TimeSpan.FromSeconds(13), $"第 3 候选预算 {dialer.Calls[2].Budget.TotalSeconds:0.#}s,应接近 15s");
    }

    [Fact]
    public async Task DialAsync_PerCandidateBudgetFloor_AppliesWhenTheShareFallsBelowThreeSeconds()
    {
        var dialer = new ScriptedDialer();
        dialer.EnqueueFails(Enumerable.Range(0, 6).Select(_ => new TimeoutException("超时")).ToArray());
        var planner = new ConnectPlanner(dialer.Dial);

        var outcome = await planner.DialAsync(
            Device(Enumerable.Range(20, 6).Select(V4).ToArray(), overlay: null),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromSeconds(15),
            CancellationToken.None);

        Assert.IsType<PlanOutcome.Unreachable>(outcome);
        Assert.True(dialer.Calls.Count == 6, $"拨号 {dialer.Calls.Count} 次,应恰为每候选一次(共 6)");
        Assert.Equal(TimeSpan.FromSeconds(3), dialer.Calls[0].Budget); // 15s ÷ 6 = 2.5s,抬到 3s 下限
        Assert.All(dialer.Calls, call => Assert.True(call.Budget >= TimeSpan.FromSeconds(3)));
    }

    // ---------------------------------------------------------------- 成功:会话交付与诚实路径

    [Fact]
    public async Task DialAsync_FirstCandidateSucceeds_DeliversTheEstablishedSession_AndStops()
    {
        var dialer = new ScriptedDialer();
        var (connected, session) = await ConnectedClientAsync();
        dialer.Enqueue(_ => Task.FromResult(connected));
        var planner = new ConnectPlanner(dialer.Dial);

        var outcome = await planner.DialAsync(
            Device([V4(20), V6("fe80::2")]),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromSeconds(15),
            CancellationToken.None);

        var reached = Assert.IsType<PlanOutcome.Reached>(outcome);
        Assert.Equal(V4(20), reached.Dial.Used);
        Assert.Equal(ConnectPathKind.LanV4, reached.Dial.Path);
        Assert.Equal(ViewerTestSupport.RemoteFingerprint, reached.Dial.ActualFingerprint);
        Assert.True(reached.Dial.Elapsed > TimeSpan.Zero);
        // R2①:交付的就是拨号确立的那个会话句柄——不是丢弃后让调用方重拨(重拨会触发对端重复审批)
        Assert.Same(connected, reached.Dial.Client);
        Assert.True(reached.Dial.Client.IsConnected);
        Assert.Equal(0, session.DisposeCount); // 规划器不动交付出去的会话
        Assert.Single(dialer.Calls); // 首候选成功:不试后续
        await reached.Dial.Client.DisposeAsync();
    }

    [Fact]
    public async Task DialAsync_FirstCandidateTimesOut_ContinuesToNextCandidateWithinBudget()
    {
        var dialer = new ScriptedDialer();
        var (connected, session) = await ConnectedClientAsync();
        dialer.Enqueue(async cancellationToken =>
        {
            await Task.Delay(30, cancellationToken);
            throw new TimeoutException("首候选超时");
        });
        dialer.Enqueue(_ => Task.FromResult(connected));
        var planner = new ConnectPlanner(dialer.Dial);

        var outcome = await planner.DialAsync(
            Device([V4(20), V6("fe80::2")]),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromSeconds(15),
            CancellationToken.None);

        var reached = Assert.IsType<PlanOutcome.Reached>(outcome);
        Assert.Equal(V6("fe80::2"), reached.Dial.Used);
        Assert.Equal(ConnectPathKind.LanV6, reached.Dial.Path);
        Assert.Same(connected, reached.Dial.Client); // R2①:失败候选被弃,成功候选的会话原样交付
        Assert.True(dialer.Calls.Count == 2, $"拨号 {dialer.Calls.Count} 次,应恰为首候选 + 次候选");
        Assert.Equal(0, session.DisposeCount);
        await reached.Dial.Client.DisposeAsync();
    }

    [Fact]
    public async Task DialAsync_VerifyCallback_ReachesTheDialAsInitiatorOptions()
    {
        var dialer = new ScriptedDialer();
        var (connected, _) = await ConnectedClientAsync();
        dialer.Enqueue(_ => Task.FromResult(connected));
        Func<string, bool> verifyFingerprint = _ => true;
        var planner = new ConnectPlanner(dialer.Dial);

        await planner.DialAsync(
            Device([V4(20)]),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint,
            TimeSpan.FromSeconds(15),
            CancellationToken.None);

        Assert.Null(dialer.Calls[0].Initiator.ExpectedFingerprint); // 免预置模式:不钉扎目录指纹
        Assert.Same(verifyFingerprint, dialer.Calls[0].Initiator.VerifyFingerprint); // T11 的裁决回调原样下传
        await connected.DisposeAsync();
    }

    [Fact]
    public async Task DialAsync_WithoutCallback_PinsToTheDirectoryFingerprint()
    {
        var dialer = new ScriptedDialer();
        var (connected, _) = await ConnectedClientAsync();
        dialer.Enqueue(_ => Task.FromResult(connected));
        var planner = new ConnectPlanner(dialer.Dial);

        await planner.DialAsync(
            Device([V4(20)]),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromSeconds(15),
            CancellationToken.None);

        Assert.Equal(ViewerTestSupport.RemoteFingerprint, dialer.Calls[0].Initiator.ExpectedFingerprint); // 精确钉扎
        Assert.Null(dialer.Calls[0].Initiator.VerifyFingerprint);
        await connected.DisposeAsync();
    }

    // ---------------------------------------------------------------- 失败:诚实分类,安全失败不漂移

    [Fact]
    public async Task DialAsync_AllCandidatesFail_UnreachableCarriesPerCandidateResults()
    {
        var dialer = new ScriptedDialer();
        dialer.EnqueueFails(
            new TimeoutException("c1"),
            new SocketException((int)SocketError.ConnectionRefused),
            new TimeoutException("c3"),
            new TimeoutException("c4"));
        var planner = new ConnectPlanner(dialer.Dial);

        var outcome = await planner.DialAsync(
            Device([V4(20), V4(21), V6("fe80::2")], overlay: "fd00::1"),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromSeconds(15),
            CancellationToken.None);

        var unreachable = Assert.IsType<PlanOutcome.Unreachable>(outcome);
        Assert.True(unreachable.Attempts.Count == 4, $"逐候选结果 {unreachable.Attempts.Count} 条,应恰为 4");
        Assert.Equal(
            new[] { V4(20), V4(21), V6("fe80::2"), new IPEndPoint(IPAddress.Parse("fd00::1"), SessionPort) },
            unreachable.Attempts.Select(attempt => attempt.EndPoint).ToArray());
        Assert.IsType<TimeoutException>(unreachable.Attempts[0].Error);
        Assert.IsType<SocketException>(unreachable.Attempts[1].Error);
        Assert.All(unreachable.Attempts, attempt => Assert.True(attempt.Elapsed >= TimeSpan.Zero));
    }

    [Fact]
    public async Task DialAsync_VerifyFailedOnFirstCandidate_AbortsImmediatelyWithoutDrift()
    {
        var dialer = new ScriptedDialer();
        var mismatch = new NoiseFingerprintMismatchException("对端实测指纹未通过发起方校验。", "fedcba9876543210");
        dialer.EnqueueFails(mismatch);
        var planner = new ConnectPlanner(dialer.Dial);

        var outcome = await planner.DialAsync(
            Device([V4(20), V6("fe80::2")]),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromSeconds(15),
            CancellationToken.None);

        var failed = Assert.IsType<PlanOutcome.VerifyFailed>(outcome);
        Assert.Same(mismatch, failed.Error); // 原样携带,不吞不换
        Assert.Single(dialer.Calls); // 安全失败:绝不换下一候选
    }

    [Fact]
    public async Task DialAsync_IdentityRejectedOnFirstCandidate_AbortsImmediatelyWithoutDrift()
    {
        var dialer = new ScriptedDialer();
        dialer.EnqueueFails(new IdentityRejectedException("本机指纹不在对端信任列表。", "fedcba9876543210"));
        var planner = new ConnectPlanner(dialer.Dial);

        var outcome = await planner.DialAsync(
            Device([V4(20), V6("fe80::2")]),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromSeconds(15),
            CancellationToken.None);

        var rejected = Assert.IsType<PlanOutcome.IdentityRejected>(outcome);
        Assert.Equal("fedcba9876543210", rejected.Fingerprint); // 对端拒绝:如实报出本机被拒时对端知道的指纹
        Assert.Single(dialer.Calls);
    }

    [Fact]
    public async Task DialAsync_ProtocolErrorOnFirstCandidate_RecordsItAndMovesToNext()
    {
        var dialer = new ScriptedDialer();
        var (connected, session) = await ConnectedClientAsync();
        dialer.EnqueueFails(new NoiseProtocolException("握手消息非法。"));
        dialer.Enqueue(_ => Task.FromResult(connected));
        var planner = new ConnectPlanner(dialer.Dial);

        var outcome = await planner.DialAsync(
            Device([V4(20), V6("fe80::2")]),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromSeconds(15),
            CancellationToken.None);

        // 简报只把身份拒 / 校验失败列为「不漂移」的安全失败;协议错误按候选失败记录后换路
        var reached = Assert.IsType<PlanOutcome.Reached>(outcome);
        Assert.True(dialer.Calls.Count == 2, $"拨号 {dialer.Calls.Count} 次,协议错误后应换下一候选");
        await reached.Dial.Client.DisposeAsync();
    }

    [Fact]
    public async Task DialAsync_ContractViolationClient_DisposesItQuietlyAndThrows()
    {
        // 终审 F4:拨号缝交付缺实测指纹 / 未连接的客户端(契约违背,生产接线不可达、防御缝保险)——
        // 规划器先安静释放已拨到的客户端再抛 InvalidOperationException,不泄漏会话资源,且不漂移到下一候选。
        var dialer = new ScriptedDialer();
        var decoder = new ScriptedDecoder();
        var unconnected = ViewerTestSupport.CreateHeadlessClient(new FakeViewSession(), decoder, MillisecondClock.Create());
        Assert.Null(unconnected.RemoteFingerprint); // 从未确立会话:实测指纹为空 = 契约违背形态
        dialer.Enqueue(_ => Task.FromResult(unconnected));
        var planner = new ConnectPlanner(dialer.Dial);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => planner.DialAsync(
            Device([V4(20)]),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromSeconds(15),
            CancellationToken.None));

        Assert.Contains("契约违背", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, decoder.DisposeCount); // 已拨到的客户端被释放(无泄漏)
        Assert.Single(dialer.Calls); // 安全失败:不漂移到下一候选
    }

    // ---------------------------------------------------------------- 预算:耗尽与取消

    [Fact]
    public async Task DialAsync_FastFailures_FinishWithinTheTotalBudget()
    {
        var dialer = new ScriptedDialer();
        dialer.Enqueue(Steps.FailAfter(30));
        dialer.Enqueue(Steps.FailAfter(30));
        dialer.Enqueue(Steps.FailAfter(30));
        dialer.Enqueue(Steps.FailAfter(30));
        var planner = new ConnectPlanner(dialer.Dial);
        var watch = Stopwatch.StartNew();

        var outcome = await planner.DialAsync(
            Device(Enumerable.Range(20, 4).Select(V4).ToArray(), overlay: null),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromMilliseconds(300),
            CancellationToken.None);

        var unreachable = Assert.IsType<PlanOutcome.Unreachable>(outcome);
        Assert.True(unreachable.Attempts.Count == 4, $"逐候选结果 {unreachable.Attempts.Count} 条,应恰为 4");
        watch.Stop();
        Assert.True(watch.Elapsed <= TimeSpan.FromMilliseconds(300) + BudgetSlack, $"总耗时 {watch.Elapsed.TotalMilliseconds:0} ms,超出预算 + 容差");
    }

    [Fact]
    public async Task DialAsync_BudgetExhausted_CutsAHungCandidate_AndReportsUnreachable()
    {
        var dialer = new ScriptedDialer();
        dialer.Enqueue(async cancellationToken =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("不可达:挂起的拨号只应以取消收场。");
        });
        var planner = new ConnectPlanner(dialer.Dial);
        var watch = Stopwatch.StartNew();

        var outcome = await planner.DialAsync(
            Device([V4(20), V6("fe80::2")]),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromMilliseconds(300),
            CancellationToken.None);

        var unreachable = Assert.IsType<PlanOutcome.Unreachable>(outcome);
        var attempt = Assert.Single(unreachable.Attempts);
        Assert.IsAssignableFrom<OperationCanceledException>(attempt.Error); // 预算截断如实记为候选的取消(TaskCanceledException 是其子类,原样保存)
        Assert.Single(dialer.Calls); // 预算耗尽后不再发起新候选
        watch.Stop();
        Assert.True(watch.Elapsed <= TimeSpan.FromMilliseconds(300) + BudgetSlack, $"总耗时 {watch.Elapsed.TotalMilliseconds:0} ms,超出预算 + 容差");
    }

    [Fact]
    public async Task DialAsync_CallerCancellation_ReturnsCancelled()
    {
        using var cts = new CancellationTokenSource(100);
        var dialer = new ScriptedDialer();
        dialer.Enqueue(async cancellationToken =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("不可达:调用方取消的拨号只应以取消收场。");
        });
        var planner = new ConnectPlanner(dialer.Dial);

        var outcome = await planner.DialAsync(
            Device([V4(20)]),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromSeconds(15),
            cts.Token);

        Assert.IsType<PlanOutcome.Cancelled>(outcome); // 调用方取消 ≠ 失败:单独如实分类
    }

    [Fact]
    public async Task DialAsync_PreCancelledCaller_ReturnsCancelledBeforeAnyDial()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var dialer = new ScriptedDialer();
        var planner = new ConnectPlanner(dialer.Dial);

        var outcome = await planner.DialAsync(
            Device([V4(20)]),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromSeconds(15),
            cts.Token);

        Assert.IsType<PlanOutcome.Cancelled>(outcome);
        Assert.Empty(dialer.Calls);
    }

    // ---------------------------------------------------------------- R2②:首连预算抬升,人工确认不被网络预算截断

    [Fact]
    public async Task DialAsync_FirstConnection_RaisesTheBudget_AboveTheApprovalWait()
    {
        var release = new TaskCompletionSource();
        var dialer = new ScriptedDialer();
        dialer.Enqueue(async cancellationToken =>
        {
            await release.Task.WaitAsync(cancellationToken); // 模拟等待对端人工审批
            var (client, _) = await ConnectedClientAsync();
            return client;
        });
        var planner = new ConnectPlanner(dialer.Dial);
        var watch = Stopwatch.StartNew();

        var task = planner.DialAsync(
            Device([V4(20)]),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromMilliseconds(300), // 网络预算 300ms;首连抬升后不得在此截断
            CancellationToken.None,
            firstConnection: true);
        await Task.Delay(600); // 放过 300ms 预算:若被截断,此刻应已是 Unreachable
        release.TrySetResult();

        var outcome = await task;
        Assert.IsType<PlanOutcome.Reached>(outcome);
        watch.Stop();
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(600), $"在 {watch.Elapsed.TotalMilliseconds:0} ms 才确立——预算抬升若失效,早在 300ms 被截断");
        var reached = (PlanOutcome.Reached)outcome;
        await reached.Dial.Client.DisposeAsync();
    }

    [Fact]
    public async Task DialAsync_NotFirstConnection_BudgetCutsTheWait_AsPlanned()
    {
        var release = new TaskCompletionSource();
        var dialer = new ScriptedDialer();
        dialer.Enqueue(async cancellationToken =>
        {
            await release.Task.WaitAsync(cancellationToken);
            var (client, _) = await ConnectedClientAsync();
            return client;
        });
        var planner = new ConnectPlanner(dialer.Dial);
        var watch = Stopwatch.StartNew();

        var task = planner.DialAsync(
            Device([V4(20)]),
            NoiseTestSupport.NewIdentity(),
            verifyFingerprint: null,
            TimeSpan.FromMilliseconds(300),
            CancellationToken.None,
            firstConnection: false); // 非首连:预算照常生效
        await Task.Delay(600);
        release.TrySetResult();

        var outcome = await task;
        var unreachable = Assert.IsType<PlanOutcome.Unreachable>(outcome);
        var attempt = Assert.Single(unreachable.Attempts);
        Assert.IsAssignableFrom<OperationCanceledException>(attempt.Error);
        watch.Stop();
        Assert.True(watch.Elapsed <= TimeSpan.FromMilliseconds(300) + BudgetSlack, $"总耗时 {watch.Elapsed.TotalMilliseconds:0} ms,非首连应在预算 + 容差内截断");
    }

    // ---------------------------------------------------------------- 参数校验

    [Fact]
    public async Task DialAsync_RejectsInvalidArguments()
    {
        var planner = new ConnectPlanner((_, _, _, _, _) => Task.FromResult<ViewClient>(null!));
        var identity = NoiseTestSupport.NewIdentity();

        await Assert.ThrowsAsync<ArgumentNullException>(() => planner.DialAsync(null!, identity, null, TimeSpan.FromSeconds(15), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => planner.DialAsync(Device(), null!, null, TimeSpan.FromSeconds(15), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => planner.DialAsync(Device(), identity, null, TimeSpan.Zero, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => planner.DialAsync(Device(), identity, null, TimeSpan.FromSeconds(-1), CancellationToken.None));
        Assert.Throws<ArgumentNullException>(() => new ConnectPlanner(null!));
    }

    /// <summary>时间相关的拨号步骤(挂在测试类下,便于复用)。</summary>
    private static class Steps
    {
        /// <summary>延迟给定毫秒后以超时失败(响应取消:预算截断时立即交出)。</summary>
        public static Func<CancellationToken, Task<ViewClient>> FailAfter(int milliseconds) => async cancellationToken =>
        {
            await Task.Delay(milliseconds, cancellationToken);
            throw new TimeoutException($"候选拨号 {milliseconds} ms 后仍超时。");
        };
    }

    // ---------------------------------------------------------------- ViewConnection.DialAsync(每候选拨号缝的生产实作)

    [Fact]
    public async Task ViewConnectionDialAsync_SuccessReturnsTheConnectedClient_Untouched()
    {
        var session = new FakeViewSession();
        var decoder = new ScriptedDecoder();

        var client = await ViewConnection.DialAsync(
            () => ViewerTestSupport.CreateHeadlessClient(session, decoder, MillisecondClock.Create()),
            new EndpointCandidate(new IPEndPoint(IPAddress.Loopback, SessionPort), ConnectPathKind.LanV4),
            NoiseTestSupport.NewIdentity(),
            new NoiseInitiatorOptions(ViewerTestSupport.RemoteFingerprint, null),
            TimeSpan.FromSeconds(15),
            cancellationToken: CancellationToken.None);

        // R2① 的生产侧:拨号缝交出已确立会话的客户端,交出后不动它
        Assert.True(client.IsConnected);
        Assert.Equal(ViewerTestSupport.RemoteFingerprint, client.RemoteFingerprint);
        Assert.Equal(0, session.DisposeCount);
        await client.DisposeAsync();
    }

    [Fact]
    public async Task ViewConnectionDialAsync_FailureDisposesTheClient_AndThrowsTheBoundedTimeout()
    {
        var session = new FakeViewSession(); // 从未连上:会话无从释放
        var decoder = new ScriptedDecoder();
        var connector = new FlakyConnector(session);
        connector.FailNext(
            new SocketException((int)SocketError.ConnectionRefused),
            new SocketException((int)SocketError.ConnectionRefused),
            new SocketException((int)SocketError.ConnectionRefused),
            new SocketException((int)SocketError.ConnectionRefused),
            new SocketException((int)SocketError.ConnectionRefused));

        var exception = await Assert.ThrowsAsync<TimeoutException>(() =>
            ViewConnection.DialAsync(
                () => HeadlessHarness.CreateClient(connector, decoder, MillisecondClock.Create()),
                new EndpointCandidate(new IPEndPoint(IPAddress.Loopback, SessionPort), ConnectPathKind.LanV4),
                NoiseTestSupport.NewIdentity(),
                new NoiseInitiatorOptions(ViewerTestSupport.RemoteFingerprint, null),
                TimeSpan.FromMilliseconds(100),
                retryDelay: TimeSpan.FromMilliseconds(40),
                log: null,
                cancellationToken: CancellationToken.None));

        Assert.IsType<SocketException>(exception.InnerException); // 既有重试语义:预算耗尽把最后一次失败装进 TimeoutException
        Assert.Equal(0, session.DisposeCount); // 未确立的会话不释放
        Assert.Equal(1, decoder.DisposeCount); // 失败不留半成品:已建的客户端资源照常回收
    }
}
