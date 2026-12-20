// Live 端到端(M2-T10)用的被控端服务进程编排:启动真实的 Qingniao.Service(临时配置),逐行收集其 stdout / stderr,
// 按「带上限的条件等待」从中取启动横幅、会话状态跃迁与助手进程号;结束时结束整棵进程树。进程随时可能退出,
// 一切等待都有期限且在进程退出时立即以带输出尾迹的异常收场(不靠固定睡眠)。
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Qingniao.Core.Logging;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

/// <summary>服务启动横幅:本机 overlay 地址、应用指纹、助手程序路径。</summary>
internal sealed record ServiceStartupInfo(IPAddress OverlayAddress, string Fingerprint, string HelperPath);

/// <summary>
/// 一次会话状态跃迁(来自服务日志的 <c>[session] 状态:前 → 后</c> 行)。<paramref name="Index"/> 是它的<b>跃迁序号</b>:
/// 按跃迁计数(不按日志行计)、从 0 起,等于它此后在 <see cref="LiveServiceProcess.Transitions"/> 里的位置——
/// 「此刻已见到的跃迁数」因此恰好是下一条跃迁的序号。
/// </summary>
internal sealed record ServiceStateTransition(int Index, SessionState From, SessionState To);

/// <summary>解析 Qingniao.Service 的控制台输出(格式以 Service 的 Program.cs 与 SessionCoordinator 的日志为准)。</summary>
internal static class ServiceOutput
{
    private static readonly Regex OverlayAddressLine = new(@"\[qng\] 本机地址:\s*(\S+)", RegexOptions.Compiled);

    private static readonly Regex FingerprintLine = new(@"\[qng\] 本机指纹:\s*([0-9A-Fa-f]{16})", RegexOptions.Compiled);

    private static readonly Regex HelperPathLine = new(@"助手程序:\s*(.+?)\s*$", RegexOptions.Compiled);

    private static readonly Regex StateTransitionLine = new(@"\[session\] 状态:(\w+) → (\w+)", RegexOptions.Compiled);

    private static readonly Regex HelperPidLine = new(@"\[helper-launch\] .*拉起\((?:服务形态,)?pid=(\d+)\)", RegexOptions.Compiled);

    private static readonly Regex SchedulerReadyLine = new(@"\[session\] 会话调度已就绪", RegexOptions.Compiled);

    private static readonly Regex TrustPromptLine = new(@"\[session\] 未知设备请求连接", RegexOptions.Compiled);

    /// <summary>读启动横幅里的本机 overlay 地址(IPv6);不是这一行返回 null。</summary>
    public static IPAddress? ReadOverlayAddress(string line)
    {
        var match = OverlayAddressLine.Match(line);
        return match.Success && IPAddress.TryParse(match.Groups[1].Value, out var address) ? address : null;
    }

