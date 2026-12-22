using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using Qingniao.Core;
using Qingniao.Core.Transport;
using Qingniao.Service;
using Qingniao.Service.Ipc;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

/// <summary>服务形态(组合根 + SCM 宿主)测试的串行集合:各用例真实建组合(管道 / QUIC 监听 / mDNS 组播 /
/// 临时身份),与并行测试互不串扰(与 qng-logging-env 同款)。</summary>
[CollectionDefinition("qng-service-form", DisableParallelization = true)]
public sealed class ServiceFormCollectionDefinition;

/// <summary>服务形态测试环境:临时目录里的配置 / 身份目录 / 日志落点,空闲端口,与真机 %ProgramData% 隔离
/// (与 E2EEnvironment 同思路,但不起进程——组合根只构造不启动)。</summary>
[SupportedOSPlatform("windows")]
internal sealed class ServiceFormTestEnv : IDisposable
{
    private const string YggPlaceholder = "no-such-yggdrasil.exe"; // 不存在 → T5 降级路径,绝不真拉 yggdrasil

    private ServiceFormTestEnv(string rootDirectory)
    {
        RootDirectory = rootDirectory;
        ConfigPath = Path.Combine(rootDirectory, "service-config.json");
        IdentityDirectory = Path.Combine(rootDirectory, "identity");
        LogPath = Path.Combine(rootDirectory, "logs", "service.log");
        PipeName = $"{TrustIpcServer.PipeName}-test-{Guid.NewGuid():N}";
        ConfigStore.Save(
            new MeshConfig
            {
                MeshPort = FreePort.Tcp(),
                AdminPort = FreePort.Tcp(),
                SessionPort = FreePort.Udp(),
                YggdrasilExePath = Path.Combine(rootDirectory, YggPlaceholder),
                VpnCidrs = [],
                StunServers = [],
                MulticastEnabled = false, // 不与局域网上的其它节点对等
                IdentityDir = IdentityDirectory,
            },
            ConfigPath);
    }

    public string RootDirectory { get; }

    public string ConfigPath { get; }

    public string IdentityDirectory { get; }

    /// <summary>服务形态的文件日志落点(临时目录内,不碰真机 %ProgramData%)。</summary>
    public string LogPath { get; }

    /// <summary>本环境专用的信任询问管道名(组合根测试缝,避免与生产管道名/并行测试冲突)。</summary>
    public string PipeName { get; }

    /// <summary>服务形态的启动参数(--service 由宿主形态携带,组合根不关心)。</summary>
    public ServiceLaunchOptions Launch(bool runAsService = false) => new()
    {
        ConfigPath = ConfigPath,
        RunAsService = runAsService,
    };

    public string ReadLog() => File.Exists(LogPath) ? File.ReadAllText(LogPath) : string.Empty;

    public static ServiceFormTestEnv Create() =>
        new(Directory.CreateTempSubdirectory("qingniao-service-form-").FullName);

    public void Dispose()
    {
        try
        {
            Directory.Delete(RootDirectory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 仍有句柄未释放(如后台任务尾巴):留给系统临时目录回收,不影响测试结论
        }
    }
}

/// <summary>
/// 组合根归一(M3-T13):<see cref="ServiceComposition.Build"/> 是控制台 / 服务两形态的唯一组合入口,
/// 产物类型逐项一致,唯一差异 = 日志落点(服务形态强制文件:LogFilePath 指向 service.log;控制台形态 = 现状
/// 控制台落点)与询问通道兜底标志(服务形态 HasConsole=false → 兜底即拒,T6 语义)。启动类故障以
/// <see cref="ServiceStartupException"/> 带退出码与控制台形态逐字一致的消息上抛(两形态同一口径)。
/// </summary>
[SupportedOSPlatform("windows")]
[Collection("qng-service-form")]
public class ServiceCompositionTests
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    private const string FingerprintA = "0123456789abcdef";

    // ---------------------------------------------------------------- brief (a):两形态产物逐项一致

