using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Qingniao.Core.Capture;
using Qingniao.Core.Encode;
using Qingniao.Core.Input;
using Qingniao.Core.Logging;
using Qingniao.SessionHelper;

try
{
    Console.OutputEncoding = Encoding.UTF8;
}
catch
{
    // 被服务拉起时没有控制台(CREATE_NO_WINDOW):编码设置失败属预期,忽略后继续。
}

HelperLaunchArguments arguments;
try
{
    arguments = HelperCommandLine.ParseArguments(args);
}
catch (CommandLineException exception)
{
    Console.Error.WriteLine(exception.Message);
    return CommandLineException.ProcessExitCode;
}

// M3A-T1:服务经 --log 给定 stdout/stderr 落点时,尽早重定向(此后的一切日志——含运行期异常的打印——都落盘)。
// 打不开落点:保持原样继续(尽力而为,不因日志设施阻断会话)。落点路径由服务按拉起日构造(helper-<date>.log 轮替)。
if (arguments.LogPath is { } logPath)
    _ = HelperLogRedirect.TryApply(logPath);
var pipeName = arguments.PipeName;

var log = Log.ForComponent(HelperSessionWorker.ComponentName);
Program.DeclarePerMonitorV2Awareness(log); // 先于任何 DXGI / SendInput 调用

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true; // 接管 Ctrl+C,走优雅收尾(向服务报告 shutdown)
    stop.Cancel();
};

// ------------------------------------------------ 组装真实实现。worker 持有通道 / 采集 / 编码器,会话结束或退出时全部释放
var channel = new HelperChannel(pipeName);
await using var worker = new HelperSessionWorker(
    channel,
    new DesktopDuplicationCapture(log),
    new MediaFoundationH264Encoder(log),
    new SendInputInjector(),
    log);

try
{
    var result = await worker.RunAsync(stop.Token);
    return result.IsFailure ? 1 : 0; // 对端结束 / 分辨率变化 / 宿主取消都是正常收场
}
catch (Exception exception) when (exception is not OutOfMemoryException)
{
    log.Error("会话助手异常退出。", exception);
    return 1;
}

// 组合根触碰 Windows 专用的命名管道 / DXGI / SendInput / DPI API:顶层语句生成的 Program 类在此以 partial 声明补上类级平台标注
// (与 T4 / T5 / T7 的类级标注先例一致;不做程序集级标注——那会把本程序集里的平台中立类型也一并标成 Windows 专用)。
/// <summary>会话助手进程的组合根(M2-T8):解析 <c>--pipe</c>(与 M3A-T1 的可选 <c>--log</c>)、声明 DPI 感知、以真实实现运行一次会话。</summary>
[SupportedOSPlatform("windows")]
internal partial class Program
{
    /// <summary>DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2((DPI_AWARENESS_CONTEXT)-4,windef.h)。</summary>
    private static nint PerMonitorAwareV2 => -4;

