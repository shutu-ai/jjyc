using System.Runtime.Versioning;
using Qingniao.Core;
using Qingniao.Core.Identity;
using Qingniao.Core.Logging;
using Qingniao.Core.Transport;
using Qingniao.LinkManager;
using Qingniao.Mesh;
using Qingniao.Service.Ipc;
using Qingniao.Service.Session;

namespace Qingniao.Service;

/// <summary>
/// 组合根产物(M3-T13):控制台 / 服务两形态共用的被控端聚合——mesh runtime、会话服务端、协调器、
/// 信任询问与信任管道、状态聚合(启动 / 就绪 / 状态跃迁横幅经统一落点输出)。两形态差异是两个解耦的旋钮,
/// 在构造期给定:日志落点(<c>logFilePath</c> — 服务形态落 service.log 且横幅全部转日志;null = 控制台形态
/// 现状)与询问通道兜底(T6 <c>HasConsole</c>,与落点互不影响)。
/// <para><see cref="RunAsync"/> 是全生命周期:启动横幅 → mesh 启动(慢的 ygg 等待为异步,SCM 30s 内可先报
/// RUNNING,T5 降级保证 ygg 起不来不阻塞)→ 就绪横幅 → 会话调度 + 周期扫描并行(任一致命故障 fail-closed
/// 整体停止)→ 取消后优雅收尾(活动会话以 shutdown 结束),返回进程退出码。横幅落点在服务形态为服务日志
/// (无控制台,横幅全部转日志);控制台形态与既有逐字节一致。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ServiceApp : IAsyncDisposable
{
    private readonly MeshConfig _config;

    private readonly ServiceLaunchOptions _launch;

    private readonly YggdrasilHost _host;

    private readonly YggdrasilKeyFile _identity;

    private readonly NodeIdentity _nodeIdentity;

    private readonly TrustList _trustList;

    private readonly string _trustListPath;

    private readonly string _helperExePath;

    private readonly AdminSocketClient _admin;

    private readonly MdnsAdvertiser _advertiser;

    private readonly MdnsDiscovery _discovery;

    private readonly ConsoleTrustPrompt _consoleTrustPrompt;

    private readonly Action<string> _writeLine; // stdout 等价落点(控制台形态 = Console.WriteLine,服务形态 = 日志 Info)

    private readonly Action<string> _writeError; // stderr 等价落点(控制台形态 = Console.Error,服务形态 = 日志 Warn)

    private int _disposed;

    internal ServiceApp(
        MeshConfig config,
        ServiceLaunchOptions launch,
        YggdrasilHost host,
        YggdrasilKeyFile identity,
        NodeIdentity nodeIdentity,
        TrustList trustList,
        string trustListPath,
        string helperExePath,
        AdminSocketClient admin,
        MdnsAdvertiser advertiser,
        MdnsDiscovery discovery,
        MeshRuntime runtime,
        QuicSessionServer sessionServer,
        TrustIpcServer trustIpc,
        ConsoleTrustPrompt consoleTrustPrompt,
        TrustBroker trustBroker,
        SessionCoordinator coordinator,
        ILog log,
        string? logFilePath,
        Action<string> writeLine,
        Action<string> writeError)
    {
        _config = config;
        _launch = launch;
        _host = host;
        _identity = identity;
        _nodeIdentity = nodeIdentity;
        _trustList = trustList;
        _trustListPath = trustListPath;
        _helperExePath = helperExePath;
        _admin = admin;
        _advertiser = advertiser;
        _discovery = discovery;
        Runtime = runtime;
        SessionServer = sessionServer;
        TrustIpc = trustIpc;
        _consoleTrustPrompt = consoleTrustPrompt;
        TrustBroker = trustBroker;
        Coordinator = coordinator;
        Log = log;
        LogFilePath = logFilePath;
        _writeLine = writeLine;
        _writeError = writeError;
    }

    /// <summary>mesh 子系统(yggdrasil 宿主 + 通告 / 发现 / VPN 扫描编排;状态跃迁见其 StateChanged)。</summary>
    public MeshRuntime Runtime { get; }

    /// <summary>会话(QUIC)服务端——被控端监听端点(服务形态强制 [::] 默认)。</summary>
    public QuicSessionServer SessionServer { get; }

    /// <summary>会话协调器(单会话闸、信任询问、助手拉起)。</summary>
    public SessionCoordinator Coordinator { get; }

    /// <summary>信任询问(托盘优先,<c>HasConsole</c> 决定兜底形态)。</summary>
    public TrustBroker TrustBroker { get; }

    /// <summary>信任询问 / 管理命令管道(托盘客户端的常驻服务端)。</summary>
    public TrustIpcServer TrustIpc { get; }

    /// <summary>组合根组件日志(「service」;服务形态落 <see cref="LogFilePath"/>,控制台形态仅控制台)。</summary>
    public ILog Log { get; }

    /// <summary>服务形态的日志文件落点;null = 控制台形态(现状,无文件落点)。</summary>
    public string? LogFilePath { get; }

    /// <summary>
    /// 全生命周期(M2-T7 既有口径逐字迁移):启动横幅 → mesh 启动(启动类故障按退出码 1 结束)→ 就绪横幅 →
    /// 会话调度与周期扫描并行,协调器致命故障 fail-closed(退出码 1)→ 取消后优雅收尾(正在停止… → 活动会话
    /// shutdown → 拆信任管道 → 停 mesh → 已退出)。返回进程退出码:0 = 优雅停止,1 = 启动 / 调度致命故障。
    /// </summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        WriteLaunchBanners();

        try
        {
            await Runtime.StartAsync(lifetime.Token);
        }
        catch (IdentityKeyException ex)
        {
            // P0-1:身份密钥不可用必须 fail-closed——非零退出、清晰指引,绝不自动重生成已有身份
            _writeError($"[qng] 身份密钥不可用,拒绝启动(绝不自动重生成): {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            _writeError($"[qng] 启动失败: {ex.Message}");
            if (_host.LastStdoutTail is { } startupTail) // I5:启动失败时附子进程输出尾迹
                _writeError($"[qng] yggdrasil 输出尾迹: {startupTail}");
            return 1;
        }

        WriteReadyBanners();

        // ------------------------------------------------ 并行运行:周期扫描循环 + 会话调度,任一故障即整体停止
        var exitCode = 0;
        var coordinatorTask = Coordinator.RunAsync(lifetime.Token); // 监听失败等致命故障使该任务带异常结束
        var scanLoop = RunScanLoopAsync(TimeSpan.FromSeconds(_launch.ScanIntervalSeconds), lifetime.Token);
        if (await Task.WhenAny(coordinatorTask, scanLoop) == coordinatorTask)
        {
            try
            {
                await coordinatorTask; // 取令牌后正常返回;否则是监听 / 接受层面的致命故障
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // 正常停止
            }
            catch (Exception ex)
            {
                _writeError($"[qng] 会话调度故障,服务退出(fail-closed): {ex.Message}");
                exitCode = 1;
                lifetime.Cancel(); // 带停扫描循环与在途会话
            }
        }

        try
        {
            await scanLoop;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            // 等待下一个周期时收到停止信号(Ctrl+C / OnStop)
        }

        _writeLine("[qng] 正在停止…");
        await Coordinator.DisposeAsync(); // 活动会话以 shutdown 收尾:助手收到 SessionEnded 后被回收(在途信任询问随之了结)
        await TrustIpc.DisposeAsync(); // 再关信任管道:先取消在途询问,后拆通道
        await Runtime.StopAsync();
        _writeLine("[qng] 已退出");
        return exitCode;
    }

    /// <summary>
    /// 收拢 RunAsync 之外的全部资源(会话服务端、发现 / 通告、admin 客户端、ygg 宿主、控制台兜底询问);
    /// 与 RunAsync 的收尾重叠安全(协调器 / 信任管道 / mesh 停止均幂等)。幂等。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await Coordinator.DisposeAsync();
        await TrustIpc.DisposeAsync();
        await Runtime.StopAsync();
        _consoleTrustPrompt.Dispose(); // 控制台兜底询问的唯一读取任务随收尾停止
        await SessionServer.DisposeAsync();
        await _discovery.DisposeAsync();
        await _advertiser.DisposeAsync();
        _admin.Dispose();
        await _host.DisposeAsync(); // YggdrasilHost.DisposeAsync = StopAsync(幂等)+ 释放
    }

    /// <summary>启动横幅(端口 / 配置 / 节点名 + 裸网模式 WARN)——启动 mesh 之前输出,与既有口径一致。</summary>
    private void WriteLaunchBanners()
    {
        _writeLine(
            $"[qng] 启动:mesh={_config.MeshPort} admin={_config.AdminPort} session={_config.SessionPort} " +
            $"配置={_launch.ConfigPath} 扫描间隔={_launch.ScanIntervalSeconds}s 节点名={Environment.MachineName}");
        if (_config.AllowedPublicKeys.Count == 0) // T3 安全审计 S1:裸网模式必须对操作者显式可见
        {
            _writeError(
                "[qng] WARN: AllowedPublicKeys 为空——任何可路由到本机 mesh 端口的主机都可与本节点对等(裸网模式)。"
                + "生产部署请在配置中设置 allowedPublicKeys 白名单。");
        }
    }

    /// <summary>就绪横幅(overlay 地址 / 身份密钥 / 指纹 / 信任列表与助手)——mesh 就绪之后输出。</summary>
    private void WriteReadyBanners()
    {
        if (_host.SelfAddress is { } selfAddress) // M4:就绪即报本机 overlay 地址;缺失(理论上不发生)则跳过,不致命
            _writeLine($"[qng] 本机地址: {selfAddress}");
        if (_host.SelfKey is { } selfKey) // P0-1:身份就绪提示(只显示公钥前 16 位,密钥材料不进日志)
        {
            var keyPrefix = selfKey[..Math.Min(16, selfKey.Length)];
            _writeLine($"[qng] 身份密钥: {_identity.FilePath}(公钥 {keyPrefix}…)");
        }

        // 指纹是公开标识:查看端连接前须与被控端操作者核对;未受信设备首次连接时询问本机用户(托盘 GUI,控制台兜底)。
        _writeLine(
            $"[qng] 本机指纹: {_nodeIdentity.Fingerprint}(查看端须核对此指纹;未受信设备首次连接时询问本机用户)");
        _writeLine(
            $"[qng] 信任列表: {_trustListPath}(受信 {_trustList.Trusted.Count} 台,拒绝 {_trustList.Denied.Count} 台);助手程序: {_helperExePath}");
    }

    /// <summary>周期扫描循环:立即一轮,再按间隔循环(停止信号优雅退出;单轮失败不杀守护进程)。</summary>
    private async Task RunScanLoopAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        while (true)
        {
            try
            {
                await Runtime.RunVpnScanCycleAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // 单轮扫描失败(如网段配置非法)不杀守护进程,下一轮再试
                _writeError($"[qng] VPN 扫描轮失败: {ex.Message}");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(cancellationToken))
                    break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break; // 等待下一个周期时收到停止信号
            }
        }
    }
}
