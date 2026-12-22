using System.Windows;
using Qingniao.ViewerCore;
using Qingniao.Viewer.Tray;

namespace Qingniao.Viewer;

/// <summary>
/// 主控端入口(M3A-T10 统一 GUI 宿主):双击 / 无参 / <c>--tray</c> = 托盘常驻(单实例,二次启动激活既有实例后
/// 以非零退出码退出);<c>--headless …</c> 走无窗复测(先挂回父控制台恢复输出);<c>--help</c> 用法说明。
/// 无窗复测的退出码:0 = 跑满时长,1 = 会话提前结束 / 连接失败 / 被取消,2 = 参数错误;托盘二次启动退出码见
/// <see cref="SingleInstanceGuard.SecondInstanceExitCode"/>。WinExe 形态下 <c>dotnet run</c> 控制台窗口消失属预期(runbook 已注明)。
/// </summary>
public partial class App : Application
{
    private GuiHost? _host;

    private SingleInstanceGuard? _guard;

    private IDisposable? _activationListener;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length == 0 || IsTrayRequest(e.Args))
        {
            RunTray();
            return;
        }

        // 控制台模式:WinExe 无自带控制台,先挂回父控制台恢复输出(无父控制台时静默放行)
        HeadlessMode.AttachParentConsole();

        if (HeadlessCommandLineParser.IsHelpRequest(e.Args))
        {
            Console.Out.WriteLine(HeadlessCommandLineParser.Usage);
            Shutdown(0);
            return;
        }

        RunHeadlessAsync(e.Args);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activationListener?.Dispose();
        _activationListener = null;
        _guard?.Dispose(); // 释放单实例互斥体(须在获取线程 = UI 线程上)
        _guard = null;
        base.OnExit(e);
    }

    /// <summary>该组参数是否请求托盘形态(仅精确的 <c>--tray</c>;双击默认 = 托盘已由无参分支覆盖,其余参数一律走控制台模式交解析器定夺)。</summary>
    private static bool IsTrayRequest(string[] args) =>
        args is ["--tray"];

    /// <summary>
    /// 托盘常驻:抢占单实例互斥体——非首例发激活信号(首例打开设备列表)后以非零退出码退出;
    /// 首例转为显式关停模式(弹窗 / 占位窗的关闭不再等于应用退出),宿主装配(<see cref="GuiHost"/>)接管托盘与询问通道。
    /// </summary>
    private void RunTray()
    {
        _guard = SingleInstanceGuard.TryAcquire(SingleInstanceGuard.DefaultMutexName);
        if (_guard is null)
        {
            SingleInstanceGuard.SignalActivation(SingleInstanceGuard.ActivationEventName);
            Shutdown(SingleInstanceGuard.SecondInstanceExitCode);
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _host = new GuiHost();
        _activationListener = _guard.RegisterActivationListener(
            SingleInstanceGuard.ActivationEventName,
            onActivate: ShowDeviceListOnUi);
        _host.Start();
    }

    /// <summary>二次启动的激活请求:打开设备列表窗(线程池等待线程回调,归队 UI 线程;与托盘菜单同一入口)。</summary>
    private void ShowDeviceListOnUi() => Dispatcher.BeginInvoke(() => _host?.OpenDeviceList());

    /// <summary>无窗复测:HeadlessMode 自己兜住一切异常并以退出码交出,这里只负责收尾。窗口消息循环在此期间空转。</summary>
    private async void RunHeadlessAsync(string[] args)
    {
        Shutdown(await HeadlessMode.RunAsync(args));
    }
}
