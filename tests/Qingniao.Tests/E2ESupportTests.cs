// 端到端编排件里不依赖任何进程的单元测试(M2-T10):服务控制台输出的解析、临时环境装配(配置 / 信任列表 / 身份)、空闲端口。
// 这些是 Live 用例(E2ELiveTests)赖以判定的全部「读数」,样本行逐字取自服务与协调器的真实输出格式。
using System.Net;
using System.Runtime.Versioning;
using Qingniao.Core;
using Qingniao.Core.Identity;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

[SupportedOSPlatform("windows")]
public sealed class E2ESupportTests
{
    // ---- 逐字取自 Program.cs 的启动横幅(stdout)与协调器 / 助手拉起的日志(stderr,带 FileConsoleLoggerProvider 的前缀)
    private const string AddressLine = "[qng] 本机地址: 200:1234:abcd:5678::1";

    private const string FingerprintLine = "[qng] 本机指纹: 0123456789abcdef(查看端须核对此指纹;未受信设备首次连接时在此询问 Y/N)";

    private const string HelperPathLine = @"[qng] 信任列表: C:\temp\trust-list.json(受信 1 台,拒绝 0 台);助手程序: C:\out\Qingniao.SessionHelper.exe";

    private const string ReadyLine = "2026-12-20 13:40:00.123 [INFO] [service] [session] 会话调度已就绪,等待查看端连接。";

    private const string TransitionLine = "2026-12-20 13:40:01.000 [INFO] [service] [session] 状态:Idle → Authenticating(指纹 0123456789abcdef)";

    private const string FallbackLaunchLine = @"2026-12-20 13:40:01.500 [INFO] [service.helper-launch] [helper-launch] 助手已按当前进程身份拉起(pid=4242):""C:\out\Qingniao.SessionHelper.exe"" --pipe qingniao-helper-0123456789abcdef";

    private const string ServiceFormLaunchLine = @"2026-12-20 13:40:01.500 [INFO] [service.helper-launch] [helper-launch] 助手已经活动会话用户令牌拉起(服务形态,pid=77):""C:\out\Qingniao.SessionHelper.exe"" --pipe qingniao-helper-0123456789abcdef";

    private const string TrustPromptLine = "2026-12-20 13:40:02.000 [WARN] [service] [session] 未知设备请求连接:指纹 fedcba9876543210,等待本机用户决定(60 秒内无应答视为拒绝)。";

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(5);

    private const string SessionEndLine = "2026-12-20 13:40:09.000 [INFO] [service] [session] 会话结束:指纹 0123456789abcdef,原因 viewerClosed(查看端关闭)。";

    // ---------------------------------------------------------------- 启动横幅

    [Fact]
    public void ReadOverlayAddress_ReadsTheBannerLine_Only()
    {
        Assert.Equal(IPAddress.Parse("200:1234:abcd:5678::1"), ServiceOutput.ReadOverlayAddress(AddressLine));
        Assert.Null(ServiceOutput.ReadOverlayAddress(FingerprintLine));
        Assert.Null(ServiceOutput.ReadOverlayAddress(HelperPathLine));
        Assert.Null(ServiceOutput.ReadOverlayAddress("[qng] 本机地址: not-an-address"));
    }

    [Fact]
    public void ReadFingerprint_ReadsSixteenHexCharacters_NormalizesToLowerCase()
    {
        Assert.Equal("0123456789abcdef", ServiceOutput.ReadFingerprint(FingerprintLine));
        Assert.Equal("abcdef0123456789", ServiceOutput.ReadFingerprint("[qng] 本机指纹: ABCDEF0123456789(…"));
        Assert.Null(ServiceOutput.ReadFingerprint("[qng] 本机指纹: 0123456789abcde")); // 15 位:不是合法指纹
        Assert.Null(ServiceOutput.ReadFingerprint(TransitionLine)); // 日志里的「指纹 …」不是横幅
    }

    [Fact]
    public void ReadHelperPath_ReadsThePathAtTheEndOfTheBannerLine()
    {
        Assert.Equal(@"C:\out\Qingniao.SessionHelper.exe", ServiceOutput.ReadHelperPath(HelperPathLine));
        Assert.Null(ServiceOutput.ReadHelperPath(FallbackLaunchLine)); // 拉起日志里有 exe 但没有「助手程序:」
        Assert.Null(ServiceOutput.ReadHelperPath(AddressLine));
    }

