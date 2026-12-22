using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Qingniao.Core.Identity;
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
/// <para>断线自动重连(M3A-T15):会话非正常结束(传输类)后由 <see cref="ReconnectSupervisor"/> 自动重拨
/// (退避 2s/5s/10s 共 3 次),成功即新建 <see cref="ViewerSession"/> 重挂桥;三败落诚实失败态并亮「重连」
/// (手动单次重拨);对端正忙 / 用户断开 / 对端正常关停 / 审批拒绝不自动重连。</para>
/// <para>查看端的事件在泵线程上引发,一律切回界面线程;状态条按固定节拍读数(不逐帧刷新)。</para>
/// </summary>
public partial class MainWindow : Window
{
    private static readonly TimeSpan StatusInterval = TimeSpan.FromMilliseconds(250);

    private readonly MainWindowContext _context;

    private readonly DeviceListViewModel _list;

    private readonly SessionInputGate _inputGate = new();

    private readonly HostNavigator _navigator = new();

    /// <summary>重连门闸(T15 审查修复):会话视图导航即换代——换代后待决的自动重连启动与重拨交付一律作废。</summary>
    private readonly ReconnectGate _reconnectGate = new();

    private readonly DispatcherTimer _statusTimer;

    private ViewerSession? _session;

    /// <summary>当前会话的目录条目(重连按其指纹回目录重查;候选重算——T9 契约)。</summary>
    private DeviceEntry? _activeEntry;

    /// <summary>最近一次重拨实际采用的目录条目(重连成功后据此刷新会话视图标题)。</summary>
    private DeviceEntry? _redialEntry;

    /// <summary>断线自动重连监理(T15):随会话装配,会话非正常结束后自动重拨。null = 无会话期。</summary>
    private ReconnectSupervisor? _reconnect;

    /// <summary>known-hosts(T8):列表连接与断线重连共用同一信任文件(T11 装配上移至此,重连直取)。</summary>
    private KnownHostsStore? _knownHosts;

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
        try
        {
            _knownHosts = new KnownHostsStore(KnownHostsStore.DefaultFilePath);
        }
        catch (KnownHostsStoreException exception)
        {
            // known-hosts 损坏 fail-closed(T8):禁连并把原因呈现在列表页,绝不当作无已知设备继续
            _context.Log.Error("已知设备文件损坏(fail-closed:设备连接已禁用)。", exception);
            _knownHosts = null;
        }

        return new DeviceListViewModel(
            _context.DirectoryProvider,
            _knownHosts,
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

        AttachNewSession(entry, dial);
    }

    /// <summary>
    /// 采用一次已确立的会话(一键连接 / 断线重连共用):新建 <see cref="ViewerSession"/>(一会话一对象:重连
    /// 绝不复用旧实例)、重挂输入 / 事件桥、刷新路径与指纹对,并随会话装配重连监理(T15)。
    /// </summary>
    private void AttachNewSession(DeviceEntry entry, DialResult dial)
    {
        if (_closing)
        {
            _ = DisposeQuietlyAsync(dial.Client); // 重连确立前窗口已关:不留会话
            return;
        }

        ReconnectButton.Visibility = Visibility.Collapsed;
        var session = new ViewerSession(_context.Log);
        session.SessionEnded += Session_SessionEnded;
        session.TrustPrompt += Session_TrustPrompt;
        session.FramePresented += Session_FramePresented;
        session.Adopt(dial);
        _session = session;
        _activeEntry = entry;
        AttachReconnectSupervisor(entry);
        _remoteFingerprint = dial.ActualFingerprint;
        RenderArea.Attach(session.Client?.Presenter);
        ShowSessionView(entry.Name);
        _context.SessionActiveChanged?.Invoke(true);
        SetState("已连接");
    }

    /// <summary>
    /// 随会话装配重连监理(T15):重拨缝 = 目录按指纹(兜底同名异指纹,交钉扎规则表如实裁决)重查条目后
    /// 走完整 <see cref="ConnectFlow"/>(候选重算、确认对话框照常);进展与结局经 Dispatcher 归队界面线程。
    /// </summary>
    private void AttachReconnectSupervisor(DeviceEntry entry)
    {
        _reconnect?.Cancel(); // 换会话:旧监理(若仍在循环)静默收场
        var supervisor = new ReconnectSupervisor(
            token => RedialAsync(entry.Fingerprint, entry.Name, token),
            text => Dispatcher.BeginInvoke(() => SetState(text)),
            _context.Log);
        supervisor.Reconnected += dial => Dispatcher.BeginInvoke(() =>
        {
            // 交付闸:重拨期间用户已导航离开会话视图(代次已换)→ 不采用、不导航,句柄就地释放(R2① 不留泄漏)
            if (_closing || _reconnectGate.IsDialStale())
            {
                _ = DisposeQuietlyAsync(dial.Client);
                return;
            }

            AttachNewSession(_redialEntry ?? entry, dial);
        });
        supervisor.Stopped += (copy, canRetry) => Dispatcher.BeginInvoke(() =>
        {
            SetState(copy);
            ReconnectButton.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
        });
        _reconnect = supervisor;
    }

