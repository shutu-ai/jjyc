using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Qingniao.Core.Logging;
using Qingniao.Service.Ipc;
namespace Qingniao.Tests;

/// <summary>四级全记录的日志替身(拉起路径的 Info / Warn 都要断言)。</summary>
internal sealed class CapturingLog : ILog
{
    private readonly ConcurrentQueue<string> _debugs = new();
    private readonly ConcurrentQueue<string> _infos = new();
    private readonly ConcurrentQueue<string> _warnings = new();
    private readonly ConcurrentQueue<string> _errors = new();

    public IReadOnlyList<string> Debugs => _debugs.ToArray();

    public IReadOnlyList<string> Infos => _infos.ToArray();

    public IReadOnlyList<string> Warnings => _warnings.ToArray();

    public IReadOnlyList<string> Errors => _errors.ToArray();

    public void Debug(string message) => _debugs.Enqueue(message);

    public void Info(string message) => _infos.Enqueue(message);

    public void Warn(string message) => _warnings.Enqueue(message);

    public void Error(string message, Exception? exception = null) => _errors.Enqueue(exception is null ? message : $"{message}: {exception}");
}

/// <summary>
/// <see cref="IHelperProcessApi"/> 的测试替身(M2-T7,R-P6:两条拉起路径都须经缝可测):
/// 按脚本给出 WTS 令牌查询 / CreateProcessAsUser / CreateProcess 三步的 Win32 结果,并记录调用与收到的命令行。
/// 「创建出的」进程 Id 用本测试进程充当(LaunchAsync 需要一个真实存在的进程来包装)。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FakeHelperProcessApi : IHelperProcessApi
{
    /// <summary>WTSQueryUserToken 的结果:0 = 可用(返回 <see cref="TokenToReturn"/>),其余为 Win32 错误码。</summary>
    public int WtsError { get; init; }

    /// <summary>WTS 路径可用时交出的令牌(真实句柄,用于断言用毕释放)。</summary>
    public SafeAccessTokenHandle? TokenToReturn { get; init; }

    /// <summary>CreateProcessAsUser 的结果:0 = 成功。</summary>
    public int AsUserError { get; init; }

    /// <summary>降级 CreateProcess 的结果:0 = 成功。</summary>
    public int FallbackError { get; init; }

    public int CreatedProcessId { get; init; } = Environment.ProcessId;

    public List<string> Calls { get; } = [];

    public List<string> CommandLines { get; } = [];

    public SafeAccessTokenHandle? TokenPassedToCreateProcessAsUser { get; private set; }

    public bool TryGetActiveSessionToken(out SafeAccessTokenHandle token, out int error)
    {
        Calls.Add("WTSQueryUserToken");
        if (WtsError != 0 || TokenToReturn is null)
        {
            token = SafeAccessTokenHandle.InvalidHandle;
            error = WtsError;
            return false;
        }

        token = TokenToReturn;
        error = 0;
        return true;
    }

    public int TryCreateProcessAsUser(SafeAccessTokenHandle userToken, string commandLine, out SafeProcessHandle? process, out int processId)
    {
        Calls.Add("CreateProcessAsUser");
        TokenPassedToCreateProcessAsUser = userToken;
        CommandLines.Add(commandLine);
        process = AsUserError == 0 ? OpenCurrentProcess() : null; // 失败时不交出句柄(与真实实现同约定)
        processId = CreatedProcessId;
        return AsUserError;
    }

    public int TryCreateProcess(string commandLine, out SafeProcessHandle? process, out int processId)
    {
        Calls.Add("CreateProcess");
        CommandLines.Add(commandLine);
        process = OpenCurrentProcess();
        processId = CreatedProcessId;
        return FallbackError;
    }

    /// <summary>打开本测试进程的一个真实自有句柄(替身交出的「新进程」句柄;被拉起逻辑用毕释放)。</summary>
    private static SafeProcessHandle OpenCurrentProcess() =>
        OpenProcess(ProcessQueryLimitedInformation, false, (uint)Environment.ProcessId);

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);
}

/// <summary>测试用的真实访问令牌句柄(复制当前进程令牌),用来断言拉起路径对句柄的释放。</summary>
[SupportedOSPlatform("windows")]
internal static class TestAccessToken
{
    public static SafeAccessTokenHandle DuplicateCurrentPrimaryToken()
    {
        using var self = WindowsIdentity.GetCurrent();
        if (!DuplicateTokenEx(self.AccessToken, 0, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out var primary))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateTokenEx 失败。");
        return primary;
    }

    private const int SecurityImpersonation = 2;

    private const int TokenPrimary = 1;

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        SafeAccessTokenHandle existingToken,
        int desiredAccess,
        IntPtr tokenAttributes,
        int impersonationLevel,
        int tokenType,
        out SafeAccessTokenHandle primaryToken);
}

/// <summary>
/// <see cref="IJobObjectSupport"/> 的测试替身(M3A-T1):记录挂入调用并给出可观察的「Job 句柄」替身——
/// 挂入即 <see cref="AssignCalls"/> 增一;「句柄释放」(助手退出挂钩 / 调用方显式释放)即 <see cref="Disposals"/> 增一。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FakeJobObjectSupport : IJobObjectSupport
{
    private const int ErrorAccessDenied = 5;

    private readonly bool _assignSucceeds = true;

    /// <summary>按构造参数决定挂入是否「成功」(false = 模拟 OS 拒绝:抛带 Win32 错误码的异常,调用方降级记 Warn)。</summary>
    public FakeJobObjectSupport(bool assignSucceeds = true) => _assignSucceeds = assignSucceeds;

    /// <summary>挂入调用次数。</summary>
    public int AssignCalls { get; private set; }

    /// <summary>「Job 句柄」被释放的次数(助手退出挂钩与显式释放都计入)。</summary>
    public int Disposals { get; private set; }

    public IDisposable AssignProcessToKillOnCloseJob(SafeProcessHandle processHandle)
    {
        AssignCalls++;
        if (!_assignSucceeds)
            throw new Win32Exception(ErrorAccessDenied, "模拟 OS 拒绝挂入 Job object(测试)");
        return new FakeJob(this);
    }

    private sealed class FakeJob(FakeJobObjectSupport owner) : IDisposable
    {
        public void Dispose() => owner.Disposals++;
    }
}
