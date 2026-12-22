using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hardcodet.Wpf.TaskbarNotification;

namespace Qingniao.Viewer.Tray;

/// <summary>托盘图标状态(M3A-T10 Produces):图标与提示按此如实呈现服务处境。</summary>
public enum TrayServiceState
{
    /// <summary>会话中:有设备正在查看 / 控制本机(安全攸关事实,最高优先)。</summary>
    Active = 0,

    /// <summary>服务正常:询问通道已连上并核验通过,等待连接请求。</summary>
    Ready = 1,

    /// <summary>mesh 降级:服务在跑,但 overlay(mesh)能力缺失;LAN 直连与发现不受影响。</summary>
    Degraded = 2,

    /// <summary>服务不可达:询问通道连不上(服务未装 / 未运行 / 核验未过)。</summary>
    Offline = 3,
}

/// <summary>托盘图标状态映射(纯函数,M3A-T10 Produces)。优先级:<b>Offline &gt; Active &gt; Degraded &gt; Ready</b>——
/// 服务不可达时其余信息无从谈起;会话进行中是安全攸关事实,压过 mesh 降级提示(裁定留档);
/// Degraded 属「可用的降级态」(LAN 直连照常),不盖过会话警示。
/// <para><b>会话中 = 双向 OR</b>(M3A-T12 审查裁定 R23):「会话中」意为任意方向的在途会话——本机在查看远端
/// (<paramref name="viewerSessionActive"/>,T11 会话视图)或远端在查看 / 控制本机(<paramref name="controlledSessionActive"/>,
/// T12 R17 status 轮询)任一为真即 Active。两个输入是独立事实,宿主分开记账、此处合并,不互相覆盖。</para></summary>
internal static class TrayStateResolver
{
    public static TrayServiceState Resolve(
        bool viewerSessionActive, bool controlledSessionActive, bool meshDegraded, bool serviceReachable) =>
        !serviceReachable ? TrayServiceState.Offline
        : viewerSessionActive || controlledSessionActive ? TrayServiceState.Active
        : meshDegraded ? TrayServiceState.Degraded
        : TrayServiceState.Ready;
}

/// <summary>托盘宿主的四个菜单动作(宿主装配注入;托盘只管图标 / 菜单 / 状态呈现)。</summary>
/// <param name="OpenDeviceList">打开设备列表(M3A-T11 交付真窗:设备目录主窗 MainWindow,GuiHost 接线)。</param>
/// <param name="OpenTrustManager">打开信任管理(M3A-T12 交付真窗:TrustManagerWindow,受信 / 拉黑两列与撤销 / 解除拉黑 / 改名,GuiHost 接线)。</param>
/// <param name="ShowAbout">关于(本机指纹展示)。</param>
/// <param name="ExitRequested">退出(只关 GUI,不停服务)。</param>
internal sealed record TrayHostActions(Action OpenDeviceList, Action OpenTrustManager, Action ShowAbout, Action ExitRequested);

/// <summary>
/// 托盘宿主(M3A-T10):TaskbarIcon(Hardcodet.NotifyIcon.Wpf,依赖裁定②)——状态着色图标、状态提示、
/// 上下文菜单(打开设备列表 / 信任管理 / 关于 / 退出)、双击 = 打开设备列表。全部动作在 WPF UI 线程上触发
/// (托盘消息即 UI 线程消息)。
/// </summary>
internal sealed class TrayHost : IDisposable
{
    /// <summary>各状态的图标主色(Ready=绿 / Active=蓝 / Degraded=橙 / Offline=灰)。</summary>
    private static readonly IReadOnlyDictionary<TrayServiceState, Color> StateColors = new Dictionary<TrayServiceState, Color>
    {
        [TrayServiceState.Active] = Color.FromRgb(0x15, 0x65, 0xC0),
        [TrayServiceState.Ready] = Color.FromRgb(0x2E, 0x7D, 0x32),
        [TrayServiceState.Degraded] = Color.FromRgb(0xEF, 0x6C, 0x00),
        [TrayServiceState.Offline] = Color.FromRgb(0x9E, 0x9E, 0x9E),
    };

    private static readonly IReadOnlyDictionary<TrayServiceState, string> StateTooltips = new Dictionary<TrayServiceState, string>
    {
        [TrayServiceState.Active] = "jjyc — 会话中:有设备正在查看 / 控制本机",
        [TrayServiceState.Ready] = "jjyc — 服务正常:等待连接请求",
        [TrayServiceState.Degraded] = "jjyc — mesh 降级:LAN 直连不受影响",
        [TrayServiceState.Offline] = "jjyc — 服务不可达:远控服务未在运行",
    };

    private readonly TrayHostActions _actions;

    private readonly Dictionary<TrayServiceState, ImageSource> _icons = [];

    private TaskbarIcon? _icon;

    private TrayServiceState _state = TrayServiceState.Offline;

    private bool _disposed;

    public TrayHost(TrayHostActions actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        _actions = actions;
    }

    /// <summary>当前呈现的托盘状态(宿主装配与测试检视用)。</summary>
    public TrayServiceState State => _state;

    /// <summary>启动托盘:生成状态图标、装配上下文菜单。只允许调用一次(在 UI 线程上);已释放即拒绝。</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_icon is not null)
            throw new InvalidOperationException("TrayHost 已启动,不可重复 Start。");

        foreach (var state in (TrayServiceState[])Enum.GetValues(typeof(TrayServiceState)))
            _icons[state] = CreateStateIcon(StateColors[state]);

        _icon = new TaskbarIcon
        {
            ToolTipText = StateTooltips[_state],
            IconSource = _icons[_state],
            ContextMenu = BuildMenu(),
            Visibility = Visibility.Visible,
        };
        _icon.TrayMouseDoubleClick += (_, _) => _actions.OpenDeviceList();
    }

    /// <summary>更新托盘状态(图标着色 + 提示文字)。须在 UI 线程上调用;未启动或已释放(退出期 Dispatcher 在途的迟到状态变更)静默放弃。</summary>
    public void SetState(TrayServiceState state)
    {
        _state = state; // 未启动 / 已释放也如实记账(State 属性保持诚实)
        if (_disposed || _icon is null)
            return;

        _icon.ToolTipText = StateTooltips[state];
        _icon.IconSource = _icons[state];
    }

    public void Dispose()
    {
        _disposed = true;
        _icon?.Dispose(); // 收图标(含其消息钩子)
        _icon = null;
    }

    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(MenuItem("打开设备列表", _actions.OpenDeviceList));
        menu.Items.Add(MenuItem("信任管理", _actions.OpenTrustManager));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem("关于", _actions.ShowAbout));
        menu.Items.Add(MenuItem("退出", _actions.ExitRequested));
        return menu;
    }

    private static MenuItem MenuItem(string header, Action onClick)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => onClick();
        return item;
    }

    /// <summary>按状态色生成一枚 32×32 圆点图标(无资产文件;冻结以跨线程安全)。</summary>
    private static ImageSource CreateStateIcon(Color color)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawEllipse(
                new SolidColorBrush(color),
                new Pen(new SolidColorBrush(Color.FromRgb(0x37, 0x37, 0x37)), thickness: 2),
                center: new Point(16, 16),
                radiusX: 12,
                radiusY: 12);
        }

        var bitmap = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
