using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Qingniao.Core.Logging;

namespace Qingniao.Service.Ipc;

/// <summary>助手进程拉起失败(M2-T7):两条路径(WTS 用户令牌 / 当前进程身份)都失败,或入参非法。<see cref="NativeErrorCode"/> 为最后一步的 Win32 错误码(无则为 0)。</summary>
public sealed class HelperLaunchException : Exception
{
    public HelperLaunchException(string message, int nativeErrorCode)
        : base(message)
    {
        NativeErrorCode = nativeErrorCode;
    }

    public HelperLaunchException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>最后一步原生调用的 Win32 错误码;非原生失败为 0。</summary>
    public int NativeErrorCode { get; }
}

/// <summary>助手拉起所依赖的原生 API 缝(M2-T7,R-P6:两条路径都必须可在测试中走到)。</summary>
internal interface IHelperProcessApi
{
    /// <summary>WTSQueryUserToken(活动控制台会话):成功返回 true 与该会话用户的主令牌;失败返回 false 与 Win32 错误码。</summary>
    bool TryGetActiveSessionToken(out SafeAccessTokenHandle token, out int error);

    /// <summary>CreateProcessAsUser:以指定用户令牌创建进程。返回 0 表示成功,<paramref name="process"/> 为新进程句柄(调用方释放)。</summary>
    int TryCreateProcessAsUser(SafeAccessTokenHandle userToken, string commandLine, out SafeProcessHandle? process, out int processId);

    /// <summary>CreateProcess(当前进程身份,dev 降级形态)。返回 0 表示成功。</summary>
    int TryCreateProcess(string commandLine, out SafeProcessHandle? process, out int processId);
}