    /// <summary>
    /// 进程启动即声明 Per-Monitor-V2 DPI 感知(T5 接口须知第 4 条):DPI 不感知的进程里 DXGI 的桌面坐标会被虚拟化
    /// (T5 实测 2560x1440 被报成 1707x960),采集分辨率与鼠标绝对坐标的映射都会跟着失真。必须先于任何 DXGI / SendInput 调用;
    /// 宿主已先行定型时会失败,只记 Debug,不阻断启动。
    /// </summary>
    private static void DeclarePerMonitorV2Awareness(ILog log)
    {
        try
        {
            if (SetProcessDpiAwarenessContext(PerMonitorAwareV2))
                return;

            log.Debug($"声明 Per-Monitor-V2 DPI 感知未生效(Win32={Marshal.GetLastWin32Error()})。");
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            log.Debug($"当前系统不提供 SetProcessDpiAwarenessContext:{exception.GetType().Name}。");
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(nint value);
}

// 跟在 Program 之后声明的类型必须显式落进命名空间:顶层语句所在的编译单元里不写命名空间的类型会进全局命名空间,
// 同名类型(如此处的 CommandLineException,服务程序集里也有一个)会被别的程序集在查 using 之前、按「逐层向外找
// 命名空间成员」的规则先行命中,悄悄改变它们的名字绑定(本任务的全量门实测:既有 ServiceCommandLineTests 12 项失败)。
namespace Qingniao.SessionHelper
{
    /// <summary>命令行无法解析:消息可直接呈现给操作者,退出码 2(与服务进程的参数错误同口径)。</summary>
    public sealed class CommandLineException(string message) : Exception(message)
    {
        /// <summary>与既有参数错误一致的进程退出码。</summary>
        public const int ProcessExitCode = 2;
    }

    /// <summary>
    /// 会话助手进程的命令行解析(M2-T8;<c>--log</c> 为 M3A-T1 扩展)。<c>--pipe &lt;name&gt;</c>(服务在拉起助手时给出,T7 的
    /// 命令行固定带此参数)与可选的 <c>--log &lt;path&gt;</c>(M3A-T1:stdout/stderr 日志落点,助手自行重定向);
    /// 两者也接受 <c>--&lt;开关&gt;=&lt;值&gt;</c> 形态。参数错误在任何初始化之前以 <see cref="CommandLineException"/> 报出。
    /// </summary>
    public static class HelperCommandLine
    {
        /// <summary>管道名开关(与 T7 <c>HelperLaunch.PipeArgumentName</c> 同值:助手不链接服务程序集,各写一份字面量)。</summary>
        public const string PipeArgumentName = "--pipe";

        /// <summary>日志落点开关(与 M3A-T1 <c>HelperLaunch.LogArgumentName</c> 同值,同上各写一份字面量)。</summary>
        public const string LogArgumentName = "--log";

        private const string Supported =
            "用法: Qingniao.SessionHelper --pipe <name> [--log <path>](name 为服务建立的管道名 qingniao-helper-<sessionId>;path 为 stdout/stderr 日志落点)";

        /// <summary>解析出管道名(--log 由调用方按需另取)。</summary>
        /// <exception cref="CommandLineException">缺少 <c>--pipe</c>、值为空、重复给出,或有无法识别的参数。</exception>
        public static string Parse(string[] args) => ParseArguments(args).PipeName;

        /// <summary>解析出全部参数:管道名与可选的日志落点。</summary>
        /// <exception cref="CommandLineException">缺少 <c>--pipe</c>、任一值为空、重复给出,或有无法识别的参数。</exception>
        public static HelperLaunchArguments ParseArguments(string[] args)
        {
            ArgumentNullException.ThrowIfNull(args);
            string? pipeName = null;
            string? logPath = null;
            for (var index = 0; index < args.Length; index++)
            {
                var argument = args[index];
                if (argument == PipeArgumentName || argument == LogArgumentName)
                {
                    if (index + 1 >= args.Length)
                        throw new CommandLineException($"错误: {argument} 需要一个值参数。{Supported}");
                    var name = TakeValue(argument, args[++index], argument == PipeArgumentName ? pipeName : logPath);
                    if (argument == PipeArgumentName)
                        pipeName = name;
                    else
                        logPath = name;
                }
                else if (argument.StartsWith(PipeArgumentName + "=", StringComparison.Ordinal))
                {
                    pipeName = TakeValue(PipeArgumentName, argument[(PipeArgumentName.Length + 1)..], pipeName);
                }
                else if (argument.StartsWith(LogArgumentName + "=", StringComparison.Ordinal))
                {
                    logPath = TakeValue(LogArgumentName, argument[(LogArgumentName.Length + 1)..], logPath);
                }
                else
                {
                    throw new CommandLineException($"错误: 无法识别的参数 \"{argument}\"。{Supported}");
                }
            }

            return new HelperLaunchArguments(
                pipeName ?? throw new CommandLineException($"错误: 缺少 {PipeArgumentName} <name>。{Supported}"),
                logPath);
        }

        private static string TakeValue(string argumentName, string value, string? existing)
        {
            if (existing is not null)
                throw new CommandLineException($"错误: {argumentName} 只能给出一次。{Supported}");
            var name = value.Trim();
            if (name.Length == 0)
                throw new CommandLineException($"错误: {argumentName} 的值不能为空。{Supported}");
            return name;
        }
    }

    /// <summary>助手进程的启动参数(M3A-T1):管道名与可选的 stdout/stderr 日志落点(null = 服务未要求落盘)。</summary>
    public sealed record HelperLaunchArguments(string PipeName, string? LogPath);
}
