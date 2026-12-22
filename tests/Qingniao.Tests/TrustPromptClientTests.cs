using System.IO;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using Qingniao.Core.Ipc;
using Qingniao.Core.Logging;
using Qingniao.Service.Ipc;
using Qingniao.Viewer.Tray;

namespace Qingniao.Tests;

/// <summary>
/// 托盘侧信任询问管道客户端(M3A-T10)逻辑件测试:服务端直用真实 <see cref="TrustIpcServer"/>(T6 服务端类),
/// 客户端为真实 <see cref="TrustPromptClient"/>(注入服务端 PID 核验缝,测试进程本身不是服务进程)。
/// <list type="bullet">
/// <item><b>协议</b>:询问挂机连接绝不先开口(静默过嗅探窗);trust-request 字段逐项入事件;trust-answer 应答送达服务端。</item>
/// <item><b>R9 残余(服务端 PID 核验)</b>:核验不通过 fail-closed——不显示询问、主动断开,且重连节奏保持(1s 退避)。</item>
/// <item><b>断线重连</b>:服务端关闭挂机连接后按 1s 退避重连,通道状态事件如实上报,后续询问继续可达。</item>
/// <item><b>托盘图标状态映射</b>:Offline / Ready / Degraded / Active 的优先级(纯函数)。</item>
/// </list>
/// 所有等待带上限;服务端一律 await using 显式释放。
/// </summary>
[SupportedOSPlatform("windows")]
public class TrustPromptClientTests
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    private const string FingerprintA = "0123456789abcdef";

    private static string NewPipeName() => $"{TrustPromptClient.PipeName}-test-{Guid.NewGuid():N}";

    private static SecurityIdentifier CurrentUserSid()
    {
        using var self = System.Security.Principal.WindowsIdentity.GetCurrent();
        return self.User!;
    }

    /// <summary>真实 T6 服务端(固定应答主体 = 测试进程用户);测试进程即 dev 形态的「本机交互登录用户」。</summary>
    private static TrustIpcServer NewServer(string pipeName) => new(pipeName, [CurrentUserSid()], new CapturingLog());

    /// <summary>被测客户端:服务端 PID 核验缝恒真(测试服务端 = 测试进程自身,不是 SYSTEM 也不是已安装服务)。</summary>
    private static TrustPromptClient NewClient(string pipeName, CapturingLog log) =>
        new(pipeName, log, verifyServerPid: _ => true);

    private static async Task<T> Within<T>(Task<T> task) => await task.WaitAsync(Short);

    [Fact]
    public void PipeName_IsFixedConstant_MatchingT6Server()
    {
        Assert.Equal("qingniao-tray-control", TrustPromptClient.PipeName);
        Assert.Equal(TrustIpcServer.PipeName, TrustPromptClient.PipeName);
    }

    [Fact]
    public async Task Prompt_ArrivesWithEveryField_OverRealT6Server()
    {
        var pipeName = NewPipeName();
        await using var server = NewServer(pipeName);
        var log = new CapturingLog();
        await using var client = NewClient(pipeName, log);
        var promptSource = new TaskCompletionSource<TrustPromptRequestEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.PromptReceived += (_, eventArgs) => promptSource.TrySetResult(eventArgs);
        client.Start();

        // 服务端取用客户端挂机的连接(客户端绝不先开口,静默过 250ms 意图嗅探窗),发出一条询问
        await using var connection = await Within(server.WaitForClientAsync(Short, CancellationToken.None));
        var requestId = Guid.NewGuid().ToString("N");
        await connection.WriteControlAsync(
            TrustIpcServer.CreateRequestMessage(FingerprintA, "设备-01234567", 60, requestId), CancellationToken.None);

        var prompt = await Within(promptSource.Task);

        // 收询问事件字段逐项(brief Step 1a)
        Assert.Equal(requestId, prompt.RequestId);
        Assert.Equal(FingerprintA, prompt.Fingerprint);
        Assert.Equal("设备-01234567", prompt.ProposedName);
        Assert.Equal(60, prompt.TimeoutSeconds);
    }

    [Fact]
    public async Task Answer_IsDeliveredToServer_ApprovedAndDenied()
    {
        var pipeName = NewPipeName();
        await using var server = NewServer(pipeName);
        await using var client = NewClient(pipeName, new CapturingLog());
        // 询问事件在读取线程上串行引发:两个显式信号源按序接住两轮询问
        var firstPrompt = new TaskCompletionSource<TrustPromptRequestEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPrompt = new TaskCompletionSource<TrustPromptRequestEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSeen = false;
        client.PromptReceived += (_, eventArgs) =>
        {
            if (!Volatile.Read(ref firstSeen))
            {
                Volatile.Write(ref firstSeen, true);
                firstPrompt.TrySetResult(eventArgs);
            }
            else
            {
                secondPrompt.TrySetResult(eventArgs);
            }
        };
        client.Start();

        await using var connection = await Within(server.WaitForClientAsync(Short, CancellationToken.None));

        // 第一轮:批准
        var requestId1 = Guid.NewGuid().ToString("N");
        await connection.WriteControlAsync(
            TrustIpcServer.CreateRequestMessage(FingerprintA, "设备-a", 60, requestId1), CancellationToken.None);
        var prompt1 = await Within(firstPrompt.Task);
        Assert.Equal(requestId1, prompt1.RequestId);
        await client.SendAnswerAsync(requestId1, approved: true, CancellationToken.None);
        var message1 = await Within(connection.ReadAsync(CancellationToken.None));
        Assert.Equal(TrustAnswerMatch.Answer, TrustIpcServer.TryMatchAnswer(message1, requestId1, out var approved1));
        Assert.True(approved1);

        // 第二轮:拒绝(同一连接上的后续询问,应答同样送达)
        var requestId2 = Guid.NewGuid().ToString("N");
        await connection.WriteControlAsync(
            TrustIpcServer.CreateRequestMessage(FingerprintA, "设备-b", 60, requestId2), CancellationToken.None);
        var prompt2 = await Within(secondPrompt.Task);
        Assert.Equal(requestId2, prompt2.RequestId);
        await client.SendAnswerAsync(requestId2, approved: false, CancellationToken.None);
        var message2 = await Within(connection.ReadAsync(CancellationToken.None));
        Assert.Equal(TrustAnswerMatch.Answer, TrustIpcServer.TryMatchAnswer(message2, requestId2, out var approved2));
        Assert.False(approved2);
    }

    [Fact]
    public async Task SendAnswerAsync_WithUnknownOrStaleRequestId_ThrowsWithoutWriting()
    {
        var pipeName = NewPipeName();
        await using var server = NewServer(pipeName);
        await using var client = NewClient(pipeName, new CapturingLog());
        client.Start();

        await using var connection = await Within(server.WaitForClientAsync(Short, CancellationToken.None));

        // 未收到过该 requestId 的询问:应答直接拒绝,不向管道写任何字节
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SendAnswerAsync("never-received", approved: true, CancellationToken.None));
        Assert.Equal(0, server.RejectedClientCount);
    }

    [Fact]
    public async Task ProtocolViolation_TriggersOfflineWarnAndBackoff_AndNextPromptStillArrives()
    {
        var pipeName = NewPipeName();
        await using var server = NewServer(pipeName);
        var log = new CapturingLog();
        await using var client = NewClient(pipeName, log);
        var promptSource = new TaskCompletionSource<TrustPromptRequestEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.PromptReceived += (_, eventArgs) => promptSource.TrySetResult(eventArgs);
        var offlineObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ChannelStateChanged += (_, eventArgs) =>
        {
            if (eventArgs.State == TrustChannelState.Offline)
                offlineObserved.TrySetResult(true);
        };
        client.Start();

        await using var connection = await Within(server.WaitForClientAsync(Short, CancellationToken.None));

        // 挂机连接上冒出非询问帧(命令应答 / 坏形状一律同罪):fail-closed 协议违例 → Warn + Offline + 1s 退避重连
        // (对照:服务端用毕的干净断开属预期收尾,见 CleanEofAfterAnsweredPrompt 用例,不走本路径)
        await connection.WriteControlAsync(
            new HelperControlMessage { Type = "ok", Body = JsonSerializer.SerializeToElement(new { }) },
            CancellationToken.None);
        await Within(offlineObserved.Task);

        Assert.Contains(log.Warnings, line => line.Contains("一轮失败", StringComparison.Ordinal));

        // 退避后自动重连:新的挂机连接就位,后续询问照常可达
        await using var second = await Within(server.WaitForClientAsync(Short, CancellationToken.None));
        var requestId = Guid.NewGuid().ToString("N");
        await second.WriteControlAsync(
            TrustIpcServer.CreateRequestMessage(FingerprintA, "设备-r", 60, requestId), CancellationToken.None);
        var prompt = await Within(promptSource.Task);
        Assert.Equal(requestId, prompt.RequestId);
    }

    [Fact]
    public async Task UnverifiableServer_IsFailClosed_NoPromptRaised_ConnectionDropped_RetryContinues()
    {
        var pipeName = NewPipeName();
        var serverLog = new CapturingLog();
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], serverLog);
        var log = new CapturingLog();
        // 核验缝恒假:冒名听端(空余实例槽)场景——绝不显示其喂来的询问
        await using var client = new TrustPromptClient(pipeName, log, verifyServerPid: _ => false);
        var promptSource = new TaskCompletionSource<TrustPromptRequestEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.PromptReceived += (_, eventArgs) => promptSource.TrySetResult(eventArgs);
        var states = new List<TrustChannelState>();
        client.ChannelStateChanged += (_, eventArgs) =>
        {
            lock (states)
                states.Add(eventArgs.State);
        };
        client.Start();

        // 客户端连上即核验、核验败即断开:服务端在嗅探窗读到 EOF(挂机连接须静默,先断开者按拒绝处置,
        // 连接不入槽)——观察面改为:询问事件永不出现、通道从未上报 Connected、客户端持续重连
        await Task.Delay(TimeSpan.FromSeconds(3.5));

        Assert.False(promptSource.Task.IsCompleted, "核验失败的服务端不得向 GUI 喂询问(R9 fail-closed)。");
        lock (states)
            Assert.DoesNotContain(TrustChannelState.Connected, states);
        Assert.Contains(log.Warnings, line => line.Contains("核验", StringComparison.Ordinal));

        // fail-closed 不等于放弃服务:退避后仍在重连(服务端每收一轮连接都落一条「已连上」Info)
        var acceptCount = serverLog.Infos.Count(line => line.Contains("已连上", StringComparison.Ordinal));
        Assert.True(acceptCount >= 2, $"客户端应在退避重连(实测服务端 accept 日志 {acceptCount} 条):\n{string.Join("\n", serverLog.Infos)}");
    }

    [Fact]
    public void IsLocalSystemProcess_NegativeForThisTestProcess()
    {
        // 测试进程以交互用户运行(非 SYSTEM):默认策略须对其返回 false(服务端核验的真值只留 Live 验证)
        Assert.False(TrustPromptClient.IsLocalSystemProcess(Environment.ProcessId));
    }

    [Fact]
    public void TryGetProcessImagePath_ReturnsOwnExecutablePath()
    {
        // QueryFullProcessImageName 4 参签名的功能性验证(审查 R2:原声明多一伪参,x86 StdCall 会错位栈):
        // 以受限查询权读回测试宿主自身镜像,路径须真实存在且指向 exe
        var path = TrustPromptClient.TryGetProcessImagePath(Environment.ProcessId);

        Assert.NotNull(path);
        Assert.True(File.Exists(path), $"镜像路径应真实存在:{path}");
        Assert.EndsWith(".exe", path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CleanEofAfterAnsweredPrompt_IsExpectedClose_NoOfflineNoWarn_ImmediateReattach()
    {
        var pipeName = NewPipeName();
        await using var server = NewServer(pipeName);
        var log = new CapturingLog();
        await using var client = NewClient(pipeName, log);
        var firstPrompt = new TaskCompletionSource<TrustPromptRequestEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPrompt = new TaskCompletionSource<TrustPromptRequestEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSeen = false;
        client.PromptReceived += (_, eventArgs) =>
        {
            if (!Volatile.Read(ref firstSeen))
            {
                Volatile.Write(ref firstSeen, true);
                firstPrompt.TrySetResult(eventArgs);
            }
            else
            {
                secondPrompt.TrySetResult(eventArgs);
            }
        };
        var states = new List<TrustChannelState>();
        client.ChannelStateChanged += (_, eventArgs) =>
        {
            lock (states)
                states.Add(eventArgs.State);
        };
        client.Start();

        // 第一轮完整问答:TrustBroker 的消费缝 = 服务端读应答后用毕即断(干净 EOF)
        await using var connection = await Within(server.WaitForClientAsync(Short, CancellationToken.None));
        var requestId1 = Guid.NewGuid().ToString("N");
        await connection.WriteControlAsync(
            TrustIpcServer.CreateRequestMessage(FingerprintA, "设备-e", 60, requestId1), CancellationToken.None);
        var prompt1 = await Within(firstPrompt.Task);
        Assert.Equal(requestId1, prompt1.RequestId);
        await client.SendAnswerAsync(requestId1, approved: true, CancellationToken.None);
        _ = await Within(connection.ReadAsync(CancellationToken.None)); // 服务端收到应答
        await connection.DisposeAsync(); // TrustBroker finally:连接用毕即断

        // 干净 EOF = 预期收尾:不退避、不掉 Offline,立即重挂机(服务端取用前已补位监听)
        await using var reattached = await Within(server.WaitForClientAsync(TimeSpan.FromSeconds(3), CancellationToken.None));
        await Task.Delay(TimeSpan.FromSeconds(1.5)); // 留出事件投递窗口,断言才有覆盖

        // 第二轮询问照常可达
        var requestId2 = Guid.NewGuid().ToString("N");
        await reattached.WriteControlAsync(
            TrustIpcServer.CreateRequestMessage(FingerprintA, "设备-f", 60, requestId2), CancellationToken.None);
        var prompt2 = await Within(secondPrompt.Task);
        Assert.Equal(requestId2, prompt2.RequestId);

        lock (states)
            Assert.DoesNotContain(TrustChannelState.Offline, states); // 服务在跑,通道不掉 Offline
        Assert.DoesNotContain(log.Warnings, line => line.Contains("一轮失败", StringComparison.Ordinal));
        Assert.Contains(log.Infos, line => line.Contains("用毕关闭", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\"C:\\x\\Qingniao.Service.exe\" --service", "C:\\x\\Qingniao.Service.exe")]
    [InlineData("C:\\x\\Qingniao.Service.exe --service", "C:\\x\\Qingniao.Service.exe")]
    [InlineData("\"C:\\Program Files\\jjyc\\Qingniao.Service.exe\"", "C:\\Program Files\\jjyc\\Qingniao.Service.exe")]
    [InlineData("C:\\x\\Qingniao.Service.exe", "C:\\x\\Qingniao.Service.exe")]
    public void NormalizeServiceImagePath_StripsQuotesAndArguments(string raw, string expected)
    {
        Assert.Equal(expected, TrustPromptClient.NormalizeImagePath(raw));
    }

    [Theory]
    [InlineData(null, "C:\\x\\s.exe", false)]
    [InlineData("C:\\x\\s.exe", null, false)]
    [InlineData("", "C:\\x\\s.exe", false)]
    [InlineData("C:\\x\\Svc.exe", "c:\\X\\SVC.EXE", true)]
    [InlineData("C:\\x\\Svc.exe", "C:\\x\\Svc.exe", true)]
    [InlineData("C:\\x\\Svc.exe", "C:\\y\\Svc.exe", false)]
    public void ImagePathsEqual_IgnoresCaseAndRequiresBothSides(string? left, string? right, bool expected)
    {
        Assert.Equal(expected, TrustPromptClient.ImagePathsEqual(left, right));
    }
}

/// <summary>托盘图标状态映射(M3A-T10 Produces):Active(会话中)/ Ready(服务正常)/ Degraded(mesh 降级)/ Offline(服务不可达)。</summary>
public class TrayStateResolverTests
{
    [Fact]
    public void UnreachableService_IsOffline_RegardlessOfOtherInputs()
    {
        Assert.Equal(TrayServiceState.Offline, TrayStateResolver.Resolve(sessionActive: false, meshDegraded: false, serviceReachable: false));
        Assert.Equal(TrayServiceState.Offline, TrayStateResolver.Resolve(sessionActive: true, meshDegraded: true, serviceReachable: false));
    }

    [Fact]
    public void ActiveSession_WinsOverDegradedMesh()
    {
        // 会话进行中是安全攸关事实,优先于 mesh 降级提示(裁定留档:会话中 > mesh 降级)
        Assert.Equal(TrayServiceState.Active, TrayStateResolver.Resolve(sessionActive: true, meshDegraded: true, serviceReachable: true));
    }

    [Fact]
    public void DegradedMesh_WithNoSession_ShowsDegraded()
    {
        Assert.Equal(TrayServiceState.Degraded, TrayStateResolver.Resolve(sessionActive: false, meshDegraded: true, serviceReachable: true));
    }

    [Fact]
    public void ReachableService_Healthy_IsReady()
    {
        Assert.Equal(TrayServiceState.Ready, TrayStateResolver.Resolve(sessionActive: false, meshDegraded: false, serviceReachable: true));
    }
}
