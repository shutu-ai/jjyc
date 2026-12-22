using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;
using Qingniao.Service.Ipc;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

/// <summary>
/// <see cref="TrustBroker"/>(<c>TrustPromptDelegate</c> 的生产实现,M3A-T6)测试:询问先路由到托盘
/// (真实命名管道,fake 托盘客户端),attach 窗口内无托盘时控制台形态回落 <see cref="ConsoleTrustPrompt"/>、
/// 服务形态(HasConsole=false)立即按拒绝(fail-closed,Review Focus 4)。协调器集成用例替换掉
/// <c>UnknownFingerprint_GetsTrustPrompt…</c> 既有测试族的询问缝:批准落盘进 Active、拒绝 SessionEnded{denied}
/// 不落盘——协调器语义零改动。审计口径(批准 / 拒绝 / 超时 / 通道不可用)逐条断言。
/// </summary>
[SupportedOSPlatform("windows")]
public class TrustBrokerTests
{
    private const string FingerprintA = "0123456789abcdef";

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    private static TrustPromptRequest RequestA() => new(FingerprintA, "设备-01234567", TimeSpan.FromSeconds(60));

    private static string NewPipeName() => $"{TrustIpcServer.PipeName}-test-{Guid.NewGuid():N}";

    private static SecurityIdentifier CurrentUserSid()
    {
        using var self = WindowsIdentity.GetCurrent();
        return self.User!;
    }

