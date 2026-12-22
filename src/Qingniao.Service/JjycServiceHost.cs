using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;

namespace Qingniao.Service;

/// <summary>
/// Windows 服务宿主(M3-T13,<c>ServiceBase</c> 薄壳,无业务逻辑):OnStart = 组合
/// (<see cref="ServiceComposition.Build"/>,服务形态:强制文件日志 + 兜底即拒)+ 后台启动
/// (<see cref="ServiceApp.RunAsync"/>,组合快速返回,慢的 ygg 等待为异步——SCM 30s 内即报 RUNNING);
/// OnStop = 取消 + 既有优雅收尾(活动会话 shutdown,T1/T5 语义照旧),经 <c>RequestAdditionalTime</c>
/// 向 SCM 正规申请收尾预算。
/// <para><b>退出码语义</b>:优雅停止 = 0;组合失败(启动类故障)= 分类码(2 配置 / 环境,1 身份不可用),
/// SCM 启动请求失败且 <c>sc query</c> 可见;后台致命故障(mesh 启动 / 会话调度 fail-closed)= 进程按该
/// 非零码结束,SCM 失败恢复(<c>actions= restart/10000</c>)接手重启。</para>
/// <para><b>安全边界</b>(审批修订):安装 / 启动 / 停止全部走 SCM 正规途径(管理员提升,scripts/*.ps1),
/// 不绕过 UAC 或既有安全机制;仅可在组织授权允许的机器上安装。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class JjycServiceHost : ServiceBase
{
    /// <summary>SCM 服务名(安装脚本与 <c>sc</c> 命令行共用)。</summary>
    public const string DefaultServiceName = "jjyc";

    /// <summary>OnStop 优雅收尾预算(取消 + 活动会话 shutdown + mesh 停止);先经 RequestAdditionalTime 向 SCM
    /// 正规申请,超出预算即如实告警(T17 实跑校准)。</summary>
    public static readonly TimeSpan DefaultStopBudget = TimeSpan.FromSeconds(25);

    private readonly ServiceLaunchOptions _launch;

    private readonly Func<ServiceLaunchOptions, ServiceApp> _build;

    private ServiceApp? _app;

    private CancellationTokenSource? _cts;

    private Task? _observer;

    /// <summary>生产构造:服务名 = <see cref="DefaultServiceName"/>,组合走 <see cref="ServiceComposition.Build"/>(服务形态)。</summary>
    public JjycServiceHost(ServiceLaunchOptions launch)
        : this(launch, DefaultServiceName)
    {
    }

    /// <summary>完整构造(测试缝:服务名与组合工厂可注入;SCM 本体不可单测,宿主语义以缝直调验证)。</summary>
    internal JjycServiceHost(ServiceLaunchOptions launch, string serviceName, Func<ServiceLaunchOptions, ServiceApp>? build = null)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        _launch = launch;
        _build = build ?? DefaultBuild;
        ServiceName = serviceName;
        CanPauseAndContinue = false;
        CanShutdown = true; // 系统关机同走优雅收尾
    }

    /// <summary>
    /// SCM 入口:注册并阻塞运行至服务停止,返回进程退出码(优雅停止 = 0)。控制台直跑 <c>--service</c>
    /// 不属 SCM 语境:以干净错误退拒(fail-closed,不假装成服务)。
    /// </summary>
    public static int Run(ServiceLaunchOptions launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        if (Environment.UserInteractive)
        {
            Console.Error.WriteLine(
                "错误: --service 须由 Windows 服务控制管理器(SCM)拉起(先以 scripts/service-install.ps1 安装);" +
                "控制台形态请去掉 --service 运行");
            return CommandLineException.ProcessExitCode;
        }

        using var host = new JjycServiceHost(launch);
        try
        {
            ServiceBase.Run(host);
        }
        catch (ServiceStartupException)
        {
            // 审查修复 #2:OnStart 组合失败时宿主已设 ExitCode 并落事件日志,SCM 已按 STOPPED+退出码上报
            // 启动失败——吞掉 ServiceBase.Run 对 OnStart 异常的 rethrow,进程按 host.ExitCode 干净退出
            // (不得以未处理异常 0xE0434352 / WER 噪音收场,退出码语义见类注释)
        }

        return host.ExitCode;
    }

    /// <summary>SCM OnStart:组合(快速)→ 后台启动。组合失败 = 启动类故障:退出码取分类码、SCM 启动请求失败。</summary>
    protected override void OnStart(string[] args)
    {
        ServiceApp app;
        try
        {
            app = _build(ResolveRelativePaths(_launch));
        }
        catch (ServiceStartupException ex)
        {
            ExitCode = ex.ExitCode; // sc query 的退出码与事件日志可见(fail-closed,绝不假装 RUNNING)
            WriteHostError(ex.Message);
            throw;
        }

        _app = app;
        _cts = new CancellationTokenSource();
        var runTask = app.RunAsync(_cts.Token);
        _observer = ObserveAsync(runTask);
    }

    /// <summary>SCM OnStop:取消生命周期令牌并等待既有优雅收尾(活动会话 shutdown;T1 握手超时 / T5 幂等停止照旧)。
    /// 等待超时则对 mesh 补一记有界兜底停止(审查修复 #3:yggdrasil 宿主无 kill-on-job,RunAsync 卡在协调器收尾
    /// 而未到 Runtime.StopAsync 时,进程退出会让 ygg 存活持 TUN/admin 口)。</summary>
    protected override void OnStop()
    {
        try
        {
            TryRequestAdditionalStopTime(); // SCM 正规通道:为优雅收尾申请预算
            _cts?.Cancel();
            try
            {
                if (_observer is not null && !_observer.Wait(DefaultStopBudget))
                {
                    WriteHostError(
                        $"[qng] 服务未在 {DefaultStopBudget.TotalSeconds:0} 秒内完成优雅收尾(活动会话 / 助手可能仍在退出);" +
                        "交由 SCM 按其预算处置。");
                    TryStopMeshBestEffort();
                }
            }
            catch (AggregateException ex)
            {
                // 观察者收尾自身故障(资源释放路径带出):如实记录并对 mesh 兜底补刀,不阻断 OnStop
                // (与 #2 同旨:停止路径不得以未处理异常收场);退出码仍走优雅停止语义
                WriteHostError($"[qng] 服务停止收尾任务异常结束: {ex.GetBaseException().Message}");
                TryStopMeshBestEffort();
            }
        }
        finally
        {
            ExitCode = 0; // 优雅停止语义;收尾超时 / 兜底失败均如实告警,处置权在 SCM 预算
        }
    }

    /// <summary>系统关机:与 OnStop 同一优雅收尾。</summary>
    protected override void OnShutdown() => OnStop();

    /// <summary>后台运行任务的观察者:非零退出码(启动 / 会话调度致命故障)→ 进程按该码结束,
    /// SCM 失败恢复(restart/10000)接手;取消路径已由 RunAsync 以 0 收尾。</summary>
    private async Task ObserveAsync(Task<int> runTask)
    {
        try
        {
            var exitCode = await runTask.ConfigureAwait(false);
            if (exitCode != 0)
            {
                _app?.Log.Error($"[qng] 服务运行任务以退出码 {exitCode} 结束,进程按非零码退出以触发 SCM 失败恢复。");
                ExitCode = exitCode;
                Environment.Exit(exitCode);
            }
        }
        catch (OperationCanceledException) when (_cts?.IsCancellationRequested ?? false)
        {
            // OnStop 触发的取消:RunAsync 已自行优雅收尾返回 0,此为兜底
        }
        catch (Exception ex)
        {
            ExitCode = 1;
            WriteHostError($"[qng] 服务运行任务异常终止: {ex.Message}");
            Environment.Exit(1);
        }
        finally
        {
            if (_app is not null)
                await _app.DisposeAsync().ConfigureAwait(false); // RunAsync 已收尾核心件,这里收拢其余资源
        }
    }

    /// <summary>服务形态的相对路径以安装目录(AppContext.BaseDirectory)为基解析:SCM 把服务进程的 CWD 置为
    /// system32,按 CWD 解析会让默认配置 / 相对参数静默落空。绝对路径原样保留;null(= 组合根默认,本就以
    /// BaseDirectory / 身份目录为基)不受影响。</summary>
    internal static ServiceLaunchOptions ResolveRelativePaths(ServiceLaunchOptions launch) => launch with
    {
        ConfigPath = ResolveAgainstBase(launch.ConfigPath),
        TrustListPath = ResolveOptional(launch.TrustListPath),
        HelperExePath = ResolveOptional(launch.HelperExePath),
    };

    private static string ResolveAgainstBase(string path) =>
        Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);

    private static string? ResolveOptional(string? path) => path is null ? null : ResolveAgainstBase(path);

    private static ServiceApp DefaultBuild(ServiceLaunchOptions launch) =>
        ServiceComposition.Build(launch, hasConsole: false, ServiceComposition.DefaultServiceLogPath);

    /// <summary>停止超时后的 mesh 兜底停止预算(ygg 杀进程 ≤5s + 重试收束余量;T17 校准)。</summary>
    private static readonly TimeSpan MeshStopBestEffortBudget = TimeSpan.FromSeconds(10);

    /// <summary>停止超时后的兜底(审查修复 #3):补一记有界的 <see cref="MeshRuntime.StopAsync"/>——幂等且
    /// 状态锁守护,与 RunAsync 迟到的重复停止互无害;仍失败只记错误,不阻断 OnStop 返回。</summary>
    private void TryStopMeshBestEffort()
    {
        var app = _app;
        if (app is null)
        {
            return;
        }

        try
        {
            app.Runtime.StopAsync().Wait(MeshStopBestEffortBudget);
        }
        catch (Exception ex)
        {
            WriteHostError($"[qng] 停止超时后的 mesh 兜底停止失败(ygg 可能存活至进程退出): {ex.Message}");
        }
    }

    /// <summary>为优雅收尾向 SCM 正规申请预算;SCM 语境之外(如测试直调)不可用,忽略即可(预算仅剩本地等待)。</summary>
    private void TryRequestAdditionalStopTime()
    {
        try
        {
            RequestAdditionalTime((int)DefaultStopBudget.TotalMilliseconds);
        }
        catch (InvalidOperationException)
        {
            // 无待决 SCM 状态(测试直调 OnStop):申请不可用,不影响收尾
        }
    }

    /// <summary>宿主级错误(组合失败 / 运行任务异常):服务内落 Windows 事件日志(AutoLog 的本机 Application
    /// 日志,无遥测);事件日志不可写(如非提升的测试进程、源未注册)回落控制台错误流,错误不静默。</summary>
    private void WriteHostError(string message)
    {
        try
        {
            EventLog.WriteEntry(message, EventLogEntryType.Error);
        }
        catch (Exception ex)
        {
            // 事件日志源未注册 / 无权限写:回落控制台(服务形态无控制台时该行随进程退出,事件日志的 SCM
            // 自动记录仍在)——诊断通道自身的故障不阻断宿主语义
            Console.Error.WriteLine($"[qng] {message}({ex.GetType().Name})");
        }
    }

    /// <summary>测试钩子:SCM 语境之外直调 OnStart(InternalsVisibleTo)。</summary>
    internal void StartForTests(string[] args) => OnStart(args);

    /// <summary>测试钩子:SCM 语境之外直调 OnStop(阻塞至优雅收尾完成)。</summary>
    internal void StopForTests() => OnStop();
}
