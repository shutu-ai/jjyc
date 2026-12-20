using System.Diagnostics;
using System.Runtime.Versioning;
using Qingniao.Service.Ipc;

namespace Qingniao.Tests;

/// <summary>
/// 会话助手拉起(M2-T7,裁定 R-P6)单元 + 真实进程测试。
/// <list type="bullet">
/// <item><b>两条路径都经 API 缝可测</b>:先试 WTSQueryUserToken(活动会话)+ CreateProcessAsUser(服务形态);任一步失败即降级为
/// 当前进程身份直接 CreateProcess(dev 形态)并记 <c>Warn</c> 注明降级;两步都失败抛 <see cref="HelperLaunchException"/>
/// (带 Win32 错误码)。WTS 成功时不降级、无 Warn,令牌用毕释放。</item>
/// <item>命令行固定为 <c>"&lt;exe&gt;" --pipe &lt;管道名&gt;</c>(T8:助手进程参数 --pipe)。</item>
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
