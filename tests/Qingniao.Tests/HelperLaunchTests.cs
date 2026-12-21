using System.Diagnostics;
using System.Runtime.Versioning;
using Qingniao.Service.Ipc;
using Qingniao.SessionHelper;

namespace Qingniao.Tests;

/// <summary>
/// 会话助手拉起(M2-T7,裁定 R-P6)单元 + 真实进程测试。
/// <list type="bullet">
/// <item><b>两条路径都经 API 缝可测</b>:先试 WTSQueryUserToken(活动会话)+ CreateProcessAsUser(服务形态);任一步失败即降级为
/// 当前进程身份直接 CreateProcess(dev 形态)并记 <c>Warn</c> 注明降级;两步都失败抛 <see cref="HelperLaunchException"/>
/// (带 Win32 错误码)。WTS 成功时不降级、无 Warn,令牌用毕释放。</item>
/// <item>命令行为 <c>"&lt;exe&gt;" --pipe &lt;管道名&gt; [--log &lt;落点&gt;]</c>(T8:--pipe;M3A-T1:--log 为可选日志落点)。</item>
/// <item><b>Job object(M3A-T1)</b>:拉起即挂入 KILL_ON_JOB_CLOSE 的 Job,服务死亡时 OS 兜底回收;挂入失败降级并记 Warn;
/// Job 所有权随助手退出释放。真实 KILL_ON_JOB_CLOSE 语义单独以真进程验证。</item>
/// <item><b>stdio 日志落点(M3A-T1)</b>:落点经命令行 --log 交给助手,由助手自行重定向(HelperLogRedirect 的真实落盘行为一并验证)。</item>
/// <item><b>真实进程</b>:dev 控制台进程里走实际可用的路径拉起一个真实 exe;会话结束回收整棵进程树(cmd → ping)。</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public class HelperLaunchTests : IDisposable
{
    private const int ErrorPrivilegeNotHeld = 1314;

    private const int ErrorFileNotFound = 2;

    private const string PipeName = "qingniao-helper-0f1e2d3c4b5a6978";

    private static string ExistingExe => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "whoami.exe");

    private readonly List<string> _tempFiles = new();

    /// <summary>创建一个仅"存在"的临时 exe 并登记;测试结束时删除。</summary>
    private string TempExePath()
    {
        var path = Path.Combine(Path.GetTempPath(), "qng-helper-" + Guid.NewGuid().ToString("N") + ".exe");
        _tempFiles.Add(path);
        File.WriteAllBytes(path, [0x4D, 0x5A]); // MZ:只需文件存在,缝测试不真的执行它
        return path;
    }

    public void Dispose()
    {
        foreach (var path in _tempFiles)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 删除失败不影响测试结论
            }
        }
    }

    // ---------------------------------------------------------------- WTS 路径(服务形态)

    [Fact]
    public void WtsPath_Succeeds_NoFallback_NoWarn_TokenReleased()
    {
        var exe = TempExePath();
        var token = TestAccessToken.DuplicateCurrentPrimaryToken();
        var api = new FakeHelperProcessApi { WtsError = 0, TokenToReturn = token, AsUserError = 0 };
        var log = new CapturingLog();

        using var process = HelperLaunch.Launch(exe, PipeName, api, log, CancellationToken.None);

        Assert.Equal(Environment.ProcessId, process.Id); // 替身以本测试进程充当被创建的进程
        Assert.Equal(["WTSQueryUserToken", "CreateProcessAsUser"], api.Calls);
        Assert.Equal([$"\"{exe}\" --pipe {PipeName}"], api.CommandLines);
        Assert.Same(token, api.TokenPassedToCreateProcessAsUser);
        Assert.True(token.IsClosed); // 令牌用毕即释放,不泄漏句柄
        Assert.Empty(log.Warnings); // 服务形态按预期工作:没有降级
        Assert.Contains(log.Infos, line => line.Contains("活动会话", StringComparison.Ordinal));
    }

    [Fact]
    public void WtsTokenUnavailable_FallsBackToCreateProcess_WithWarn()
    {
        var exe = TempExePath();
        var api = new FakeHelperProcessApi { WtsError = ErrorPrivilegeNotHeld, FallbackError = 0 };
        var log = new CapturingLog();

        using var process = HelperLaunch.Launch(exe, PipeName, api, log, CancellationToken.None);

        Assert.Equal(Environment.ProcessId, process.Id);
        Assert.Equal(["WTSQueryUserToken", "CreateProcess"], api.Calls);
        Assert.Equal([$"\"{exe}\" --pipe {PipeName}"], api.CommandLines);
        var warning = Assert.Single(log.Warnings);
        Assert.Contains("1314", warning, StringComparison.Ordinal); // 注明失败码
        Assert.Contains("降级", warning, StringComparison.Ordinal);   // 与降级事实
    }

    [Fact]
    public void CreateProcessAsUserFails_FallsBackToCreateProcess_WithWarn()
    {
        var exe = TempExePath();
        var token = TestAccessToken.DuplicateCurrentPrimaryToken();
        var api = new FakeHelperProcessApi { WtsError = 0, TokenToReturn = token, AsUserError = ErrorPrivilegeNotHeld, FallbackError = 0 };
        var log = new CapturingLog();

        using var process = HelperLaunch.Launch(exe, PipeName, api, log, CancellationToken.None);

        Assert.Equal(["WTSQueryUserToken", "CreateProcessAsUser", "CreateProcess"], api.Calls);
        Assert.True(token.IsClosed);
        Assert.Contains("1314", Assert.Single(log.Warnings), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, ErrorPrivilegeNotHeld, ErrorFileNotFound)] // WTS 可用,CreateProcessAsUser 失败,降级也失败
    [InlineData(ErrorPrivilegeNotHeld, 0, ErrorFileNotFound)] // WTS 不可用,降级失败
    public void BothPathsFail_ThrowsWithFallbackNativeErrorCode(int wtsError, int asUserError, int fallbackError)
    {
        var exe = TempExePath();
        var token = wtsError == 0 ? TestAccessToken.DuplicateCurrentPrimaryToken() : null;
        var api = new FakeHelperProcessApi
        {
            WtsError = wtsError,
            TokenToReturn = token,
            AsUserError = asUserError,
            FallbackError = fallbackError,
        };

        var exception = Assert.Throws<HelperLaunchException>(
            () => HelperLaunch.Launch(exe, PipeName, api, new CapturingLog(), CancellationToken.None));

        Assert.Equal(fallbackError, exception.NativeErrorCode);
        Assert.Contains(fallbackError.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.True(token is null || token.IsClosed); // 走到 WTS 路径时令牌同样被释放
    }

    // ---------------------------------------------------------------- 入参与命令行

    [Fact]
    public void CommandLine_QuotesExePath_AndPassesPipeArgument()
    {
        Assert.Equal(@"""C:\tools\helper.exe"" --pipe qingniao-helper-abc", HelperLaunch.BuildCommandLine(@"C:\tools\helper.exe", "qingniao-helper-abc"));
        Assert.Equal("--pipe", HelperLaunch.PipeArgumentName);
    }

    [Fact]
    public void MissingExe_ThrowsFileNotFound_BeforeAnyNativeCall()
    {
        var api = new FakeHelperProcessApi();

        Assert.Throws<FileNotFoundException>(
            () => HelperLaunch.Launch(
                Path.Combine(Path.GetTempPath(), "qng-missing-" + Guid.NewGuid().ToString("N") + ".exe"),
                PipeName, api, new CapturingLog(), CancellationToken.None));

        Assert.Empty(api.Calls);
    }

    [Fact]
    public void Cancelled_ThrowsBeforeAnyNativeCall()
    {
        var api = new FakeHelperProcessApi();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(
            () => HelperLaunch.Launch(ExistingExe, PipeName, api, new CapturingLog(), cancelled.Token));

        Assert.Empty(api.Calls);
    }

    [Theory]
    [InlineData("", PipeName)]
    [InlineData("   ", PipeName)]
    [InlineData(null, PipeName)]
    public void BlankExePath_ThrowsArgumentException(string? exePath, string pipeName)
    {
        Assert.ThrowsAny<ArgumentException>(
            () => HelperLaunch.Launch(exePath!, pipeName, new FakeHelperProcessApi(), new CapturingLog(), CancellationToken.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public void BlankPipeName_ThrowsArgumentException(string? pipeName)
    {
        Assert.ThrowsAny<ArgumentException>(
            () => HelperLaunch.Launch(ExistingExe, pipeName!, new FakeHelperProcessApi(), new CapturingLog(), CancellationToken.None));
    }

    // ---------------------------------------------------------------- 真实进程(dev 控制台形态)

    [Fact]
    public async Task RealLaunch_UsesAvailablePath_AndReturnsReapableProcess()
    {
        var log = new CapturingLog();

        using var process = HelperLaunch.Launch(ExistingExe, PipeName, new WindowsHelperProcessApi(), log, CancellationToken.None); // 真实原生实现

        Assert.True(process.Id > 0);
        // dev 控制台进程没有 SE_TCB:WTS 路径不可用,应降级并记 Warn;若测试进程本身以 SYSTEM/服务身份运行则走 WTS 路径。
        // 两种结局恰居其一,且都必须留下可追溯的日志行。
        var wtsSucceeded = log.Infos.Any(line => line.Contains("活动会话", StringComparison.Ordinal));
        Assert.Equal(!wtsSucceeded, log.Warnings.Any(line => line.Contains("降级", StringComparison.Ordinal)));
        Assert.Empty(log.Errors);

        await HelperLaunch.StopAsync(process, CancellationToken.None); // 回收不抛;whoami 收到未知参数后自行退出,或被立即结束
        Assert.True(process.HasExited);
    }

    [Fact]
    public async Task RealStop_KillsEntireProcessTree()
    {
        var startedAt = DateTime.Now;
        using var parent = Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"))
        {
            Arguments = "/c ping -n 60 127.0.0.1",
            CreateNoWindow = true,
            UseShellExecute = false,
        })!;
        try
        {
            // 等子进程 ping 真正出现(按启动时间过滤,避免误抓本机已有的 ping)
            var deadline = DateTime.UtcNow.AddSeconds(15);
            Process[] children;
            do
            {
                await Task.Delay(50);
                children = [.. Process.GetProcessesByName("PING").Where(child => WasStartedAfter(child, startedAt))];
            }
            while (children.Length == 0 && DateTime.UtcNow < deadline);
            var child = Assert.Single(children);

            await HelperLaunch.StopAsync(parent, CancellationToken.None);

            Assert.True(parent.HasExited);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); // 整棵树随会话结束回收
            Assert.True(child.HasExited);
            child.Dispose();
        }
        finally
        {
            if (!parent.HasExited)
                parent.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task RealStop_OnAlreadyExitedProcess_DoesNotThrow()
    {
        using var exited = Process.Start(new ProcessStartInfo(ExistingExe) { CreateNoWindow = true, UseShellExecute = false })!;
        await exited.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));

        await HelperLaunch.StopAsync(exited, CancellationToken.None);
        await HelperLaunch.StopAsync(exited, CancellationToken.None); // 幂等
        Assert.True(exited.HasExited);
    }

    // ---------------------------------------------------------------- Job object(M3A-T1)

    /// <summary>(M3A-T1)拉起即挂入 Job object;助手进程退出后「Job 句柄」随之释放(退出挂钩生效)。</summary>
    [Fact]
    public async Task JobObject_AssignedOnLaunch_ReleasedWhenHelperExits()
    {
        var job = new FakeJobObjectSupport();
        var log = new CapturingLog();

        using var process = HelperLaunch.Launch(
            ExistingExe, PipeName, new WindowsHelperProcessApi(), log, CancellationToken.None, jobObject: job);

        Assert.Equal(1, job.AssignCalls); // 拉起即挂入
        Assert.Equal(0, job.Disposals);   // 助手还活着:句柄必须握着(提前释放 = KILL_ON_JOB_CLOSE 立即杀助手)

        await HelperLaunch.StopAsync(process, CancellationToken.None); // 结束整棵树
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (job.Disposals == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(50); // Exited 事件的送达与 WaitForExitAsync 返回异步:带上限等待挂钩释放
        Assert.Equal(1, job.Disposals);
        Assert.DoesNotContain(log.Warnings, line => line.Contains("Job object", StringComparison.Ordinal));
    }

    /// <summary>(M3A-T1)挂入失败(OS 拒绝)不致命:降级为无 Job 继续拉起,Warn 带失败原因(含 Win32 错误码),不吞原因。</summary>
    [Fact]
    public void JobObjectAssignmentFailure_DegradesToPlainLaunch_WithWarn()
    {
        var exe = TempExePath();
        var api = new FakeHelperProcessApi { WtsError = ErrorPrivilegeNotHeld, FallbackError = 0 };
        var log = new CapturingLog();

        using var process = HelperLaunch.Launch(
            exe, PipeName, api, log, CancellationToken.None, jobObject: new FakeJobObjectSupport(assignSucceeds: false));

        var warning = Assert.Single(log.Warnings, line => line.Contains("Job object", StringComparison.Ordinal));
        Assert.Contains("模拟 OS 拒绝挂入", warning, StringComparison.Ordinal); // 缝抛出的原因(Win32Exception 消息)进了日志,不吞原因
        Assert.Equal(Environment.ProcessId, process.Id);
        Assert.Equal(["WTSQueryUserToken", "CreateProcess"], api.Calls); // 拉起流程照常走完(本例 WTS 不可用:直落降级路径)
    }

    /// <summary>
    /// (M3A-T1)KILL_ON_JOB_CLOSE 的真实 OS 语义:进程挂入 Job 后,关闭 Job 句柄(= 服务进程死亡时 OS 关闭其全部句柄的
    /// 同型事件)即终止其中进程——包括挂入<b>之后</b>才派生的子进程(成员资格继承)。子进程在其父已挂入后再等它出现,
    /// 排除「子进程诞生于挂入前、不在 Job 里」的竞态。
    /// </summary>
    [Fact]
    public async Task RealJobObject_KillOnJobClose_TerminatesAssignedProcessTree()
    {
        var startedAt = DateTime.Now;
        using var parent = Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"))
        {
            Arguments = "/c ping -n 60 127.0.0.1",
            CreateNoWindow = true,
            UseShellExecute = false,
        })!;
        try
        {
            using var job = new WindowsJobObjectSupport().AssignProcessToKillOnCloseJob(parent.SafeHandle); // 真实 OS:普通子进程挂入必成,失败即抛

            // 等待「挂入后才派生」的子进程出现(cmd 尚在运行 → ping 是挂入后新建的,必然继承 Job 成员资格)
            var deadline = DateTime.UtcNow.AddSeconds(15);
            Process[] children;
            do
            {
                await Task.Delay(50);
                children = [.. Process.GetProcessesByName("PING").Where(child => WasStartedAfter(child, startedAt))];
            }
            while (children.Length == 0 && DateTime.UtcNow < deadline);
            var child = Assert.Single(children);

            job.Dispose(); // 关闭 Job 句柄 = KILL_ON_JOB_CLOSE:服务死亡兜底回收的同型语义

            await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(parent.HasExited);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); // Job 内的子进程一并终止
            Assert.True(child.HasExited);
            child.Dispose();
        }
        finally
        {
            if (!parent.HasExited)
                parent.Kill(entireProcessTree: true);
        }
    }

    // ---------------------------------------------------------------- stdio 日志落点(M3A-T1:落点经命令行交给助手,助手自行重定向)

    /// <summary>(M3A-T1)命令行形态:给定落点即追加 <c>--log "&lt;path&gt;"</c>;null 不带开关(保持 T8 既有形态)。</summary>
    [Fact]
    public void CommandLine_CarriesQuotedLogPath_OnlyWhenGiven()
    {
        Assert.Equal(
            @"""C:\tools\helper.exe"" --pipe qingniao-helper-abc --log ""C:\ProgramData\Qingniao\logs\helper-2026-12-21.log""",
            HelperLaunch.BuildCommandLine(@"C:\tools\helper.exe", "qingniao-helper-abc", @"C:\ProgramData\Qingniao\logs\helper-2026-12-21.log"));
        Assert.Equal(@"""C:\tools\helper.exe"" --pipe qingniao-helper-abc", HelperLaunch.BuildCommandLine(@"C:\tools\helper.exe", "qingniao-helper-abc", null));
        Assert.Equal("--log", HelperLaunch.LogArgumentName);
    }

    /// <summary>(M3A-T1)拉起参数断言重定向落点:WTS(服务)形态把落点按命令行交给助手,拉起路径不变。</summary>
    [Fact]
    public void Launch_CarriesLogDestinationInCommandLine_OnWtsPath()
    {
        var exe = TempExePath();
        var token = TestAccessToken.DuplicateCurrentPrimaryToken();
        var api = new FakeHelperProcessApi { WtsError = 0, TokenToReturn = token, AsUserError = 0 };
        var logPath = @"C:\ProgramData\Qingniao\logs\helper-2026-12-21.log"; // 落点只是命令行参数:无须真实存在

        using var process = HelperLaunch.Launch(exe, PipeName, api, new CapturingLog(), CancellationToken.None, helperLogPath: logPath);

        Assert.Equal([$"\"{exe}\" --pipe {PipeName} --log \"{logPath}\""], api.CommandLines);
        Assert.Equal(["WTSQueryUserToken", "CreateProcessAsUser"], api.Calls);
    }

    /// <summary>(M3A-T1)降级形态同样把落点交给助手。</summary>
    [Fact]
    public void Launch_CarriesLogDestinationInCommandLine_OnFallbackPath()
    {
        var exe = TempExePath();
        var api = new FakeHelperProcessApi { WtsError = ErrorPrivilegeNotHeld, FallbackError = 0 };
        var logPath = @"C:\ProgramData\Qingniao\logs\helper-2026-12-21.log";

        using var process = HelperLaunch.Launch(exe, PipeName, api, new CapturingLog(), CancellationToken.None, helperLogPath: logPath);

        Assert.Equal([$"\"{exe}\" --pipe {PipeName} --log \"{logPath}\""], api.CommandLines);
    }

    /// <summary>(M3A-T1)真实重定向行为:HelperLogRedirect 把 Console.Out / Console.Error 的按行输出同步追加到落点文件(两流同落点、保序、UTF-8)。</summary>
    [Fact]
    public void HelperLogRedirect_WritesConsoleLinesToLogFile()
    {
        var logPath = TempLogPath();
        var previousOut = Console.Out;
        var previousError = Console.Error;
        try
        {
            Assert.True(HelperLogRedirect.TryApply(logPath)); // 目录不存在时先建

            Console.Out.WriteLine("stdout-行");
            Console.Error.WriteLine("stderr-行");
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError); // 即刻还原:全局 Console 的替换窗口最小化
        }

        Assert.Equal(["stdout-行", "stderr-行"], File.ReadAllLines(logPath));
    }

    /// <summary>(M3A-T1)落点打不开(父目录被文件占用):不生效(返回 false)、保持原落点,不抛出。</summary>
    [Fact]
    public void HelperLogRedirect_UnopenablePath_ReturnsFalse_KeepsOriginal()
    {
        var blocker = Path.Combine(Path.GetTempPath(), "qng-redirect-block-" + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllBytes(blocker, [0x00]); // 让落点的「目录」落在一个已存在的文件之下:建目录必败
        _tempFiles.Add(blocker);
        var previousOut = Console.Out;
        var previousError = Console.Error;
        try
        {
            Assert.False(HelperLogRedirect.TryApply(Path.Combine(blocker, "sub", "helper.log")));
            Assert.Same(previousOut, Console.Out); // 原落点未被替换
            Assert.Same(previousError, Console.Error);
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    /// <summary>测试专用的临时日志落点(登记到清理清单)。</summary>
    private string TempLogPath()
    {
        var path = Path.Combine(Path.GetTempPath(), "qng-helper-stdio-" + Guid.NewGuid().ToString("N") + ".log");
        _tempFiles.Add(path);
        return path;
    }

    private static bool WasStartedAfter(Process process, DateTime when)
    {
        try
        {
            return process.StartTime >= when;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false; // 已退出或无权查询:不是要找的子进程
        }
    }
}