    /// <summary>brief (a):控制台 / 服务两形态的产物类型逐项一致(mesh runtime、会话服务端、协调器、
    /// 信任询问、信任管道全为生产实现);唯一差异 = 日志落点(服务形态强制文件 + 会话端口强制 [::] 默认)。
    /// 两形态各用一份环境(独立端口 / 管道 / 临时身份),同一端口上并立两个 QUIC 监听本就是非法状态。</summary>
    [Fact]
    public async Task ConsoleAndServiceForms_ProduceProductionComponents_ItemByItem_ExceptLogDestination()
    {
        using var consoleEnv = ServiceFormTestEnv.Create();
        using var serviceEnv = ServiceFormTestEnv.Create();
        await using var consoleForm = ServiceComposition.Build(consoleEnv.Launch(), hasConsole: true, consoleEnv.PipeName, logFilePath: null);
        await using var serviceForm = ServiceComposition.Build(serviceEnv.Launch(), hasConsole: false, serviceEnv.PipeName, serviceEnv.LogPath);

        Assert.IsType<MeshRuntime>(consoleForm.Runtime);
        Assert.IsType<MeshRuntime>(serviceForm.Runtime);
        Assert.IsType<SessionCoordinator>(consoleForm.Coordinator);
        Assert.IsType<SessionCoordinator>(serviceForm.Coordinator);
        Assert.IsType<QuicSessionServer>(consoleForm.SessionServer);
        Assert.IsType<QuicSessionServer>(serviceForm.SessionServer);
        Assert.IsType<TrustBroker>(consoleForm.TrustBroker);
        Assert.IsType<TrustBroker>(serviceForm.TrustBroker);
        Assert.IsType<TrustIpcServer>(consoleForm.TrustIpc);
        Assert.IsType<TrustIpcServer>(serviceForm.TrustIpc);

        // 唯一差异 1:日志落点——控制台形态保持现状(无文件),服务形态强制 service.log
        Assert.Null(consoleForm.LogFilePath);
        Assert.Equal(serviceEnv.LogPath, serviceForm.LogFilePath);

        // 唯一差异随附语义:服务形态会话端口监听 [::](默认;安装形态不带 --listen)
        using var listenWait = new CancellationTokenSource(Short);
        var endPoint = await serviceForm.SessionServer.WaitForListenAsync(listenWait.Token);
        Assert.Equal(IPAddress.IPv6Any, endPoint.Address);
    }

    // ---------------------------------------------------------------- brief (b):服务形态兜底即拒

