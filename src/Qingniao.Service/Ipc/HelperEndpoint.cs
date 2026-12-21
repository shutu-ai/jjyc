using System.Diagnostics;
using System.Runtime.Versioning;
using Qingniao.Core.Ipc;
using Qingniao.Core.Logging;

namespace Qingniao.Service.Ipc;

/// <summary>助手通道的可调参数(M2-T7)。</summary>
public sealed record HelperEndpointOptions
{
    /// <summary>助手程序路径(T8 的 Qingniao.SessionHelper);组合根按部署给定。</summary>
    public string HelperExePath { get; init; } = "Qingniao.SessionHelper.exe";

    /// <summary>等待助手连上管道的时限(自拉起起计)。</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>等待助手发出 HelperReady 的时限。</summary>
    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>服务发出 SessionEnded 后等助手自行关闭管道的宽限;到期即强制关闭并回收进程。</summary>
    public TimeSpan GracefulCloseTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Job object 缝(M3A-T1):设置时每次拉起把助手进程挂入 KILL_ON_JOB_CLOSE 的 Job object
    /// (服务进程死亡时 OS 兜底终止孤儿助手);null = 不挂。
    /// </summary>
    public IJobObjectSupport? JobObjectSupport { get; init; }

    /// <summary>
    /// 助手 stdout/stderr 的日志文件落点(M3A-T1):每次拉起求值一次(便于按日期轮替),经命令行 <c>--log</c> 开关
    /// 交给助手进程、由助手自行重定向(2026-12 实测:OS 级 stdio 重定向与 WTS 路径必需的交互桌面互斥,
    /// 见 HelperLaunch 类注释);null = 不落盘。
    /// </summary>
    public Func<string>? HelperLogPathProvider { get; init; }
}

/// <summary>
/// 助手通道工厂的生产入口(M2-T7):组合根与 T10 端到端测试经此取得「拉起真实助手进程」的
/// <see cref="IHelperEndpointFactory"/>;测试注入替身时直接构造内部实现。
/// </summary>
[SupportedOSPlatform("windows")]
public static class HelperEndpoints
{
    /// <summary>拉起 <see cref="HelperEndpointOptions.HelperExePath"/> 指定的助手程序。</summary>
    public static IHelperEndpointFactory Launching(HelperEndpointOptions options, ILog log)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(log);
        return new LaunchedHelperEndpointFactory(options, new ProcessHelperLauncher(options), log);
    }
}

/// <summary>助手通道建立失败(M2-T7):管道建不出、助手拉起失败、未按时连上或就绪、首条消息不是 HelperReady。</summary>
public sealed class HelperStartException : Exception
{
    public HelperStartException(string message)
        : base(message)
    {
    }

    public HelperStartException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// 一次会话里「服务 ↔ 助手」的通道(M2-T7)。生产实现 <see cref="LaunchedHelperEndpoint"/> = 命名管道 + 助手进程;
/// 测试以进程内假助手经同一真实协议对接。
/// <para>线程约定:<see cref="ReadAsync"/> 只允许一个读者(协调器的上行泵);写者可多个。</para>
/// </summary>
public interface IHelperEndpoint : IAsyncDisposable
{
    /// <summary>助手进程 Id;进程内实现可为 null。</summary>
    int? HelperProcessId { get; }

    /// <summary>读助手上行的下一条消息(视频帧或控制行)。助手关闭管道抛 <see cref="EndOfStreamException"/>。</summary>
    Task<HelperPipeMessage> ReadAsync(CancellationToken cancellationToken);

    /// <summary>向助手下行一条控制消息(SessionStart / InputBatch …)。</summary>
    Task WriteControlAsync(HelperControlMessage message, CancellationToken cancellationToken);

    /// <summary>
    /// 协议关停:写出 <c>SessionEnded{reason}</c> → 等助手关闭其端(宽限内,期间本方法是管道的唯一读者)→ 关管道 →
    /// 回收助手进程树。<b>调用方须先停止上行泵</b>:会话期的读者是泵,关停期由本方法接管读取,否则没人读到 EOF。
    /// 有界:不依赖调用方的取消令牌;幂等。
    /// </summary>
    Task EndAsync(string reason);
}

/// <summary>为一次会话建立 <see cref="IHelperEndpoint"/>(M2-T7):建管道 → 拉起助手 → 核验身份 → 等 HelperReady → 发 SessionStart。</summary>
public interface IHelperEndpointFactory
{
    /// <exception cref="HelperStartException">通道建立失败(任何一步)。</exception>
    Task<IHelperEndpoint> StartAsync(HelperSessionStart start, CancellationToken cancellationToken);
}

/// <summary>助手进程拉起缝(生产 = <see cref="HelperLaunch"/>)。</summary>
internal interface IHelperLauncher
{
    Task<IHelperProcess> LaunchAsync(string pipeName, CancellationToken cancellationToken);
}

/// <summary>被拉起的助手进程句柄(生产 = 真实进程树;测试 = 进程内替身)。</summary>
internal interface IHelperProcess : IAsyncDisposable
{
    /// <summary>助手进程 Id——服务按它核验连上管道的客户端。</summary>
    int Id { get; }

    /// <summary>结束整棵进程树并等待其退出。</summary>
    Task StopAsync(CancellationToken cancellationToken);
}

/// <summary><see cref="IHelperLauncher"/> 的生产实现:经 <see cref="HelperLaunch.LaunchAsync"/> 拉起真实的助手进程
/// (组合根给定的 Job object 与 stdio 落点随每次拉起传递;落点每次求值,便于按日期轮替)。</summary>
[SupportedOSPlatform("windows")]
internal sealed class ProcessHelperLauncher(HelperEndpointOptions options) : IHelperLauncher
{
    public async Task<IHelperProcess> LaunchAsync(string pipeName, CancellationToken cancellationToken) =>
        new LaunchedProcess(await HelperLaunch.LaunchAsync(
            options.HelperExePath,
            pipeName,
            cancellationToken,
            jobObject: options.JobObjectSupport,
            helperLogPath: options.HelperLogPathProvider?.Invoke()));

    private sealed class LaunchedProcess(Process process) : IHelperProcess
    {
        /// <summary>进程 Id 留底:进程对象释放后不能再向它取 Id。</summary>
        private readonly int _id = process.Id;

        public int Id => _id;

        public async Task StopAsync(CancellationToken cancellationToken) =>
            await HelperLaunch.StopAsync(process, cancellationToken);

        public ValueTask DisposeAsync()
        {
            process.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