    [Fact]
    public void SchedulerReady_AndTrustPrompt_AreRecognized()
    {
        Assert.True(ServiceOutput.IsSchedulerReady(ReadyLine));
        Assert.False(ServiceOutput.IsSchedulerReady(TransitionLine));
        Assert.True(ServiceOutput.IsTrustPrompt(TrustPromptLine));
        Assert.False(ServiceOutput.IsTrustPrompt(SessionEndLine));
    }

    // ---------------------------------------------------------------- 状态跃迁与助手进程号

    [Fact]
    public void ReadStateTransition_ParsesBothStates_AndLeavesTheOrderingToTheCollector()
    {
        // 序号不取自日志行:解析恒给 0,由收集方按跃迁计数赋予(见 WaitForState_AfterTheTransitionsSeenSoFar_…)
        Assert.Equal(new ServiceStateTransition(0, SessionState.Idle, SessionState.Authenticating), ServiceOutput.ReadStateTransition(TransitionLine));
        Assert.Equal(
            new ServiceStateTransition(0, SessionState.Authenticating, SessionState.Active),
            ServiceOutput.ReadStateTransition("… [session] 状态:Authenticating → Active(指纹 0123456789abcdef)"));
        Assert.Equal(
            new ServiceStateTransition(0, SessionState.Active, SessionState.Idle),
            ServiceOutput.ReadStateTransition("… [session] 状态:Active → Idle(指纹 0123456789abcdef)"));
    }

    [Theory]
    [InlineData(ReadyLine)]
    [InlineData(SessionEndLine)]
    [InlineData("… [session] 状态:Idle → Nowhere")]
    [InlineData("… [session] 状态:Somewhere → Idle")]
    public void ReadStateTransition_IgnoresNonTransitionLines(string line)
    {
        Assert.Null(ServiceOutput.ReadStateTransition(line));
    }

    [Fact]
    public void ReadHelperPid_ReadsBothLaunchWordings_Only()
    {
        Assert.Equal(4242, ServiceOutput.ReadHelperPid(FallbackLaunchLine));
        Assert.Equal(77, ServiceOutput.ReadHelperPid(ServiceFormLaunchLine));
        Assert.Null(ServiceOutput.ReadHelperPid(TransitionLine)); // 跃迁行里的「指纹」不是进程号
        Assert.Null(ServiceOutput.ReadHelperPid(HelperPathLine));
    }

    // ---------------------------------------------------------------- 跃迁等待:afterIndex 的语义

    /// <summary>
    /// afterIndex = 「此刻之前已见到的跃迁数」:跃迁序号按跃迁计(不按日志行计)、从 0 起,恰好等于下一条跃迁的序号,
    /// 所以等待只认此后到达的跃迁——会话二开始后等的 Active,不能被会话一的那条满足。
    /// 等待的首次探测是同步的:返回的任务一出来就已完成,说明它被此前的跃迁满足了。
    /// </summary>
    [Fact]
    public async Task WaitForState_AfterTheTransitionsSeenSoFar_IgnoresEarlierOnes_AndReturnsTheLaterOne()
    {
        var service = LiveServiceProcess.Detached();
        service.AppendLine(ReadyLine);
        service.AppendLine("… [session] 状态:Idle → Authenticating(指纹 0123456789abcdef)");
        service.AppendLine(SessionEndLine);
        service.AppendLine("… [session] 状态:Authenticating → Active(指纹 0123456789abcdef)");
        service.AppendLine("[qng] 跳过自身节点 mDNS 候选 PC (10.0.0.1)");
        service.AppendLine("… [session] 状态:Active → Idle(指纹 0123456789abcdef)");
        Assert.Equal(new[] { 0, 1, 2 }, service.Transitions.Select(transition => transition.Index)); // 夹在普通日志行之间也按跃迁计数

        var transitionsBefore = service.Transitions.Count; // 端到端用例里的写法:会话二开始前已见到的跃迁数
        var pendingActive = service.WaitForStateAsync(SessionState.Active, transitionsBefore, Short);
        Assert.False(pendingActive.IsCompleted); // 会话一的 Active(序号 1)在「此刻之前」:不得满足

        service.AppendLine("… [session] 状态:Idle → Authenticating(指纹 0123456789abcdef)");
        service.AppendLine("… [session] 状态:Authenticating → Active(指纹 0123456789abcdef)");
        var activeAgain = await pendingActive;

        Assert.Equal(new ServiceStateTransition(4, SessionState.Authenticating, SessionState.Active), activeAgain);
        var pendingIdle = service.WaitForStateAsync(SessionState.Idle, activeAgain.Index, Short);
        Assert.False(pendingIdle.IsCompleted); // 会话一的 Idle(序号 2)不在这条 Active 之后:不算
        service.AppendLine("… [session] 状态:Active → Idle(指纹 0123456789abcdef)");
        Assert.Equal(5, (await pendingIdle).Index);
    }

