using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Qingniao.Core.Identity;
using Qingniao.Core.Logging;
using Qingniao.LinkManager;
using Qingniao.ViewerCore;
using Qingniao.ViewerCore.Directory;

namespace Qingniao.Viewer.Tray;

/// <summary>
/// GUI 宿主装配(M3A-T10,brief Consumes「宿主装配」):托盘(<see cref="TrayHost"/>)、询问客户端
/// (<see cref="TrustPromptClient"/>)与询问弹窗(<see cref="ApprovalWindow"/>)、设备目录及其 R7 重建纪律的
/// 唯一持有者。全部状态在 WPF UI 线程上汇合(客户端事件已由其构造线程的 SynchronizationContext 投递;
/// 网卡变更事件经 Dispatcher 归队)。
/// <para><b>R7(目录生命周期裁定)</b>:网卡变更 → 旧 <see cref="DeviceDirectory"/> 与其 mDNS 发现实例一并
/// Dispose,<b>携新发现实例重建新目录</b>(库限制:发现实例 Stop→Start 静默失效,一律新建;devices.json 随新目录
/// 重播种)。重建以信号量串行,失败只记 Error 不弃托盘。</para>
/// <para><b>托盘状态输入</b>:服务可达性取自询问通道状态(T6 挂机连接);<b>会话中</b>按 R23 双向记账——
/// 本机查看远端(T11 会话视图,<see cref="SetViewerSessionActive"/>)与远端查看 / 控制本机(T12 R17 status
/// 轮询,<see cref="SetControlledSessionActive"/>)是两个独立事实,托盘图标按双向 OR 呈现(任一为真即 Active,
/// 映射已测试钉住 TrayStateResolverTests);<b>mesh 降级</b>自 M3A-T12(R17)起取自服务端 <c>status</c> 命令:
/// 按数秒级节奏轮询(通道连上后立即补一次),失败保留上次值如实留痕。离线可由通道不可达直接推导,
/// 轮询只在通道可达时进行。</para>
/// <para><b>退出语义</b>:退出 = 关 GUI(托盘 / 询问通道 / 目录),<b>不停服务</b>(服务是独立进程,SCM 自管)。</para>
/// </summary>
internal sealed class GuiHost : IAsyncDisposable
{
    /// <summary>查看端(托盘)日志落点:控制台在 WinExe 形态不可见,双落点文件为主(%LocalAppData%\Qingniao\logs\viewer.log)。</summary>
    public static readonly string ViewerLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Qingniao", "logs", "viewer.log");

    /// <summary>本机服务身份目录(与被控端共用;Per 机身份,目录过滤只比它)。</summary>
    private static readonly string ServiceIdentityDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Qingniao", "identity");

    private static readonly ILog ComponentLog = Log.ForComponent("gui-host", ViewerLogPath);

    private readonly Dispatcher _dispatcher;

    private readonly TrustPromptClient _client;

    private readonly TrayHost _tray;

    /// <summary>服务状态轮询(R17):数秒级节奏即可(Active/Degraded 是缓变事实;命令连接短命,轮询廉价)。</summary>
    private static readonly TimeSpan StatusPollInterval = TimeSpan.FromSeconds(5);

    /// <summary>状态轮询计时器(UI 线程;只在询问通道可达时真正发问)。</summary>
    private readonly DispatcherTimer _statusTimer;

    private readonly SemaphoreSlim _directoryRebuild = new(1, 1);

    private NetworkChangeSupervisor? _supervisor;

    private MdnsDiscovery? _discovery;

    private DeviceDirectory? _directory;

    private string? _ownFingerprint;

    private volatile bool _serviceReachable;

    /// <summary>本机在查看远端(查看端视角,T11 会话视图的输入;R23:与被控方向分开记账)。</summary>
    private bool _viewerSessionActive;

    /// <summary>远端在查看 / 控制本机(被控端视角,T12 R17 status 轮询的输入;安全攸关事实,与查看方向分开记账)。</summary>
    private bool _controlledSessionActive;

    private bool _meshDegraded;

    private ApprovalWindow? _approvalWindow;

    private Window? _deviceWindow;

