using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Qingniao.Core.Logging;
using Qingniao.ViewerCore;

namespace Qingniao.Viewer;

/// <summary>
/// 主控端窗口(M2-T10):目标输入(节点名或 overlay 地址)与目标指纹、连接 / 断开、视频渲染区(<see cref="RenderHost"/>)、
/// 状态条(指纹对、输入响应 RTT 的 P50 / P95、呈现帧率)。会话逻辑在 <see cref="ViewerSession"/>,这里只有界面。
/// <para>查看端的事件在泵线程上引发,一律切回界面线程;状态条按固定节拍读数(不逐帧刷新)。</para>
/// </summary>
public partial class MainWindow : Window
{
    private static readonly TimeSpan StatusInterval = TimeSpan.FromMilliseconds(250);

    private static readonly ILog ComponentLog = Log.ForComponent("viewer");

    private readonly DispatcherTimer _statusTimer;

    private ViewerSession? _session;

    private string? _localFingerprint;

    private string? _remoteFingerprint;

    private long _lastFrames;

    private long _lastSampleAt;

    private bool _closing;

    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();
        RenderArea.Input += RenderArea_Input;
        _statusTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = StatusInterval };
        _statusTimer.Tick += (_, _) => RefreshStatus();
        _statusTimer.Start();
        LoadLocalFingerprintAsync();
    }

    // ---------------------------------------------------------------- 连接 / 断开

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not null)
        {
            return;
        }

        SetBusy(true);
        try
        {
            var fingerprint = FingerprintBox.Text.Trim();
            var remote = await ViewerTarget.ResolveAsync(
                ViewerTarget.Parse(TargetBox.Text, HeadlessCommandLineParser.DefaultPort),
                CancellationToken.None);
            var identity = await Task.Run(() => ViewerIdentity.Load());
            _localFingerprint = identity.Fingerprint;
            _remoteFingerprint = null;
            SetState($"连接中 → {remote}(网络未就绪时会在时限内重试)");

            var session = new ViewerSession(ComponentLog);
            session.SessionEnded += Session_SessionEnded;
            session.TrustPrompt += Session_TrustPrompt;
            await session.ConnectAsync(remote, identity, fingerprint, RenderArea.WindowHandle, CancellationToken.None);
            if (_closing)
            {
                await session.DisposeAsync(); // 连接期间窗口已被关:不留会话
                return;
            }

            _session = session;
            RenderArea.Attach(session.Client?.Presenter);
            _lastFrames = 0;
            _lastSampleAt = Stopwatch.GetTimestamp();
            SetState("已连接");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ComponentLog.Error("连接失败。", exception);
            SetState("连接失败:" + exception.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void Disconnect_Click(object sender, RoutedEventArgs e) => await DisconnectAsync();

    private async Task DisconnectAsync()
    {
        var session = _session;
        _session = null;
        RenderArea.Detach(); // 呈现器随 ViewClient 释放:先摘掉,不再碰它
        if (session is not null)
        {
            await session.DisposeAsync();
            SetState("已断开");
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        _closing = true; // 连接还在进行时关窗:连上之后不留会话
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
        SetState(e.Origin == ViewSessionEndOrigin.Remote
            ? $"被控端结束会话:{e.Reason}"
            : $"会话结束:{e.Reason}");
        if (ended is not null)
        {
            await ended.DisposeAsync();
        }

        RefreshButtons();
    }

    private void Session_TrustPrompt(object? sender, TrustPromptEventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            SetState($"已连接:等待对方批准({e.Timeout.TotalSeconds:0} 秒内无应答视为拒绝)"));

    // ---------------------------------------------------------------- 状态条

    private void RenderArea_Input(Core.Input.InputEvent inputEvent) => _session?.SendInput(inputEvent);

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
            ComponentLog.Error("读取查看端身份失败(fail-closed:不自动重生成)。", exception);
            _localFingerprint = "不可用";
        }
    }

    private void SetState(string state) => StateText.Text = state;

    private void SetBusy(bool busy)
    {
        _busy = busy;
        RefreshButtons();
    }

    private void RefreshButtons()
    {
        ConnectButton.IsEnabled = !_busy && _session is null;
        DisconnectButton.IsEnabled = !_busy && _session is not null;
    }
}
