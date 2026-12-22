using System.Windows;
using System.Windows.Threading;
using Qingniao.Core.Logging;

namespace Qingniao.Viewer.Tray;

/// <summary>
/// 信任询问对话框(M3A-T10):指纹全串 + 拟记名 + 倒计时(取服务端下发的 timeoutSeconds,生产 = 协调器 60s),
/// 「允许」「拒绝」两键经 <see cref="TrustPromptClient.SendAnswerAsync"/> 送应答。倒计时到零即关窗不送应答——
/// 服务端按无应答拒绝,两侧语义一致(fail-closed)。应答发出后按钮即禁用;通道已断开时 SendAnswerAsync
/// 抛 <see cref="InvalidOperationException"/>:如实记日志并关窗(服务端会按无应答收场)。
/// </summary>
public partial class ApprovalWindow : Window
{
    private static readonly ILog ComponentLog = Log.ForComponent("approval");

    private readonly TrustPromptClient _client;

    private readonly TrustPromptRequestEventArgs _request;

    private readonly DispatcherTimer _countdown;

    private int _secondsRemaining;

    private bool _answering;

    public ApprovalWindow(TrustPromptClient client, TrustPromptRequestEventArgs request)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        _client = client;
        _request = request;
        InitializeComponent();

        FingerprintText.Text = $"设备指纹:{request.Fingerprint}";
        ProposedNameText.Text = $"批准后将记为:{request.ProposedName}";
        _secondsRemaining = request.TimeoutSeconds;
        RefreshCountdown();

        _countdown = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _countdown.Tick += (_, _) => OnCountdownTick();
        _countdown.Start();
    }

    private void OnCountdownTick()
    {
        if (_answering)
            return;

        _secondsRemaining--;
        if (_secondsRemaining <= 0)
        {
            // 逾期未答:关窗不送应答,服务端按无应答拒绝(与倒计时文案承诺一致)
            _countdown.Stop();
            ComponentLog.Info($"[approval] 询问 {_request.RequestId} 到时未答,关窗(服务端按拒绝处理)。");
            Close();
            return;
        }

        RefreshCountdown();
    }

    private async void Allow_Click(object sender, RoutedEventArgs e) => await AnswerAsync(approved: true);

    private async void Deny_Click(object sender, RoutedEventArgs e) => await AnswerAsync(approved: false);

    private async Task AnswerAsync(bool approved)
    {
        if (_answering)
            return;

        _answering = true;
        _countdown.Stop();
        AllowButton.IsEnabled = false;
        DenyButton.IsEnabled = false;
        CountdownText.Text = "正在发送应答…";
        try
        {
            await _client.SendAnswerAsync(_request.RequestId, approved, System.Threading.CancellationToken.None);
            ComponentLog.Info($"[approval] 询问 {_request.RequestId} 已应答:{(approved ? "允许" : "拒绝")}。");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 通道已断开 / 询问已被新询问取代:应答送不出,服务端按无应答收场;如实留痕后关窗
            ComponentLog.Error($"[approval] 询问 {_request.RequestId} 应答送出失败(通道失效),按无应答了结。", exception);
        }

        Close();
    }

    private void RefreshCountdown() =>
        CountdownText.Text = $"{_secondsRemaining} 秒内应答,逾期视为拒绝";

    protected override void OnClosed(EventArgs e)
    {
        _countdown.Stop();
        base.OnClosed(e);
    }
}
