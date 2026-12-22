using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Qingniao.Core.Logging;
using Qingniao.ViewerCore;
using Qingniao.ViewerCore.Directory;
using Qingniao.ViewerCore.Input;

namespace Qingniao.Viewer;

/// <summary>宿主窗口的装配上下文(M3A-T11):由 GUI 宿主(<see cref="Tray.GuiHost"/>)注入——目录提供者(网卡变更后
/// 宿主会整体重建目录实例)、托盘的会话中标志回调与日志落点。窗口只经这些缝与宿主耦合。</summary>
/// <param name="DirectoryProvider">当前设备目录(可能为 null:身份读取失败 / 重建失败时目录停摆)。</param>
/// <param name="SessionActiveChanged">托盘状态输入:会话中(安全攸关事实)。</param>
/// <param name="Log">查看端组件日志(宿主已按 GUI 形态双落点)。</param>
internal sealed record MainWindowContext(
    Func<DeviceDirectory?> DirectoryProvider,
    Action<bool>? SessionActiveChanged,
    ILog Log);

/// <summary>
/// 主控端宿主窗口(M3A-T11):设备列表页(一键连接)↔ 会话视图的宿主导航。列表与连接逻辑在
/// <see cref="DeviceListViewModel"/>;会话视图沿用 M2——渲染区(<see cref="RenderHost"/>)、状态条(指纹对 /
/// 输入响应 RTT 的 P50 / P95、呈现帧率)、键鼠捕获,外加审批修订的三件事:①渲染区按源分辨率等比 letterbox
/// (<see cref="AspectFitDecorator"/>);②随窗口缩放等比缩放(同一装饰器的布局);③失焦即释放全部按下态并暂停注入
/// (<see cref="SessionInputGate"/>)。审批等待期间沿用 M2「等待对方批准」文案,不设任何超时(R16)。
/// <para>查看端的事件在泵线程上引发,一律切回界面线程;状态条按固定节拍读数(不逐帧刷新)。</para>
/// </summary>
public partial class MainWindow : Window
{
    private static readonly TimeSpan StatusInterval = TimeSpan.FromMilliseconds(250);

    private readonly MainWindowContext _context;

    private readonly DeviceListViewModel _list;

    private readonly SessionInputGate _inputGate = new();

    private readonly HostNavigator _navigator = new();

    private readonly DispatcherTimer _statusTimer;

    private ViewerSession? _session;

    private string? _localFingerprint;

    private string? _remoteFingerprint;

    private long _lastFrames;

    private long _lastSampleAt;

    private bool _closing;

