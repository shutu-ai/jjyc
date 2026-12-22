using System.Runtime.Versioning;
using Qingniao.Viewer.Tray;

namespace Qingniao.Tests;

/// <summary>
/// HKCU 自启(M3A-T10)逻辑件测试:真实 HKCU(编译期常量钉住键路径与生产值名 <c>jjyc</c>),功能用例以
/// <b>测试专用值名</b>落到真实的 Run 键上(避免覆盖开发者机器上可能已存在的正式 <c>jjyc</c> 条目),
/// 每个用例 finally 清理,不向注册表泄漏。
/// </summary>
[SupportedOSPlatform("windows")]
public class StartupLauncherTests
{
    /// <summary>测试专用值名:与生产值名同键(真实 HKCU Run),名带 GUID 互不干扰且可精确清理。</summary>
    private static string NewTestValueName() => $"{StartupLauncher.ValueName}-test-{Guid.NewGuid():N}";

    [Fact]
    public void RunKeyPath_AndProductionValueName_AreTheContract()
    {
        // brief 逐字:HKCU\Software\Microsoft\Windows\CurrentVersion\Run,值名 jjyc → exe 路径 --tray
        Assert.Equal(@"Software\Microsoft\Windows\CurrentVersion\Run", StartupLauncher.RunKeyPath);
        Assert.Equal("jjyc", StartupLauncher.ValueName);
        Assert.Equal("--tray", StartupLauncher.TrayArgument);
    }

    [Fact]
    public void Enable_WritesQuotedPathWithTrayFlag_AndIsEnabledReadsTrue()
    {
        var valueName = NewTestValueName();
        try
        {
            var exePath = @"C:\Program Files\jjyc\Qingniao.Viewer.exe";

            StartupLauncher.Enable(valueName, exePath);

            Assert.True(StartupLauncher.IsEnabled(valueName));
            Assert.Equal($"\"{exePath}\" {StartupLauncher.TrayArgument}", StartupLauncher.ReadCommand(valueName));
        }
        finally
        {
            StartupLauncher.Disable(valueName);
        }
    }

    [Fact]
    public void Disable_RemovesTheValue_AndIsEnabledReadsFalse()
    {
        var valueName = NewTestValueName();
        StartupLauncher.Enable(valueName, @"C:\x\Qingniao.Viewer.exe");
        Assert.True(StartupLauncher.IsEnabled(valueName));

        StartupLauncher.Disable(valueName);

        Assert.False(StartupLauncher.IsEnabled(valueName));
        Assert.Null(StartupLauncher.ReadCommand(valueName));
    }

    [Fact]
    public void Disable_WhenValueAbsent_IsANoop()
    {
        var valueName = NewTestValueName();
        StartupLauncher.Disable(valueName); // 未 Enable 过:不得抛
        Assert.False(StartupLauncher.IsEnabled(valueName));
    }

    [Fact]
    public void Enable_OverwritesExistingValue()
    {
        var valueName = NewTestValueName();
        try
        {
            StartupLauncher.Enable(valueName, @"C:\old\Qingniao.Viewer.exe");
            StartupLauncher.Enable(valueName, @"C:\new\Qingniao.Viewer.exe");

            Assert.True(StartupLauncher.IsEnabled(valueName));
            Assert.Contains(@"C:\new\Qingniao.Viewer.exe", StartupLauncher.ReadCommand(valueName), StringComparison.Ordinal);
            Assert.DoesNotContain("old", StartupLauncher.ReadCommand(valueName), StringComparison.Ordinal);
        }
        finally
        {
            StartupLauncher.Disable(valueName);
        }
    }

    [Fact]
    public void BuildCommand_QuotesThePathAndAppendsTrayFlag()
    {
        Assert.Equal("\"C:\\Program Files\\jjyc\\Qingniao.Viewer.exe\" --tray",
            StartupLauncher.BuildCommand(@"C:\Program Files\jjyc\Qingniao.Viewer.exe"));
    }
}

/// <summary>
/// 单实例(M3A-T10)逻辑件测试:命名 Mutex 的首例 / 二例判定、释放后可再入、<see cref="System.Threading.AbandonedMutexException"/>
/// (前实例崩溃未释放)按「可接管」处置,以及激活信号(二次启动通知首例打开设备列表)的送达。全部用测试专用名称,
/// 不碰生产名称(<c>Local\jjyc-*</c> 常量另有钉住用例)。
/// </summary>
public class SingleInstanceGuardTests
{
    private static string NewMutexName() => $@"Local\jjyc-tests-singleton-{Guid.NewGuid():N}";

    private static string NewEventName() => $@"Local\jjyc-tests-activate-{Guid.NewGuid():N}";

    [Fact]
    public void Names_ArePerSessionLocal_UnderJjycPrefix()
    {
        // Local\ 作用域 = 每登录会话一份(托盘是 per-user 资源);前缀 jjyc(新代码命名口径)
        Assert.StartsWith(@"Local\jjyc-", SingleInstanceGuard.DefaultMutexName, StringComparison.Ordinal);
        Assert.StartsWith(@"Local\jjyc-", SingleInstanceGuard.ActivationEventName, StringComparison.Ordinal);
    }

