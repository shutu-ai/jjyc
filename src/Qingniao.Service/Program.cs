using System.Net;
using System.Runtime.Versioning;
using System.Text;
using Qingniao.Core;
using Qingniao.Core.Identity;
using Qingniao.Core.Logging;
using Qingniao.Core.Security;
using Qingniao.Core.Transport;
using Qingniao.LinkManager;
using Qingniao.Mesh;
using Qingniao.Service;
using Qingniao.Service.Ipc;
using Qingniao.Service.Session;

try
{
    Console.OutputEncoding = Encoding.UTF8;
}
catch
{
    // 控制台编码设置失败(如重定向环境不支持)时忽略,继续运行。
}

ServiceLaunchOptions launch;
try
{
    launch = ServiceCommandLine.Parse(args);
}
catch (CommandLineException ex)
{
    Console.Error.WriteLine(ex.Message);
    return CommandLineException.ProcessExitCode;
}

if (launch.RunAsService)
{
    // M3:安装为 Windows 服务时在此接入 SCM;M2 仅预留开关,传入即明确退出(fail-closed,不假装成服务)
    Console.Error.WriteLine("错误: --service 尚未实现(M3 安装为 Windows 服务);当前仅支持控制台形态,请去掉 --service 运行");
    return CommandLineException.ProcessExitCode;
}

// 缺文件回落默认配置;文件存在但非法时报错退出(与 SelfCheck 同口径)
MeshConfig config;
try
{
    config = ConfigStore.LoadOrDefault(launch.ConfigPath);
}
catch (ConfigException ex)
{
    Console.Error.WriteLine($"错误: {ex.Message}");
    return 2;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // 接管 Ctrl+C,走优雅停止
    cts.Cancel();
};

// ------------------------------------------------ 组装真实实现(R15 接口 + 生产实现)
// P0-1:节点长期身份持久化——密钥 PEM 落 identityDir(默认 %ProgramData%\Qingniao\identity),
// 损坏时 fail-closed 拒绝启动(绝不自动重生成);conf 仅引用 PrivateKeyPath,不含密钥材料。
// 身份组件构造含参数校验(identityDir/exePath 空白):非法配置走干净退出口径,不得裸崩。
YggdrasilKeyFile identity;
try
{
    identity = new YggdrasilKeyFile(
        config.IdentityDir,
        new YggdrasilExportKeyFactory(config.YggdrasilExePath, tempDirectory: config.IdentityDir).GenerateAsync);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"[qng] 启动失败: {ex.Message}");
    return 2; // 参数或配置非法(与配置加载同一口径)
}

// M2-T2:应用层节点身份(Ed25519 + X25519,会话握手的双方认证用)与 yggdrasil 密钥同在 identityDir 的严格 ACL 之内;
// 损坏同样 fail-closed,绝不静默重生成(换了身份就等于换了一台设备)。
NodeIdentity nodeIdentity;
try
{
    nodeIdentity = new IdentityStore(config.IdentityDir, Log.ForComponent("identity")).GetOrCreate();
}
catch (Exception ex) when (ex is IdentityCorruptException or IdentityStoreException)
{
    Console.Error.WriteLine($"[qng] 节点身份不可用,拒绝启动(绝不自动重生成): {ex.Message}");
    return 1;
}

// M2-T7:信任设备列表——默认落在身份目录内(只有 SYSTEM / Administrators / 服务账户可写;标准用户进程不能自我受信)。
// 文件损坏即拒绝启动:信任列表不可信时不得「当作全部未知」继续提供远程会话。
var trustListPath = launch.TrustListPath ?? Path.Combine(config.IdentityDir, "trust-list.json");
TrustList trustList;
try
{
    trustList = new TrustList(trustListPath);
}
catch (TrustListException ex)
{
    Console.Error.WriteLine($"[qng] 信任列表不可用,拒绝启动: {ex.Message}");
    return 2;
}