    internal MainWindow(MainWindowContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        InitializeComponent();
        _context = context;
        _list = BuildViewModel();
        ListPage.ViewModel = _list;
        _list.SessionReady += List_SessionReady;
        RenderArea.Input += RenderArea_Input;
        _navigator.PageChanged += ApplyPage;
        ApplyPage(_navigator.Current); // 初始即按状态推导两页可见性(会话视图 Hidden:布局照跑、HWND 已建而不可见)
        Activated += (_, _) => _inputGate.Resume(); // 重新聚焦:恢复注入(失焦时按下态已全部释放)
        Deactivated += (_, _) => SuspendInput();
        _statusTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = StatusInterval };
        _statusTimer.Tick += (_, _) => RefreshStatus();
        _statusTimer.Start();
        LoadLocalFingerprintAsync();
    }

    // ---------------------------------------------------------------- 设备列表(一键连接)

    private DeviceListViewModel BuildViewModel()
    {
        KnownHostsStore? knownHosts = null;
        try
        {
            knownHosts = new KnownHostsStore(KnownHostsStore.DefaultFilePath);
        }
        catch (KnownHostsStoreException exception)
        {
            // known-hosts 损坏 fail-closed(T8):禁连并把原因呈现在列表页,绝不当作无已知设备继续
            _context.Log.Error("已知设备文件损坏(fail-closed:设备连接已禁用)。", exception);
        }

        return new DeviceListViewModel(
            _context.DirectoryProvider,
            knownHosts,
            () => ViewerIdentity.Load(),
            CreatePlanner,
            ConnectDialogs(),
            action => Dispatcher.BeginInvoke(action),
            _context.Log);
    }

    /// <summary>生产拨号缝:按候选建窗上查看客户端(R2①:已确立会话随 DialResult 交付,ViewerSession 复用)。</summary>
    private ConnectPlanner CreatePlanner() => new(
        (candidate, identity, initiator, budget, cancellationToken) => ViewConnection.DialAsync(
            () => new ViewClient(RenderArea.WindowHandle, _context.Log),
            candidate,
            identity,
            initiator,
            budget,
            _context.Log,
            cancellationToken));

    /// <summary>确认对话框(首连 / 换名 / 身份变化):指纹核对文案 + 明确的是 / 否;拒绝即中止且不落盘。
    /// 流程内部的续接在任意线程上恢复(ConfigureAwait(false)),弹窗必须显式归队界面线程。</summary>
    private ConnectFlowDialogs ConnectDialogs() => new()
    {
        ConfirmFirstConnectAsync = (name, fingerprint) => ConfirmAsync(
            $"首次连接「{name}」",
            $"设备名:{name}\n对端指纹:{fingerprint}\n\n"
            + "请与该设备上显示的指纹核对一致后再信任(网络通告不可作为信任依据)。\n信任并连接?"),
        ConfirmRenameAsync = (oldName, newName, fingerprint) => ConfirmAsync(
            "设备改名",
            $"指纹 {fingerprint} 的设备\n原名「{oldName}」,现通告为「{newName}」。\n\n"
            + $"更新信任记录(「{oldName}」迁移为「{newName}」)并连接?"),
        ConfirmIdentityChangedAsync = (name, pinned, fingerprint, isMeasured) => ConfirmAsync(
            "设备身份变化",
            isMeasured
                ? $"「{name}」此前信任的指纹:{pinned}\n本次实测指纹:{fingerprint}\n\n"
                    + "这不是同一个设备身份。仅当你确认这是同一台设备重装系统或更换密钥后,才应重新信任;\n"
                    + "否则请勿信任(可能是伪造通告或中间人)。重新信任并连接?"
                : $"「{name}」此前信任的指纹:{pinned}\n本次通告指纹:{fingerprint}(未经握手核实,连接时再校验)\n\n"
                    + "这不是同一个设备身份,且上面的指纹来自未经认证的网络通告。仅当你确认这是同一台设备\n"
                    + "重装系统或更换密钥后才应重新信任;否则请勿信任。重新信任并连接?"),
    };

    private Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(
        Dispatcher.Invoke(() =>
            MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No))
        == MessageBoxResult.Yes);

    private void List_SessionReady(DeviceEntry entry, DialResult dial)
    {
        if (_closing)
        {
            _ = DisposeQuietlyAsync(dial.Client); // 连接完成前窗口已关:不留会话
            return;
        }

        var session = new ViewerSession(_context.Log);
        session.SessionEnded += Session_SessionEnded;
        session.TrustPrompt += Session_TrustPrompt;
        session.FramePresented += Session_FramePresented;
        session.Adopt(dial);
        _session = session;
        _remoteFingerprint = dial.ActualFingerprint;
        RenderArea.Attach(session.Client?.Presenter);
        ShowSessionView(entry.Name);
        _context.SessionActiveChanged?.Invoke(true);
        SetState("已连接");
    }

    // ---------------------------------------------------------------- 导航(可见性从唯一状态推导)

    /// <summary>
    /// 按导航状态推导两页可见性(<b>唯一</b>改可见性的地方)。会话视图离开会话态即 Hidden:Win32 子窗口
    /// (airspace 之上)随 HwndHost 的 IsVisible 收起,列表页不被黑色渲染窗压死;Hidden 保布局,
    /// 渲染区保持已建已排,拨号缝在列表页之下仍拿得到有效句柄。
    /// </summary>
    private void ApplyPage(HostPage page)
    {
        ListPage.Visibility = page == HostPage.DeviceList ? Visibility.Visible : Visibility.Collapsed;
        SessionView.Visibility = page == HostPage.SessionView ? Visibility.Visible : Visibility.Hidden;
    }

    private void ShowSessionView(string deviceName)
    {
        _navigator.ShowSessionView();
        SessionTitle.Text = deviceName;
        PathText.Text = "路径:" + (_session?.PathDisplay is { Length: > 0 } path ? path : "—");
        BackButton.IsEnabled = true;
    }

    private void ShowListPage()
    {
        _navigator.ShowListPage();
        BackButton.IsEnabled = false;
        SetState("未连接");
        _list.NotifySessionEnded();
        _list.Refresh(); // 会话期间目录可能有驱逐 / 拒绝(无事件):回列表即补看
    }

    // ---------------------------------------------------------------- 连接 / 断开(M2 语义)

    private async void Back_Click(object sender, RoutedEventArgs e) => await DisconnectAsync();

    private async Task DisconnectAsync()
    {
        var session = _session;
        _session = null;
        RenderArea.Detach(); // 呈现器随 ViewClient 释放:先摘掉,不再碰它
        if (session is not null)
        {
            await session.DisposeAsync(); // 查看端释放(被控端随即察觉断开并回到 Idle);输入闸收场在其后,不漏进垂死的会话
            _context.SessionActiveChanged?.Invoke(false);
        }

        _inputGate.Reset(); // 会话收场:按下态记账清零(不带入下一次)、暂停态一并解除
        ShowListPage();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        _statusTimer.Stop(); // 状态节拍随窗收场(Tick 捕获 this:不停则窗口滞留)
        _closing = true; // 连接还在进行时关窗:连上之后不留会话
        _list.CancelConnect();
        if (_session is null)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        await DisconnectAsync(); // 先让查看端释放(被控端随即回到 Idle),再关窗
        Close();
    }

    // ---------------------------------------------------------------- 查看端事件(泵线程 → 界面线程)

    private void Session_SessionEnded(object? sender, ViewSessionEndedEventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => _ = EndSessionOnUiThreadAsync(e));

    private async Task EndSessionOnUiThreadAsync(ViewSessionEndedEventArgs e)
    {
        var ended = _session;
        _session = null;
        RenderArea.Detach();
        SetState(SessionEndCopy.Describe(e.Reason, e.Origin)); // R16(b):审批拒绝 / 超时按会话域失败如实点名
        _context.SessionActiveChanged?.Invoke(false);
        if (ended is not null)
        {
            await ended.DisposeAsync();
        }

        _inputGate.Reset(); // 远端结束会话:释放记账的按下态(如失焦瞬间会话被拒),不留进下一次
        // 留在会话视图如实展示结束原因;「断开并返回」仍可用(无会话时只导航,不再断开)
    }

    private void Session_TrustPrompt(object? sender, TrustPromptEventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            SetState($"已连接:等待对方批准({e.Timeout.TotalSeconds:0} 秒内无应答视为拒绝)"));

    private void Session_FramePresented(object? sender, FramePresentedEventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            // 源分辨率到手(或变化):letterbox 重新排版(①);等比缩放由布局随窗口尺寸自动完成(②)
            RenderFit.SourceWidth = e.Width;
            RenderFit.SourceHeight = e.Height;
        });

    // ---------------------------------------------------------------- 键鼠:闸 + 会话(失焦释放按下态,审批修订③)

    private void RenderArea_Input(Core.Input.InputEvent inputEvent)
    {
        var session = _session;
        if (session is null)
        {
            return;
        }

        foreach (var sendable in _inputGate.Observe(inputEvent))
        {
            session.SendInput(sendable);
        }
    }

    /// <summary>窗口失焦(切窗 / 最小化):释放全部按下态(修饰键 / 鼠标键)并暂停注入,杜绝远端卡键卡标。
    /// 释放事件必须先于暂停期被丢弃的任何输入到达远端;不再改动状态条(「等待对方批准」等文案不被覆盖,R16)。</summary>
    private void SuspendInput()
    {
        var session = _session;
        if (session is null)
        {
            return;
        }

        foreach (var release in _inputGate.Suspend())
        {
            session.SendInput(release);
        }
    }

    private void RefreshStatus()
    {
        var client = _session?.Client;
        if (client?.RemoteFingerprint is { } remoteFingerprint)
        {
            _remoteFingerprint = remoteFingerprint; // 连接期间记下对端指纹;会话结束后继续显示这一对
        }

        FingerprintsText.Text = $"指纹对:本机 {_localFingerprint ?? "—"} ⇄ 对端 {_remoteFingerprint ?? "—"}";
        if (client is null)
        {
            LatencyText.Text = "P50 — / P95 —";
            FpsText.Text = "— fps";
            return;
        }

        var rtt = client.Rtt.Snapshot(); // 输入响应 RTT(查看端时钟):M2-L 只测得并展示,不带阈值
        LatencyText.Text = rtt.Count == 0
            ? "P50 — / P95 —(尚无输入响应样本)"
            : $"P50 {rtt.P50Ms:0.0} / P95 {rtt.P95Ms:0.0} ms(样本 {rtt.Count})";

        var now = Stopwatch.GetTimestamp();
        var frames = client.FramesPresented;
        var elapsed = Stopwatch.GetElapsedTime(_lastSampleAt, now).TotalSeconds;
        if (elapsed > 0)
        {
            FpsText.Text = $"{(frames - _lastFrames) / elapsed:0.0} fps";
            _lastFrames = frames;
            _lastSampleAt = now;
        }
    }

    private async void LoadLocalFingerprintAsync()
    {
        try
        {
            _localFingerprint = await Task.Run(() => ViewerIdentity.Load().Fingerprint);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _context.Log.Error("读取查看端身份失败(fail-closed:不自动重生成)。", exception);
            _localFingerprint = "不可用";
        }
    }

    private void SetState(string state) => StateText.Text = state;

    private static async Task DisposeQuietlyAsync(ViewClient? client)
    {
        if (client is not null)
        {
            await client.DisposeAsync();
        }
    }
}
