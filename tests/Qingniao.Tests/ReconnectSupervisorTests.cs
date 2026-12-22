// 断线自动重连监理(M3A-T15)的单元测试:传输类掉线 → 退避 2s/5s/10s 恰三次重拨(退避在每次尝试之前,假时钟驱动)、
// 三败即诚实失败态(点名最后一次失败,亮「重连」)、Busy / 身份拒 / 指纹校验失败等安全类立即停(不打扰对方 / 绝不重试)、
// 用户断开与对端正常关停零重拨(分类表)、重连成功交付新 DialResult(新 ViewerSession 采用,输入桥重挂)、
// 取消不留孤儿拨号(已确立的客户端被释放)。指纹中途变化经真实 ConnectFlow 全流程断言:同名异指纹交钉扎规则表
// ② 如实阻断,重信放行。全部无窗、不碰网络;时间断言只数「恰好几次拨号」,不卡真实毫秒。
using System.Net;
using System.Runtime.Versioning;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;
using Qingniao.Core.Input;
using Qingniao.Core.Logging;
using Qingniao.LinkManager;
using Qingniao.Viewer;
using Qingniao.ViewerCore;
using Qingniao.ViewerCore.Directory;

namespace Qingniao.Tests;

[SupportedOSPlatform("windows")]
public sealed class ReconnectSupervisorTests : IAsyncDisposable
{
    private const string FingerprintA = "0123456789abcdef";

    private const string FingerprintSpoofed = "9999ffffffffffff";

    private const string DeviceName = "甲设备";

    private const int SessionPort = 13381;

    private static readonly IPEndPoint LanV4 = new(IPAddress.Parse("192.168.1.10"), SessionPort);

    private IntegrationHarness? _integration;

    public async ValueTask DisposeAsync()
    {
        if (_integration is { } harness)
        {
            await harness.Directory.DisposeAsync();
            TryDelete(harness.Store.FilePath);
            TryDelete(harness.DeviceStorePath);
        }
    }

    // ---------------------------------------------------------------- (a) 传输类掉线:退避重拨序列

    [Fact]
    public async Task TransportDrop_AutoRedialsThreeTimesWithBackoff_BeforeEachAttempt()
    {
        var harness = NewHarness();
        harness.Redialer.EnqueueTransportFailures(3);

        harness.Supervisor.Start();
        Assert.Equal(["重连中(1/3)"], harness.Statuses); // 退避在先:状态先行,不立即拨
        Assert.Equal(0, harness.Redialer.Calls);

        await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(2), () => harness.Redialer.Calls == 1);
        Assert.Equal(1, harness.Redialer.Calls); // 恰一次:2 秒退避后第 1 拨

