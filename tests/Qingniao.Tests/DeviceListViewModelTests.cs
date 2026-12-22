// 设备列表视图模型与连接流(M3A-T11)的逻辑测试:目录事件 → 列表刷新排序(在线在前,名次之)、连接命令状态机
// (Idle→Connecting(候选路径)→Active/Failed 分类文案)、首连确认流(TOFU:确认后才 Record)、指纹变化阻断与
// 显式重新信任、同指纹换名迁移、诚实失败分类(不可达/超时/身份校验失败/被拒)。全部经注入假件驱动,不碰 WPF / 网络;
// 目录事件经注入的 marshal 委托转发(测试为「排队 + 手动冲刷」),借以断言事件不被就地消费(目录锁内回调的契约)。
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Threading;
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
public sealed class DeviceListViewModelTests : IAsyncDisposable
{
    private const string FingerprintA = "0123456789abcdef";

    private const string FingerprintB = "fedcba9876543210";

    private const string FingerprintSpoofed = "9999ffffffffffff";

    /// <summary>本机指纹(目录用它过滤自身通告;测试通告只用 A / B,不会被过滤)。</summary>
    private const string FingerprintOwn = "aaaa00000000aaaa";

    private const string DeviceName = "甲设备";

    private const int SessionPort = 13381;

    private static readonly IPEndPoint LanV4 = new(IPAddress.Parse("192.168.1.10"), SessionPort);

    private Harness? _harness;

    public async ValueTask DisposeAsync()
    {
        if (_harness is { } harness)
        {
            await harness.DirectoryProvider.Current!.DisposeAsync();
            TryDelete(harness.Store.FilePath);
            TryDelete(harness.DeviceStorePath);
        }
    }

    // ---------------------------------------------------------------- 目录事件 → 列表刷新

    [Fact]
    public async Task DirectoryEvents_RefreshRowsViaMarshal_SortedOnlineFirstThenName()
    {
        var harness = NewHarness();

        harness.Discovery.Fire(Peer(FingerprintB, "B设备", "192.168.1.20"));
        harness.Discovery.Fire(Peer(FingerprintA, "A设备", "192.168.1.10"));
        Assert.Empty(harness.ViewModel.Rows); // 事件在 marshal 队列里:不被就地消费(目录锁内同步回调的契约)

        harness.Flush();
        // 排序:在线在前,名次之(序等值排序,与目录快照同口径)
        Assert.Equal(
            ["A设备", "B设备"],
            harness.ViewModel.Rows.Select(row => row.Name).ToArray());
        Assert.All(harness.ViewModel.Rows, row => Assert.True(row.IsOnline));
        Assert.Equal(FingerprintA[..8], harness.ViewModel.Rows[0].FingerprintShort);
        Assert.False(harness.ViewModel.Rows[0].Trusted); // 未钉扎:无信任徽章

        foreach (var _ in Enumerable.Range(0, 4))
        {
            harness.Clock.Advance(TimeSpan.FromSeconds(30)); // t120:超过 OfflineAfter(90s),A 转离线
        }

        harness.Discovery.Fire(Peer(FingerprintB, "B设备", "192.168.1.20")); // B 续命:保持在线
        harness.Flush();

        // 排序:在线在前(B),名次之只影响同组内
        Assert.Equal(
            ["B设备", "A设备"],
            harness.ViewModel.Rows.Select(row => row.Name).ToArray());
        Assert.True(harness.ViewModel.Rows[0].IsOnline);
        Assert.False(harness.ViewModel.Rows[1].IsOnline);
    }

    [Fact]
    public async Task DirectoryRebuild_NewInstanceIsResubscribed_OnNextRefresh()
    {
        var harness = NewHarness();
        harness.Discovery.Fire(Peer(FingerprintA, "A设备", "192.168.1.10"));
        harness.Flush();
        Assert.Single(harness.ViewModel.Rows);

        // 网卡变更重建(R7):旧目录连同旧发现实例一并释放,宿主携同一落盘缓存换上新目录实例
        // (生产即如此:devices.json 共享,新目录播种旧条目);只有重新订阅到新实例,新事件才可见
        await harness.DirectoryProvider.Current!.DisposeAsync(); // StopAsync 冲刷落盘
        await using var rebuilt = harness.NewDirectory();
        harness.DirectoryProvider.Current = rebuilt;
        harness.ViewModel.Refresh();
        harness.Discovery.Fire(Peer(FingerprintB, "B设备", "192.168.1.20"));
        harness.Flush();

        Assert.Equal(2, harness.ViewModel.Rows.Count);
    }

    // ---------------------------------------------------------------- 连接命令状态机