var helperExePath = launch.HelperExePath ?? Path.Combine(AppContext.BaseDirectory, "Qingniao.SessionHelper.exe");
// M3A-T1:助手 stdout/stderr 落盘 %ProgramData%\Qingniao\logs\helper-<date>.log(每次拉起求值一次,按拉起日轮替,
// 追加写;打开失败自动降级为不重定向,不阻断会话);助手进程挂入 KILL_ON_JOB_CLOSE 的 Job object——
// 服务进程死亡时 OS 关闭其全部句柄,孤儿助手被 OS 兜底回收,不依赖服务自身的清理逻辑。
var helperLogDirectory = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Qingniao", "logs");
var log = Log.ForComponent("service");

// M3A-T2:助手日志目录对交互用户放开写权限(WTS 服务形态的助手以交互用户身份自行创建/追加
// helper-<date>.log,写入失败静默不报错——见 HelperLogRedirect 与 AclFile 类注释;身份目录的受限
// ACL 不含该主体,不在此放开则助手日志会静默写不进去)。失败只 Warn:日志故障不打断业务。
if (!AclFile.EnsureHelperLogsDirectory(helperLogDirectory))
    log.Warn($"[qng] 助手日志目录创建或挂 ACL 失败,助手日志可能无法落盘:{helperLogDirectory}");

await using var host = new YggdrasilHost(config, identity: identity);
using var admin = new AdminSocketClient(port: config.AdminPort);
var orchestrator = new LinkOrchestrator(admin);
// M3A-T3:通告 TXT 增自身指纹(fp)/会话端口(sp)——设备目录主键与免指纹连接的数据源,
// 由组合根注入服务身份指纹(NodeIdentity.Fingerprint,公开标识,不含密钥材料)。
await using var advertiser = new MdnsAdvertiser(
    Environment.MachineName, config.MeshPort, nodeIdentity.Fingerprint, config.SessionPort); // R2: nodeName = MachineName
await using var discovery = new MdnsDiscovery();
var scanner = new VpnCidrScanner();
var runtime = new MeshRuntime(config, Environment.MachineName, host, advertiser, discovery, scanner, orchestrator); // I1: 自身名过滤

orchestrator.PeerAdded += (_, link) =>
    Console.WriteLine($"[qng] 已添加 {link.Endpoint} ({link.Source})");
host.Exited += (_, e) =>
{
    // I5:意外退出时把子进程自身的错误文本(配置解析、wintun 加载等)带到操作者面前
    var line = $"[qng] yggdrasil 进程意外退出 (pid={e.ProcessId}),看门狗将按退避自动重启";
    if (!string.IsNullOrEmpty(e.StdoutTail))
        line += $";输出尾迹: {e.StdoutTail}";
    if (host.LastRestartError is { } restartError) // P0-1:重启轮连续失败(身份/探针等)对操作者可见
        line += $";最近一次重启失败: {restartError}";
    Console.Error.WriteLine(line);
};
// M3A-T5:mesh 状态横幅——Active/Degraded 如实可见(降级不得被误报为正常);处理器只打横幅(事件契约)。
// Degraded 走 stderr(错误尾迹随行);Active 走 stdout。
runtime.StateChanged += (_, e) =>
{
    switch (e.Current)
    {
        case MeshState.Active when host.SelfAddress is { } overlay:
            Console.WriteLine($"[qng] mesh: Active({overlay})");
            break;
        case MeshState.Active:
            Console.Error.WriteLine("[qng] mesh: Active,但 overlay 地址未知");
            break;
        case MeshState.Degraded:
        {
            // R8:#2:ygg 输出尾迹随行(若有)——操作者定位漂移/配置根因不离开控制台
            var line = $"[qng] mesh: Degraded({e.Reason}),LAN 直连与发现不受影响";
            if (host.LastStdoutTail is { } tail)
                line += $";yggdrasil 输出尾迹: {tail}";
            Console.Error.WriteLine(line);
            break;
        }
    }
};

// ------------------------------------------------ M2-T7 会话:被控端接受查看端的加密会话(QUIC + Noise)
// 准入谓词(裁定 Option A):拒绝名单在握手层即被拒(无会话无通道);受信与未知设备完成握手,未知者由协调器
// 经控制消息 TrustPrompt 询问本机用户(60 秒默认拒绝;M3A-T6 起询问经托盘管道呈现,控制台退居兜底)。
// 监听 [::](Yggdrasil overlay 地址是 IPv6);--listen 可改。
var sessionEndPoint = new IPEndPoint(launch.ListenAddress ?? IPAddress.IPv6Any, config.SessionPort);
await using var sessionServer = new QuicSessionServer(
    sessionEndPoint, nodeIdentity, fingerprint => trustList.Classify(fingerprint) != TrustState.Denied);
