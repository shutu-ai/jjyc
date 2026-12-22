using System.Runtime.Versioning;
using System.Text;
using Qingniao.Service;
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
    // M3-T13:SCM 宿主形态(安装为 Windows 服务后由 SCM 拉起;binPath 携带 --service,见 scripts/service-install.ps1)。
    // 阻塞至服务停止并交出进程退出码(优雅停止 = 0;后台致命故障在宿主内按非零码结束以触发 SCM 失败恢复,不回到这里)。
    return JjycServiceHost.Run(launch);
}

// 控制台形态(dev / Live):日志落点 = 现状(logFilePath: null → stdout/stderr 原样直写,与有无控制台窗口
// 无关——审查修复 #1);HasConsole 探针仅喂询问通道兜底(T6)。见 ServiceComposition.Build。
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // 接管 Ctrl+C,走优雅停止
    cts.Cancel();
};

ServiceApp app;
try
{
    app = ServiceComposition.Build(launch, TrustBroker.DetectHasConsole(), logFilePath: null);
}
catch (ServiceStartupException ex)
{
    Console.Error.WriteLine(ex.Message); // 启动类故障:消息与退出码沿用既有控制台口径(组合根内逐字组装)
    return ex.ExitCode;
}

var exitCode = await app.RunAsync(cts.Token);
await app.DisposeAsync(); // RunAsync 已做优雅收尾,这里收拢其余资源(会话服务端 / 发现 / 通告 / admin / ygg 宿主)
return exitCode;

// 组合根触碰 Windows 专用的 QUIC 载体 / 命名管道 / WTS API:顶层语句生成的 Program 类在此以 partial 声明补上类级平台标注
// (与 T4/T5 的类级标注先例一致;不做程序集级标注——那会把本程序集里的平台中立类型也一并标成 Windows 专用,
// 其消费方随之全部报 CA1416)。
/// <summary>被控端服务进程入口(M3-T13 起双形态:控制台 dev/Live 形态 + <c>--service</c> SCM 服务形态)。</summary>
[SupportedOSPlatform("windows")]
internal partial class Program
{
}