/// <summary>
/// 会话助手拉起与回收(M2-T7,裁定 R-P6)。
/// <para><b>两条路径</b>:先试 <c>WTSQueryUserToken</c>(活动控制台会话的用户主令牌)+ <c>CreateProcessAsUser</c>——服务形态
/// (SESSION 0 中的服务替交互用户在其实时会话内启动助手);该路径需要 SE_TCB 特权(仅 SYSTEM / 服务持有),
/// dev 控制台进程里必然失败,于是降级为当前进程身份直接 <c>CreateProcess</c>(同用户,dev 形态),并记 <c>Warn</c> 注明降级。
/// 任一步失败都降级;两步都失败抛 <see cref="HelperLaunchException"/>。两条路径都经 <see cref="IHelperProcessApi"/> 缝,
/// 测试以替身各自走通。</para>
/// <para><b>进程参数</b>:命令行为 <c>"&lt;helperExePath&gt;" --pipe &lt;pipeName&gt; [--log &lt;logPath&gt;]</c>
/// (T8:助手进程参数 --pipe;--log 为 M3A-T1 的可选日志落点,助手自行把 stdout/stderr 重定向到该文件。
/// 2026-12 尖刺实测(dev 控制台进程经 CreateProcessW 以当前进程身份创建;CreateProcessAsUser 需服务特权,未实测):
/// STARTF_USESTDHANDLES——文件句柄或匿名管道句柄、含/不含 PROC_THREAD_ATTRIBUTE_HANDLE_LIST、
/// CREATE_NO_WINDOW 或 DETACHED_PROCESS、hStdInput NULL 或 NUL,各形态遍历——与 lpDesktop=winsta0\default 并用时,
/// 新进程一律以 0xC0000142 初始化失败且输出零落盘;同一形态去掉 lpDesktop 即一切正常。lpDesktop 是把助手放进
/// 交互桌面所必需,故 OS 级 stdio 重定向按此实测不可用,落点改经参数传递、由助手进程自行重定向)。
/// 新进程不继承任何句柄(服务端的管道句柄、密钥文件句柄都不外泄),无窗口。</para>
/// <para><b>安全边界</b>:助手只拿到管道名;私钥永远只在本服务进程内,助手不接触任何私钥。</para>
/// <para><b>回收</b>:<see cref="StopAsync(Process, CancellationToken)"/> 结束整棵进程树(助手若再派生子进程一并回收),
/// 会话结束时由协调器调用。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public static class HelperLaunch
{
    /// <summary>助手进程接收管道名的命令行开关(T8:启动即以 <c>--pipe &lt;name&gt;</c> 连管道并发 HelperReady)。</summary>
    public const string PipeArgumentName = "--pipe";

    /// <summary>助手 stdout/stderr 日志落点的命令行开关(M3A-T1:助手进程自行把 stdout/stderr 重定向到该文件,追加写)。</summary>
    public const string LogArgumentName = "--log";

    /// <summary>等待助手进程退出的默认时限。</summary>
    public static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(5);

    /// <summary>拉起助手进程:先 WTS 用户令牌(服务形态),失败降级当前进程身份(dev 形态)。返回的进程由调用方负责回收与释放。</summary>
    public static Task<Process> LaunchAsync(string helperExePath, string pipeName, CancellationToken cancellationToken) =>
        LaunchAsync(helperExePath, pipeName, cancellationToken, jobObject: null, helperLogPath: null);

    /// <summary>
    /// 拉起助手进程(可选 Job object 与日志落点):<paramref name="jobObject"/> 非空时把助手进程挂入 KILL_ON_JOB_CLOSE 的
    /// Job object(服务死亡时 OS 兜底回收孤儿助手);<paramref name="helperLogPath"/> 非空时经命令行开关 <see cref="LogArgumentName"/>
    /// 把落点交给助手,由助手进程自行把 stdout/stderr 追加重定向到该文件(路径由调用方按需带日期轮替)。
    /// 两者的失败都只降级并记 Warn,不阻断拉起。返回的进程由调用方负责回收与释放。
    /// </summary>
    public static Task<Process> LaunchAsync(
        string helperExePath,
        string pipeName,
        CancellationToken cancellationToken,
        IJobObjectSupport? jobObject = null,
        string? helperLogPath = null) =>
        Task.FromResult(Launch(
            helperExePath, pipeName, new WindowsHelperProcessApi(), Log.ForComponent("service.helper-launch"),
            cancellationToken, jobObject, helperLogPath));

    /// <summary>拉起助手进程(带 API 缝与日志缝的入口,测试两条路径用)。原生创建本身是同步调用,无异步阶段。</summary>
    internal static Process Launch(
        string helperExePath,
        string pipeName,
        IHelperProcessApi api,
        ILog log,
        CancellationToken cancellationToken,
        IJobObjectSupport? jobObject = null,
        string? helperLogPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(helperExePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(log);
        if (helperLogPath is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(helperLogPath);
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(helperExePath))
            throw new FileNotFoundException($"助手程序不存在:{helperExePath}", helperExePath);

        var commandLine = BuildCommandLine(helperExePath, pipeName, helperLogPath);

        // 1) 服务形态:活动会话用户令牌 + CreateProcessAsUser
        if (api.TryGetActiveSessionToken(out var userToken, out var wtsError))
        {
            using (userToken)
            {
                var asUserError = api.TryCreateProcessAsUser(userToken, commandLine, out var process, out var processId);
                if (asUserError == 0)
                {
                    log.Info($"[helper-launch] 助手已经活动会话用户令牌拉起(服务形态,pid={processId}):{commandLine}");
                    return FinishLaunch(jobObject, process!, processId, log); // 成功才交出句柄(缝的约定)
                }

                log.Warn($"[helper-launch] CreateProcessAsUser 失败(Win32={asUserError}),降级为当前进程身份直接拉起(dev 形态)。");
            }
        }
        else
        {
            log.Warn(
                $"[helper-launch] WTSQueryUserToken 不可用(Win32={wtsError};需 SE_TCB 特权,仅 SYSTEM / 服务持有,dev 控制台形态预期如此)," +
                "降级为当前进程身份直接拉起(dev 形态)。");
        }

        // 2) dev 形态:当前进程身份直接创建
        var fallbackError = api.TryCreateProcess(commandLine, out var fallbackProcess, out var fallbackProcessId);
        if (fallbackError != 0)
            throw new HelperLaunchException($"助手进程拉起失败(Win32={fallbackError}):{commandLine}", fallbackError);

        log.Info($"[helper-launch] 助手已按当前进程身份拉起(pid={fallbackProcessId}):{commandLine}");
        return FinishLaunch(jobObject, fallbackProcess!, fallbackProcessId, log);
    }

    /// <summary>创建成功后的收尾:挂入 Job object(可选)→ 由句柄包装为 <see cref="Process"/> → Job 所有权随助手退出释放。
    /// 挂入失败(缝抛出,含 Win32 错误码)降级为无 Job 继续,Warn 带原因——OS 兜底不可用时操作者必须能查到为什么。</summary>
    private static Process FinishLaunch(IJobObjectSupport? jobObject, SafeProcessHandle processHandle, int processId, ILog log)
    {
        IDisposable? job = null;
        if (jobObject is not null)
        {
            try
            {
                job = jobObject.AssignProcessToKillOnCloseJob(processHandle);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                log.Warn(
                    $"[helper-launch] 助手进程未能挂入 Job object,服务死亡时的 OS 兜底回收不可用(pid={processId}):{exception.Message}");
            }
        }

        var process = Attach(processHandle, processId);
        if (job is not null)
            ReleaseJobWhenHelperExits(process, job, log);
        return process;
    }

    /// <summary>
    /// 助手进程退出即释放其 Job 所有权(KILL_ON_JOB_CLOSE 只在最后一个句柄关闭时触发:助手活着时句柄必须握着,
    /// 助手退出后无需再握)。尽力而为:挂钩失败(进程已退出、系统拒绝)只记 Warn——句柄留到服务退出,由 OS 兜底关闭,
    /// 语义仍然正确(彼时 Job 为空或助手为孤儿,都被终结)。
    /// </summary>
    private static void ReleaseJobWhenHelperExits(Process helper, IDisposable job, ILog log)
    {
        try
        {
            if (helper.HasExited)
            {
                job.Dispose(); // 已退出:Job 里已无进程,所有权即刻可收
                return;
            }

            helper.EnableRaisingEvents = true;
            helper.Exited += (_, _) => job.Dispose();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            log.Warn($"[helper-launch] Job 所有权未能在助手退出时释放(留至服务退出由 OS 兜底):{exception.Message}。");
        }
    }

    /// <summary>构造助手命令行:<c>"&lt;exe&gt;" --pipe &lt;pipeName&gt;</c>(路径加引号,允许含空格)。</summary>
    internal static string BuildCommandLine(string helperExePath, string pipeName) =>
        BuildCommandLine(helperExePath, pipeName, helperLogPath: null);

    /// <summary>
    /// 构造助手命令行:<c>"&lt;exe&gt;" --pipe &lt;pipeName&gt; --log "&lt;logPath&gt;"</c>(exe 与日志路径加引号,允许含空格;
    /// <paramref name="helperLogPath"/> 为 null = 不带日志开关,保持 T8 既有形态)。
    /// </summary>
    internal static string BuildCommandLine(string helperExePath, string pipeName, string? helperLogPath) =>
        helperLogPath is null
            ? $"\"{helperExePath}\" {PipeArgumentName} {pipeName}"
            : $"\"{helperExePath}\" {PipeArgumentName} {pipeName} {LogArgumentName} \"{helperLogPath}\"";

    /// <summary>会话结束:结束整棵助手进程树并等待其退出(默认时限 <see cref="DefaultStopTimeout"/>)。进程对象不在此释放,归调用方。</summary>
    public static Task StopAsync(Process helper, CancellationToken cancellationToken) =>
        StopAsync(helper, DefaultStopTimeout, cancellationToken);

    internal static async Task StopAsync(Process helper, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(helper);
        if (helper.HasExited)
            return;

        try
        {
            helper.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) when (helper.HasExited)
        {
            return; // 与退出竞态:目标状态已达成
        }

        await helper.WaitForExitAsync(cancellationToken).WaitAsync(timeout, cancellationToken);
    }

    /// <summary>由原生句柄包装为 <see cref="Process"/>:句柄保持到包装完成,期间进程对象不会消失(即使它已自行退出)。</summary>
    private static Process Attach(SafeProcessHandle process, int processId)
    {
        using (process)
        {
            return Process.GetProcessById(processId);
        }
    }
}

/// <summary>
/// <see cref="IHelperProcessApi"/> 的原生实现:wtsapi32 / kernel32 / advapi32 / userenv,全部 in-box。
/// CreateProcessAsUser 之前启用调用方令牌中「存在但未启用」的相关特权(SeIncreaseQuotaPrivilege、SeAssignPrimaryTokenPrivilege),
/// 并为用户令牌构造独立环境块(CreateEnvironmentBlock);两者失败都不致命——由 CreateProcessAsUser 给出最终裁决。
/// 新进程不继承句柄、无窗口,桌面固定 <c>winsta0\default</c>(交互会话的默认桌面)。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsHelperProcessApi : IHelperProcessApi
{
    private const uint ErrorNoSuchLogonSession = 1367;

    private const uint CreateNoWindow = 0x0800_0000;

    private const uint CreateUnicodeEnvironment = 0x0000_0400;

    private const uint TokenQuery = 0x0008;

    private const uint TokenAdjustPrivileges = 0x0020;

    private const int SePrivilegeEnabled = 0x0002;

    private const uint DuplicateSameAccess = 0x0000_0002;

    private const string SeIncreaseQuotaPrivilege = "SeIncreaseQuotaPrivilege";

    private const string SeAssignPrimaryTokenPrivilege = "SeAssignPrimaryTokenPrivilege";

    /// <summary>助手应运行所在的桌面:交互会话的默认窗口站 / 桌面(采集与 SendInput 都需要)。</summary>
    private const string InteractiveDesktop = "winsta0\\default";

    public bool TryGetActiveSessionToken(out SafeAccessTokenHandle token, out int error)
    {
        var sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == uint.MaxValue)
        {
            token = SafeAccessTokenHandle.InvalidHandle;
            error = (int)ErrorNoSuchLogonSession; // 没有活动控制台会话(如登录界面):无用户令牌可取
            return false;
        }

        if (WTSQueryUserToken(sessionId, out token))
        {
            error = 0;
            return true;
        }

        error = Marshal.GetLastWin32Error();
        return false;
    }

    public int TryCreateProcessAsUser(
        SafeAccessTokenHandle userToken,
        string commandLine,
        out SafeProcessHandle? process,
        out int processId)
    {
        process = null; // 失败:不交出句柄
        processId = 0;
        TryEnablePrivilege(SeIncreaseQuotaPrivilege);
        TryEnablePrivilege(SeAssignPrimaryTokenPrivilege);

        var commandLinePointer = Marshal.StringToHGlobalUni(commandLine);
        var environmentPointer = IntPtr.Zero;
        var haveEnvironment = false;
        try
        {
            haveEnvironment = CreateEnvironmentBlock(out environmentPointer, userToken, bInherit: false);
            var flags = CreateNoWindow | (haveEnvironment ? CreateUnicodeEnvironment : 0);
            var startup = CreateStartupInfo();
            if (!CreateProcessAsUserW(
                    userToken, IntPtr.Zero, commandLinePointer, IntPtr.Zero, IntPtr.Zero,
                    bInheritHandles: false, flags,
                    haveEnvironment ? environmentPointer : IntPtr.Zero,
                    IntPtr.Zero, ref startup, out var information))
            {
                return Marshal.GetLastWin32Error();
            }

            process = AdoptProcessHandle(information.hProcess);
            processId = information.dwProcessId;
            CloseHandle(information.hThread);
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(commandLinePointer);
            if (haveEnvironment)
                DestroyEnvironmentBlock(environmentPointer);
        }
    }

    public int TryCreateProcess(string commandLine, out SafeProcessHandle? process, out int processId)
    {
        process = null; // 失败:不交出句柄
        processId = 0;
        var commandLinePointer = Marshal.StringToHGlobalUni(commandLine);
        try
        {
            var startup = CreateStartupInfo();
            if (!CreateProcessW(
                    IntPtr.Zero, commandLinePointer, IntPtr.Zero, IntPtr.Zero,
                    bInheritHandles: false, CreateNoWindow,
                    IntPtr.Zero, IntPtr.Zero, ref startup, out var information))
            {
                return Marshal.GetLastWin32Error();
            }

            process = AdoptProcessHandle(information.hProcess);
            processId = information.dwProcessId;
            CloseHandle(information.hThread);
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(commandLinePointer);
        }
    }

    private static STARTUPINFO CreateStartupInfo() => new()
    {
        cb = Marshal.SizeOf<STARTUPINFO>(),
        lpDesktop = InteractiveDesktop,
    };

    /// <summary>
    /// 把 CreateProcess 交回的裸进程句柄转成自有的 <see cref="SafeProcessHandle"/>(经 DuplicateHandle——
    /// 结构体内的 SafeHandle 字段不能由原生句柄直接封送创建),随后关闭裸进程句柄。自有句柄让进程对象在包装为
    /// <see cref="Process"/> 之前不会消失(即使新进程已自行退出)。
    /// </summary>
    private static SafeProcessHandle AdoptProcessHandle(IntPtr rawProcessHandle)
    {
        var currentProcess = new IntPtr(-1); // GetCurrentProcess() 伪句柄
        if (!DuplicateHandle(currentProcess, rawProcessHandle, currentProcess, out var owned, 0, false, DuplicateSameAccess))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateHandle(助手进程句柄)失败。");

        CloseHandle(rawProcessHandle);
        return owned;
    }

    /// <summary>启用当前进程令牌中的一条特权;特权不存在或调整失败都不致命(由随后的 CreateProcessAsUser 裁决)。</summary>
    private static void TryEnablePrivilege(string privilegeName)
    {
        using var current = Process.GetCurrentProcess();
        if (!OpenProcessToken(current.Handle, TokenAdjustPrivileges | TokenQuery, out var token))
            return;

        using (token)
        {
            if (!LookupPrivilegeValueW(IntPtr.Zero, privilegeName, out var luid))
                return;

            var privileges = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SePrivilegeEnabled };
            AdjustTokenPrivileges(token, disableAllPrivileges: false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess; // 裸句柄:经 AdoptProcessHandle 转为自有 SafeProcessHandle(结构体内的 SafeHandle 字段不能由原生句柄封送创建)
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public int PrivilegeCount;
        public LUID Luid;
        public int Attributes;
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(uint sessionId, out SafeAccessTokenHandle phUserToken);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUserW(
        SafeAccessTokenHandle hToken,
        IntPtr lpApplicationName,
        IntPtr lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        IntPtr lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        IntPtr lpApplicationName,
        IntPtr lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        IntPtr lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(
        IntPtr hSourceProcessHandle,
        IntPtr hSourceHandle,
        IntPtr hTargetProcessHandle,
        out SafeProcessHandle lpTargetHandle,
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwOptions);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, SafeAccessTokenHandle hToken, [MarshalAs(UnmanagedType.Bool)] bool bInherit);

    [DllImport("userenv.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out SafeAccessTokenHandle tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(IntPtr lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(
        SafeAccessTokenHandle tokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState,
        int bufferLength,
        IntPtr previousState,
        IntPtr returnLength);
}