    [Fact]
    public void SecondAcquireWithSameName_IsNotPrimary_AndExitCodeIsNonZero()
    {
        // 互斥体有线程亲和:同线程 WaitOne 是递归获取(恒真)——「二次实例」须是另一线程。
        // 生产里两实例是两进程,线程 ID 必然不同;测试用专用线程持锁 + 测试线程二取,保证两线程 ID 不同。
        // (实证踩坑:await 不钉线程——Task.Run 的 async lambda 在首个 await 即把线程归还线程池,
        //  二例可被派到同一个线程 ID 上递归获取成功,假 "primary"。故持有者用阻塞式专用 Thread。)
        var mutexName = NewMutexName();
        var ownerAcquired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOwner = new ManualResetEventSlim(false);
        SingleInstanceGuard? acquired = null;
        var owner = new Thread(() =>
        {
            acquired = SingleInstanceGuard.TryAcquire(mutexName);
            ownerAcquired.TrySetResult(acquired is not null);
            releaseOwner.Wait(); // 阻塞持锁:专用线程不回线程池,线程 ID 全程存活
        });
        owner.Start();
        Assert.True(WaitFor(ownerAcquired.Task, TimeSpan.FromSeconds(15)));
        Assert.NotNull(acquired);
        Assert.True(acquired!.IsPrimaryInstance);

        using var second = SingleInstanceGuard.TryAcquire(mutexName); // 测试线程 ≠ 持有线程
        Assert.Null(second); // 二次启动检测到既有实例
        Assert.NotEqual(0, SingleInstanceGuard.SecondInstanceExitCode); // 退出码非零(brief Step 1c)

        releaseOwner.Set();
        owner.Join(TimeSpan.FromSeconds(15));
        acquired?.Dispose(); // 非获取线程释放:ReleaseMutex 的 ApplicationException 由 Dispose 按目标状态一致放行
    }

    [Fact]
    public void Dispose_ReleasesTheMutex_NextAcquireBecomesPrimary()
    {
        var mutexName = NewMutexName();
        var first = SingleInstanceGuard.TryAcquire(mutexName);
        Assert.NotNull(first);
        first.Dispose();

        using var second = SingleInstanceGuard.TryAcquire(mutexName);
        Assert.NotNull(second);
    }

    [Fact]
    public void AbandonedMutex_FromCrashedOwner_IsTreatedAsAcquirable()
    {
        var mutexName = NewMutexName();
        var releaseOwner = new ManualResetEventSlim(false);
        var ownerAcquired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // 拥有线程拿到互斥体后不释放直接退出(模拟前实例崩溃):内核随后把互斥体标记为 abandoned
        var owner = new Thread(() =>
        {
            var owned = new System.Threading.Mutex(initiallyOwned: true, mutexName, out var createdNew);
            ownerAcquired.TrySetResult(createdNew);
            releaseOwner.Wait(); // 等测试确认它持有
            // 刻意不 ReleaseMutex、不 Dispose:线程退出即弃权
            _ = owned;
        });
        owner.Start();
        Assert.True(WaitFor(ownerAcquired.Task, TimeSpan.FromSeconds(15))); // 并行管道测试施压下线程调度留足余量

        // 持有期间:二次获取失败
        using (var whileHeld = SingleInstanceGuard.TryAcquire(mutexName))
            Assert.Null(whileHeld);

        releaseOwner.Set();
        owner.Join(TimeSpan.FromSeconds(15));

        // 崩溃残留的 abandoned 互斥体:接管成功(不抛、不永久锁死)
        using var afterCrash = SingleInstanceGuard.TryAcquire(mutexName);
        Assert.NotNull(afterCrash);
    }

    [Fact]
    public async Task ActivationSignal_ReachesThePrimaryListener()
    {
        var eventName = NewEventName();
        using var primary = SingleInstanceGuard.TryAcquire(NewMutexName());
        Assert.NotNull(primary);

        var activated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = primary.RegisterActivationListener(eventName, () => activated.TrySetResult(true));

        SingleInstanceGuard.SignalActivation(eventName); // 二次启动一侧

        await activated.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void ActivationSignal_WithoutPrimaryListener_DoesNotThrow()
    {
        // 竞态边界(留档):首例在持锁与注册监听之间的毫秒级窗口内收到信号会丢失——激活属便利 UX,
        // 二次实例仍以非零退出码退出,损失可接受;此处只钉「无监听者时发信号不得抛」。
        var eventName = NewEventName();
        SingleInstanceGuard.SignalActivation(eventName);
        SingleInstanceGuard.SignalActivation(eventName); // 幂等重复发送
    }

    private static bool WaitFor(Task task, TimeSpan timeout)
    {
        try
        {
            return task.Wait(timeout);
        }
        catch (AggregateException)
        {
            return false;
        }
    }
}