    /// <summary>
    /// 一次重拨(生产缝):导航代次捕获(交付闸)→ 目录重读(网卡变更后目录可能整体重建,快照即最新
    /// 事实;目录停摆如实点名,不冒充「设备不在目录」)→ 指纹精确取同一身份(候选重算),不在目录时兜底
    /// 同名异指纹条目(② 身份变化在拨号前如实阻断)→ 完整连接流程。设备已从目录消失、身份读取失败均按
    /// 诚实分类收场,不自动重生成身份。
    /// </summary>
    private async Task<ConnectFlowResult> RedialAsync(string fingerprint, string deviceName, CancellationToken cancellationToken)
    {
        _reconnectGate.CaptureForDial(); // 交付闸的第一半:拨号开始的代次(交付时据此判过期)
        var directory = _context.DirectoryProvider();
        if (directory is null)
        {
            // 目录停摆(身份读取失败 / 重建失败时宿主置空,重建后恢复):如实点名,不当作「设备不在目录」
            return new ConnectFlowResult.Failed(
                ConnectFailureKind.NoCandidates,
                "未能重连:设备目录尚未就绪(等待目录重建后自动再试;若持续如此请重启应用)。");
        }

        var entry = ReconnectSupervisor.ResolveEntry(directory.Snapshot(), fingerprint, deviceName);
        if (entry is null)
        {
            return new ConnectFlowResult.Failed(
                ConnectFailureKind.NoCandidates,
                $"未能重连:设备已不在设备目录中(可能已离线或被移除;指纹 {fingerprint})。");
        }

        _redialEntry = entry;
        NodeIdentity identity;
        try
        {
            identity = ViewerIdentity.Load();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _context.Log.Error("读取查看端身份失败(fail-closed:不自动重生成)。", exception);
            return new ConnectFlowResult.Failed(
                ConnectFailureKind.InternalError,
                $"连接失败:读取查看端身份失败(fail-closed:不自动重生成):{exception.Message}");
        }

        var flow = new ConnectFlow(CreatePlanner(), _knownHosts, ConnectDialogs(), _context.Log);
        return await flow.ConnectAsync(entry, identity, cancellationToken).ConfigureAwait(false);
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
        _reconnectGate.LeaveSessionView(); // 换代:待决的自动重连启动与重拨交付自此作废(不得从列表页背后偷起)
        BackButton.IsEnabled = false;
        SetState("未连接");
        _list.NotifySessionEnded();
        _list.Refresh(); // 会话期间目录可能有驱逐 / 拒绝(无事件):回列表即补看
    }

    // ---------------------------------------------------------------- 连接 / 断开(M2 语义)

    private async void Back_Click(object sender, RoutedEventArgs e)
    {
        _reconnect?.Cancel(); // 在途自动 / 手动重连一并收场(静默),再走断开导航
        await DisconnectAsync();
    }

    /// <summary>「重连」(T15,自动重连三败后的诚实失败态):手动单次重拨全流程;在途时监理自行拒绝重复点击。</summary>
    private async void Reconnect_Click(object sender, RoutedEventArgs e)
    {
        if (_reconnect is not null)
        {
            await _reconnect.RetryOnceAsync();
        }
    }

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
        _reconnect?.Cancel(); // 在途自动 / 手动重连收场(监理会把取消后的孤儿客户端就地释放,不留泄漏)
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
        _context.SessionActiveChanged?.Invoke(false);
        var generation = _reconnectGate.CaptureForSessionEnd(); // 让出界面线程之前捕获(旧会话释放在下个 await 让出)
        if (ended is not null)
        {
            await ended.DisposeAsync();
        }

        _inputGate.Reset(); // 远端结束会话:释放记账的按下态(如失焦瞬间会话被拒),不留进下一次
        if (ended is not null)
        {
            // 会话在场时结束:按裁决分流——传输类自动重连(状态条改由监理驱动,三败再落诚实失败态),
            // 其余如实呈现不自动重连(R16:不打扰对方)
            switch (ReconnectSupervisor.ClassifySessionEnd(e))
            {
                case ReconnectVerdict.Redial when _reconnect is not null && !_closing
                    && _reconnectGate.MayAutoStart(generation):
                    // 换代闸:让出界面线程期间用户已导航(「断开并返回」落在释放的 await 上)→ 不再发起
                    _reconnect.Start();
                    break;
                case ReconnectVerdict.Stop stop:
                    SetState(stop.Copy);
                    ReconnectButton.Visibility = Visibility.Collapsed;
                    break;
                default:
                    SetState(SessionEndCopy.Describe(e.Reason, e.Origin)); // R16(b):审批拒绝 / 超时按会话域失败如实点名
                    break;
            }
        }
        else
        {
            // 迟到的结束事件(用户已断开收场,或在途重连刚被取消):只呈现既有文案,绝不发起重连
            // (否则排队中的传输类结束事件会在列表页背后偷起重连,成功后还会把用户拽回会话视图)
            SetState(SessionEndCopy.Describe(e.Reason, e.Origin));
        }

        // 重连在途时留在会话视图;「断开并返回」仍可用(无会话时只导航,同时取消在途重连)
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
