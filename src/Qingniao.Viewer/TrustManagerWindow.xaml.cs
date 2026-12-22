using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Qingniao.Core.Logging;
using Qingniao.Viewer.Tray;

namespace Qingniao.Viewer;

/// <summary>信任管理窗口的装配上下文(M3A-T12):由 GUI 宿主(<see cref="Tray.GuiHost"/>)注入——命令客户端
/// (生产 = <see cref="TrustPromptClient"/>,与询问弹窗共用同一实例与同一管道)、本机指纹提供者(宿主持有的
/// 被控端身份;身份损坏时返回 null,窗口如实显示「不可用」)与日志落点。窗口只经这些缝与宿主耦合。</summary>
/// <param name="Commands">信任管理命令客户端(短命命令连接,R13)。</param>
/// <param name="OwnFingerprint">本机指纹(带外核对锚点);null = 身份不可用。</param>
/// <param name="Log">查看端组件日志(宿主已按 GUI 形态双落点)。</param>
internal sealed record TrustManagerContext(
    ITrustCommandClient Commands,
    Func<string?> OwnFingerprint,
    ILog Log);

/// <summary>
/// 信任管理窗口(M3A-T12):受信 / 拉黑两列 + 行操作(撤销→拉黑须二次确认、解除拉黑→未知、改名)+ 本机指纹
/// 醒目置顶(带外核对锚点)。逻辑全在 <see cref="TrustManagerViewModel"/>(视图模型测试覆盖),本类只有装配、
/// 对话框与动作按钮的可用性推导;服务不可达(<see cref="TrustManagerViewModel.ServiceAvailable"/>=false)时
/// 全部管理动作禁用并在状态区提示。
/// </summary>
public partial class TrustManagerWindow : Window
{
    private readonly TrustManagerViewModel _viewModel;

    internal TrustManagerWindow(TrustManagerContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        InitializeComponent();
        _viewModel = new TrustManagerViewModel(
            context.Commands,
            context.OwnFingerprint,
            ConfirmRevokeAsync,
            action => Dispatcher.BeginInvoke(action),
            context.Log);
        DataContext = _viewModel;
        TrustedList.SelectionChanged += (_, _) => OnSelectionChanged();
        DeniedList.SelectionChanged += (_, _) => OnSelectionChanged();
        _viewModel.PropertyChanged += (_, _) => UpdateActionEnabled();
        Loaded += async (_, _) => await _viewModel.RefreshAsync(); // 打开即加载(服务不可达即刻可见)
        Activated += (_, _) => _ = _viewModel.RefreshAsync(); // 切回窗口:补看带外变更(如另一端的服务端改动)
        UpdateActionEnabled();
    }

    /// <summary>行选中变化:受信行预填改名框;并重推动作按钮的可用性。</summary>
    private void OnSelectionChanged()
    {
        if (TrustedList.SelectedItem is TrustRow trusted)
        {
            RenameBox.Text = trusted.DisplayName; // 预填现名:改动即可见,不改名直接点「改名」= 原值幂等
        }

        UpdateActionEnabled();
    }

    /// <summary>动作按钮的可用性从唯一状态推导:服务可达 + 不在途 + 选中行匹配该动作的表(改名仅受信行)。</summary>
    private void UpdateActionEnabled()
    {
        var canAct = _viewModel.ServiceAvailable && !_viewModel.IsBusy;
        RevokeButton.IsEnabled = canAct && TrustedList.SelectedItem is TrustRow;
        RenameBox.IsEnabled = canAct && TrustedList.SelectedItem is TrustRow;
        RenameButton.IsEnabled = canAct && TrustedList.SelectedItem is TrustRow;
        UndenyButton.IsEnabled = canAct && DeniedList.SelectedItem is TrustRow;
        RefreshButton.IsEnabled = !_viewModel.IsBusy;
    }

    /// <summary>撤销的二次确认对话框:文案含裁定语义「撤销立即生效:新连接被拒,正在进行的会话被终止」
    /// (TrustManagerViewModel.RevokeConfirmText,测试钉住);默认按钮 = 否(破坏性动作,默认不执行)。</summary>
    private Task<bool> ConfirmRevokeAsync(TrustRow row) => Task.FromResult(
        MessageBox.Show(
            this,
            TrustManagerViewModel.RevokeConfirmText(row),
            "撤销信任",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes);

    private async void Revoke_Click(object sender, RoutedEventArgs e)
    {
        if (TrustedList.SelectedItem is TrustRow row)
            await _viewModel.RevokeAsync(row);
    }

    private async void Undeny_Click(object sender, RoutedEventArgs e)
    {
        if (DeniedList.SelectedItem is TrustRow row)
            await _viewModel.UndenyAsync(row);
    }

    private async void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (TrustedList.SelectedItem is TrustRow row)
            await _viewModel.RenameAsync(row, RenameBox.Text);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await _viewModel.RefreshAsync();
}