    [Fact]
    public async Task Connect_TrustedDevice_DialsExactPin_WithoutDialogs_AndHandsTheSessionOver()
    {
        var harness = NewHarness();
        harness.Store.Record(DeviceName, FingerprintA);
        harness.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        harness.Flush();
        var (client, _) = await ConnectedClientAsync();
        harness.Dialer.Enqueue((_, _) => Task.FromResult(client));

        var row = harness.ViewModel.Rows.Single(entry => entry.Name == DeviceName);
        Assert.True(row.Trusted); // 已钉扎同指纹:信任徽章
        await harness.ViewModel.ConnectAsync(row);

        Assert.Equal(DeviceListPhase.Active, harness.ViewModel.Phase);
        var call = Assert.Single(harness.Dialer.Calls);
        Assert.Null(call.Initiator.VerifyFingerprint); // 日常重连:精确钉扎(目录指纹即期望指纹),无 GUI 参与
        Assert.Equal(FingerprintA, call.Initiator.ExpectedFingerprint);
        Assert.Empty(harness.Dialogs.FirstConnectAsks);
        Assert.Empty(harness.Dialogs.IdentityChangedAsks);
        Assert.Empty(harness.Dialogs.RenameAsks);
        Assert.Contains("已连接", harness.ViewModel.StatusText, StringComparison.Ordinal);
        Assert.Contains("LAN IPv4 直连", harness.ViewModel.StatusText, StringComparison.Ordinal);
        Assert.Equal("LAN IPv4 直连 192.168.1.10:13381", harness.ViewModel.Rows[0].LastPath);
        var (entry, dial) = Assert.Single(harness.SessionReadyEvents);
        Assert.Equal(DeviceName, entry.Name);
        Assert.Same(client, dial.Client); // R2①:交付的会话句柄原样上交,不重拨
    }