    private static HelperControlMessage AnswerLine(string requestId, bool approved) => new()
    {
        Type = TrustIpcServer.AnswerMessageType,
        Body = JsonSerializer.SerializeToElement(new { v = 1, requestId, approved }),
    };

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? Short);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("等待条件在时限内未满足。");
            await Task.Delay(10);
        }
    }

    // ---------------------------------------------------------------- 托盘路径(真实管道) + 协调器集成

    /// <summary>brief (a)+(g):fake 托盘连上 → 收到询问 JSON → 批准 → AskAsync 为 true 且 TrustList 落盘、会话进 Active
    /// (即 <c>UnknownFingerprint_GetsTrustPrompt_ThenApproved…</c> 既有族场景的 TrustBroker 替换版,协调器无感)。</summary>
    [Fact]
    public async Task TrayApprovesOverRealPipe_AskAsyncTrue_CoordinatorPersistsTrustAndGoesActive()
    {
        var trustListPath = Path.Combine(
            Directory.CreateTempSubdirectory("qingniao-trust-broker-test-").FullName, "trust-list.json");
        var log = new CapturingLog();
        var pipeName = NewPipeName();
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], log);
        using var console = new ConsoleTrustPrompt(new FakeLineSource(), new RecordingWriter());
        var broker = new TrustBroker(server, console, hasConsole: true, attachWindow: Short, log);
        await using var harness = CoordinatorHarness.Start(
            options: new SessionCoordinatorOptions { RefusalGracePeriod = TimeSpan.FromMilliseconds(150) },
            trustListPath: trustListPath,
            promptOverride: broker.AskAsync);

        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Authenticating);

        // fake 托盘(同用户、真实管道)连上,收到询问 JSON(协议形状逐字段断言)
        await using var tray = await HelperPipeTestClient.ConnectAsync(pipeName, Short);
        var request = Assert.IsType<HelperControlLine>(await tray.ReadAsync(CancellationToken.None).WaitAsync(Short));
        Assert.Equal(TrustIpcServer.RequestMessageType, request.Message.Type);
        Assert.Equal(1, request.Message.Body.GetProperty("v").GetInt32());
        var requestId = request.Message.Body.GetProperty("requestId").GetString();
        Assert.True(Guid.TryParse(requestId, out _));
        Assert.Equal(FingerprintA, request.Message.Body.GetProperty("fingerprint").GetString());
        Assert.Equal("设备-01234567", request.Message.Body.GetProperty("proposedName").GetString());
        Assert.Equal(60, request.Message.Body.GetProperty("timeoutSeconds").GetInt32());

        await tray.WriteControlAsync(AnswerLine(requestId!, approved: true), CancellationToken.None);

        await harness.NextStateAsync(SessionState.Active);
        var persisted = new TrustList(trustListPath); // 先落盘、后进会话(协调器既有语义)
        Assert.Equal(TrustState.Trusted, persisted.Classify(FingerprintA));
        Assert.Equal("设备-01234567", Assert.Single(persisted.Trusted).DisplayName);

        // 审计:批准 + 应答方 SID(测试进程即应答用户)
        using var self = WindowsIdentity.GetCurrent();
        Assert.Contains(log.Warnings, line => line.Contains("批准", StringComparison.Ordinal) && line.Contains(self.User!.Value, StringComparison.Ordinal));
    }

    /// <summary>brief (b):托盘拒绝 → false 且不落盘(协调器既有拒绝语义:SessionEnded{denied}、不拉助手)。</summary>
    [Fact]
    public async Task TrayDeniesOverRealPipe_SessionEndedDenied_NotPersisted()
    {
        var trustListPath = Path.Combine(
            Directory.CreateTempSubdirectory("qingniao-trust-broker-test-").FullName, "trust-list.json");
        var pipeName = NewPipeName();
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new CapturingLog());
        using var console = new ConsoleTrustPrompt(new FakeLineSource(), new RecordingWriter());
        var broker = new TrustBroker(server, console, hasConsole: true, attachWindow: Short, new CapturingLog());
        await using var harness = CoordinatorHarness.Start(
            options: new SessionCoordinatorOptions { RefusalGracePeriod = TimeSpan.FromMilliseconds(150), DeniedReconnectBackoff = TimeSpan.Zero },
            trustListPath: trustListPath,
            promptOverride: broker.AskAsync);

        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Authenticating);

        await using var tray = await HelperPipeTestClient.ConnectAsync(pipeName, Short);
        var request = Assert.IsType<HelperControlLine>(await tray.ReadAsync(CancellationToken.None).WaitAsync(Short));
        await tray.WriteControlAsync(AnswerLine(request.Message.Body.GetProperty("requestId").GetString()!, approved: false), CancellationToken.None);

        await harness.NextStateAsync(SessionState.Idle);
        var ended = await harness.WaitControlAsync(viewer, SessionControlMessages.SessionEndedType);
        Assert.Equal(SessionEndReasons.Denied, SessionControlMessages.ReadEndReason(ended));
        Assert.Equal(0, harness.HelperLauncher.LaunchCount);
        Assert.Equal(TrustState.Unknown, new TrustList(trustListPath).Classify(FingerprintA)); // 拒绝不落盘
        Assert.Empty(new TrustList(trustListPath).Denied);
    }

    // ---------------------------------------------------------------- attach 窗口与兜底

    /// <summary>brief (c):attach 窗口内无托盘客户端,控制台形态回落 ConsoleTrustPrompt(询问文本打到控制台、应答读自假标准输入)。</summary>
    [Fact]
    public async Task NoTrayWithinAttachWindow_ConsoleForm_FallsBackToConsolePrompt()
    {
        await using var server = new TrustIpcServer(NewPipeName(), [CurrentUserSid()], new CapturingLog());
        var consoleInput = new FakeLineSource();
        var consoleOutput = new RecordingWriter();
        using var console = new ConsoleTrustPrompt(consoleInput, consoleOutput);
        var log = new CapturingLog();
        var broker = new TrustBroker(server, console, hasConsole: true, attachWindow: TimeSpan.FromMilliseconds(300), log);

        var asking = broker.AskAsync(RequestA(), CancellationToken.None).WaitAsync(Short);

        // attach 窗口内无托盘连上:询问文本出现在控制台(兜底已接管)
        await WaitUntilAsync(() => consoleOutput.Lines.Any(line => line.Contains("信任询问", StringComparison.Ordinal)));

        consoleInput.Enqueue("y"); // 操作者在控制台答 Y

        Assert.True(await asking);
        Assert.Contains(log.Warnings, line => line.Contains("回落", StringComparison.Ordinal));
        Assert.Contains(
            log.Warnings,
            line => line.Contains("批准", StringComparison.Ordinal)
                && line.Contains(FingerprintA, StringComparison.Ordinal)
                && line.Contains(CurrentUserSid().Value, StringComparison.Ordinal)); // #5:控制台兜底审计同样落应答方 SID
    }

    /// <summary>brief (d)(Review Focus 4):服务形态(HasConsole=false)下 attach 窗口内无托盘——立即按拒绝并记日志,不挂起。</summary>
    [Fact]
    public async Task NoTrayWithinAttachWindow_ServiceForm_DeniesImmediately()
    {
        await using var server = new TrustIpcServer(NewPipeName(), [CurrentUserSid()], new CapturingLog());
        using var console = new ConsoleTrustPrompt(new FakeLineSource(), new RecordingWriter());
        var log = new CapturingLog();
        var broker = new TrustBroker(server, console, hasConsole: false, attachWindow: TimeSpan.FromMilliseconds(300), log);

        var watch = Stopwatch.StartNew();
        var answer = await broker.AskAsync(RequestA(), CancellationToken.None).WaitAsync(Short);
        watch.Stop();

        Assert.False(answer);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"应在 attach 窗口量级立即了结,实际 {watch.Elapsed.TotalMilliseconds:0} ms");
        Assert.Contains(log.Warnings, line => line.Contains("拒绝", StringComparison.Ordinal) && line.Contains(FingerprintA, StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- 应答匹配与通道失败

    /// <summary>brief (f):requestId 不符的迟到应答被忽略,不属于本询问;其后的正确应答照常裁决。</summary>
    [Fact]
    public async Task LateAnswerWithWrongRequestId_IsIgnored_CorrectAnswerStillDecides()
    {
        var pipeName = NewPipeName();
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new CapturingLog());
        using var console = new ConsoleTrustPrompt(new FakeLineSource(), new RecordingWriter());
        var broker = new TrustBroker(server, console, hasConsole: true, attachWindow: Short, new CapturingLog());

        var asking = broker.AskAsync(RequestA(), CancellationToken.None).WaitAsync(Short);
        await using var tray = await HelperPipeTestClient.ConnectAsync(pipeName, Short);
        var request = Assert.IsType<HelperControlLine>(await tray.ReadAsync(CancellationToken.None).WaitAsync(Short));
        var requestId = request.Message.Body.GetProperty("requestId").GetString()!;

        await tray.WriteControlAsync(AnswerLine("异号应答-不是本询问", approved: true), CancellationToken.None); // 迟到 / 串线的「批准」:不得采纳
        await tray.WriteControlAsync(AnswerLine(requestId, approved: false), CancellationToken.None); // 正确应答:裁决

        Assert.False(await asking);
    }

    /// <summary>协调器超时语义照旧:等托盘应答期间取消令牌到点,询问按无应答了结(超时审计)。</summary>
    [Fact]
    public async Task CancelledWhileAwaitingTrayAnswer_CountsAsTimeout_AndDenies()
    {
        var pipeName = NewPipeName();
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new CapturingLog());
        using var console = new ConsoleTrustPrompt(new FakeLineSource(), new RecordingWriter());
        var log = new CapturingLog();
        var broker = new TrustBroker(server, console, hasConsole: false, attachWindow: Short, log);

        using var cancellation = new CancellationTokenSource();
        var asking = broker.AskAsync(RequestA(), cancellation.Token).WaitAsync(Short);
        await using var tray = await HelperPipeTestClient.ConnectAsync(pipeName, Short);
        _ = await tray.ReadAsync(CancellationToken.None).WaitAsync(Short); // 询问已送达:此刻处于等应答阶段
        cancellation.Cancel(); // 协调器超时 / 查看端断开的等价物

        Assert.False(await asking);
        // #4:attach 已完成(询问已送达)的超时,审计须带「已连上但无应答」与应答方 SID,区别于「无人连上」
        Assert.Contains(
            log.Warnings,
            line => line.Contains("超时", StringComparison.Ordinal)
                && line.Contains("已连上但无应答", StringComparison.Ordinal)
                && line.Contains(FingerprintA, StringComparison.Ordinal)
                && line.Contains(CurrentUserSid().Value, StringComparison.Ordinal));
    }

    /// <summary>Review Focus 4(托盘崩溃变体):应答在途时托盘断开,服务形态立即按拒绝(通道不可用)了结,不悬挂。</summary>
    [Fact]
    public async Task TrayVanishesMidPrompt_ServiceForm_DeniesViaChannelUnavailable()
    {
        var pipeName = NewPipeName();
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new CapturingLog());
        using var console = new ConsoleTrustPrompt(new FakeLineSource(), new RecordingWriter());
        var log = new CapturingLog();
        var broker = new TrustBroker(server, console, hasConsole: false, attachWindow: Short, log);

        var asking = broker.AskAsync(RequestA(), CancellationToken.None).WaitAsync(Short);
        var tray = await HelperPipeTestClient.ConnectAsync(pipeName, Short);
        _ = await tray.ReadAsync(CancellationToken.None).WaitAsync(Short); // 询问已送达
        await tray.DisposeAsync(); // 托盘崩溃 / 退出

        Assert.False(await asking);
        Assert.Contains(log.Warnings, line => line.Contains("通道不可用", StringComparison.Ordinal));
    }
}
