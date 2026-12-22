using System.Text;
using System.Runtime.Versioning;
using System.Text.Json;
using Qingniao.Core.Crypto;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;
using Qingniao.Service.Ipc;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

/// <summary>
/// 会话协调器状态机(M2-T7)测试:假传输端注入查看端连接(假件绕过握手、直接以给定指纹出现),
/// 助手侧走真实命名管道 + 进程内假助手。钉死状态机 <c>Idle → Authenticating → Active ↔ Idle</c> 与信任决策:
/// <list type="bullet">
/// <item>受信:不询问,直接进 Active 并拉起助手;查看端断开回到 Idle,助手收到 SessionEnded{viewerDisconnected} 后见 EOF,进程被回收。</item>
/// <item>未知:经控制消息 TrustPrompt 询问,人在决定之前会话<b>休眠</b>(不拉起助手、不转发输入、不处理控制消息);
///   Y → 信任落盘后进 Active;N / 超时 → SessionEnded{denied|timeout} + 断开,回到 Idle 且不落盘,可再连再询问;
///   询问期间查看端断开 → 回 Idle,事后到来的「同意」不被采纳。</item>
/// <item>拒绝(Denied):不询问直接断。单会话:Authenticating / Active 期间的第二连接收到 SessionBusy。</item>
/// <item>Active 中继(M2-B):助手上行帧 → 查看端;查看端输入 → 管道 InputBatch 原样透传;助手上行控制行 → 查看端控制流;
///   助手报告 SessionEnded → 透传并结束会话;助手退出 → 回 Idle;助手拉起失败 → 回 Idle 且可重连。</item>
/// <item>接受循环:握手失败 / 握手期身份拒绝不影响服务;监听失败使循环故障;取消时活动会话以 shutdown 收尾。</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public class SessionCoordinatorTests
{
    private const string FingerprintA = "0123456789abcdef";

    private const string FingerprintB = "fedcba9876543210";

    private const string FingerprintC = "aaaaaaaaaaaaaaaa";

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    private static byte[] InputEnvelope(int sequence) =>
        Encoding.UTF8.GetBytes($$"""{"seq":{{sequence}},"tick":123,"events":[{"k":"mouse","p":"AQID"}]}"""); // 插值串不能带 u8 后缀

    private static async Task<InProcessFakeHelper> SingleHelperAsync(CoordinatorHarness harness) =>
        await harness.WaitUntilAsync(() => harness.HelperLauncher.Helpers.SingleOrDefault());

    // ---------------------------------------------------------------- 受信:直接进 Active

    [Fact]
    public async Task TrustedFingerprint_EntersActive_WithoutPrompt_AndStartsHelper()
    {
        await using var harness = CoordinatorHarness.Start(
            seed: trust => trust.Trust(FingerprintA, "办公室台式机"),
            options: new SessionCoordinatorOptions { Fps = 24, BitrateKbps = 4000 });
        Assert.Equal(SessionState.Idle, harness.State);

        var viewer = harness.Connect(FingerprintA);

        await harness.NextStateAsync(SessionState.Active);
        Assert.Empty(harness.Prompt.Requests); // 受信设备不询问
        var helper = await SingleHelperAsync(harness);
        var start = await helper.Started.Task.WaitAsync(Short);
        Assert.Equal(HelperSessionStart.NativeSize, start.Width); // 0 = 桌面原生分辨率
        Assert.Equal(24, start.Fps);
        Assert.Equal(4000, start.BitrateKbps);
        Assert.Matches("^[0-9a-f]{16}$", start.SessionId); // 会话标识 = 管道名后缀
        Assert.Empty(viewer.SentControls); // 受信直入:服务不发多余控制消息
        Assert.Equal(SessionState.Active, harness.State);
    }

    [Fact]
    public async Task ViewerDisconnect_ActiveSession_ReturnsToIdle_HelperSeesSessionEndedThenEof_ProcessReaped()
    {
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"));
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        viewer.Disconnect(); // 查看端断开

        // 关停宽限给的是 10 秒:3 秒内就回到 Idle,说明是「助手收到 SessionEnded 后自行关闭管道端」,不是等宽限到期强杀
        await harness.NextStateAsync(SessionState.Idle, TimeSpan.FromSeconds(3));
        await helper.Ended.Task.WaitAsync(Short);
        Assert.Equal(SessionEndReasons.ViewerDisconnected, helper.EndReason); // 先收到 SessionEnded
        var process = Assert.IsType<InProcessHelperProcess>(Assert.Single(harness.HelperLauncher.Processes));
        Assert.True(process.Stopped);                                           // 再被回收
        Assert.Equal(1, viewer.DisposeCount);                                   // 会话已释放
        await harness.DrainTransitionsAsync();

        // 回到 Idle 后可再连
        var again = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        Assert.Equal(2, harness.HelperLauncher.LaunchCount);
        again.Disconnect();
        await harness.NextStateAsync(SessionState.Idle);
    }

    [Fact]
    public async Task StateChanges_AreRaisedInOrder_WithFingerprint()
    {
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"));
        var raised = new List<SessionStateChangedEventArgs>();
        harness.Coordinator.StateChanged += (_, args) => raised.Add(args);

        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        viewer.Disconnect();
        await harness.NextStateAsync(SessionState.Idle);
        await harness.WaitUntilAsync(() => raised.Count >= 3 ? raised : null);

        Assert.Equal(
            [(SessionState.Idle, SessionState.Authenticating, FingerprintA), (SessionState.Authenticating, SessionState.Active, FingerprintA), (SessionState.Active, SessionState.Idle, (string?)FingerprintA)],
            raised.Take(3).Select(args => (args.Previous, args.Current, args.Fingerprint)));
    }

    // ---------------------------------------------------------------- 撤销信任的会话终止(M3A-T7 审批修订 R4)

    [Fact]
    public async Task RevokeTrustedFingerprint_TerminatesActiveSession_DenyPersists_ReconnectRefused()
    {
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"));
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        // 撤销 = TrustList.Deny 且终止该指纹的活动会话(经生产执行件,与 IPC revoke 命令同一语义入口;
        // 信任列表用协调器在用的同一实例——文件是持久层,不是共享总线)
        var processor = new TrustCommandProcessor(harness.TrustList, harness.Coordinator);
        Assert.True(await processor.RevokeAsync(FingerprintA).WaitAsync(Short));

        // 活动会话终止:沿既有「查看端断开」关停次序(助手收 SessionEnded{viewerDisconnected} 后被回收),回到 Idle
        await harness.NextStateAsync(SessionState.Idle, TimeSpan.FromSeconds(3));
        await helper.Ended.Task.WaitAsync(Short);
        Assert.Equal(SessionEndReasons.ViewerDisconnected, helper.EndReason); // 既有终止语义,而非悬挂
        var process = Assert.IsType<InProcessHelperProcess>(Assert.Single(harness.HelperLauncher.Processes));
        Assert.True(process.Stopped);
        Assert.Equal(TrustState.Denied, harness.TrustList.Classify(FingerprintA)); // 撤销落盘(文件往返)
        Assert.Equal(TrustState.Denied, new TrustList(harness.TrustListPath).Classify(FingerprintA));

        // 撤销后新连接被拒:同指纹重连在信任闸门即断(SessionEnded{denied}),不再拉起助手
        var reconnect = harness.Connect(FingerprintA);
        var ended = await harness.WaitControlAsync(reconnect, SessionControlMessages.SessionEndedType);
        Assert.Equal(SessionEndReasons.Denied, SessionControlMessages.ReadEndReason(ended));
        await harness.NextStateAsync(SessionState.Idle);
        Assert.Equal(1, harness.HelperLauncher.LaunchCount); // 仅撤销前的那一次
    }

    [Fact]
    public async Task DisconnectFingerprint_NoMatchingSession_ReturnsFalse_ActiveSessionUnaffected()
    {
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"));
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        Assert.False(await harness.Coordinator.DisconnectFingerprintAsync(FingerprintB).WaitAsync(Short)); // 别的指纹:无会话可断
        Assert.Equal(SessionState.Active, harness.State); // 活动会话未受牵连

        viewer.Disconnect(); // 会话照常自然结束
        await harness.NextStateAsync(SessionState.Idle);
        await helper.Ended.Task.WaitAsync(Short);

        Assert.False(await harness.Coordinator.DisconnectFingerprintAsync(FingerprintA).WaitAsync(Short)); // 会话已不在:幂等返回 false
    }

    [Fact]
    public async Task Undeny_ClearsDeniedReconnectBackoff_ImmediateReconnectGetsPrompt()
    {
        // R12:undeny = 移出拒绝表 且 清除 Denied 重连退避窗(撤销语义的镜像)——否则窗内「解除拉黑后的立即重连」
        // 仍被静默丢弃,验收 M4「解除拉黑后可再连」不成立。
        await using var harness = CoordinatorHarness.Start(
            seed: trust => trust.Trust(FingerprintA, "pc"),
            options: new SessionCoordinatorOptions
            {
                RefusalGracePeriod = TimeSpan.FromMilliseconds(150),
                DeniedReconnectBackoff = TimeSpan.FromSeconds(10), // 长窗:整个测试序列稳落窗内,结论不靠时序运气
            });
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        var processor = new TrustCommandProcessor(harness.TrustList, harness.Coordinator);
        await processor.RevokeAsync(FingerprintA).WaitAsync(Short); // 撤销:Deny + 终止活动会话(R4)
        await harness.NextStateAsync(SessionState.Idle, TimeSpan.FromSeconds(3));

        var refused = harness.Connect(FingerprintA); // 撤销后重连:拒绝即断——这一幕起退避窗(M3A-T1)
        var ended = await harness.WaitControlAsync(refused, SessionControlMessages.SessionEndedType);
        Assert.Equal(SessionEndReasons.Denied, SessionControlMessages.ReadEndReason(ended));
        await harness.NextStateAsync(SessionState.Idle);

        Assert.True(await processor.UndenyAsync(FingerprintA).WaitAsync(Short)); // 解除拉黑:确有在途退避窗被清除

        // 前窗内立即重连:得到 TrustPrompt(未被静默丢弃)——验收 M4「解除拉黑后可再连」
        var reconnect = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Authenticating);
        var prompt = await harness.Prompt.NextRequestAsync().WaitAsync(Short);
        Assert.Equal(FingerprintA, prompt.Fingerprint);

        // 无在途退避窗的解除:如实返回 false(FingerprintB 直接落盘拒绝,未经拒绝回绝路径,不起窗)
        harness.TrustList.Deny(FingerprintB);
        Assert.False(await processor.UndenyAsync(FingerprintB).WaitAsync(Short));
    }

    [Fact]
    public async Task DisconnectFingerprint_TeardownFails_ReturnsFalse_SessionEndsViaOwnPathOnly()
    {
        // R14:终止发起失败时如实返回 false——撤销审计不得声称「会话终止=是」;会话仍由其自身路径收尾。
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"));
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        viewer.DisposeFailure = new IOException("终止发起失败(测试)");
        var processor = new TrustCommandProcessor(harness.TrustList, harness.Coordinator);
        Assert.False(await processor.RevokeAsync(FingerprintA).WaitAsync(Short)); // Deny 已落盘,但终止未完成:审计不得记「是」
        Assert.Equal(TrustState.Denied, harness.TrustList.Classify(FingerprintA));
        Assert.Equal(SessionState.Active, harness.State); // 连接未被终止:会话仍在(如实未终止)

        viewer.DisposeFailure = null;
        viewer.Disconnect(); // 会话经自身路径(查看端断开)收尾
        await harness.NextStateAsync(SessionState.Idle);
        await helper.Ended.Task.WaitAsync(Short);
    }

    // ---------------------------------------------------------------- 未知:TOFU 询问

    [Fact]
    public async Task UnknownFingerprint_GetsTrustPrompt_ThenApproved_PersistsTrust_AndGoesActive()
    {
        await using var harness = CoordinatorHarness.Start();
        var viewer = harness.Connect(FingerprintA);

        await harness.NextStateAsync(SessionState.Authenticating);
        var prompt = await harness.Prompt.NextRequestAsync().WaitAsync(Short);
        Assert.Equal(FingerprintA, prompt.Fingerprint);
        Assert.Equal("设备-01234567", prompt.ProposedDisplayName); // 主机名 M2 不可得:指纹前 8 位作占位名
        Assert.Equal(TimeSpan.FromSeconds(60), prompt.Timeout);    // 默认 60 秒

        var sent = Assert.Single(viewer.SentControls); // 查看端经控制流得知「正在等待被控端批准」
        Assert.Equal(SessionControlMessages.TrustPromptType, sent.Type);
        Assert.Equal("设备-01234567", sent.Body.GetProperty("displayName").GetString());
        Assert.Equal(60, sent.Body.GetProperty("timeoutSeconds").GetInt32());

        // 人在决定之前:仍是 Authenticating,助手尚未拉起
        Assert.Equal(SessionState.Authenticating, harness.State);
        Assert.Equal(0, harness.HelperLauncher.LaunchCount);
        Assert.Equal(TrustState.Unknown, new TrustList(harness.TrustListPath).Classify(FingerprintA));

        var gate = Assert.Single(harness.Prompt.Pending);
        gate.SetResult(true); // 控制台答 Y

        await harness.NextStateAsync(SessionState.Active);
        var persisted = new TrustList(harness.TrustListPath); // 先落盘、后进会话
        Assert.Equal(TrustState.Trusted, persisted.Classify(FingerprintA));
        Assert.Equal("设备-01234567", Assert.Single(persisted.Trusted).DisplayName);
        _ = await SingleHelperAsync(harness);
    }

    [Fact]
    public async Task UnknownFingerprint_BeforeDecision_SessionIsDormant()
    {
        await using var harness = CoordinatorHarness.Start();
        var viewer = harness.Connect(FingerprintA);
        var prompt = await harness.Prompt.NextRequestAsync().WaitAsync(Short);

        // 决定之前查看端发来的输入不被转发、查看端发来的控制消息不被处理
        viewer.PushInput(InputEnvelope(1));
        viewer.PushControl(new ControlMessage { Type = "SessionHello", Body = JsonSerializer.SerializeToElement(new { protocolVersion = 1 }) });
        await Task.Delay(150); // 负空间:给泵足够机会(若实现有误,此刻助手已被拉起 / 输入已被转发)
        Assert.Equal(0, harness.HelperLauncher.LaunchCount);
        Assert.Equal(SessionState.Authenticating, harness.State);
        Assert.Single(viewer.SentControls); // 仍只有 TrustPrompt
        _ = prompt;

        gate(harness).SetResult(true);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);
        await Task.Delay(150);
        Assert.DoesNotContain(helper.Received, message => message.Type == HelperMessageTypes.InputBatch); // 休眠期的输入不会被补发
    }

    [Fact]
    public async Task UnknownFingerprint_Refused_GetsSessionEndedDenied_Idle_NotPersisted_CanReconnect()
    {
        // M3A-T1:退避显式关闭(默认 5 秒开启,由 DeniedFingerprint_ReconnectInsideBackoffWindow_… 单独钉死)——
        // 本测试钉的是「拒绝 ≠ 拉黑:不落盘、可立即重连再次询问」的既有语义
        await using var harness = CoordinatorHarness.Start(options: new SessionCoordinatorOptions { DeniedReconnectBackoff = TimeSpan.Zero });
        var viewer = harness.Connect(FingerprintA);
        await harness.Prompt.NextRequestAsync().WaitAsync(Short);

        gate(harness).SetResult(false); // 控制台答 N

        await harness.NextStateAsync(SessionState.Idle);
        var ended = await harness.WaitControlAsync(viewer, SessionControlMessages.SessionEndedType);
        Assert.Equal(SessionEndReasons.Denied, SessionControlMessages.ReadEndReason(ended));
        Assert.Equal(1, viewer.DisposeCount); // fail-closed:会话已释放
        var persisted = new TrustList(harness.TrustListPath);
        Assert.Equal(TrustState.Unknown, persisted.Classify(FingerprintA)); // 拒绝 ≠ 显式拉黑:不落盘
        Assert.Empty(persisted.Denied);
        Assert.Equal(0, harness.HelperLauncher.LaunchCount);

        // 同一台设备可再连,再次被询问
        var again = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Authenticating);
        var secondPrompt = await harness.Prompt.NextRequestAsync().WaitAsync(Short);
        Assert.Equal(FingerprintA, secondPrompt.Fingerprint);
        await harness.WaitControlAsync(again, SessionControlMessages.TrustPromptType);
        gate(harness).SetResult(false);
        await harness.NextStateAsync(SessionState.Idle);
    }

    [Fact]
    public async Task UnknownFingerprint_PromptTimesOut_DefaultsToDeny()
    {
        await using var harness = CoordinatorHarness.Start(options: new SessionCoordinatorOptions { PromptTimeout = TimeSpan.FromMilliseconds(400), RefusalGracePeriod = TimeSpan.FromMilliseconds(150) });
        var viewer = harness.Connect(FingerprintA);
        await harness.Prompt.NextRequestAsync().WaitAsync(Short); // 询问一直没人应答

        await harness.NextStateAsync(SessionState.Idle, TimeSpan.FromSeconds(5));
        var ended = await harness.WaitControlAsync(viewer, SessionControlMessages.SessionEndedType);
        Assert.Equal(SessionEndReasons.Timeout, SessionControlMessages.ReadEndReason(ended));
        Assert.Equal(TrustState.Unknown, new TrustList(harness.TrustListPath).Classify(FingerprintA));
        Assert.Equal(0, harness.HelperLauncher.LaunchCount);
    }

    [Fact]
    public async Task ViewerDisconnectsDuringPrompt_SessionEnds_LateApprovalIsNotHonored()
    {
        await using var harness = CoordinatorHarness.Start();
        var viewer = harness.Connect(FingerprintA);
        await harness.Prompt.NextRequestAsync().WaitAsync(Short);

        viewer.Disconnect(); // 等待批准期间查看端走了

        await harness.NextStateAsync(SessionState.Idle);
        Assert.Equal(1, viewer.DisposeCount);
        gate(harness).SetResult(true); // 事后来迟的「同意」:连接已不在,不得据此落盘信任
        await Task.Delay(150);
        Assert.Equal(TrustState.Unknown, new TrustList(harness.TrustListPath).Classify(FingerprintA));
        Assert.Equal(0, harness.HelperLauncher.LaunchCount);
    }

    [Fact]
    public async Task DeniedFingerprint_DisconnectedWithoutPrompt()
    {
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Deny(FingerprintC));
        var viewer = harness.Connect(FingerprintC);

        await harness.NextStateAsync(SessionState.Idle);
        var ended = await harness.WaitControlAsync(viewer, SessionControlMessages.SessionEndedType);
        Assert.Equal(SessionEndReasons.Denied, SessionControlMessages.ReadEndReason(ended));
        Assert.Empty(harness.Prompt.Requests); // 被拒设备不询问
        Assert.Equal(0, harness.HelperLauncher.LaunchCount);
        Assert.Equal(1, viewer.DisposeCount);
    }

    /// <summary>
    /// (M3A-T1)Denied 退避:本机用户明确拒绝(N)后,同指纹在 <see cref="SessionCoordinatorOptions.DeniedReconnectBackoff"/>
    /// 期内立即重连被<b>静默丢弃</b>——不发 TrustPrompt、不认领会话(状态保持 Idle)、不发任何控制消息;
    /// 期外恢复既有流程(再次询问)。
    /// </summary>
    [Fact]
    public async Task DeniedFingerprint_ReconnectInsideBackoffWindow_IsSilentlyDropped_ThenRecovers()
    {
        await using var harness = CoordinatorHarness.Start(options: new SessionCoordinatorOptions
        {
            RefusalGracePeriod = TimeSpan.FromMilliseconds(150),
            DeniedReconnectBackoff = TimeSpan.FromSeconds(1),
        });
        var viewer = harness.Connect(FingerprintA);
        await harness.Prompt.NextRequestAsync().WaitAsync(Short);
        gate(harness).SetResult(false); // 本机用户答 N

        await harness.NextStateAsync(SessionState.Idle);
        var ended = await harness.WaitControlAsync(viewer, SessionControlMessages.SessionEndedType);
        Assert.Equal(SessionEndReasons.Denied, SessionControlMessages.ReadEndReason(ended));
        await harness.DrainTransitionsAsync();

        // 退避期内立即重连:静默丢弃
        var retried = harness.Connect(FingerprintA);
        await Task.Delay(300); // 负空间:给「误入询问 / 误认领」以暴露机会
        Assert.Equal(SessionState.Idle, harness.State); // 无会话:单会话闸未被占用
        Assert.Single(harness.Prompt.Requests);         // 无 TrustPrompt:只有第一次询问
        Assert.Empty(retried.SentControls);             // 静默:不给重连方发任何控制消息
        Assert.Equal(0, harness.HelperLauncher.LaunchCount);

        // 期外恢复:再次照常询问
        await Task.Delay(1200); // 越过 1 秒退避窗
        var again = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Authenticating);
        var secondPrompt = await harness.Prompt.NextRequestAsync().WaitAsync(Short);
        Assert.Equal(FingerprintA, secondPrompt.Fingerprint);
        Assert.Contains(harness.Log.Warnings, line => line.Contains("静默丢弃", StringComparison.Ordinal));
        gate(harness).SetResult(false);
        await harness.NextStateAsync(SessionState.Idle);
        _ = retried;
    }

    /// <summary>(M3A-T1)选项校验:DeniedReconnectBackoff 不能为负(0 = 关闭退避,合法)。</summary>
    [Fact]
    public void NegativeDeniedReconnectBackoff_IsRejected()
    {
        var options = new SessionCoordinatorOptions { DeniedReconnectBackoff = TimeSpan.FromMilliseconds(-1) };
        Assert.Throws<ArgumentException>(options.Validate);
    }

    // ---------------------------------------------------------------- 单会话:SessionBusy

    [Fact]
    public async Task SecondConnectionWhileActive_GetsSessionBusy_FirstUnaffected_ThenReconnectable()
    {
        await using var harness = CoordinatorHarness.Start(seed: trust =>
        {
            trust.Trust(FingerprintA, "pc-a");
            trust.Trust(FingerprintB, "pc-b");
            trust.Trust(FingerprintC, "pc-c");
        });
        var first = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        await harness.DrainTransitionsAsync();

        var second = harness.Connect(FingerprintB);

        var busy = await harness.WaitControlAsync(second, SessionControlMessages.SessionBusyType);
        Assert.Equal(JsonValueKind.Object, busy.Body.ValueKind);
        await harness.WaitUntilAsync(() => second.DisposeCount == 1 ? second : null); // 回绝消息读走之后会话才释放
        Assert.Equal(SessionState.Active, harness.State); // 活动会话不受影响
        Assert.Equal(1, harness.HelperLauncher.LaunchCount);
        await harness.DrainTransitionsAsync();

        first.Disconnect();
        await harness.NextStateAsync(SessionState.Idle);

        var third = harness.Connect(FingerprintC); // 之后的新连接照常进会话
        await harness.NextStateAsync(SessionState.Active);
        Assert.Equal(2, harness.HelperLauncher.LaunchCount);
    }

    [Fact]
    public async Task SecondConnectionWhilePromptPending_GetsSessionBusy()
    {
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintB, "pc-b"));
        var pending = harness.Connect(FingerprintA);
        await harness.Prompt.NextRequestAsync().WaitAsync(Short);

        var second = harness.Connect(FingerprintB); // 受信设备,但单会话闸已被占用

        await harness.WaitControlAsync(second, SessionControlMessages.SessionBusyType);
        Assert.Equal(SessionState.Authenticating, harness.State);
        Assert.Equal(0, harness.HelperLauncher.LaunchCount);

        gate(harness).SetResult(false);
        await harness.NextStateAsync(SessionState.Idle);
        _ = pending;
    }

    // ---------------------------------------------------------------- Active:中继

    [Fact]
    public async Task FramesFromHelper_AreRelayedToViewerInOrder()
    {
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"));
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        var frames = new[]
        {
            new FrameHeader { FrameId = 0, CaptureTimestampTicks = 1000, Flags = FrameHeader.FlagKeyFrame },
            new FrameHeader { FrameId = 1, CaptureTimestampTicks = 1033, Flags = 0 },
            new FrameHeader { FrameId = 2, CaptureTimestampTicks = 1066, Flags = 0 },
        };
        var payloads = new[] { new byte[] { 0, 0, 0, 1, 0x65 }, new byte[] { 0, 0, 0, 1, 0x41, 1, 2, 3 }, new byte[] { 0, 0, 0, 1, 0x41, 9 } };
        for (var index = 0; index < frames.Length; index++)
            await helper.SendFrameAsync(frames[index], payloads[index]);

        await harness.WaitUntilAsync(() => viewer.SentFrames.Count == 3 ? viewer : null);
        var sent = viewer.SentFrames.ToArray();
        Assert.Equal(frames, sent.Select(frame => frame.Header)); // 顺序保持
        Assert.Equal(payloads, sent.Select(frame => frame.Payload)); // 字节完整
        Assert.Equal(SessionState.Active, harness.State);
    }

    [Fact]
    public async Task InputFromViewer_IsForwardedToHelperAsInputBatch_FieldsVerbatim()
    {
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"));
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        viewer.PushInput(InputEnvelope(7));

        var batch = await harness.WaitUntilAsync(() => helper.Received.FirstOrDefault(message => message.Type == HelperMessageTypes.InputBatch));
        Assert.Equal("""{"seq":7,"tick":123,"events":[{"k":"mouse","p":"AQID"}]}""", batch.Body.GetRawText()); // 查看端信封逐字段透传
    }

    [Fact]
    public async Task InputThatIsNotAJsonObject_EndsSession()
    {
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"));
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        viewer.PushInput([0x00, 0x01, 0x02, 0x03]); // 不是查看端的 JSON 输入信封:协议不符,不静默丢弃

        await harness.NextStateAsync(SessionState.Idle);
        Assert.Equal(SessionEndReasons.InputRejected, helper.EndReason);
        Assert.Equal(1, viewer.DisposeCount);
    }

    [Fact]
    public async Task HelperControlLine_IsRelayedToViewerControlStream()
    {
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"));
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        await helper.SendControlAsync(HelperControlMessage.Parse("""{"type":"InputAck","seq":7,"tick":123}"""u8.ToArray()));

        var ack = await harness.WaitControlAsync(viewer, "InputAck");
        Assert.Equal("""{"seq":7,"tick":123}""", ack.Body.GetRawText());
        Assert.Equal(SessionState.Active, harness.State);
    }

    [Fact]
    public async Task HelperReportedSessionEnded_IsRelayedAndEndsSession()
    {
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"));
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        await helper.SendControlAsync(new HelperSessionEnded("resized").ToMessage());

        await harness.NextStateAsync(SessionState.Idle);
        var ended = await harness.WaitControlAsync(viewer, SessionControlMessages.SessionEndedType);
        Assert.Equal("resized", SessionControlMessages.ReadEndReason(ended)); // 助手侧原因原样到达查看端
        Assert.Equal(1, viewer.DisposeCount);
    }

    [Fact]
    public async Task HelperExits_ActiveSession_ReturnsToIdle()
    {
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"));
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        await helper.ExitAsync(); // 助手进程崩溃 / 退出:服务读到管道 EOF

        await harness.NextStateAsync(SessionState.Idle);
        Assert.Equal(1, viewer.DisposeCount);
        Assert.Contains(harness.Log.Warnings, line => line.Contains(SessionEndReasons.HelperClosed, StringComparison.Ordinal));
    }

    [Fact]
    public async Task HelperIgnoresSessionEnded_IsForceReapedAfterGrace()
    {
        var launcher = new InProcessFakeHelperLauncher(configure: helper => helper.IgnoreSessionEnded = true);
        await using var harness = CoordinatorHarness.Start(
            seed: trust => trust.Trust(FingerprintA, "pc"), launcher: launcher, gracefulCloseTimeout: TimeSpan.FromMilliseconds(300));
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        viewer.Disconnect();

        await harness.NextStateAsync(SessionState.Idle);
        Assert.Equal(SessionEndReasons.ViewerDisconnected, helper.EndReason); // 通知送达了
        await helper.Ended.Task.WaitAsync(Short);
        Assert.True(Assert.IsType<InProcessHelperProcess>(Assert.Single(launcher.Processes)).Stopped); // 但它不守规矩:宽限后被强制回收
        Assert.Contains(harness.Log.Warnings, line => line.Contains("强制回收", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HelperStartFailure_EndsSession_ReturnsToIdle_CanReconnect()
    {
        var launcher = new InProcessFakeHelperLauncher { LaunchFailure = new HelperStartException("助手程序不存在(测试)") };
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"), launcher: launcher);
        var viewer = harness.Connect(FingerprintA);

        await harness.NextStateAsync(SessionState.Idle);
        Assert.Equal(1, viewer.DisposeCount);
        Assert.Equal(1, launcher.LaunchCount);
        Assert.Contains(harness.Log.Errors, line => line.Contains(SessionEndReasons.HelperStartFailed, StringComparison.Ordinal));

        launcher.LaunchFailure = null;
        var again = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        Assert.Equal(2, launcher.LaunchCount);
    }

    // ---------------------------------------------------------------- 接受循环

    [Fact]
    public async Task AcceptLoop_SurvivesHandshakeFailures_AndHandshakeLevelRejections()
    {
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"));
        harness.FakeAcceptor.FailNextAccept(new NoiseProtocolException("对端在握手完成前关闭连接(测试)"));
        harness.FakeAcceptor.FailNextAccept(new IdentityRejectedException("对端指纹不受信任(测试)", FingerprintB));
        var viewer = harness.Connect(FingerprintA);

        await harness.NextStateAsync(SessionState.Active); // 前两次失败不影响随后这条连接
        Assert.Contains(harness.Log.Warnings, line => line.Contains(FingerprintB, StringComparison.Ordinal)); // 被拒设备的指纹进日志
        Assert.Contains(harness.Log.Warnings, line => line.Contains("握手", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ListenFailure_FaultsTheAcceptLoop()
    {
        var harness = CoordinatorHarness.Start(
            configureAcceptor: acceptor => acceptor.FailListen(new InvalidOperationException("端口被占用(测试)")));
        try
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.RunTask.WaitAsync(Short));
            Assert.Contains("端口被占用", failure.Message);
            Assert.Equal(SessionState.Idle, harness.State);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    public async Task StoppingTheService_EndsActiveSessionWithShutdown_AndRunLoopCompletes()
    {
        var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"));
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        await harness.StopAsync(); // 服务停止(Ctrl+C)

        Assert.Equal(SessionEndReasons.Shutdown, helper.EndReason);
        await helper.Ended.Task.WaitAsync(Short);
        Assert.Equal(SessionState.Idle, harness.State);
        Assert.Equal(1, viewer.DisposeCount);
        await harness.DisposeAsync();
    }

    // ---------------------------------------------------------------- 控制台询问的应答解析(控制台 I/O 本身是薄适配,不在此测)

    [Theory]
    [InlineData("Y", true)]
    [InlineData("y", true)]
    [InlineData("  yes ", true)]
    [InlineData("是", true)]
    [InlineData("N", false)]
    [InlineData("n", false)]
    [InlineData("", false)] // 直接回车 = 拒绝
    [InlineData(null, false)] // 输入流结束(无控制台 / 会话 0)= 拒绝
    [InlineData("maybe", false)] // 含糊 = 拒绝(fail-closed)
    public void ConsolePromptAnswer_ParsesYesAndEverythingElseIsNo(string? line, bool expected) =>
        Assert.Equal(expected, ConsoleTrustPrompt.ParseAnswer(line));

    private static TaskCompletionSource<bool> gate(CoordinatorHarness harness) =>
        harness.Prompt.Pending.LastOrDefault() ?? throw new InvalidOperationException("没有挂起的询问。");
}