    [Fact]
    public async Task Connect_StateMachine_ShowsCandidatePathsWhileConnecting_ThenActiveCopy()
    {
        var harness = NewHarness();
        harness.Store.Record(DeviceName, FingerprintA);
        harness.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        harness.Discovery.Fire(OverlayPeer(FingerprintA, DeviceName));
        harness.Flush();
        var (client, _) = await ConnectedClientAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Dialer.Enqueue(async (_, _) =>
        {
            await release.Task; // 拨号挂起在途:Connecting 相位确定可观察(不与线程池时序竞速)
            return client;
        });
        var statuses = new List<string>();
        harness.ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DeviceListViewModel.StatusText))
            {
                statuses.Add(harness.ViewModel.StatusText);
            }
        };

        var row = harness.ViewModel.Rows.Single(entry => entry.Name == DeviceName);
        var connecting = harness.ViewModel.ConnectAsync(row);
        Assert.Equal(DeviceListPhase.Connecting, harness.ViewModel.Phase); // 拨号在途:Connecting
        release.SetResult();
        await connecting;

        Assert.Equal(DeviceListPhase.Active, harness.ViewModel.Phase);
        Assert.Contains(statuses, text => text.Contains("LAN IPv4", StringComparison.Ordinal) && text.Contains("overlay", StringComparison.Ordinal));
        Assert.Contains(statuses, text => text.Contains("已连接", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Connect_UnreachableAttempts_HonestCopyPerClassification()
    {
        // 主动拒绝:生产形态——拨号缝重试耗尽后把最后一击(端口未开的 ConnectionRefused)包进 TimeoutException;
        // 解包裁决为「拒绝 / 不可达」,不得谎报成「超时」(否则最常见的真实失败失真)
        var refused = NewHarness();
        refused.Store.Record(DeviceName, FingerprintA);
        refused.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        refused.Flush();
        refused.Dialer.EnqueueFails(WrappedByAttemptTimeout(new SocketException((int)SocketError.ConnectionRefused)));
        await refused.ViewModel.ConnectAsync(refused.ViewModel.Rows[0]);
        Assert.Equal(DeviceListPhase.Failed, refused.ViewModel.Phase);
        Assert.Contains("拒绝", refused.ViewModel.StatusText, StringComparison.Ordinal);

        // 防御性:若某候选以原始 SocketException 冒头(重试语义之外),同样归「拒绝 / 不可达」
        var rawRefused = NewHarness();
        rawRefused.Store.Record(DeviceName, FingerprintA);
        rawRefused.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        rawRefused.Flush();
        rawRefused.Dialer.EnqueueFails(new SocketException((int)SocketError.ConnectionReset));
        await rawRefused.ViewModel.ConnectAsync(rawRefused.ViewModel.Rows[0]);
        Assert.Contains("拒绝", rawRefused.ViewModel.StatusText, StringComparison.Ordinal);

        // 超时:真正无响应——内层是 SocketError.TimedOut 的包超时
        var timedOut = NewHarness();
        timedOut.Store.Record(DeviceName, FingerprintA);
        timedOut.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        timedOut.Flush();
        timedOut.Dialer.EnqueueFails(WrappedByAttemptTimeout(new SocketException((int)SocketError.TimedOut)));
        await timedOut.ViewModel.ConnectAsync(timedOut.ViewModel.Rows[0]);
        Assert.Equal(DeviceListPhase.Failed, timedOut.ViewModel.Phase);
        Assert.Contains("超时", timedOut.ViewModel.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("拒绝", timedOut.ViewModel.StatusText, StringComparison.Ordinal);

        // 超时(QUIC 形):内层 QuicException(ConnectionTimeout)
        var quicTimedOut = NewHarness();
        quicTimedOut.Store.Record(DeviceName, FingerprintA);
        quicTimedOut.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        quicTimedOut.Flush();
        quicTimedOut.Dialer.EnqueueFails(WrappedByAttemptTimeout(new QuicException(QuicError.ConnectionTimeout, null, "QUIC 连接超时")));
        await quicTimedOut.ViewModel.ConnectAsync(quicTimedOut.ViewModel.Rows[0]);
        Assert.Contains("超时", quicTimedOut.ViewModel.StatusText, StringComparison.Ordinal);

        // 被拒:本机身份被对端拒绝(安全失败原样上抛,不包装,R16c)
        var rejected = NewHarness();
        rejected.Store.Record(DeviceName, FingerprintA);
        rejected.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        rejected.Flush();
        rejected.Dialer.EnqueueFails(new IdentityRejectedException("身份被拒", FingerprintA));
        await rejected.ViewModel.ConnectAsync(rejected.ViewModel.Rows[0]);
        Assert.Equal(DeviceListPhase.Failed, rejected.ViewModel.Phase);
        Assert.Contains("拒", rejected.ViewModel.StatusText, StringComparison.Ordinal);
    }

    /// <summary>按生产拨号缝的真实形态包装:候选内可重试失败重试耗尽后,最后一击装在 TimeoutException 里交出(ViewConnection 契约)。</summary>
    private static Exception WrappedByAttemptTimeout(Exception lastStrike) =>
        new TimeoutException($"连接在时限内未成功(最后一次:{lastStrike.GetType().Name})。", lastStrike);

    [Fact]
    public async Task Connect_MixedAttempts_TheCopyMentionsWhatWasTried()
    {
        var harness = NewHarness();
        harness.Store.Record(DeviceName, FingerprintA);
        harness.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        harness.Discovery.Fire(OverlayPeer(FingerprintA, DeviceName));
        harness.Flush();
        harness.Dialer.EnqueueFails(
            WrappedByAttemptTimeout(new SocketException((int)SocketError.ConnectionRefused)),
            WrappedByAttemptTimeout(new SocketException((int)SocketError.TimedOut)));

        await harness.ViewModel.ConnectAsync(harness.ViewModel.Rows[0]);

        Assert.Equal(DeviceListPhase.Failed, harness.ViewModel.Phase);
        Assert.Contains("超时", harness.ViewModel.StatusText, StringComparison.Ordinal);
        Assert.Contains("拒绝", harness.ViewModel.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connect_SecondConnectWhileBusy_IsRefusedWithoutNewDial()
    {
        var harness = NewHarness();
        harness.Store.Record(DeviceName, FingerprintA);
        harness.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        harness.Flush();
        var (client, _) = await ConnectedClientAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Dialer.Enqueue(async (_, _) =>
        {
            await release.Task;
            return client;
        });

        var row = harness.ViewModel.Rows[0];
        var first = harness.ViewModel.ConnectAsync(row);
        var second = harness.ViewModel.ConnectAsync(row); // 单飞闸:同一时刻只允许一次连接
        await second;
        release.SetResult();
        await first;

        Assert.Equal(DeviceListPhase.Active, harness.ViewModel.Phase);
        Assert.Single(harness.Dialer.Calls);
    }

    // ---------------------------------------------------------------- 首连确认流(TOFU)

    [Fact]
    public async Task FirstConnect_ConfirmRecordsThenReconnects()
    {
        var harness = NewHarness(); // 空白 known-hosts:首连
        harness.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        harness.Flush();
        harness.EnqueueVerifiedDial(FingerprintA); // 第一次拨号:规则表裁决 RequireExplicitConfirm → 拒
        harness.EnqueueVerifiedDial(FingerprintA); // 确认并 Record 后重连:放行
        harness.Dialogs.FirstConnectAnswer = true;

        var row = harness.ViewModel.Rows[0];
        Assert.False(row.Trusted);
        await harness.ViewModel.ConnectAsync(row);

        Assert.Equal([DeviceName], harness.Dialogs.FirstConnectAsks);
        Assert.True(harness.Store.TryGet(DeviceName, out var recorded));
        Assert.Equal(FingerprintA, recorded); // 确认之后才 Record
        Assert.Equal(DeviceListPhase.Active, harness.ViewModel.Phase);
        Assert.Equal(2, harness.Dialer.Calls.Count);
        Assert.All(harness.Dialer.Calls, call => Assert.NotNull(call.Initiator.VerifyFingerprint)); // 首连全程走校验回调模式
        var (_, dial) = Assert.Single(harness.SessionReadyEvents);
        Assert.Equal(FingerprintA, dial.ActualFingerprint);
    }

    [Fact]
    public async Task FirstConnect_DenyAborts_WithoutPersistingOrRedialing()
    {
        var harness = NewHarness();
        harness.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        harness.Flush();
        harness.EnqueueVerifiedDial(FingerprintA);
        harness.Dialogs.FirstConnectAnswer = false;

        await harness.ViewModel.ConnectAsync(harness.ViewModel.Rows[0]);

        Assert.Equal(DeviceListPhase.Failed, harness.ViewModel.Phase);
        Assert.Contains("取消", harness.ViewModel.StatusText, StringComparison.Ordinal);
        Assert.Equal([DeviceName], harness.Dialogs.FirstConnectAsks);
        Assert.False(harness.Store.TryGet(DeviceName, out _)); // 拒绝即中止:不落盘
        Assert.Empty(harness.SessionReadyEvents);
        Assert.Single(harness.Dialer.Calls); // 不重拨
    }

    // ---------------------------------------------------------------- 指纹变化:阻断 + 显式重新信任

    [Fact]
    public async Task FingerprintChanged_IsBlockedPreDial_ExplicitRetrustRecordsThenConnects()
    {
        var harness = NewHarness();
        harness.Store.Record(DeviceName, FingerprintB); // 该名下钉扎的是旧指纹
        harness.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10")); // 通告新指纹
        harness.Flush();
        var (client, _) = await ConnectedClientAsync();
        harness.Dialer.Enqueue((_, _) => Task.FromResult(client)); // 重新信任后:精确钉扎直连
        harness.Dialogs.IdentityChangedAnswer = true;

        var row = harness.ViewModel.Rows[0];
        Assert.False(row.Trusted); // 钉扎指纹与通告不符:不作已信任
        await harness.ViewModel.ConnectAsync(row);

        // 阻断在拨号之前:仅一次拨号,且是重新信任之后的精确钉扎(规则表 ② 纯目录事实即可裁决)
        var call = Assert.Single(harness.Dialer.Calls);
        Assert.Null(call.Initiator.VerifyFingerprint);
        Assert.Equal(FingerprintA, call.Initiator.ExpectedFingerprint);
        Assert.Equal((DeviceName, FingerprintB, FingerprintA, false), Assert.Single(harness.Dialogs.IdentityChangedAsks));
        Assert.True(harness.Store.TryGet(DeviceName, out var rePinned));
        Assert.Equal(FingerprintA, rePinned); // 显式重新信任 = Record 覆盖
        Assert.Equal(DeviceListPhase.Active, harness.ViewModel.Phase);
    }

    [Fact]
    public async Task FingerprintChanged_RetrustDenied_NoChangeNoDial()
    {
        var harness = NewHarness();
        harness.Store.Record(DeviceName, FingerprintB);
        harness.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        harness.Flush();
        harness.Dialogs.IdentityChangedAnswer = false;

        await harness.ViewModel.ConnectAsync(harness.ViewModel.Rows[0]);

        Assert.Equal(DeviceListPhase.Failed, harness.ViewModel.Phase);
        Assert.True(harness.Store.TryGet(DeviceName, out var pinned));
        Assert.Equal(FingerprintB, pinned); // 拒绝重新信任:原钉扎原样保留
        Assert.Empty(harness.Dialer.Calls);
    }

    [Fact]
    public async Task FingerprintChanged_AtHandshake_RetrustDialogSaysTheFingerprintWasMeasured()
    {
        // 流程期间钉扎被外部改写:预裁决未拦(该名当时无记录),握手实测才撞上「名下已钉别的指纹」;
        // 此时的对话框见到的是握手实测指纹(isMeasured=true),措辞须区别于拨号前阻断的「未经核实声称」
        var harness = NewHarness();
        harness.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        harness.Flush();
        var (client, _) = await ConnectedClientAsync();
        harness.Dialer.Enqueue((initiator, _) =>
        {
            harness.Store.Record(DeviceName, FingerprintSpoofed); // 模拟流程期间外部改写钉扎
            var verify = initiator.VerifyFingerprint
                ?? throw new InvalidOperationException("测试步骤要求校验回调模式,拨号缝却收到精确钉扎。");
            if (!verify(FingerprintA))
            {
                throw new NoiseFingerprintMismatchException(
                    $"对端实测指纹 {FingerprintA} 未通过发起方校验(免预置指纹模式),拒绝握手并关闭连接。", FingerprintA);
            }

            return Task.FromResult(client);
        });
        harness.EnqueueVerifiedDial(FingerprintA); // 重信后重连:Trusted 放行
        harness.Dialogs.IdentityChangedAnswer = true;

        await harness.ViewModel.ConnectAsync(harness.ViewModel.Rows[0]);

        Assert.Equal((DeviceName, FingerprintSpoofed, FingerprintA, true), Assert.Single(harness.Dialogs.IdentityChangedAsks));
        Assert.True(harness.Store.TryGet(DeviceName, out var rePinned));
        Assert.Equal(FingerprintA, rePinned);
        Assert.Equal(DeviceListPhase.Active, harness.ViewModel.Phase);
    }

    // ---------------------------------------------------------------- 同指纹换名(④)

    [Fact]
    public async Task RenameFlow_ConfirmMigratesThePinnedName_AndConnects()
    {
        var harness = NewHarness();
        harness.Store.Record("旧名", FingerprintA);
        harness.Discovery.Fire(Peer(FingerprintA, "新名", "192.168.1.10")); // 同指纹换名
        harness.Flush();
        harness.EnqueueVerifiedDial(FingerprintA); // 第一次拨号:名下无记录 → ④ 确认前拒
        harness.EnqueueVerifiedDial(FingerprintA); // Rename 后重连:Trusted 放行
        harness.Dialogs.RenameAnswer = true;

        await harness.ViewModel.ConnectAsync(harness.ViewModel.Rows[0]);

        Assert.Equal(("旧名", "新名", FingerprintA), Assert.Single(harness.Dialogs.RenameAsks));
        Assert.True(harness.Store.TryGet("新名", out var migrated));
        Assert.Equal(FingerprintA, migrated);
        Assert.False(harness.Store.TryGet("旧名", out _)); // 自旧名迁起,不残留
        Assert.Equal(DeviceListPhase.Active, harness.ViewModel.Phase);
    }

    // ---------------------------------------------------------------- ① 声称与实测不符:硬失败,不提供重新信任

    [Fact]
    public async Task ClaimMismatch_AtHandshake_IsAHardFail_WithoutDialogOrRecord()
    {
        var harness = NewHarness();
        harness.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10")); // 声称 A
        harness.Flush();
        harness.EnqueueVerifiedDial(FingerprintSpoofed); // 实测是第三者指纹:声称(A)与实测不符 → ① 硬失败
        harness.Dialogs.FirstConnectAnswer = true; // 若误给出口,这里会暴露

        await harness.ViewModel.ConnectAsync(harness.ViewModel.Rows[0]);

        Assert.Equal(DeviceListPhase.Failed, harness.ViewModel.Phase);
        Assert.Contains("身份校验失败", harness.ViewModel.StatusText, StringComparison.Ordinal);
        Assert.Empty(harness.Dialogs.FirstConnectAsks); // 疑似干扰:不给确认 / 重信入口
        Assert.False(harness.Store.TryGet(DeviceName, out _));
    }

    // ---------------------------------------------------------------- fail-closed:信任文件不可用 / 身份不可用

    [Fact]
    public async Task Connect_WithoutTrustStore_IsFailClosed_BeforeAnyDial()
    {
        var harness = NewHarness(disableTrustStore: true); // known-hosts.json 损坏 → GUI 禁连(T8 语义)
        harness.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        harness.Flush();

        await harness.ViewModel.ConnectAsync(harness.ViewModel.Rows[0]);

        Assert.Equal(DeviceListPhase.Failed, harness.ViewModel.Phase);
        Assert.Contains("禁连", harness.ViewModel.StatusText, StringComparison.Ordinal);
        Assert.Empty(harness.Dialer.Calls);
    }

    [Fact]
    public async Task Connect_IdentityUnavailable_FailsHonestly_WithoutAnyDial()
    {
        var harness = NewHarness();
        harness.Discovery.Fire(Peer(FingerprintA, DeviceName, "192.168.1.10"));
        harness.Flush();
        harness.IdentityProvider = () => throw new InvalidOperationException("查看端身份损坏(fail-closed)");

        await harness.ViewModel.ConnectAsync(harness.ViewModel.Rows[0]);

        Assert.Equal(DeviceListPhase.Failed, harness.ViewModel.Phase);
        Assert.Contains("身份", harness.ViewModel.StatusText, StringComparison.Ordinal);
        Assert.Empty(harness.Dialer.Calls);
    }

    // ---------------------------------------------------------------- 路径显示 / 会话结束文案 / 会话采用

    [Fact]
    public void PathDisplay_DescribesEachPathKind_Honestly()
    {
        Assert.Equal(
            "LAN IPv4 直连 192.168.1.10:13381",
            ConnectPaths.Describe(new DialResult(LanV4, ConnectPathKind.LanV4, FingerprintA, TimeSpan.FromSeconds(1), UnconnectedClient())));
        Assert.Equal(
            "LAN IPv6 直连 [fe80::1]:13381",
            ConnectPaths.Describe(new DialResult(new IPEndPoint(IPAddress.Parse("fe80::1"), SessionPort), ConnectPathKind.LanV6, FingerprintA, TimeSpan.FromSeconds(1), UnconnectedClient())));
        Assert.Equal(
            "overlay 中继 [2001:db8::1]:13381",
            ConnectPaths.Describe(new DialResult(new IPEndPoint(IPAddress.Parse("2001:db8::1"), SessionPort), ConnectPathKind.Overlay, FingerprintA, TimeSpan.FromSeconds(1), UnconnectedClient())));
    }

    [Fact]
    public void SessionEndCopy_KeepsM2Wording_AndNamesDenialAndTimeoutHonestly()
    {
        Assert.Contains("拒绝", SessionEndCopy.Describe("denied", ViewSessionEndOrigin.Remote));
        Assert.Contains("批准", SessionEndCopy.Describe("timeout", ViewSessionEndOrigin.Remote));
        Assert.Equal("被控端结束会话:resized", SessionEndCopy.Describe("resized", ViewSessionEndOrigin.Remote));
        Assert.Equal("会话结束:connectionClosed", SessionEndCopy.Describe("connectionClosed", ViewSessionEndOrigin.Local));
    }

    [Fact]
    public async Task ViewerSession_Adopt_TakesOverTheDialedSession_AndShowsThePath()
    {
        var (client, _) = await ConnectedClientAsync();
        await using var session = new ViewerSession(new RecordingLog());
        session.Adopt(new DialResult(LanV4, ConnectPathKind.LanV4, FingerprintA, TimeSpan.FromSeconds(2), client));

        Assert.Equal("LAN IPv4 直连 192.168.1.10:13381", session.PathDisplay);
        Assert.Same(client, session.Client);
        Assert.True(session.SendInput(new Wheel(120))); // 输入通道已就位

        await using var again = new ViewerSession(new RecordingLog());
        Assert.Throws<ArgumentNullException>(() => again.Adopt(null!));
        Assert.Throws<InvalidOperationException>(() => session.Adopt(
            new DialResult(LanV4, ConnectPathKind.LanV4, FingerprintA, TimeSpan.Zero, UnconnectedClient()))); // 一会话一对象
    }

    // ---------------------------------------------------------------- 宿主导航(可见性从唯一状态推导,airspace 防回归)

    [Fact]
    public void HostNavigator_TogglesPages_RaisingChangedExactlyOnRealTransitions()
    {
        var changes = new List<HostPage>();
        var navigator = new HostNavigator();
        navigator.PageChanged += changes.Add;
        Assert.Equal(HostPage.DeviceList, navigator.Current); // 初始:列表页

        navigator.ShowListPage(); // 幂等:已在列表态,不发事件
        navigator.ShowSessionView();
        navigator.ShowSessionView(); // 幂等:已在会话态
        navigator.ShowListPage();

        // 恰在真实切换时发事件;窗口据此推导两页可见性(离开会话态 → SessionView.Hidden,HwndHost 收起子窗口)
        Assert.Equal([HostPage.SessionView, HostPage.DeviceList], changes);
        Assert.Equal(HostPage.DeviceList, navigator.Current);
    }

    // ---------------------------------------------------------------- 列表绑定防回归(ItemsSource)

    [Fact]
    public void DeviceListPage_ListIsBoundToViewModelRows_BindingCannotSilentlyRegress()
    {
        // 无窗构造列表页(专用 STA 线程,不显示任何窗口),直接检视 ListView 的 ItemsSource 绑定:
        // 列表整页不可用的回归(Critical:漏绑 Rows)在编译期与运行期都不可见,必须显式守住
        var binding = OnSta(() =>
        {
            var page = new DeviceListPage();
            return System.Windows.Data.BindingOperations.GetBinding(page.DeviceList, System.Windows.Controls.ListView.ItemsSourceProperty);
        });

        Assert.NotNull(binding);
        Assert.Equal(nameof(DeviceListViewModel.Rows), binding.Path.Path);
    }

    /// <summary>专用 STA 线程上执行(创建 WPF 依赖对象需要);不进消息循环、不显示窗口。</summary>
    private static T OnSta<T>(Func<T> action)
    {
        var result = default(T);
        var thread = new Thread(() => result = action());
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "STA 线程超时(列表页构造不应挂起)。");
        return result!;
    }

    // ---------------------------------------------------------------- 等比适配(会话视图 letterbox)

    [Theory]
    [InlineData(1920, 1080, 1100, 600, 1066, 600)] // 宽源入矮容器:上下加黑边,按高度顶满
    [InlineData(800, 600, 1100, 740, 986, 740)] // 小源放大到满高:仍等比
    [InlineData(4000, 500, 1000, 1000, 1000, 125)] // 极端宽源:按宽度顶满
    [InlineData(1100, 700, 1100, 700, 1100, 700)] // 同比例:原样
    public void AspectFit_ComputesProportionalSize_InsideTheAvailableArea(
        int sourceWidth, int sourceHeight, int availableWidth, int availableHeight, int expectedWidth, int expectedHeight)
    {
        Assert.Equal((expectedWidth, expectedHeight), AspectFit.ComputeFit(sourceWidth, sourceHeight, availableWidth, availableHeight));
    }

    [Fact]
    public void AspectFit_UnknownOrDegenerateSizes_FallsBackToTheAvailableSize()
    {
        Assert.Equal((1100, 740), AspectFit.ComputeFit(0, 0, 1100, 740)); // 首帧未到:铺满可用区(尚无画面可保比)
        Assert.Equal((0, 0), AspectFit.ComputeFit(1920, 1080, 0, 0)); // 窗口最小化:0 尺寸
    }

    // ---------------------------------------------------------------- 装配与假件

    private Harness NewHarness(bool disableTrustStore = false)
    {
        var harness = new Harness(disableTrustStore);
        _harness = harness;
        return harness;
    }

    private static DeviceDirectory NewDirectory(IMdnsDiscovery discovery, FakeTimeProvider clock, string deviceStorePath)
    {
        var directory = new DeviceDirectory(
            discovery,
            clock,
            new DeviceStore(deviceStorePath),
            FingerprintOwn, // 本机指纹(目录用它过滤自身通告;测试通告不含它)
            capacity: 512);
        directory.StartAsync(); // 先订阅 PeerFound 再等待事件(与生产装配同序)
        return directory;
    }

    private static KnownHostsStore NewStore() => new(NewTempPath("known-hosts"));

    private static string NewTempPath(string prefix) => Path.Combine(
        Path.GetTempPath(), "jjyc-tests", $"{prefix}-{Guid.NewGuid():N}.json");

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

    private static PeerDiscovered Peer(string fingerprint, string nodeName, string ipv4) =>
        new(nodeName, IPAddress.Parse(ipv4), Port: 13380,
            Fingerprint: fingerprint, SessionPort: SessionPort, OverlayAddress: null);

    private static PeerDiscovered OverlayPeer(string fingerprint, string nodeName) =>
        new(nodeName, IPAddress.Parse("192.168.1.10"), Port: 13380,
            Fingerprint: fingerprint, SessionPort: SessionPort, OverlayAddress: "2001:db8::1");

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

    private static ViewClient UnconnectedClient() =>
        ViewerTestSupport.CreateHeadlessClient(new FakeViewSession(), new ScriptedDecoder(), MillisecondClock.Create());

    /// <summary>测试装配件:假发现 + 假时钟 + 临时文件存储 + 假拨号器 + 记录型对话框 + 排队 marshal。</summary>
    private sealed class Harness
    {
        static Harness()
        {
            Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "jjyc-tests"));
        }

        public Harness(bool disableTrustStore)
        {
            DirectoryProvider.Current = DeviceListViewModelTests.NewDirectory(Discovery, Clock, DeviceStorePath);
            ViewModel = new DeviceListViewModel(
                DirectoryProvider.Get,
                disableTrustStore ? null : Store, // null = 信任文件损坏(fail-closed 禁连路径)
                () => IdentityProvider(),
                () => new ConnectPlanner(Dialer.Dial),
                Dialogs.ToDialogs(),
                Marshal,
                new RecordingLog());
            ViewModel.SessionReady += (entry, dial) => SessionReadyEvents.Add((entry, dial));
            ViewModel.Refresh();
        }

        public FakeDiscovery Discovery { get; } = new();

        public FakeTimeProvider Clock { get; } = new();

        public ScriptedDialer Dialer { get; } = new();

        public RecordingDialogs Dialogs { get; } = new();

        public DirectoryProvider DirectoryProvider { get; } = new();

        public KnownHostsStore Store { get; } = NewStore();

        /// <summary>设备目录落盘路径(重建时共享:与生产 devices.json 语义一致,新目录播种旧条目)。</summary>
        public string DeviceStorePath { get; } = NewTempPath("devices");

        public Func<NodeIdentity> IdentityProvider { get; set; } = NoiseTestSupport.NewIdentity;

        public List<(DeviceEntry Entry, DialResult Dial)> SessionReadyEvents { get; } = [];

        public DeviceListViewModel ViewModel { get; }

        private readonly Queue<Action> _uiQueue = new();

        /// <summary>重建一个目录实例(网卡变更,R7):共享发现假件与落盘缓存,重新订阅。</summary>
        public DeviceDirectory NewDirectory() =>
            DeviceListViewModelTests.NewDirectory(Discovery, Clock, DeviceStorePath);

        /// <summary>
        /// 拨号缝的一步:忠实执行规划器交下的校验回调(T8 免预置模式的生产语义)——实测指纹交回裁决,
        /// 不放行即抛 <see cref="NoiseFingerprintMismatchException"/>(携带实测指纹),放行才交付已连客户端。
        /// </summary>
        public void EnqueueVerifiedDial(string measuredFingerprint) =>
            Dialer.Enqueue(async (initiator, _) =>
            {
                var verify = initiator.VerifyFingerprint
                    ?? throw new InvalidOperationException("测试步骤要求校验回调模式,拨号缝却收到精确钉扎。");
                if (!verify(measuredFingerprint))
                {
                    throw new NoiseFingerprintMismatchException(
                        $"对端实测指纹 {measuredFingerprint} 未通过发起方校验(免预置指纹模式),拒绝握手并关闭连接。",
                        measuredFingerprint);
                }

                var (client, _) = await ConnectedClientAsync();
                return client;
            });

        public void Flush()
        {
            while (_uiQueue.Count > 0)
            {
                _uiQueue.Dequeue()();
            }
        }

        /// <summary>测试的「界面线程」:动作排队不就地执行,Flush 手动冲刷——借以断言目录事件被转发而非就地消费。</summary>
        private void Marshal(Action action) => _uiQueue.Enqueue(action);
    }

    /// <summary>目录提供者的可变壳:借以模拟网卡变更后的目录重建(宿主换上新实例)。</summary>
    private sealed class DirectoryProvider
    {
        public DeviceDirectory? Current;

        public DeviceDirectory? Get() => Current;
    }

    /// <summary>假拨号器:逐候选按脚本交出/抛出;记录每次调用的候选与发起方校验模式供断言。</summary>
    private sealed class ScriptedDialer
    {
        private readonly Queue<Func<NoiseInitiatorOptions, CancellationToken, Task<ViewClient>>> _script = new();

        public List<(EndpointCandidate Candidate, TimeSpan Budget, NoiseInitiatorOptions Initiator)> Calls { get; } = [];

        public void Enqueue(Func<NoiseInitiatorOptions, CancellationToken, Task<ViewClient>> step) => _script.Enqueue(step);

        public void EnqueueFails(params Exception[] exceptions)
        {
            foreach (var exception in exceptions)
            {
                Enqueue((_, _) => Task.FromException<ViewClient>(exception));
            }
        }

        public CandidateDialAsync Dial => (candidate, identity, initiator, budget, cancellationToken) =>
        {
            Calls.Add((candidate, budget, initiator));
            lock (_script)
            {
                Assert.True(_script.Count > 0, $"拨号脚本耗尽:候选 {candidate.EndPoint} 不应有第 {Calls.Count} 次拨号。");
                return _script.Dequeue()(initiator, cancellationToken);
            }
        };
    }

    /// <summary>确认对话框的记录假件:三种询问各自记下入参并按预设布尔应答。</summary>
    private sealed class RecordingDialogs
    {
        public bool FirstConnectAnswer;

        public bool RenameAnswer;

        public bool IdentityChangedAnswer;

        public List<string> FirstConnectAsks { get; } = [];

        public List<(string OldName, string NewName, string Fingerprint)> RenameAsks { get; } = [];

        public List<(string Name, string Pinned, string Fingerprint, bool IsMeasured)> IdentityChangedAsks { get; } = [];

        public ConnectFlowDialogs ToDialogs() => new()
        {
            ConfirmFirstConnectAsync = (name, _) =>
            {
                FirstConnectAsks.Add(name);
                return Task.FromResult(FirstConnectAnswer);
            },
            ConfirmRenameAsync = (oldName, newName, fingerprint) =>
            {
                RenameAsks.Add((oldName, newName, fingerprint));
                return Task.FromResult(RenameAnswer);
            },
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