    /// <summary>brief (b)(T6 断言复用):服务形态 HasConsole=false,attach 窗口内无托盘 → 立即按拒绝
    /// (fail-closed,不挂起占住单会话闸),审计落服务日志文件。</summary>
    [Fact]
    public async Task ServiceForm_HasConsoleFalse_UnknownDevice_DeniedImmediately_AuditedToLog()
    {
        using var env = ServiceFormTestEnv.Create();
        await using var app = ServiceComposition.Build(env.Launch(), hasConsole: false, env.PipeName, env.LogPath);

        var watch = Stopwatch.StartNew();
        var answer = await app.TrustBroker
            .AskAsync(new TrustPromptRequest(FingerprintA, "设备-01234567", TimeSpan.FromSeconds(60)), CancellationToken.None)
            .WaitAsync(Short);
        watch.Stop();

        Assert.False(answer);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"应在 attach 窗口量级立即了结,实际 {watch.Elapsed.TotalMilliseconds:0} ms");
        var log = env.ReadLog();
        Assert.Contains("服务形态无控制台", log); // T6 兜底语义:无人可应答,拒绝立了结
        Assert.Contains("按拒绝", log);
        Assert.Contains(FingerprintA, log);
    }

    // ---------------------------------------------------------------- brief (c):文件日志落点写读回

    /// <summary>brief (c):服务形态的组合根日志写进配置的 service.log(写一行读回,含级别与组件名);
    /// 控制台形态无文件落点(现状)。</summary>
    [Fact]
    public async Task ServiceForm_CompositionLogRoundTripsToConfiguredFile_ConsoleFormHasNoFile()
    {
        using var env = ServiceFormTestEnv.Create();
        await using var app = ServiceComposition.Build(env.Launch(), hasConsole: false, env.PipeName, env.LogPath);

        app.Log.Info("文件落点-组合根标记");

        var log = env.ReadLog();
        Assert.Contains("文件落点-组合根标记", log);
        Assert.Contains("[INFO]", log);
        Assert.Contains("[service]", log); // 组合根组件名随行,便于定位来源
    }

    // ---------------------------------------------------------------- brief (d):--service 参数解析

    /// <summary>brief (d):<c>--service</c> 单独传入即 RunAsService,其余取默认(M2 预留的解析语义,M3 起该开关
    /// 由 SCM 宿主真正消费——解析行为钉住不变)。</summary>
    [Fact]
    public void ServiceSwitch_ParsesAlone_WithOtherDefaults()
    {
        var options = ServiceCommandLine.Parse(["--service"]);

        Assert.True(options.RunAsService);
        Assert.Equal(ServiceLaunchOptions.DefaultConfigPath, options.ConfigPath);
        Assert.Equal(ServiceLaunchOptions.DefaultScanIntervalSeconds, options.ScanIntervalSeconds);
        Assert.Null(options.TrustListPath);
        Assert.Null(options.HelperExePath);
        Assert.Null(options.ListenAddress);
    }

    /// <summary>(审查修复 #1):控制台形态的日志落点只由 <c>logFilePath</c> 决定,与 HasConsole 运行时探针解耦——
    /// 无控制台窗口的控制台形态(Live 挂具 CreateNoWindow + 重定向管道、任务计划非交互)保持现状:stdout/stderr
    /// 原样直写(无日志格式前缀、不落 service.log、不吃 QNG_LOG_LEVEL 过滤),HasConsole 仅喂 TrustBroker。</summary>
    [Fact]
    public async Task ConsoleForm_HasConsoleProbeFalse_LogDestinationStillConsole()
    {
        using var env = ServiceFormTestEnv.Create();
        using var console = ConsoleCapture.Begin();
        await using var app = ServiceComposition.Build(env.Launch(), hasConsole: false, env.PipeName, logFilePath: null);

        Assert.Null(app.LogFilePath); // 落点仍 = 控制台(现状),不写 service.log

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // 预取消:RunAsync 只走横幅与启动档,输出全部经控制台落点(ygg 缺失 → Degraded 横幅)
        await app.RunAsync(cts.Token).WaitAsync(Short);

        var text = console.Text;
        Assert.Contains("[qng] WARN: AllowedPublicKeys", text); // 裸网 WARN 原样直写 stderr(无 [WARN] 包装)
        Assert.DoesNotContain("[INFO]", text); // 无文件日志 provider 的「时间 [级别] [组件]」格式
        Assert.DoesNotContain("[WARN]", text);
        Assert.Equal(string.Empty, env.ReadLog()); // 控制台形态不落 service.log(现状)
    }

    // ---------------------------------------------------------------- 启动类故障:退出码与控制台消息同口径

    /// <summary>配置文件存在但 JSON 非法 → 启动类故障:退出码 2,消息与控制台形态逐字一致(「错误: …」带路径)。</summary>
    [Fact]
    public void Build_ConfigJsonInvalid_ThrowsStartupException_ExitCode2_WithConsoleFormMessage()
    {
        using var env = ServiceFormTestEnv.Create();
        File.WriteAllText(env.ConfigPath, "{ not json");

        var exception = Assert.Throws<ServiceStartupException>(() =>
            ServiceComposition.Build(env.Launch(), hasConsole: false, env.PipeName, env.LogPath));

        Assert.Equal(2, exception.ExitCode);
        Assert.StartsWith("错误: ", exception.Message, StringComparison.Ordinal);
        Assert.Contains(env.ConfigPath, exception.Message, StringComparison.Ordinal);
    }

    /// <summary>信任列表损坏 → 拒绝启动(信任列表不可信时不得当作全部未知继续提供远程会话):退出码 2,
    /// 消息与控制台形态逐字一致。</summary>
    [Fact]
    public void Build_TrustListCorrupt_ThrowsStartupException_ExitCode2_FailClosed()
    {
        using var env = ServiceFormTestEnv.Create();
        var trustListPath = Path.Combine(env.IdentityDirectory, "trust-list.json");
        Directory.CreateDirectory(env.IdentityDirectory);
        File.WriteAllText(trustListPath, "not json at all");

        var exception = Assert.Throws<ServiceStartupException>(() =>
            ServiceComposition.Build(env.Launch(), hasConsole: false, env.PipeName, env.LogPath));

        Assert.Equal(2, exception.ExitCode);
        Assert.StartsWith("[qng] 信任列表不可用,拒绝启动:", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>节点身份损坏 → fail-closed 拒绝启动,绝不自动重生成(R19 之外的红线:换了身份等于换了设备):
    /// 退出码 1,消息与控制台形态逐字一致。</summary>
    [Fact]
    public void Build_NodeIdentityCorrupt_ThrowsStartupException_ExitCode1_NoRegeneration()
    {
        using var env = ServiceFormTestEnv.Create();
        Directory.CreateDirectory(env.IdentityDirectory);
        File.WriteAllText(Path.Combine(env.IdentityDirectory, "app-identity.keys"), "corrupted key material");

        var exception = Assert.Throws<ServiceStartupException>(() =>
            ServiceComposition.Build(env.Launch(), hasConsole: false, env.PipeName, env.LogPath));

        Assert.Equal(1, exception.ExitCode);
        Assert.StartsWith("[qng] 节点身份不可用,拒绝启动(绝不自动重生成):", exception.Message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 服务形态 RunAsync 全生命周期(文件落点)

    /// <summary>yggdrasil 起不来(T5)→ Degraded 横幅如实落服务日志、LAN 会话不受阻语义照旧;取消 → 优雅收尾
    /// (正在停止…/已退出)返回 0。这是服务形态 OnStart 后台任务 / OnStop 优雅收尾所复用的同一段生命周期。</summary>
    [Fact]
    public async Task ServiceForm_RunAsync_YggMissing_DegradesToLog_StopsGracefullyOnCancel()
    {
        using var env = ServiceFormTestEnv.Create();
        await using var app = ServiceComposition.Build(env.Launch(), hasConsole: false, env.PipeName, env.LogPath);
        using var cts = new CancellationTokenSource();

        var runTask = app.RunAsync(cts.Token);
        await WaitUntilAsync(() => env.ReadLog().Contains("mesh: Degraded", StringComparison.Ordinal));

        cts.Cancel();
        Assert.Equal(0, await runTask.WaitAsync(Short));

        var log = env.ReadLog();
        Assert.Contains("[qng] 启动:", log); // 启动横幅进日志(服务形态无控制台,横幅全部转日志)
        Assert.Contains("[qng] 本机指纹:", log);
        Assert.Contains("[qng] 正在停止…", log);
        Assert.Contains("[qng] 已退出", log);
    }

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
}