        await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(5), () => harness.Redialer.Calls == 2);
        Assert.Equal(2, harness.Redialer.Calls); // 再隔 5 秒第 2 拨

        await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(10), () => harness.Redialer.Calls == 3);
        Assert.Equal(3, harness.Redialer.Calls); // 再隔 10 秒第 3 拨

        await harness.Supervisor.Completion; // 三败:循环收场,不挂起
        Assert.Equal(["重连中(1/3)", "重连中(2/3)", "重连中(3/3)"], harness.Statuses);
        Assert.False(harness.Supervisor.IsActive);
    }

    // ---------------------------------------------------------------- (b) 第 3 次失败:停止 + 诚实失败态

    [Fact]
    public async Task ThirdFailure_StopsHonestly_WhileIntermediateFailuresKeepGoing()
    {
        var harness = NewHarness();
        harness.Redialer.EnqueueTransportFailures(3);

        harness.Supervisor.Start();
        await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(2), () => harness.Redialer.Calls == 1);
        Assert.Empty(harness.Stops); // 第 1 败:仍在循环

        await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(5), () => harness.Redialer.Calls == 2);
        Assert.Empty(harness.Stops); // 第 2 败:仍在循环

        await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(10), () => harness.Redialer.Calls == 3);
        await harness.Supervisor.Completion;

        var stop = Assert.Single(harness.Stops);
        Assert.True(stop.CanRetry); // 亮「重连」按钮的手动重试口令
        Assert.Contains("自动重连失败", stop.Copy, StringComparison.Ordinal);
        Assert.Contains("已重试 3 次", stop.Copy, StringComparison.Ordinal);
        Assert.Contains("超时", stop.Copy, StringComparison.Ordinal); // 最后一次失败如实点名
        Assert.Empty(harness.ReconnectedDials);
        // 第 4 次拨号不存在:拨号脚本已耗尽,再拨会在假件里炸(循环确已停止)
    }

    // ---------------------------------------------------------------- (c) 立即停止:Busy 显示 / 安全类不重试

    [Fact]
    public void SessionBusyEnd_StopsWithHonestBusyCopy_NeverRedials()
    {
        var verdict = ReconnectSupervisor.ClassifySessionEnd(
            End(ViewSessionEndReasons.SessionBusy, ViewSessionEndOrigin.Remote));

        var stop = Assert.IsType<ReconnectVerdict.Stop>(verdict);
        Assert.Contains("对端", stop.Copy, StringComparison.Ordinal);
        Assert.Contains("忙", stop.Copy, StringComparison.Ordinal);
    }

    public static TheoryData<ConnectFailureKind, string> ImmediateStopCases => new()
    {
        // 安全类沿 ViewConnection.IsRetryable 口径:身份被拒 / 握手校验失败重试无济于事,绝不重试
        { ConnectFailureKind.Rejected, "连接被拒" },
        { ConnectFailureKind.VerifyFailed, "身份校验失败" },
        { ConnectFailureKind.TrustStoreUnavailable, "已知设备文件不可用" },
        { ConnectFailureKind.Aborted, "已取消" }, // 用户在重连弹出的确认框上拒绝:不再追问
        { ConnectFailureKind.InternalError, "本端错误" }, // 本端缺陷:重试同样失败
    };

    [Theory]
    [MemberData(nameof(ImmediateStopCases))]
    public async Task NonTransportRedialFailure_StopsImmediately_WithoutAnotherAttempt(
        ConnectFailureKind kind, string copyFragment)
    {
        var harness = NewHarness();
        harness.Redialer.Enqueue(_ => Task.FromResult<ConnectFlowResult>(
            new ConnectFlowResult.Failed(kind, copyFragment + "(测试注入的完整人读文案)。")));

        harness.Supervisor.Start();
        await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(2), () => harness.Redialer.Calls == 1);
        await harness.Supervisor.Completion;

        Assert.Equal(1, harness.Redialer.Calls); // 一次即停:没有第 2 次拨号
        var stop = Assert.Single(harness.Stops);
        Assert.False(stop.CanRetry); // 不亮「重连」按钮(安全类 / 本端缺陷 / 用户刚拒绝)
        Assert.Contains(copyFragment, stop.Copy, StringComparison.Ordinal);
        Assert.Empty(harness.ReconnectedDials);
    }

    // ---------------------------------------------------------------- (d) 用户断开 / 对端正常关停:零重拨

    [Fact]
    public void ClassifySessionEnd_Table_MatchesTheReconnectPolicy()
    {
        (string Reason, ViewSessionEndOrigin Origin, bool Redial, string? CopyFragment)[] cases =
        [
            (ViewSessionEndReasons.Cancelled, ViewSessionEndOrigin.Local, false, "会话结束"), // 用户主动断开:绝不重连
            (ViewSessionEndReasons.ConnectionClosed, ViewSessionEndOrigin.Local, true, null), // 传输掉线:重拨
            (ViewSessionEndReasons.DecodeFailed, ViewSessionEndOrigin.Local, true, null),
            (ViewSessionEndReasons.PresentFailed, ViewSessionEndOrigin.Local, true, null),
            (ViewSessionEndReasons.InvalidControlMessage, ViewSessionEndOrigin.Local, true, null),
            (ViewSessionEndReasons.SessionBusy, ViewSessionEndOrigin.Remote, false, "忙"), // 对端正忙:立即停,不打扰
            ("shutdown", ViewSessionEndOrigin.Remote, false, "被控端结束会话"), // 对端正常关停:不重拨
            ("denied", ViewSessionEndOrigin.Remote, false, "拒绝"), // 审批拒绝:自动重拨会反复打扰对方
            ("timeout", ViewSessionEndOrigin.Remote, false, "批准"), // 审批超时视为拒绝:同上
            ("helperClosed", ViewSessionEndOrigin.Remote, true, null), // 被控端组件故障:重拨重启链路
            ("helperStartFailed", ViewSessionEndOrigin.Remote, true, null),
            ("resized", ViewSessionEndOrigin.Remote, true, null), // 远端原因透传(未知具体):按可恢复处理
            ("inputRejected", ViewSessionEndOrigin.Remote, true, null),
        ];

        foreach (var (reason, origin, redial, fragment) in cases)
        {
            var verdict = ReconnectSupervisor.ClassifySessionEnd(End(reason, origin));
            switch (verdict)
            {
                case ReconnectVerdict.Redial:
                    Assert.True(redial, $"{reason}:应为重拨,却判为停止");
                    break;
                case ReconnectVerdict.Stop stop:
                    Assert.False(redial, $"{reason}:应为停止,却判为重拨");
                    if (fragment is not null)
                    {
                        Assert.Contains(fragment, stop.Copy, StringComparison.Ordinal);
                    }

                    break;
                default:
                    Assert.Fail($"{reason}:未知裁决形态");
                    break;
            }
        }
    }

    // ---------------------------------------------------------------- (e) 重连成功:新会话生效、桥重挂

    [Fact]
    public async Task ReconnectSuccess_DeliversANewDial_AndANewViewerSessionCarriesTheBridges()
    {
        var harness = NewHarness();
        var (client1, _) = await ConnectedClientAsync();
        var (client2, session2) = await ConnectedClientAsync();
        var first = new ViewerSession(new RecordingLog()); // 既有会话(承载旧客户端)
        first.Adopt(new DialResult(LanV4, ConnectPathKind.LanV4, FingerprintA, TimeSpan.FromSeconds(1), client1));

        harness.Redialer.EnqueueTransportFailures(1);
        harness.Redialer.EnqueueReach(client2);

        harness.Supervisor.Start();
        await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(2), () => harness.Redialer.Calls == 1);
        await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(5), () => harness.Redialer.Calls == 2);
        await harness.Supervisor.Completion;

        var dial = Assert.Single(harness.ReconnectedDials); // 交付的是新拨号确立的会话句柄(R2①)
        Assert.Same(client2, dial.Client);
        Assert.NotSame(client1, dial.Client);
        Assert.Empty(harness.Stops); // 成功收场:不落失败态

        // 调用方以「新建」的 ViewerSession 采用(一会话一对象:复用旧对象即 InvalidOperationException)
        var second = new ViewerSession(new RecordingLog());
        second.Adopt(dial);
        Assert.NotSame(first, second);
        Assert.Same(client2, second.Client);
        Assert.True(second.SendInput(new Wheel(120))); // 输入桥随新会话重挂
        Assert.Equal("LAN IPv4 直连 192.168.1.10:13381", second.PathDisplay); // 路径显示按新拨号如实刷新

        await first.DisposeAsync();
        await second.DisposeAsync();
        Assert.True(session2.DisposeCount >= 1); // 收场释放链完整(会话随客户端释放)
    }

    // ---------------------------------------------------------------- 指纹中途变化:② 如实阻断 / 重信放行(全流程)

    [Fact]
    public async Task FingerprintChangedMidReconnect_Declined_BlocksHonestly_WithoutAnyDial()
    {
        var harness = NewIntegrationHarness();
        harness.Store.Record(DeviceName, FingerprintA); // 首连已钉扎的旧身份
        harness.Announce(FingerprintSpoofed, DeviceName, "192.168.1.10"); // 重连时对端换身份重通告(同名异指纹)
        harness.Dialogs.IdentityChangedAnswer = false;

        var supervisor = harness.NewSupervisor();
        supervisor.Start();
        await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(2)); // 第 1 次重拨:走真实 ConnectFlow
        await harness.WaitAsync(() => !supervisor.IsActive);
        await supervisor.Completion;

        // ② 在拨号之前即阻断:确认框按「未经握手核实的声称指纹」措辞(isMeasured=false)
        Assert.Equal((DeviceName, FingerprintA, FingerprintSpoofed, false), Assert.Single(harness.Dialogs.IdentityChangedAsks));
        Assert.Empty(harness.Dialer.Calls); // 一次拨号都不发生
        var stop = Assert.Single(harness.Stops);
        Assert.False(stop.CanRetry); // 用户刚拒绝重信:不亮「重连」(避免反复追问)
        Assert.Contains("保持不变", stop.Copy, StringComparison.Ordinal);
        Assert.True(harness.Store.TryGet(DeviceName, out var pinned));
        Assert.Equal(FingerprintA, pinned); // 拒绝重信:原钉扎原样保留
        Assert.Empty(harness.ReconnectedDials);
    }

    [Fact]
    public async Task FingerprintChangedMidReconnect_Accepted_RetTrustsThenReconnects()
    {
        var harness = NewIntegrationHarness();
        harness.Store.Record(DeviceName, FingerprintA);
        harness.Announce(FingerprintSpoofed, DeviceName, "192.168.1.10");
        harness.Dialogs.IdentityChangedAnswer = true;
        var (client, _) = await ConnectedClientAsync();
        harness.Dialer.Enqueue((initiator, _) =>
        {
            // 重信后走精确钉扎直连(② 的放行路径):期望指纹须是新指纹
            Assert.Null(initiator.VerifyFingerprint);
            return Task.FromResult(client);
        });

        var supervisor = harness.NewSupervisor();
        supervisor.Start();
        await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(2));
        await harness.WaitAsync(() => !supervisor.IsActive);
        await supervisor.Completion;

        Assert.True(harness.Store.TryGet(DeviceName, out var rePinned));
        Assert.Equal(FingerprintSpoofed, rePinned); // 显式重新信任 = Record 覆盖钉扎
        var dial = Assert.Single(harness.ReconnectedDials);
        Assert.Same(client, dial.Client);
        Assert.Single(harness.Dialer.Calls);
        Assert.Empty(harness.Stops);
    }

    // ---------------------------------------------------------------- 重连条目解析(候选重算 / 同名异指纹交规则表)

    [Fact]
    public void ResolveEntry_PrefersSameFingerprint_AndFallsBackToSameNameForThePinRule()
    {
        var sameIdentity = Entry(FingerprintA, DeviceName);
        var renamedIdentity = Entry(FingerprintSpoofed, DeviceName);
        var other = Entry("cccc111122223333", "乙设备");
        DeviceEntry[] snapshot = [other, renamedIdentity, sameIdentity];

        // 同一身份:按指纹精确取(目录可能已换端点——候选重算的 T9 契约)
        Assert.Same(sameIdentity, ReconnectSupervisor.ResolveEntry(snapshot, FingerprintA, DeviceName));
        // 指纹不在目录(对端换身份):按名取「同名异指纹」条目,交钉扎规则表如实裁决(② 阻断)
        Assert.Same(renamedIdentity, ReconnectSupervisor.ResolveEntry(snapshot, "dddd000011112222", DeviceName));
        // 既无同指纹也无同名:设备已不在目录,如实失败
        Assert.Null(ReconnectSupervisor.ResolveEntry(snapshot, "dddd000011112222", "不存在"));
    }

    // ---------------------------------------------------------------- 取消:退避中 / 在途拨号,不留孤儿

    [Fact]
    public async Task CancelDuringBackoff_ExitsSilently_WithoutAnyDial()
    {
        var harness = NewHarness();
        harness.Supervisor.Start();
        harness.Supervisor.Cancel();

        await harness.Supervisor.Completion;
        Assert.Equal(0, harness.Redialer.Calls);
        Assert.Empty(harness.Stops); // 静默收场:用户已在收尾(返回列表 / 关窗),不打失败态
        Assert.False(harness.Supervisor.IsActive);
    }

    [Fact]
    public async Task CancelDuringInFlightDial_ExitsSilently_AndStopsTheDial()
    {
        var harness = NewHarness();
        harness.Redialer.Enqueue(async token =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token); // 挂起在途,直到调用方取消
            }
            catch (OperationCanceledException)
            {
            }

            return new ConnectFlowResult.Cancelled(); // 规划器契约:取消即收手,拨号缝自清理
        });

        harness.Supervisor.Start();
        await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(2), () => harness.Redialer.Calls == 1);
        harness.Supervisor.Cancel();

        await harness.Supervisor.Completion;
        Assert.Equal(1, harness.Redialer.Calls);
        Assert.Empty(harness.Stops);
        Assert.Empty(harness.ReconnectedDials);
        Assert.False(harness.Supervisor.IsActive);
    }

    [Fact]
    public async Task ReachedAfterCancel_OrphanClientIsDisposed_NoLeak()
    {
        var harness = NewHarness();
        var (client, session) = await ConnectedClientAsync();
        harness.Redialer.Enqueue(async token =>
        {
            try
            {
                await Task.Delay(50, token); // 不理会取消的拨号:仍交出已确立会话
            }
            catch (OperationCanceledException)
            {
            }

            return Reach(client);
        });

        harness.Supervisor.Start();
        await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(2), () => harness.Redialer.Calls == 1);
        harness.Supervisor.Cancel();

        await harness.Supervisor.Completion;
        await ViewerTestSupport.UntilAsync(() => session.DisposeCount >= 1, "取消后的孤儿客户端未被释放(泄漏)");
        Assert.Empty(harness.ReconnectedDials); // 取消后不交付:调用方已不在会话态
        Assert.Empty(harness.Stops);
    }

    // ---------------------------------------------------------------- 「重连」按钮:手动单次重拨

    [Fact]
    public async Task ManualRetry_AfterExhaustion_SucceedsWithoutBackoff()
    {
        var harness = NewHarness();
        harness.Redialer.EnqueueTransportFailures(3);
        var (client, _) = await ConnectedClientAsync();
        harness.Redialer.EnqueueReach(client);

        harness.Supervisor.Start();
        await ExhaustAsync(harness);
        Assert.True(harness.Stops[^1].CanRetry);

        await harness.Supervisor.RetryOnceAsync(); // 手动重拨:立即一次,不再自动退避
        Assert.Equal(4, harness.Redialer.Calls);
        var dial = Assert.Single(harness.ReconnectedDials);
        Assert.Same(client, dial.Client);
        Assert.Single(harness.Stops); // 成功:不追加失败态
    }

    [Fact]
    public async Task ManualRetry_TransportFailure_StopsHonestly_AndOffersRetryAgain()
    {
        var harness = NewHarness();
        harness.Redialer.EnqueueTransportFailures(3);
        harness.Supervisor.Start();
        await ExhaustAsync(harness);

        harness.Redialer.EnqueueTransportFailures(1);
        await harness.Supervisor.RetryOnceAsync();

        Assert.Equal(4, harness.Redialer.Calls);
        Assert.Equal(2, harness.Stops.Count);
        Assert.True(harness.Stops[^1].CanRetry);
        Assert.Contains("手动重连失败", harness.Stops[^1].Copy, StringComparison.Ordinal);
        Assert.Empty(harness.ReconnectedDials);
    }

    // ---------------------------------------------------------------- 单飞闸:不叠发、不双拨

    [Fact]
    public async Task StartOrRetryWhileCycleActive_IsRefused_WithoutStackingDials()
    {
        var harness = NewHarness();
        harness.Redialer.EnqueueTransportFailures(1);

        harness.Supervisor.Start();
        harness.Supervisor.Start(); // 重复启动:单飞闸拒绝
        await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(2), () => harness.Redialer.Calls == 1);

        await harness.Supervisor.RetryOnceAsync(); // 循环在途:手动重拨同样被拒
        Assert.Equal(1, harness.Redialer.Calls); // 没有任何叠加拨号

        harness.Supervisor.Cancel();
        await harness.Supervisor.Completion;
        Assert.False(harness.Supervisor.IsActive);
    }

    // ---------------------------------------------------------------- 假件与装配

    private static Harness NewHarness() => new();

    private static ViewSessionEndedEventArgs End(string reason, ViewSessionEndOrigin origin) =>
        new(reason, origin, null, 0);

    private static ConnectFlowResult Reach(ViewClient client) =>
        new ConnectFlowResult.Reached(
            new DialResult(LanV4, ConnectPathKind.LanV4, FingerprintA, TimeSpan.Zero, client),
            ConnectPaths.Describe(new DialResult(LanV4, ConnectPathKind.LanV4, FingerprintA, TimeSpan.Zero, client)));

    /// <summary>按生产拨号缝的真实形态包装:候选内可重试失败重试耗尽后,最后一击装在 TimeoutException 里交出(ViewConnection 契约)。</summary>
    private static Exception WrappedByAttemptTimeout(Exception lastStrike) =>
        new TimeoutException($"连接在时限内未成功(最后一次:{lastStrike.GetType().Name})。", lastStrike);

    /// <summary>三连败自动循环的快进:把 2s/5s/10s 退避各推一格(每格先等定时器挂起)并等三次拨号落定。</summary>
    private static async Task ExhaustAsync(Harness harness)
    {
        var expected = 0;
        foreach (var gap in new[] { 2, 5, 10 })
        {
            expected++;
            await harness.AdvanceBackoffAsync(TimeSpan.FromSeconds(gap), () => harness.Redialer.Calls >= expected);
        }

        await harness.Supervisor.Completion;
    }

    /// <summary>造一个已确立会话的查看客户端(假会话,不碰网络),与 ConnectPlannerTests 同法。</summary>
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

    private static DeviceEntry Entry(string fingerprint, string name) => new(
        fingerprint,
        name,
        SessionPort,
        [LanV4],
        OverlayAddress: null,
        DateTimeOffset.UtcNow,
        DevicePresence.Online);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// 监理测试专用虚拟时钟:在既有 FakeTimeProvider 形态上加「在途定时器」可见性(<see cref="HasPendingTimers"/>)。
    /// 重拨循环跑在线程池续体上——先等「退避定时器已挂起」再推进时间,消除「宿主续体还没挂表、测试已把时间推过格子」
    /// 的调度竞态(挂表晚于推进时,下一格要到再下一次推进才到期,循环即假死)。
    /// </summary>
    internal sealed class SupervisedClock : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ParkedTimer> _timers = [];
        private DateTimeOffset _utcNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        /// <summary>是否存在尚未触发的定时器(循环已停在退避等待里,此刻推进时间必到期)。</summary>
        public bool HasPendingTimers
        {
            get { lock (_gate) { return _timers.Count > 0; } }
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;

        /// <summary>推进虚拟时间,并按注册顺序同步触发所有到期定时器(一次性:触发即移除)。</summary>
        public void Advance(TimeSpan delta)
        {
            ParkedTimer[] due;
            lock (_gate)
            {
                _utcNow += delta;
                due = _timers.Where(timer => timer.DueTime <= _utcNow).ToArray();
            }

            foreach (var timer in due)
            {
                timer.Fire(_utcNow);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ParkedTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        private void Add(ParkedTimer timer)
        {
            lock (_gate)
            {
                _timers.Add(timer);
            }
        }

        private void Remove(ParkedTimer timer)
        {
            lock (_gate)
            {
                _timers.Remove(timer);
            }
        }

        /// <summary>虚拟定时器:到期的判定由 <see cref="SupervisedClock.Advance"/> 驱动(单发:触发后自动移除)。</summary>
        private sealed class ParkedTimer(SupervisedClock owner, TimerCallback? callback, object? state) : ITimer
        {
            private readonly object _gate = new();
            private DateTimeOffset _dueTime;
            private bool _disposed;

            public DateTimeOffset DueTime
            {
                get { lock (_gate) { return _dueTime; } }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (dueTime == Timeout.InfiniteTimeSpan)
                    {
                        owner.Remove(this);
                        return true;
                    }

                    _dueTime = owner.GetUtcNow() + dueTime;
                    owner.Add(this);
                    return true;
                }
            }

            internal void Fire(DateTimeOffset now)
            {
                bool fire;
                lock (_gate)
                {
                    fire = !_disposed && now >= _dueTime;
                    if (fire)
                    {
                        owner.Remove(this);
                    }
                }

                if (fire)
                {
                    callback?.Invoke(state);
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    _disposed = true;
                }

                owner.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>监理级装配件:假时钟 + 脚本重拨器 + 状态 / 结局记录。</summary>
    private sealed class Harness
    {
        public SupervisedClock Clock { get; } = new();

        public ScriptedRedialer Redialer { get; } = new();

        public List<string> Statuses { get; } = [];

        public List<(string Copy, bool CanRetry)> Stops { get; } = [];

        public List<DialResult> ReconnectedDials { get; } = [];

        public ReconnectSupervisor Supervisor { get; }

        public Harness()
        {
            Supervisor = new ReconnectSupervisor(
                Redialer.Dial,
                Statuses.Add,
                new RecordingLog(),
                Clock);
            Supervisor.Reconnected += dial => ReconnectedDials.Add(dial);
            Supervisor.Stopped += (copy, canRetry) => Stops.Add((copy, canRetry));
        }

        /// <summary>有界等待条件成立(拨号与状态经线程池续体推进,不与调度时序竞速)。</summary>
        public Task WaitAsync(Func<bool> condition, [System.Runtime.CompilerServices.CallerMemberName] string what = "") =>
            ViewerTestSupport.UntilAsync(condition, what, TimeSpan.FromSeconds(10));

        /// <summary>
        /// 推进一步退避(确定性):先等循环停在退避等待里(定时器已挂起),再推进时间到点,
        /// 最后等给定条件成立。没有第一步,宿主续体的挂表可能晚于推进,循环会假死到再下一次推进。
        /// </summary>
        public async Task AdvanceBackoffAsync(TimeSpan delta, Func<bool>? until = null)
        {
            await WaitAsync(() => Clock.HasPendingTimers, "退避定时器未挂起(循环未停在等待里)");
            Clock.Advance(delta);
            if (until is not null)
            {
                await WaitAsync(until);
            }
        }
    }

    /// <summary>假重拨器:按脚本交出结局;脚本耗尽后的多余拨号即测试失败(防叠发 / 防多余重试的显式守卫)。</summary>
    private sealed class ScriptedRedialer
    {
        private readonly object _gate = new();
        private readonly Queue<Func<CancellationToken, Task<ConnectFlowResult>>> _script = [];
        private int _calls;

        public int Calls
        {
            get { lock (_gate) { return _calls; } }
        }

        public void Enqueue(Func<CancellationToken, Task<ConnectFlowResult>> step)
        {
            lock (_gate)
            {
                _script.Enqueue(step);
            }
        }

        /// <summary>追加若干步传输类失败(诚实分类的 <see cref="ConnectFailureKind.TimedOut"/>,与规划器超时收场同形)。</summary>
        public void EnqueueTransportFailures(int count)
        {
            for (var index = 0; index < count; index++)
            {
                Enqueue(_ => Task.FromResult<ConnectFlowResult>(
                    new ConnectFlowResult.Failed(ConnectFailureKind.TimedOut, $"连接超时:对端无响应(重拨第 {index + 1} 次)。")));
            }
        }

        public void EnqueueReach(ViewClient client) => Enqueue(_ => Task.FromResult(Reach(client)));

        public ReconnectSupervisor.RedialAsync Dial => token =>
        {
            Func<CancellationToken, Task<ConnectFlowResult>> step;
            lock (_gate)
            {
                _calls++;
                Assert.True(_script.Count > 0, $"重拨脚本耗尽:不应有第 {_calls} 次重拨。");
                step = _script.Dequeue();
            }

            return step(token);
        };
    }

    // ------------------------------------------------------------ 全流程装配件(真实 ConnectFlow + 目录 + 钉扎)

    private IntegrationHarness NewIntegrationHarness()
    {
        var harness = new IntegrationHarness();
        _integration = harness;
        return harness;
    }

    /// <summary>全流程装配件:假发现 + 假时钟 + 临时文件存储 + 逐候选拨号假件 + 记录型对话框 + 真实 ConnectFlow。</summary>
    private sealed class IntegrationHarness
    {
        static IntegrationHarness()
        {
            System.IO.Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "jjyc-tests"));
        }

        public SupervisedClock Clock { get; } = new();

        public FakeDiscovery Discovery { get; } = new();

        public KnownHostsStore Store { get; }

        public DeviceDirectory Directory { get; }

        public CandidateScriptedDialer Dialer { get; } = new();

        public RecordingDialogs Dialogs { get; } = new();

        public NodeIdentity Identity { get; } = NoiseTestSupport.NewIdentity();

        public ILog Log { get; } = new RecordingLog();

        public string DeviceStorePath { get; }

        public List<(string Copy, bool CanRetry)> Stops { get; } = [];

        public List<DialResult> ReconnectedDials { get; } = [];

        public IntegrationHarness()
        {
            Store = new KnownHostsStore(Path.Combine(
                Path.GetTempPath(), "jjyc-tests", $"reconnect-known-hosts-{Guid.NewGuid():N}.json"));
            DeviceStorePath = Path.Combine(
                Path.GetTempPath(), "jjyc-tests", $"reconnect-devices-{Guid.NewGuid():N}.json");
            Directory = new DeviceDirectory(
                Discovery,
                Clock,
                new DeviceStore(DeviceStorePath),
                "aaaa00000000aaaa", // 本机指纹(目录用它过滤自身通告)
                capacity: 512);
            Directory.StartAsync();
        }

        /// <summary>通告一台设备(mDNS 假件同步触发;LAN v4 端点 + 会话端口齐备)。</summary>
        public void Announce(string fingerprint, string nodeName, string ipv4) =>
            Discovery.Fire(new PeerDiscovered(
                nodeName, IPAddress.Parse(ipv4), Port: 13380,
                Fingerprint: fingerprint, SessionPort: SessionPort, OverlayAddress: null));

        /// <summary>生产同形的重拨委托:目录按指纹(兜底同名)重查条目 → 真实 ConnectFlow 全流程。</summary>
        public ReconnectSupervisor NewSupervisor()
        {
            var supervisor = new ReconnectSupervisor(
                async token =>
                {
                    var entry = ReconnectSupervisor.ResolveEntry(Directory.Snapshot(), FingerprintA, DeviceName);
                    if (entry is null)
                    {
                        return new ConnectFlowResult.Failed(
                            ConnectFailureKind.NoCandidates, $"未能重连:设备已不在设备目录中(指纹 {FingerprintA})。");
                    }

                    var flow = new ConnectFlow(new ConnectPlanner(Dialer.Dial), Store, Dialogs.ToDialogs(), Log);
                    return await flow.ConnectAsync(entry, Identity, token).ConfigureAwait(false);
                },
                _ => { },
                Log,
                Clock);
            supervisor.Reconnected += dial => ReconnectedDials.Add(dial);
            supervisor.Stopped += (copy, canRetry) => Stops.Add((copy, canRetry));
            return supervisor;
        }

        public Task WaitAsync(Func<bool> condition, [System.Runtime.CompilerServices.CallerMemberName] string what = "") =>
            ViewerTestSupport.UntilAsync(condition, what, TimeSpan.FromSeconds(10));

        /// <summary>推进一步退避(确定性):先等循环停在退避等待里,再推进时间(与 Harness.AdvanceBackoffAsync 同法)。</summary>
        public async Task AdvanceBackoffAsync(TimeSpan delta, Func<bool>? until = null)
        {
            await WaitAsync(() => Clock.HasPendingTimers, "退避定时器未挂起(循环未停在等待里)");
            Clock.Advance(delta);
            if (until is not null)
            {
                await WaitAsync(until);
            }
        }
    }

    /// <summary>逐候选拨号假件:按脚本交出 / 抛出,记录每次调用的候选与发起方校验模式(与 DeviceListViewModelTests 同法)。</summary>
    private sealed class CandidateScriptedDialer
    {
        private readonly object _gate = new();
        private readonly Queue<Func<NoiseInitiatorOptions, CancellationToken, Task<ViewClient>>> _script = [];

        public List<(EndpointCandidate Candidate, TimeSpan Budget, NoiseInitiatorOptions Initiator)> Calls { get; } = [];

        public void Enqueue(Func<NoiseInitiatorOptions, CancellationToken, Task<ViewClient>> step)
        {
            lock (_gate)
            {
                _script.Enqueue(step);
            }
        }

        public CandidateDialAsync Dial => (candidate, identity, initiator, budget, cancellationToken) =>
        {
            Func<NoiseInitiatorOptions, CancellationToken, Task<ViewClient>> step;
            lock (_gate)
            {
                Calls.Add((candidate, budget, initiator));
                Assert.True(_script.Count > 0, $"拨号脚本耗尽:候选 {candidate.EndPoint} 不应有第 {Calls.Count} 次拨号。");
                step = _script.Dequeue();
            }

            return step(initiator, cancellationToken);
        };
    }

    /// <summary>确认对话框的记录假件:重信询问记下入参并按预设布尔应答。</summary>
    private sealed class RecordingDialogs
    {
        public bool IdentityChangedAnswer;

        public List<(string Name, string Pinned, string Fingerprint, bool IsMeasured)> IdentityChangedAsks { get; } = [];

        public ConnectFlowDialogs ToDialogs() => new()
        {
            ConfirmFirstConnectAsync = (name, _) => Task.FromResult(false), // 重连语境不该走到首连询问;误入即拒并显形
            ConfirmRenameAsync = (oldName, newName, fingerprint) => Task.FromResult(false),
            ConfirmIdentityChangedAsync = (name, pinned, fingerprint, isMeasured) =>
            {
                IdentityChangedAsks.Add((name, pinned, fingerprint, isMeasured));
                return Task.FromResult(IdentityChangedAnswer);
            },
        };
    }

    /// <summary>假发现器:Fire 在调用线程上同步触发 PeerFound,与真库语义一致(与 DeviceDirectoryTests 同法)。</summary>
    private sealed class FakeDiscovery : IMdnsDiscovery
    {
        public event EventHandler<PeerDiscovered>? PeerFound;

        public void Fire(PeerDiscovered discovered) => PeerFound?.Invoke(this, discovered);

        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;
    }
}
