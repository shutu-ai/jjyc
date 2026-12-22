using System.Diagnostics;
using System.Runtime.Versioning;
using Qingniao.Service;

namespace Qingniao.Tests;

/// <summary>
/// <see cref="JjycServiceHost"/> 薄壳的可测部分(M3-T13):组合经测试缝注入(SCM 本体不可单测,实装路径由 T17
/// 管理员实跑验证)。钉住:OnStart 快速返回(组合后即交还,慢子系统在后台)、启动类故障设退出码并按 SCM 语义上抛、
/// 相对路径以安装目录(AppContext.BaseDirectory)为基(SCM 把 CWD 置为 system32,默认配置不得静默落空)、
/// OnStop → 取消 + 优雅收尾 + ExitCode 0、未启动即 Stop 幂等无副作用。
/// </summary>
[SupportedOSPlatform("windows")]
[Collection("qng-service-form")]
public class ServiceHostTests
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    /// <summary>未 OnStart 即 OnStop:幂等无副作用,ExitCode 0(优雅路径语义)。</summary>
    [Fact]
    public void OnStop_BeforeOnStart_IsNoop_ExitCodeZero()
    {
        using var env = ServiceFormTestEnv.Create();
        using var host = new JjycServiceHost(env.Launch(runAsService: true), "jjyc-test-" + Guid.NewGuid().ToString("N"));

        host.StopForTests();

        Assert.Equal(0, host.ExitCode);
    }

    /// <summary>组合失败(启动类故障)→ ExitCode 取分类码(2)并按 SCM 语义上抛(启动请求失败,fail-closed);
    /// 故障消息走宿主错误通道(控制台形态同一份文本)。</summary>
    [Fact]
    public void OnStart_CompositionFailure_SetsClassifiedExitCode_PropagatesToScm()
    {
        using var env = ServiceFormTestEnv.Create();
        using var console = ConsoleCapture.Begin();
        using var host = new JjycServiceHost(
            env.Launch(runAsService: true),
            "jjyc-test-" + Guid.NewGuid().ToString("N"),
            build: _ => throw new ServiceStartupException(2, "错误: 组合探针故障"));

        var exception = Assert.Throws<ServiceStartupException>(() => host.StartForTests([]));

        Assert.Equal(2, exception.ExitCode);
        Assert.Equal(2, host.ExitCode);
        Assert.Contains("组合探针故障", console.Text); // 宿主错误通道可见(服务内为事件日志,测试进程回落控制台)
    }

    /// <summary>服务形态的相对路径(SCM 把 CWD 置为 system32)以安装目录为基解析,默认配置不得静默落空;
    /// 捕获经测试缝进行,组合随即以探针故障中止(轻量,不建真实组件)。</summary>
    [Fact]
    public void OnStart_ResolvesRelativePathsAgainstInstallDirectory()
    {
        using var env = ServiceFormTestEnv.Create();
        ServiceLaunchOptions? captured = null;
        using var host = new JjycServiceHost(
            new ServiceLaunchOptions { ConfigPath = "configs\\sample.json", HelperExePath = "helpers\\q.exe", RunAsService = true },
            "jjyc-test-" + Guid.NewGuid().ToString("N"),
            build: launch =>
            {
                captured = launch;
                throw new ServiceStartupException(2, "探针:到此为止");
            });

        Assert.Throws<ServiceStartupException>(() => host.StartForTests([]));

        Assert.NotNull(captured);
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "configs\\sample.json"), captured.ConfigPath);
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "helpers\\q.exe"), captured.HelperExePath);
        Assert.Equal(2, host.ExitCode);
    }

    /// <summary>全链路:OnStart 快速返回(组合 + 后台启动,SCM 30s 预算内绰绰有余)→ 后台任务真实运转
    /// (ygg 缺失降级横幅落服务日志)→ OnStop 取消并优雅收尾,ExitCode 0。</summary>
    [Fact]
    public async Task StartStopCycle_RealComposition_RunsInBackground_StopsGracefully_ExitCodeZero()
    {
        using var env = ServiceFormTestEnv.Create();
        ServiceApp? app = null;
        using var host = new JjycServiceHost(
            env.Launch(runAsService: true),
            "jjyc-test-" + Guid.NewGuid().ToString("N"),
            build: launch => app = ServiceComposition.Build(launch, hasConsole: false, env.PipeName, env.LogPath));

        var startWatch = Stopwatch.StartNew();
        host.StartForTests([]);
        startWatch.Stop();

        Assert.NotNull(app);
        Assert.True(startWatch.Elapsed < TimeSpan.FromSeconds(5), $"OnStart 应快速返回,实际 {startWatch.Elapsed.TotalMilliseconds:0} ms");
        await WaitUntilAsync(() => env.ReadLog().Contains("mesh: Degraded", StringComparison.Ordinal)); // 后台任务已运转

        host.StopForTests();

        Assert.Equal(0, host.ExitCode);
        var log = env.ReadLog();
        Assert.Contains("[qng] 启动:", log);
        Assert.Contains("[qng] 正在停止…", log);
        Assert.Contains("[qng] 已退出", log);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? Short);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("等待条件在时限内未满足。");
            await Task.Delay(10);
        }
    }
}