    // ---------------------------------------------------------------- 临时环境

    [Fact]
    public void Environment_WritesALoadableConfig_ASeededTrustList_AndAViewerIdentity_InsideOneTempDirectory()
    {
        using var environment = E2EEnvironment.Create(yggdrasilDirectory: null);
        try
        {
            var config = ConfigStore.Load(environment.ConfigPath);

            Assert.Equal(environment.MeshPort, config.MeshPort);
            Assert.Equal(environment.AdminPort, config.AdminPort);
            Assert.Equal(environment.SessionPort, config.SessionPort);
            Assert.Equal(environment.ServiceIdentityDirectory, config.IdentityDir);
            Assert.Equal(E2EPrerequisites.LoopbackModeRequested, config.YggdrasilHeadless); // 默认 TUN 模式(overlay 地址要靠 TUN 接口路由);回环降级开关打开时 headless
            Assert.False(config.MulticastEnabled); // 单机回环不与局域网对等
            Assert.Null(environment.YggdrasilExePath); // 没给 yggdrasil 目录:回落仓库的相对路径
            Assert.Equal(3, new[] { environment.MeshPort, environment.AdminPort, environment.SessionPort }.Distinct().Count());
            Assert.All(
                new[] { environment.MeshPort, environment.AdminPort, environment.SessionPort },
                port => Assert.InRange(port, 1024, 65535));

            // 信任列表用生产的 TrustList 写成:查看端指纹已在受信表里(被控端不会询问)
            var trustList = new TrustList(environment.TrustListPath);
            Assert.Equal(TrustState.Trusted, trustList.Classify(environment.ViewerFingerprint));
            Assert.Equal(E2EEnvironment.ViewerDisplayName, Assert.Single(trustList.Trusted).DisplayName);
            Assert.Equal(TrustState.Unknown, trustList.Classify("fedcba9876543210"));
            Assert.Equal(environment.ViewerFingerprint, new IdentityStore(environment.ViewerIdentityDirectory).GetOrCreate().Fingerprint); // 身份落盘可复用

            // 服务与助手程序都在测试输出目录里;助手 = 服务 exe 同目录(服务默认的助手路径)
            Assert.Equal("Qingniao.Service.exe", Path.GetFileName(environment.ServiceExePath));
            Assert.Equal(Path.GetDirectoryName(environment.ServiceExePath), Path.GetDirectoryName(environment.ExpectedHelperPath));
            Assert.Equal(environment.SessionPort, environment.SessionEndPoint(IPAddress.IPv6Loopback).Port);

            Assert.StartsWith(Path.GetTempPath(), environment.RootDirectory, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            var root = environment.RootDirectory;
            environment.Dispose();
            Assert.False(Directory.Exists(root)); // 用毕即删,不向 %TEMP% 泄漏
        }
    }

    [Fact]
    public void Environment_RejectsAYggdrasilDirectoryWithoutTheBinaries()
    {
        using var environment = E2EEnvironment.Create(yggdrasilDirectory: null);
        Assert.Throws<FileNotFoundException>(() => E2EEnvironment.Create(environment.RootDirectory));
    }

    [Fact]
    public void FreePort_ReturnsDistinctPortsInTheLegalRange()
    {
        var tcp = FreePort.Tcp();
        var udp = FreePort.Udp();

        Assert.NotEqual(tcp, udp);
        Assert.InRange(tcp, 1024, 65535);
        Assert.InRange(udp, 1024, 65535);
    }
}
