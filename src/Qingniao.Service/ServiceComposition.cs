using System.Net;
using System.Runtime.Versioning;
using Qingniao.Core;
using Qingniao.Core.Identity;
using Qingniao.Core.Ipc;
using Qingniao.Core.Logging;
using Qingniao.Core.Security;
using Qingniao.Core.Transport;
using Qingniao.LinkManager;
using Qingniao.Mesh;
using Qingniao.Service.Ipc;
using Qingniao.Service.Session;

namespace Qingniao.Service;

/// <summary>启动类故障(配置 / 身份 / 信任列表 / 信任管道):消息与控制台形态逐字一致,ExitCode 即进程退出码
/// (2 = 配置或环境非法,1 = 身份不可用等 fail-closed 档)。控制台形态打印后按码退出;服务形态令 SCM 启动失败
/// 并以该码落服务退出码。</summary>
public sealed class ServiceStartupException(int exitCode, string message) : Exception(message)
{
    /// <summary>与既有控制台口径一致的进程退出码。</summary>
    public int ExitCode { get; } = exitCode;
}

/// <summary>
/// 被控端服务进程的组合根(M3-T13):<see cref="Build"/> 是控制台 / 服务两形态的唯一装配入口
/// (M2-T7 顶层语句逐字迁移,控制台形态行为不变)。装配内容:身份(R19 首来者,GetOrCreate)→ 信任列表
/// (fail-closed)→ mesh runtime → 会话服务端 → 信任询问管道与协调器。两形态差异是两个解耦的旋钮:
/// 日志落点(<c>logFilePath</c>:服务形态 = <see cref="FileConsoleLoggerProvider"/> → service.log,
/// 控制台形态 = 现状控制台,不受运行时有无控制台窗口影响)与询问通道兜底(T6 <c>HasConsole</c>:
/// 服务形态无控制台,询问兜底立即拒绝)。
/// <para>启动类故障以 <see cref="ServiceStartupException"/> 上抛(消息与退出码两形态同一口径);装配半成品
/// 随之收拢,不留孤儿监听 / 管道。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public static class ServiceComposition
{
    /// <summary>服务形态的强制日志落点:%ProgramData%\Qingniao\logs\service.log(本地日志,不含屏幕内容,无遥测)。</summary>
    public static string DefaultServiceLogPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Qingniao", "logs", "service.log");

    /// <summary>按形态组装(审查修复 #1:两个旋钮解耦——<paramref name="hasConsole"/> 仅喂询问通道兜底
    /// (T6;控制台形态 = <c>DetectHasConsole()</c>,服务形态 = false);日志落点由 <paramref name="logFilePath"/>
    /// 独立决定:null = 控制台形态现状(stdout/stderr 原样直写,无控制台窗口的运行亦不落文件),
    /// 服务形态由宿主传 <see cref="DefaultServiceLogPath"/>)。信任管道用生产名。</summary>
    public static ServiceApp Build(ServiceLaunchOptions launch, bool hasConsole, string? logFilePath) =>
        Build(launch, hasConsole, TrustIpcServer.PipeName, logFilePath);

    /// <summary>完整组装(测试缝:信任管道名与日志落点可注入,生产一律走上一重载)。装配半成品随启动类故障收拢。</summary>
    internal static ServiceApp Build(ServiceLaunchOptions launch, bool hasConsole, string trustPipeName, string? logFilePath = null)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentException.ThrowIfNullOrWhiteSpace(trustPipeName);

        // 缺文件回落默认配置;文件存在但非法时报错退出(与 SelfCheck 同口径)
        MeshConfig config;
        try
        {
            config = ConfigStore.LoadOrDefault(launch.ConfigPath);
        }
        catch (ConfigException ex)
        {
            throw new ServiceStartupException(2, $"错误: {ex.Message}");
        }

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
            throw new ServiceStartupException(2, $"[qng] 启动失败: {ex.Message}");
        }

        // M2-T2:应用层节点身份(Ed25519 + X25519,会话握手的双方认证用)与 yggdrasil 密钥同在 identityDir 的严格 ACL 之内;
        // 损坏同样 fail-closed,绝不静默重生成(换了身份就等于换了一台设备)。R19:身份铸造 = 首来者,
        // 服务安装不预置身份,控制台 / 服务任一侧 GetOrCreate 均可。
        NodeIdentity nodeIdentity;
        try
        {
            nodeIdentity = new IdentityStore(config.IdentityDir, Log.ForComponent("identity", logFilePath)).GetOrCreate();
        }
        catch (Exception ex) when (ex is IdentityCorruptException or IdentityStoreException)
        {
            throw new ServiceStartupException(1, $"[qng] 节点身份不可用,拒绝启动(绝不自动重生成): {ex.Message}");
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
            throw new ServiceStartupException(2, $"[qng] 信任列表不可用,拒绝启动: {ex.Message}");
        }

        var helperExePath = launch.HelperExePath ?? Path.Combine(AppContext.BaseDirectory, "Qingniao.SessionHelper.exe");
        // M3A-T1:助手 stdout/stderr 落盘 %ProgramData%\Qingniao\logs\helper\helper-<date>.log(每次拉起求值一次,按拉起日轮替,
        // 追加写;打开失败自动降级为不重定向,不阻断会话);助手进程挂入 KILL_ON_JOB_CLOSE 的 Job object——
        // 服务进程死亡时 OS 关闭其全部句柄,孤儿助手被 OS 兜底回收,不依赖服务自身的清理逻辑。
        // M3A 终审 F2:落点收进专用的 logs\helper\ 子目录——父级 logs 目录承载 service.log(信任审批 /
        // 撤销的审计日志),对交互用户不放开任何条目,否则交互用户可删 / 截断审计日志。
        var helperLogDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Qingniao", "logs", "helper");
        var log = Log.ForComponent("service", logFilePath);

        // 横幅落点只随日志落点走(审查修复 #1:与 HasConsole 解耦):logFilePath = null 即控制台形态现状
        // (Console / Console.Error 原样直写,逐字节一致——无控制台窗口的控制台形态不落文件日志);
        // 服务形态(logFilePath = service.log)横幅全部转日志。
        Action<string> writeLine = logFilePath is null ? static line => Console.WriteLine(line) : line => log.Info(line);
        Action<string> writeError = logFilePath is null ? static line => Console.Error.WriteLine(line) : line => log.Warn(line);

        // M3A-T2:助手日志专用子目录对交互用户放开写权限(WTS 服务形态的助手以交互用户身份自行创建/追加
        // helper-<date>.log,写入失败静默不报错——见 HelperLogRedirect 与 AclFile 类注释;身份目录的受限
        // ACL 不含该主体,不在此放开则助手日志会静默写不进去)。放开只到该专用子目录(F2),父级 logs 不在列。
        // 失败只 Warn:日志故障不打断业务。
        if (!AclFile.EnsureHelperLogsDirectory(helperLogDirectory))
            log.Warn($"[qng] 助手日志目录创建或挂 ACL 失败,助手日志可能无法落盘:{helperLogDirectory}");

        var host = new YggdrasilHost(config, identity: identity);
        var admin = new AdminSocketClient(port: config.AdminPort);
        var orchestrator = new LinkOrchestrator(admin);
        // M3A-T3:通告 TXT 增自身指纹(fp)/会话端口(sp)——设备目录主键与免指纹连接的数据源,
        // 由组合根注入服务身份指纹(NodeIdentity.Fingerprint,公开标识,不含密钥材料)。
        var advertiser = new MdnsAdvertiser(
            Environment.MachineName, config.MeshPort, nodeIdentity.Fingerprint, config.SessionPort); // R2: nodeName = MachineName
        var discovery = new MdnsDiscovery();
        var scanner = new VpnCidrScanner();
        var runtime = new MeshRuntime(config, Environment.MachineName, host, advertiser, discovery, scanner, orchestrator); // I1: 自身名过滤

        orchestrator.PeerAdded += (_, link) =>
            writeLine($"[qng] 已添加 {link.Endpoint} ({link.Source})");
        host.Exited += (_, e) =>
        {
            // I5:意外退出时把子进程自身的错误文本(配置解析、wintun 加载等)带到操作者面前
            var line = $"[qng] yggdrasil 进程意外退出 (pid={e.ProcessId}),看门狗将按退避自动重启";
            if (!string.IsNullOrEmpty(e.StdoutTail))
                line += $";输出尾迹: {e.StdoutTail}";
            if (host.LastRestartError is { } restartError) // P0-1:重启轮连续失败(身份/探针等)对操作者可见
                line += $";最近一次重启失败: {restartError}";
            writeError(line);
        };
        // M3A-T5:mesh 状态横幅——Active/Degraded 如实可见(降级不得被误报为正常);处理器只打横幅(事件契约)。
        // 控制台形态:Degraded 走 stderr(错误尾迹随行),Active 走 stdout;服务形态一律落日志。
        runtime.StateChanged += (_, e) =>
        {
            switch (e.Current)
            {
                case MeshState.Active when host.SelfAddress is { } overlay:
                    writeLine($"[qng] mesh: Active({overlay})");
                    break;
                case MeshState.Active:
                    writeError("[qng] mesh: Active,但 overlay 地址未知");
                    break;
                case MeshState.Degraded:
                {
                    // R8:#2:ygg 输出尾迹随行(若有)——操作者定位漂移/配置根因不离开日志
                    var line = $"[qng] mesh: Degraded({e.Reason}),LAN 直连与发现不受影响";
                    if (host.LastStdoutTail is { } tail)
                        line += $";yggdrasil 输出尾迹: {tail}";
                    writeError(line);
                    break;
                }
            }
        };

        // ------------------------------------------------ M2-T7 会话:被控端接受查看端的加密会话(QUIC + Noise)
        // 准入谓词(裁定 Option A):拒绝名单在握手层即被拒(无会话无通道);受信与未知设备完成握手,未知者由协调器
        // 经控制消息 TrustPrompt 询问本机用户(60 秒默认拒绝;M3A-T6 起询问经托盘管道呈现,控制台退居兜底)。
        // 监听 [::](Yggdrasil overlay 地址是 IPv6);--listen 可改。服务形态安装不带 --listen,即默认 [::]。
        var sessionEndPoint = new IPEndPoint(launch.ListenAddress ?? IPAddress.IPv6Any, config.SessionPort);
        var sessionServer = new QuicSessionServer(
            sessionEndPoint, nodeIdentity, fingerprint => trustList.Classify(fingerprint) != TrustState.Denied);

        TrustIpcServer trustIpc;
        try
        {
            // M3A-T6:信任询问首选路由到交互用户 GUI(托盘)——qingniao-tray-control 管道(DACL = SYSTEM +
            // Administrators + Interactive;连接时核验客户端进程令牌用户 SID = 本机交互登录用户:服务形态取 WTS
            // 活动会话,dev 形态回落当前进程用户,SYSTEM 不代答;首条消息后模拟复核沿 HelperConnection 先例)。
            // attach 窗口(默认 2 秒)内无托盘客户端:控制台形态回落 ConsoleTrustPrompt,服务形态(无控制台)立即
            // 按拒绝(fail-closed,不占住单会话闸)。
            trustIpc = new TrustIpcServer(trustPipeName, new WindowsHelperProcessApi(), log);
        }
        catch (Exception ex)
        {
            // 管道名被另一实例占用等:询问无处呈现即无从批准,按启动类故障干净退出(fail-closed,不裸崩);
            // 装配半成品收拢,不留孤儿监听(均幂等释放,启动路径无同步上下文,阻塞等待无死锁风险)。
            sessionServer.DisposeAsync().AsTask().GetAwaiter().GetResult();
            discovery.DisposeAsync().AsTask().GetAwaiter().GetResult();
            advertiser.DisposeAsync().AsTask().GetAwaiter().GetResult();
            admin.Dispose();
            host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw new ServiceStartupException(2, $"[qng] 信任询问管道创建失败(是否有另一个实例在运行?): {ex.Message}");
        }

        var consoleTrustPrompt = new ConsoleTrustPrompt(); // 兜底:进程内一个实例(唯一的标准输入读取任务随进程存活)
        var trustBroker = new TrustBroker(trustIpc, consoleTrustPrompt, hasConsole, log);
        var coordinator = new SessionCoordinator(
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

        // M3A-T7:信任管理命令面接线——同一条 qingniao-tray-control 管道多路复用(询问为服务端主动推,命令为托盘
        // 请求-响应)。授权口径(审批修订):管道允许主体(本机交互登录用户)即可管理,与控制台 Y/N 同级信任;
        // 逐命令审计落日志(操作者 SID)。revoke 语义完整化(R4):TrustList.Deny 且经协调器按指纹终止活动会话。
        // M3A-T12(R17):status 观察命令一并接线——托盘的 Active(会话中)/ Degraded(mesh 降级)图标自此有
        // 服务侧真值来源(协调器状态 + mesh 运行时状态),不再由查看端假定。
        trustIpc.AttachCommandExecutor(new TrustCommandProcessor(trustList, coordinator, runtime));

        // M2-T10:会话状态跃迁写进日志——服务进程之外(端到端测试 / 操作者)观察协调器状态的唯一通道:
        // 「查看端断开后回到 Idle、可再连」由此在带外可见。跃迁本身来自 SessionCoordinator.StateChanged(T7)。
        coordinator.StateChanged += (_, change) =>
            log.Info($"[session] 状态:{change.Previous} → {change.Current}{(change.Fingerprint is null ? string.Empty : $"(指纹 {change.Fingerprint})")}");

        return new ServiceApp(
            config, launch, host, identity, nodeIdentity, trustList, trustListPath, helperExePath,
            admin, advertiser, discovery, runtime, sessionServer, trustIpc, consoleTrustPrompt,
            trustBroker, coordinator, log,
            logFilePath: logFilePath, writeLine: writeLine, writeError: writeError);
    }
}
