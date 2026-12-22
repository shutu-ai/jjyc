using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Qingniao.ViewerCore.Directory;

namespace Qingniao.Viewer;

/// <summary>
/// 设备列表页(M3A-T11):列表呈现与连接交互,逻辑都在 <see cref="ViewModel"/>(视图模型测试覆盖),这里只有界面。
/// <para><b>周期刷新</b>:目录的驱逐 / 容量拒绝不产生事件(T4 契约),靠 2s 快照刷新 + 窗口激活补看;
/// 目录变更事件(mDNS 接收线程)由视图模型转发到界面线程。</para>
/// </summary>
public partial class DeviceListPage : UserControl
{
    /// <summary>快照刷新步长:2s(列表小,快照廉价;拖后于清扫 30s 步长即可)。</summary>
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

    private readonly DispatcherTimer _refreshTimer;

    public DeviceListPage()
    {
        InitializeComponent();
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = RefreshInterval,
        };
        _refreshTimer.Tick += (_, _) => ViewModel?.Refresh();
        IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue)
            {
                ViewModel?.Refresh(); // 激活 / 切回列表页:补看无事件的目录收缩(驱逐 / 拒绝)
                _refreshTimer.Start();
            }
            else
            {
                _refreshTimer.Stop();
            }
        };
        Loaded += (_, _) => _refreshTimer.Start();
        Unloaded += (_, _) => _refreshTimer.Stop();
    }

    /// <summary>视图模型(宿主窗口注入并负责生命周期)。</summary>
    public DeviceListViewModel? ViewModel
    {
        get => DataContext as DeviceListViewModel;
        set => DataContext = value;
    }

    private void DeviceList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // 只认行内的双击(表头 / 空白处不算);行选中与否以命中行的 DataContext 为准
        if (ViewModel is not null && ((FrameworkElement?)e.OriginalSource)?.DataContext is DeviceRow row)
        {
            _ = ViewModel.ConnectAsync(row);
        }
    }

    private void Connect_Click(object sender, RoutedEventArgs e) => ConnectSelected();

    private void Refresh_Click(object sender, RoutedEventArgs e) => ViewModel?.Refresh();

    private void ConnectSelected()
    {
        if (ViewModel is not null && DeviceList.SelectedItem is DeviceRow row)
        {
            _ = ViewModel.ConnectAsync(row);
        }
    }
}
