using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Qingniao.ViewerCore;
using Qingniao.ViewerCore.Timing;

namespace Qingniao.Viewer;

/// <summary>
/// 无窗复测(M2-T10 Step 4 的命令行入口):解析参数 → 取查看端身份 → 解析目标 → <see cref="HeadlessViewRunner"/> 跑一段会话 →
/// 把 M2-L 的各列测得值打到标准输出。不建任何窗口、不呈现,解出的帧计数后即释放——所以「呈现 fps」这一列在无窗模式里是
/// <b>解码帧率</b>;真正的呈现帧率以 WPF 窗口状态条为准。
/// <para>Ctrl+C 提前结束:运行以 <see cref="OperationCanceledException"/> 收场、不出测量结果(半截会话不是一次测量),退出码 1。</para>
/// <para>M3A-T10 起 exe 为 WinExe(控制台子系统 → GUI 子系统):进程不再自带控制台,控制台模式(--headless / 帮助)
/// 先经 <see cref="AttachParentConsole"/> 挂回父控制台恢复输出;<c>dotnet run</c> / 资源管理器双击启动时控制台窗口
/// 消失属预期(runbook 已注明)。</para>
/// </summary>
internal static class HeadlessMode
{
    /// <summary>AttachConsole 的特殊进程 id:挂到启动本进程的父进程控制台。</summary>
    private const uint AttachParentProcess = unchecked(0xFFFFFFFF);

    /// <summary>
    /// 把输出挂回父控制台并恢复 UTF-8(WinExe 切换后控制台模式的恢复步;M3A-T10):
    /// 无父控制台(资源管理器 / 双击)或已重定向时静默放行——重定向场景标准流照常可用。
    /// </summary>
    public static void AttachParentConsole()
    {
        if (!AttachConsole(AttachParentProcess))
            return; // 无父控制台可挂:输出落重定向流或无处可落,均不阻断

        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch (Exception exception) when (exception is IOException)
        {
            // 控制台编码设置失败(如重定向环境不支持)时忽略,继续运行
        }
    }

    public static async Task<int> RunAsync(string[] args)
    {
        HeadlessCommandLine command;
        try
        {
            command = HeadlessCommandLineParser.Parse(args);
        }
        catch (HeadlessCommandLineException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return HeadlessCommandLineException.ProcessExitCode;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"错误: 参数无法解析:{exception.GetType().Name}:{exception.Message}");
            return HeadlessCommandLineException.ProcessExitCode;
        }

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true; // 接管 Ctrl+C:会话以取消收场,被控端随即察觉断开
            stop.Cancel();
        };

        try
        {
            var remote = await ViewerTarget.ResolveAsync(command.Remote, stop.Token).ConfigureAwait(false);
            var identity = ViewerIdentity.Load(command.IdentityDirectory);
            Console.WriteLine(
                $"无窗复测:目标 {remote};对端指纹 {command.ExpectedRemoteFingerprint};本机指纹 {identity.Fingerprint};" +
                $"时长 {command.Seconds} s,输入探测间隔 {command.ProbeIntervalMilliseconds} ms");

            var result = await HeadlessViewRunner.RunAsync(command.ToOptions(identity, remote), stop.Token).ConfigureAwait(false);
            WriteMeasurements(result);
            return result.CompletedDuration ? 0 : 1;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Console.Error.WriteLine("无窗复测:已取消(Ctrl+C);本次未跑满时长,不出测量结果。");
            return 1;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"无窗复测失败:{exception.GetType().Name}:{exception.Message}");
            return 1;
        }
    }

    /// <summary>M2-L 口径分列:输入响应 RTT / 查看端呈现段 / 帧间隔(发送端域)/ 呈现帧率 / 网络 RTT(无载体)。只测得并记录,不设阈值。</summary>
    private static void WriteMeasurements(HeadlessResult result)
    {
        Console.WriteLine($"会话时长 {result.Duration.TotalSeconds:F2} s;呈现 {result.FramesPresented} 帧({result.FramesPerSecond:F1} fps,无窗 = 解码帧率)");
        WriteColumn("输入响应 RTT(查看端时钟;空批次探测,覆盖网络 + 服务 / 助手中继全程)", result.Latency, "ms");
        WriteColumn("查看端呈现段(解码,无窗)", result.PresentSegment, "ms");
        WriteColumn("帧间隔(发送端域 captureTicks)", result.FrameIntervals, "ms");
        Console.WriteLine("网络 RTT(ping):未测得——M2 控制协议没有 ping / pong 载体");
        Console.WriteLine($"会话结束原因:{result.SessionEndReason}{(result.CompletedDuration ? "(时长跑满,调用方收场)" : string.Empty)}");
    }

    private static void WriteColumn(string name, LatencyStats stats, string unit) =>
        Console.WriteLine($"{name}:P50 {stats.P50Ms:F2} / P95 {stats.P95Ms:F2} / P99 {stats.P99Ms:F2} {unit}(样本 {stats.Count})");

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);
}