// M3A-T6:信任询问首选路由到交互用户 GUI(托盘)——qingniao-tray-control 管道(DACL = SYSTEM + Administrators + Interactive;
// 连接时核验客户端进程令牌用户 SID = 本机交互登录用户:服务形态取 WTS 活动会话,dev 形态回落当前进程用户,SYSTEM 不代答;
// 首条消息后模拟复核沿 HelperConnection 先例)。attach 窗口(默认 2 秒)内无托盘客户端:控制台形态回落 ConsoleTrustPrompt,
// 服务形态(无控制台)立即按拒绝(fail-closed,不占住单会话闸)。
TrustIpcServer trustIpc;
try
{
    trustIpc = new TrustIpcServer(log);
}
catch (Exception ex)
{
    // 管道名被另一实例占用等:询问无处呈现即无从批准,按启动类故障干净退出(fail-closed,不裸崩)
    Console.Error.WriteLine($"[qng] 信任询问管道创建失败(是否有另一个实例在运行?): {ex.Message}");
    return 2;
}

using var consoleTrustPrompt = new ConsoleTrustPrompt(); // 兜底:进程内一个实例(唯一的标准输入读取任务随进程存活)
var trustBroker = new TrustBroker(trustIpc, consoleTrustPrompt, TrustBroker.DetectHasConsole(), log);
await using var coordinator = new SessionCoordinator(
    new SessionCoordinatorOptions(),
    new QuicSessionAcceptor(sessionServer),
    trustList,
    trustBroker.AskAsync,
    HelperEndpoints.Launching(
        new HelperEndpointOptions
        {
            HelperExePath = helperExePath,
            JobObjectSupport = new WindowsJobObjectSupport(),
            HelperLogPathProvider = () => Path.Combine(helperLogDirectory, $"helper-{DateTimeOffset.Now:yyyy-MM-dd}.log"),
        },
        log),
    log);

// M3A-T7:信任管理命令面接线——同一条 qingniao-tray-control 管道多路复用(询问为服务端主动推,命令为托盘请求-响应)。
// 授权口径(审批修订):管道允许主体(本机交互登录用户)即可管理,与控制台 Y/N 同级信任;逐命令审计落日志(操作者 SID)。
// revoke 语义完整化(R4):TrustList.Deny 且经协调器按指纹终止活动会话。
trustIpc.AttachCommandExecutor(new TrustCommandProcessor(trustList, coordinator));

// M2-T10:会话状态跃迁写进控制台日志——服务进程之外(端到端测试 / 操作者)观察协调器状态的唯一通道:
// 「查看端断开后回到 Idle、可再连」由此在带外可见。跃迁本身来自 SessionCoordinator.StateChanged(T7)。
coordinator.StateChanged += (_, change) =>
    log.Info($"[session] 状态:{change.Previous} → {change.Current}{(change.Fingerprint is null ? string.Empty : $"(指纹 {change.Fingerprint})")}");

Console.WriteLine(
    $"[qng] 启动:mesh={config.MeshPort} admin={config.AdminPort} session={config.SessionPort} " +
    $"配置={launch.ConfigPath} 扫描间隔={launch.ScanIntervalSeconds}s 节点名={Environment.MachineName}");
if (config.AllowedPublicKeys.Count == 0) // T3 安全审计 S1:裸网模式必须对操作者显式可见
{
    Console.Error.WriteLine(
        "[qng] WARN: AllowedPublicKeys 为空——任何可路由到本机 mesh 端口的主机都可与本节点对等(裸网模式)。"
        + "生产部署请在配置中设置 allowedPublicKeys 白名单。");
}

try
{
    await runtime.StartAsync(cts.Token);
}
catch (IdentityKeyException ex)
{
    // P0-1:身份不可用必须 fail-closed——非零退出、清晰指引,绝不自动重生成已有身份
    Console.Error.WriteLine($"[qng] 身份密钥不可用,拒绝启动(绝不自动重生成): {ex.Message}");
    return 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[qng] 启动失败: {ex.Message}");
    if (host.LastStdoutTail is { } startupTail) // I5:启动失败时附子进程输出尾迹
        Console.Error.WriteLine($"[qng] yggdrasil 输出尾迹: {startupTail}");
    return 1;
}

