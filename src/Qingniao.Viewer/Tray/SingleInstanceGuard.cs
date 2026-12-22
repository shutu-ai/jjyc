using System.IO;
using System.Runtime.Versioning;
using System.Threading;

namespace Qingniao.Viewer.Tray;

/// <summary>
/// 托盘单实例(M3A-T10,brief Produces:命名 Mutex,二次启动激活既有窗口后退出)。
/// <list type="bullet">
/// <item><see cref="TryAcquire"/>:首例返回持有互斥体的 <see cref="SingleInstanceGuard"/>;后例返回 null——
/// 调用方(App)发激活信号后以 <see cref="SecondInstanceExitCode"/>(非零)退出。</item>
/// <item><b>崩溃接管</b>(AbandonedMutexException):前实例崩溃未释放时,内核把互斥体标记为 abandoned,
/// 本类把「等到但带弃权标记」视作成功接管,不抛、不永久锁死。</item>
/// <item><see cref="SignalActivation"/> / <see cref="RegisterActivationListener"/>:二次实例 → 首例的「打开设备列表」
/// 通知,经会话本地命名事件(<c>Local\</c> 前缀:托盘是 per-user 资源,不同登录会话各有一份托盘)。</item>
/// </list>
/// 互斥体与线程亲和:在 UI 线程获取(<see cref="TryAcquire"/>),也须在 UI 线程释放(<see cref="Dispose"/>——App.OnExit)。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SingleInstanceGuard : IDisposable
{
    /// <summary>默认互斥体名(会话本地;前缀 jjyc)。</summary>
    public const string DefaultMutexName = @"Local\jjyc-viewer-single-instance";

    /// <summary>激活信号事件名(会话本地;前缀 jjyc)。</summary>
    public const string ActivationEventName = @"Local\jjyc-viewer-activate";

    /// <summary>二次启动的进程退出码(非零;headless 复测占用 0/1/2 语义,这里取 1,不同模式互不相干)。</summary>
    public const int SecondInstanceExitCode = 1;

    private readonly Mutex _mutex;

    private RegisteredWaitHandle? _registration;

    private int _disposed;

    private SingleInstanceGuard(Mutex mutex)
    {
        _mutex = mutex;
        IsPrimaryInstance = true;
    }

    /// <summary>是否为首例(持有互斥体);后例拿不到实例(null),此属性恒 true,只作自证。</summary>
    public bool IsPrimaryInstance { get; }

    /// <summary>
    /// 尝试以首例身份持有 <paramref name="mutexName"/>。已是实例在跑 → null;前实例崩溃留下的 abandoned
    /// 互斥体 → 视为可接管,正常返回首例。
    /// </summary>
    public static SingleInstanceGuard? TryAcquire(string mutexName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mutexName);
        var mutex = new Mutex(initiallyOwned: false, mutexName, out _);
        bool owned;
        try
        {
            owned = mutex.WaitOne(TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            owned = true; // 前实例崩溃未释放:互斥体已随弃权落到本线程手里,接管
        }

        if (!owned)
        {
            mutex.Dispose(); // 已有实例在跑:互斥体归它,本进程即刻退出
            return null;
        }

        return new SingleInstanceGuard(mutex);
    }

    /// <summary>通知既有实例「有人二次启动了」(打开设备列表)。事件不存在(首例尚未建)时创建后置位,不抛。</summary>
    public static void SignalActivation(string eventName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        try
        {
            using var activation = new EventWaitHandle(false, EventResetMode.AutoReset, eventName, out _);
            activation.Set();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            // 激活是便利 UX:信号发不出(权限 / 竞态)不影响「二次实例按非零退出码退出」的主契约
        }
    }

    /// <summary>
    /// 注册激活监听(首例调用;线程池等待,不占线程)。返回的释放器必须由调用方在退出时释放。
    /// 注:<see cref="TryAcquire"/> 与本注册之间存在毫秒级窗口,窗口内的信号会丢失——激活属便利 UX,
    /// 二次实例仍按非零退出码退出,损失可接受(留档)。
    /// </summary>
    public IDisposable RegisterActivationListener(string eventName, Action onActivate)
    {
        ArgumentNullException.ThrowIfNull(onActivate);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        var activation = new EventWaitHandle(false, EventResetMode.AutoReset, eventName, out _);
        _registration = ThreadPool.RegisterWaitForSingleObject(
            activation,
            static (state, timedOut) => ((Action)state!).Invoke(),
            onActivate,
            millisecondsTimeOutInterval: -1,
            executeOnlyOnce: false);
        return new ActivationListener(this, activation);
    }

    /// <summary>释放:注销监听、释放互斥体(须在获取线程上)。幂等。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _registration?.Unregister(null);
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 线程亲和错位(非获取线程释放)或所有权已随弃权丢失:目标状态(不再持有)一致,如实放行
        }

        _mutex.Dispose();
    }

    /// <summary>激活监听的释放器:注销线程池等待并关事件句柄。</summary>
    private sealed class ActivationListener(SingleInstanceGuard owner, EventWaitHandle activation) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            owner._registration?.Unregister(null);
            owner._registration = null;
            activation.Dispose();
        }
    }
}