    private Window? _trustWindow;

    private Window? _aboutWindow;

    private int _disposed;

    public GuiHost()
    {
        _dispatcher = Dispatcher.CurrentDispatcher; // 构造于 UI 线程(App.OnStartup)
        _client = new TrustPromptClient(ComponentLog);
        _client.PromptReceived += OnPromptReceived;
        _client.ChannelStateChanged += OnChannelStateChanged;
        _statusTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = StatusPollInterval };
        _statusTimer.Tick += (_, _) => PollServiceStatusQuietly();
        _tray = new TrayHost(new TrayHostActions(
            OpenDeviceList: OpenDeviceList,
            OpenTrustManager: ShowTrustManager,
            ShowAbout: ShowAbout,
            ExitRequested: ExitRequested));
    }

    /// <summary>启动:托盘可见、询问通道开始挂机重连、状态轮询起步、设备目录装配(尽力而为,失败只记日志)。</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _tray.Start();
        _client.Start();
        _statusTimer.Start(); // 通道连上时会立即补一次轮询(Tick 只是节奏兜底)
        StartDirectoryAssemblyQuietly();
        UpdateTrayState();
        ComponentLog.Info("[gui-host] 托盘宿主已启动(--tray);退出仅关 GUI,不停服务。");
    }

    /// <summary>托盘状态输入:本机在查看远端(T11 会话视图;查看端视角)。R23:与被控方向是两个事实,
    /// 分开记账——「会话中」图标按双向 OR 呈现(见 <see cref="TrayStateResolver"/>)。</summary>
    public void SetViewerSessionActive(bool viewerSessionActive)
    {
        _viewerSessionActive = viewerSessionActive;
        UpdateTrayState();
    }

    /// <summary>托盘状态输入:远端在查看 / 控制本机(T12 R17 status 轮询;被控端视角,安全攸关事实)。</summary>
    public void SetControlledSessionActive(bool controlledSessionActive)
    {
        _controlledSessionActive = controlledSessionActive;
        UpdateTrayState();
    }

    /// <summary>托盘状态输入:mesh 降级(T5 状态)。来源:T12 status 轮询(服务端 mesh 运行时状态,诚实呈现)。</summary>
    public void SetMeshDegraded(bool meshDegraded)
    {
        _meshDegraded = meshDegraded;
        UpdateTrayState();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        CloseWindow(ref _aboutWindow);
        CloseWindow(ref _trustWindow);
        CloseWindow(ref _deviceWindow);
        CloseWindow(ref _approvalWindow);
        _statusTimer.Stop(); // 状态轮询随宿主收场(Tick 捕获 this:不停则计时器滞留)
        _tray.Dispose();
        await _client.DisposeAsync();
        await DisposeDirectoryQuietlyAsync();
        _supervisor?.Dispose();
        _directoryRebuild.Dispose();
        ComponentLog.Info("[gui-host] 托盘宿主已退出(GUI 关闭;服务不受影响)。");
    }

    // ------------------------------------------------------------ 询问弹窗

    private void OnPromptReceived(object? sender, TrustPromptRequestEventArgs request)
    {
        // UI 线程(客户端已投递)。单会话闸保证同时只有一个询问;万一窗口滞留(如用户不答)而新询问先到:
        // 保留在窗询问、忽略新询问(服务端按无应答拒绝)——不做弹窗排队,不互相覆盖
        if (_approvalWindow is { IsLoaded: true })
        {
            ComponentLog.Warn($"[gui-host] 已有询问弹窗在窗,忽略新询问 {request.RequestId}(服务端将按无应答拒绝)。");
            return;
        }

        CloseWindow(ref _approvalWindow);
        _approvalWindow = new ApprovalWindow(_client, request);
        _approvalWindow.Show();
        ComponentLog.Info($"[gui-host] 询问弹窗已呈现:指纹 {request.Fingerprint},拟记名 {request.ProposedName},{request.TimeoutSeconds}s。");
    }

    private void OnChannelStateChanged(object? sender, TrustChannelStateEventArgs eventArgs)
    {
        _serviceReachable = eventArgs.State == TrustChannelState.Connected;
        UpdateTrayState();
        if (_serviceReachable)
            PollServiceStatusQuietly(); // 通道刚连上:立即补一次状态查询(不等下一个轮询节拍)
    }

    private void UpdateTrayState() => _tray.SetState(
        TrayStateResolver.Resolve(_viewerSessionActive, _controlledSessionActive, _meshDegraded, _serviceReachable));

    /// <summary>
    /// 服务状态轮询(R17,托盘 Active(会话中)/ Degraded 的数据源):经 <see cref="TrustPromptClient"/>
    /// 的短命命令连接问服务端 mesh 状态与会话占用。只在通道可达时发问(离线已由通道状态直接推导,不必空问);
    /// 失败只记 Info、保留上次状态(可达性归询问通道管,这里不越权翻转;命令连接短命,单次失败不指明服务处境)。
    /// </summary>
    private void PollServiceStatusQuietly()
    {
        if (!_serviceReachable)
            return;

        _ = PollAsync();

        async Task PollAsync()
        {
            try
            {
                var status = await _client.QueryStatusAsync().ConfigureAwait(true); // UI 线程发起,续体回 UI 线程
                SetControlledSessionActive(status.SessionActive);
                SetMeshDegraded(status.MeshDegraded);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ComponentLog.Info($"[gui-host] 服务状态查询失败(保留上次状态):{exception.Message}。");
            }
        }
    }

    // ------------------------------------------------------------ 菜单动作

    private void ExitRequested() => _ = DisposeAndShutDownAsync();

    private async Task DisposeAndShutDownAsync()
    {
        try
        {
            await DisposeAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 收尾异常不拦退出:目标状态(窗口 / 图标 / 通道不再活动)一致,如实留痕
            ComponentLog.Error("[gui-host] 退出收尾异常(仍按退出处理)。", exception);
        }
        finally
        {
            Application.Current.Shutdown(0);
        }
    }

    /// <summary>打开设备列表(M3A-T11 交付真窗):宿主导航窗(设备列表页 ↔ 会话视图)。菜单与二次启动激活共用本入口。</summary>
    public void OpenDeviceList()
    {
        ComponentLog.Info("[gui-host] 打开设备列表(托盘菜单 / 二次启动激活)。");
        if (FocusExisting(ref _deviceWindow))
            return;

        // 目录提供者交缝而不交实例:网卡变更会整体重建目录(R7),窗口在刷新时换订阅
        _deviceWindow = new MainWindow(new MainWindowContext(
            DirectoryProvider: () => _directory,
            SessionActiveChanged: SetViewerSessionActive,
            Log: ComponentLog));
        _deviceWindow.Show();
    }

    /// <summary>打开信任管理(M3A-T12 交付真窗):受信 / 拉黑两列,撤销(二次确认)/ 解除拉黑 / 改名,
    /// 本机指纹带外核对锚点。命令经询问客户端同一实例的短命命令连接(T7 管道命令面,R13)。</summary>
    private void ShowTrustManager()
    {
        ComponentLog.Info("[gui-host] 打开信任管理(撤销 / 解除拉黑 / 改名,经 T7 管道命令)。");
        if (FocusExisting(ref _trustWindow))
            return;

        _trustWindow = new TrustManagerWindow(new TrustManagerContext(
            Commands: _client,
            OwnFingerprint: () => _ownFingerprint,
            Log: ComponentLog));
        _trustWindow.Show();
    }

    private void ShowAbout()
    {
        if (FocusExisting(ref _aboutWindow))
            return;

        var fingerprintText = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { FontWeight = FontWeights.Bold, Text = "jjyc(去中心化 Windows 远程控制)" });
        panel.Children.Add(new TextBlock { Margin = new Thickness(0, 8, 0, 0), Text = $"版本:{typeof(GuiHost).Assembly.GetName().Version}" });
        panel.Children.Add(new TextBlock { Margin = new Thickness(0, 8, 0, 0), Text = "查看端身份指纹(本机,per 用户):" });
        panel.Children.Add(fingerprintText);
        panel.Children.Add(new TextBlock
        {
            Margin = new Thickness(0, 8, 0, 0),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x66, 0x66, 0x66)),
            TextWrapping = TextWrapping.Wrap,
            Text = "指纹是设备的唯一标识;对端批准本机前会在弹窗中核对此串。",
        });
        _aboutWindow = new Window
        {
            Title = "关于 — jjyc",
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize,
            Content = panel,
        };
        _aboutWindow.Show();
        _ = LoadViewerFingerprintAsync(fingerprintText);
    }

    /// <summary>取查看端(per 用户)身份指纹填入关于窗;失败如实显示,不静默。</summary>
    private async Task LoadViewerFingerprintAsync(TextBlock target)
    {
        try
        {
            var fingerprint = await Task.Run(() => ViewerIdentity.Load().Fingerprint);
            target.Text = fingerprint;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ComponentLog.Error("[gui-host] 查看端身份读取失败(关于窗如实显示)。", exception);
            target.Text = $"读取失败:{exception.Message}";
        }
    }

    private static bool FocusExisting<TWindow>(ref TWindow? window) where TWindow : Window
    {
        if (window is { IsLoaded: true })
        {
            window.Activate();
            return true;
        }

        CloseWindow(ref window);
        return false;
    }

    private static void CloseWindow<TWindow>(ref TWindow? window) where TWindow : Window
    {
        if (window is not { IsLoaded: true })
        {
            window = null;
            return;
        }

        try
        {
            window.Close();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ComponentLog.Warn($"[gui-host] 窗口 {window.Title} 关闭失败:{exception.Message}。");
        }

        window = null;
    }

    // ------------------------------------------------------------ 设备目录装配(R7:一律新建,不 Stop→Start)

    private void StartDirectoryAssemblyQuietly()
    {
        try
        {
            _ownFingerprint = new IdentityStore(ServiceIdentityDirectory, ComponentLog).GetOrCreate().Fingerprint;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 服务身份损坏(fail-closed 档):目录停摆但不弃托盘——发现服务于设备列表(T11),询问弹窗不依赖它
            ComponentLog.Error("[gui-host] 本机服务身份读取失败,设备目录不装配(信任询问不受影响)。", exception);
            return;
        }

        _supervisor = new NetworkChangeSupervisor();
        _supervisor.NetworkChanged += OnNetworkChanged;
        _supervisor.StartAsync();
        _ = RebuildDirectoryAsync();
        ComponentLog.Info($"[gui-host] 设备目录已装配(自身指纹 {_ownFingerprint}),网卡变更将重建 mDNS 实例。");
    }

    private void OnNetworkChanged(object? sender, EventArgs e) =>
        _ = _dispatcher.InvokeAsync(async () => await RebuildDirectoryAsync());

    /// <summary>R7 重建:Dispose 旧目录与旧发现实例,携<b>新</b>发现实例构造<b>新</b>目录(禁 Stop→Start 复用)。串行化。</summary>
    private async Task RebuildDirectoryAsync()
    {
        if (_ownFingerprint is null)
            return;

        await _directoryRebuild.WaitAsync();
        try
        {
            await DisposeDirectoryQuietlyAsync();

            var discovery = new MdnsDiscovery();
            var directory = new DeviceDirectory(
                discovery,
                TimeProvider.System,
                new DeviceStore(DeviceStore.DefaultFilePath),
                _ownFingerprint);
            directory.StartAsync(); // 先订阅 PeerFound,再启动发现:不丢首波通告
            await discovery.StartAsync();
            _discovery = discovery;
            _directory = directory;
            ComponentLog.Info("[gui-host] 设备目录已(重)建:新 mDNS 发现实例就位。");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 重建失败(组播不可用等):目录停摆但不弃托盘,下次网卡变更再试
            ComponentLog.Error("[gui-host] 设备目录重建失败(下次网卡变更再试)。", exception);
        }
        finally
        {
            _directoryRebuild.Release();
        }
    }

    private async Task DisposeDirectoryQuietlyAsync()
    {
        if (_directory is not null)
        {
            await _directory.DisposeAsync();
            _directory = null;
        }

        if (_discovery is not null)
        {
            await _discovery.DisposeAsync();
            _discovery = null;
        }
    }
}