    /// <summary>读启动横幅里的被控端指纹(小写 16 位十六进制);不是这一行返回 null。</summary>
    public static string? ReadFingerprint(string line)
    {
        var match = FingerprintLine.Match(line);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    /// <summary>读启动横幅里服务实际使用的助手程序路径;不是这一行返回 null。</summary>
    public static string? ReadHelperPath(string line)
    {
        var match = HelperPathLine.Match(line);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>读一行会话状态跃迁日志(序号留给收集方按跃迁赋予,这里恒为 0);不是跃迁行或状态名未知返回 null。</summary>
    public static ServiceStateTransition? ReadStateTransition(string line)
    {
        var match = StateTransitionLine.Match(line);
        if (!match.Success
            || !Enum.TryParse<SessionState>(match.Groups[1].Value, out var from)
            || !Enum.TryParse<SessionState>(match.Groups[2].Value, out var to))
        {
            return null;
        }

        return new ServiceStateTransition(0, from, to);
    }

    /// <summary>读助手拉起日志里的进程号(服务形态与 dev 降级两种措辞);不是这一行返回 null。</summary>
    public static int? ReadHelperPid(string line)
    {
        var match = HelperPidLine.Match(line);
        return match.Success && int.TryParse(match.Groups[1].Value, out var pid) ? pid : null;
    }

    /// <summary>是否为「会话调度已就绪」日志(监听已起,可以连接)。</summary>
    public static bool IsSchedulerReady(string line) => SchedulerReadyLine.IsMatch(line);

    /// <summary>是否为「未知设备请求连接」日志(信任列表没起作用才会出现)。</summary>
    public static bool IsTrustPrompt(string line) => TrustPromptLine.IsMatch(line);
}

/// <summary>
/// 真实的被控端服务进程:<c>Qingniao.Service --config &lt;临时配置&gt; --trust-list &lt;预置信任列表&gt;</c>,不传 --helper
/// (验证服务默认从自身输出目录拉起助手)。stdout / stderr(服务日志走 stderr,UTF-8)逐行收集;等待 = 带期限的条件等待,
/// 每来一行新日志或进程退出都会重新探测,进程一退出即以带输出尾迹的异常结束等待。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class LiveServiceProcess : IAsyncDisposable
{
    /// <summary>服务日志行数的保留上限(诊断尾迹用)。</summary>
    private const int MaxRetainedLines = 2000;

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

    private readonly object _signalGate = new();

    private readonly ConcurrentQueue<string> _lines = new();

    private readonly ConcurrentQueue<ServiceStateTransition> _transitions = new();

    private TaskCompletionSource _signal = NewSignal();

    private Process? _process;

    private Task? _readers;

    private int _transitionCount;

    private int _stopped;

    private readonly bool _detached;

    private LiveServiceProcess(Process process, int id)
    {
        _process = process;
        Id = id;
    }

    private LiveServiceProcess()
    {
        _detached = true;
    }

    /// <summary>
    /// 不挂进程的实例(仅测试用):用 <see cref="AppendLine"/> 把日志行喂进来,验证跃迁等待的逻辑;
    /// 没有进程可退出,永远视作「仍在运行」。
    /// </summary>
    internal static LiveServiceProcess Detached() => new();

    /// <summary>喂入一行服务输出(与读流收到一行等效);返回后等待者会被唤醒。仅 <see cref="Detached"/> 实例用。</summary>
    internal void AppendLine(string line) => Append(line);

    /// <summary>启动服务进程并立即返回;就绪与否由 <see cref="WaitForStartupAsync"/> 判定。</summary>
    public static LiveServiceProcess Start(E2EEnvironment environment)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = environment.ServiceExePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, // 服务启动即把控制台编码设为 UTF-8;重定向时两个流都是 UTF-8(本机实测)
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            WorkingDirectory = environment.RootDirectory,
        };
        startInfo.ArgumentList.Add("--config");
        startInfo.ArgumentList.Add(environment.ConfigPath);
        startInfo.ArgumentList.Add("--trust-list");
        startInfo.ArgumentList.Add(environment.TrustListPath);
        startInfo.Environment[Log.EnvVarName] = "Info"; // 不受操作者全局的日志级别影响:状态跃迁是 Info 级

        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"服务进程未能启动:{environment.ServiceExePath}");
            }
        }
        catch
        {
            process.Dispose();
            throw;
        }

        var service = new LiveServiceProcess(process, process.Id);
        try
        {
            process.StandardInput.Close(); // 没有标准输入:万一出现信任询问,服务按「输入已结束 → 拒绝」立即收场,而不是等 60 秒
            process.Exited += service.OnProcessExited;
            process.EnableRaisingEvents = true;
            service._readers = Task.WhenAll(
                service.ReadLinesAsync(process.StandardOutput),
                service.ReadLinesAsync(process.StandardError));
        }
        catch
        {
            _ = service.StopAsync();
            throw;
        }

        return service;
    }

    /// <summary>服务进程号。</summary>
    public int Id { get; }

    /// <summary>进程是否已退出。</summary>
    public bool HasExited
    {
        get
        {
            if (_process is null)
            {
                return !_detached; // 已停止的实例:进程确已退出;不挂进程的测试实例:视作仍在运行
            }

            try
            {
                return _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true; // 进程对象已释放(已停止)
            }
        }
    }

    /// <summary>退出码(尚未退出为 null)。</summary>
    public int? ExitCode
    {
        get
        {
            try
            {
                return _process is { HasExited: true } ? _process.ExitCode : null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    /// <summary>已收到的日志行快照(stdout 与 stderr 按到达序混排)。</summary>
    public IReadOnlyList<string> Lines => _lines.ToArray();

    /// <summary>已观察到的会话状态跃迁,按跃迁序号(= 到达序)排列。</summary>
    public IReadOnlyList<ServiceStateTransition> Transitions =>
        _transitions.ToArray().OrderBy(transition => transition.Index).ToArray();

    /// <summary>等待启动横幅与监听就绪:overlay 地址、指纹、助手路径、会话调度已就绪。服务中途退出即抛(带输出尾迹)。</summary>
    public async Task<ServiceStartupInfo> WaitForStartupAsync(TimeSpan timeout)
    {
        var overlayLine = await FirstLineAsync(
            line => ServiceOutput.ReadOverlayAddress(line) is not null,
            "启动横幅「本机地址」(yggdrasil admin 就绪)",
            timeout);
        var fingerprintLine = await FirstLineAsync(
            line => ServiceOutput.ReadFingerprint(line) is not null,
            "启动横幅「本机指纹」",
            timeout);
        var helperLine = await FirstLineAsync(
            line => ServiceOutput.ReadHelperPath(line) is not null,
            "启动横幅「助手程序」",
            timeout);
        await FirstLineAsync(
            ServiceOutput.IsSchedulerReady,
            "「会话调度已就绪」(QUIC 监听已起)",
            timeout);
        return new ServiceStartupInfo(
            ServiceOutput.ReadOverlayAddress(overlayLine)!,
            ServiceOutput.ReadFingerprint(fingerprintLine)!,
            ServiceOutput.ReadHelperPath(helperLine)!);
    }

    /// <summary>
    /// 等「此后的」跃迁到 <paramref name="to"/>:<paramref name="afterIndex"/> 传此刻已见到的跃迁数(= <see cref="Transitions"/> 的 Count)
    /// 或某条跃迁的序号,只有序号不早于它的跃迁才算——此前(例如上一个会话)的同名跃迁不会被当成本次的。
    /// 带上限;到期抛 TimeoutException。
    /// </summary>
    public Task<ServiceStateTransition> WaitForStateAsync(SessionState to, int afterIndex, TimeSpan timeout) =>
        WaitForAsync(
            () => Transitions.FirstOrDefault(transition => transition.Index >= afterIndex && transition.To == to),
            $"状态跃迁到 {to}(序号 ≥ {afterIndex};当前已见到 {DescribeTransitions()})",
            timeout);

    /// <summary>等第一条满足 <paramref name="predicate"/> 的日志行出现并返回它。</summary>
    private Task<string> FirstLineAsync(Func<string, bool> predicate, string what, TimeSpan timeout) =>
        WaitForAsync(
            () => _lines.FirstOrDefault(line => predicate(line)),
            what,
            timeout);

    /// <summary>等待助手拉起日志出现并取其进程号(只在 <paramref name="afterLineCount"/> 行之后的日志里找)。</summary>
    public async Task<int> WaitForHelperPidAsync(int afterLineCount, TimeSpan timeout) =>
        await WaitForValueAsync<int>(
            () => _lines.Skip(afterLineCount).Select(ServiceOutput.ReadHelperPid).FirstOrDefault(pid => pid is not null),
            "助手拉起日志(pid)",
            timeout);

    /// <summary>
    /// 等助手拉起日志出现,并趁它还活着拿到它的进程句柄(在会话进行中调用):之后对它退出的判定只看这个进程对象,
    /// 不受进程号被复用的影响。
    /// </summary>
    public async Task<Process> WaitForHelperAsync(int afterLineCount, TimeSpan timeout)
    {
        var helper = Process.GetProcessById(await WaitForHelperPidAsync(afterLineCount, timeout));
        try
        {
            _ = helper.SafeHandle; // 立刻打开并持有句柄
            return helper;
        }
        catch
        {
            helper.Dispose();
            throw;
        }
    }

    /// <summary>是否出现过信任询问(信任列表预置失败才会出现)。</summary>
    public bool TrustPromptSeen => _lines.Any(ServiceOutput.IsTrustPrompt);

    /// <summary>最近若干行日志(诊断用)。</summary>
    public string Tail(int maxLines = 60) =>
        string.Join(Environment.NewLine, _lines.ToArray().TakeLast(maxLines));

    /// <summary>
    /// 带期限的条件等待(引用类型):条件成立即返回;进程已退出立即抛出(带退出码与输出尾迹);到期抛 TimeoutException(带输出尾迹)。
    /// 每来一行新日志或进程退出都会重新探测。
    /// </summary>
    public async Task<T> WaitForAsync<T>(Func<T?> probe, string what, TimeSpan timeout)
        where T : class
    {
        T? found = null;
        await WaitCoreAsync(() => (found = probe()) is not null, what, timeout);
        return found!;
    }

    /// <summary>值类型版本(见 <see cref="WaitForAsync{T}"/>)。</summary>
    public async Task<T> WaitForValueAsync<T>(Func<T?> probe, string what, TimeSpan timeout)
        where T : struct
    {
        T? found = null;
        await WaitCoreAsync(() => (found = probe()) is not null, what, timeout);
        return found!.Value;
    }

    private async Task WaitCoreAsync(Func<bool> probe, string what, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var version = TakeSignal(); // 先取信号再探测:两步之间到达的行不会漏
            if (probe())
            {
                return;
            }

            EnsureRunningOrThrow();
            var remaining = timeout - watch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException($"等待{what}超时({timeout.TotalSeconds:0} s)。服务输出尾迹:{Environment.NewLine}{Tail()}");
            }

            await version.Task.WaitAsync(remaining);
        }
    }

    /// <summary>结束整棵服务进程树(服务、它拉起的 yggdrasil 与会话助手),等它退出并收好读流;幂等。</summary>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        var process = _process;
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync().WaitAsync(StopTimeout);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or TimeoutException)
        {
            // 已自行退出 / 系统级拒绝 / 等待超时:目标状态一致,继续收尾
        }

        if (_readers is { } readers)
        {
            await SignalCompletionAsync(readers);
        }

        process.Exited -= OnProcessExited;
        process.Dispose();
        _process = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private string DescribeTransitions() =>
        _transitions.IsEmpty ? "尚无跃迁" : string.Join(" → ", Transitions.Select(transition => transition.To));

    private void EnsureRunningOrThrow()
    {
        if (!HasExited)
        {
            return;
        }

        throw new InvalidOperationException(
            $"被控端服务进程已退出(退出码 {ExitCode?.ToString() ?? "未知"});服务输出尾迹:{Environment.NewLine}{Tail()}");
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TaskCompletionSource TakeSignal()
    {
        lock (_signalGate)
        {
            return _signal;
        }
    }

    private void SignalAll()
    {
        lock (_signalGate)
        {
            _signal.TrySetResult();
            _signal = NewSignal();
        }
    }

    private void OnProcessExited(object? sender, EventArgs eventArgs)
    {
        SignalAll(); // 进程退出:让所有在等的条件立即复核(它们会发现进程已退出)
        _ = SignalCompletionAsync(_readers ?? Task.CompletedTask);
    }

    private void Append(string line)
    {
        if (_lines.Count < MaxRetainedLines)
        {
            _lines.Enqueue(line);
        }

        if (ServiceOutput.ReadStateTransition(line) is { } transition)
        {
            // 序号按跃迁计(不按日志行计):第 n 条跃迁的 Index = n,等于它在 Transitions 里的位置。
            // (审查修复波 I-1:此前取日志行号,「此后的跃迁」会被上一个会话里行号更大的同名跃迁满足。)
            _transitions.Enqueue(transition with { Index = Interlocked.Increment(ref _transitionCount) - 1 });
        }

        SignalAll();
    }

    /// <summary>逐行读一个流直到对端关闭;进程被结束时管道断裂属预期。</summary>
    private async Task ReadLinesAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                Append(line);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 管道随进程结束而关闭
        }
    }

    private static async Task SignalCompletionAsync(Task readers)
    {
        try
        {
            await readers.WaitAsync(StopTimeout);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            // 进程被结束时管道断裂属预期;读流迟迟不结束(有后代进程握着管道)也不再等
        }
    }
}