if (host.SelfAddress is { } selfAddress) // M4:就绪即报本机 overlay 地址;缺失(理论上不发生)则跳过,不致命
    Console.WriteLine($"[qng] 本机地址: {selfAddress}");
if (host.SelfKey is { } selfKey) // P0-1:身份就绪提示(只显示公钥前 16 位,密钥材料不进日志)
{
    var keyPrefix = selfKey[..Math.Min(16, selfKey.Length)];
    Console.WriteLine($"[qng] 身份密钥: {identity.FilePath}(公钥 {keyPrefix}…)");
}

// 指纹是公开标识:查看端连接前须与被控端操作者核对;未受信设备首次连接时询问本机用户(托盘 GUI,控制台兜底)。
Console.WriteLine(
    $"[qng] 本机指纹: {nodeIdentity.Fingerprint}(查看端须核对此指纹;未受信设备首次连接时询问本机用户)");
Console.WriteLine(
    $"[qng] 信任列表: {trustListPath}(受信 {trustList.Trusted.Count} 台,拒绝 {trustList.Denied.Count} 台);助手程序: {helperExePath}");

// ------------------------------------------------ 并行运行:周期扫描循环 + 会话调度,任一故障即整体停止
var exitCode = 0;
var coordinatorTask = coordinator.RunAsync(cts.Token); // 监听失败等致命故障使该任务带异常结束
var scanLoop = RunScanLoopAsync(runtime, TimeSpan.FromSeconds(launch.ScanIntervalSeconds), cts.Token);
if (await Task.WhenAny(coordinatorTask, scanLoop) == coordinatorTask)
{
    try
    {
        await coordinatorTask; // 取令牌后正常返回;否则是监听 / 接受层面的致命故障
    }
    catch (OperationCanceledException) when (cts.IsCancellationRequested)
    {
        // 正常停止
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[qng] 会话调度故障,服务退出(fail-closed): {ex.Message}");
        exitCode = 1;
        cts.Cancel(); // 带停扫描循环与在途会话
    }
}

try
{
    await scanLoop;
}
catch (OperationCanceledException) when (cts.IsCancellationRequested)
{
    // 等待下一个周期时收到 Ctrl+C
}

Console.WriteLine("[qng] 正在停止…");
await coordinator.DisposeAsync(); // 活动会话以 shutdown 收尾:助手收到 SessionEnded 后被回收(在途信任询问随之了结)
await trustIpc.DisposeAsync(); // 再关信任管道:先取消在途询问,后拆通道
await runtime.StopAsync();
Console.WriteLine("[qng] 已退出");
return exitCode;

// ------------------------------------------------ 周期扫描循环:立即一轮,再按间隔循环(Ctrl+C 优雅停止)
static async Task RunScanLoopAsync(MeshRuntime runtime, TimeSpan interval, CancellationToken cancellationToken)
{
    using var timer = new PeriodicTimer(interval);
    while (true)
    {
        try
        {
            await runtime.RunVpnScanCycleAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            break;
        }
        catch (Exception ex)
        {
            // 单轮扫描失败(如网段配置非法)不杀守护进程,下一轮再试
            Console.Error.WriteLine($"[qng] VPN 扫描轮失败: {ex.Message}");
        }

        try
        {
            if (!await timer.WaitForNextTickAsync(cancellationToken))
                break;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            break; // 等待下一个周期时收到 Ctrl+C
        }
    }
}

// 组合根触碰 Windows 专用的 QUIC 载体 / 命名管道 / WTS API:顶层语句生成的 Program 类在此以 partial 声明补上类级平台标注
// (与 T4/T5 的类级标注先例一致;不做程序集级标注——那会把本程序集里的平台中立类型也一并标成 Windows 专用,
// 其消费方随之全部报 CA1416)。
/// <summary>被控端服务进程的组合根(M2-T7):组网守护 + 会话调度并行运行。</summary>
[SupportedOSPlatform("windows")]
internal partial class Program
{
}
