namespace Qingniao.Viewer;

/// <summary>宿主窗口的两态(M3A-T11):设备列表 / 会话视图。</summary>
internal enum HostPage
{
    /// <summary>设备列表页(一键连接入口)。</summary>
    DeviceList,

    /// <summary>会话视图(渲染区 / 状态条)。</summary>
    SessionView,
}

/// <summary>
/// 宿主窗口的导航状态机(M3A-T11):设备列表 ↔ 会话视图。纯逻辑、无窗可测。
/// <para><b>为什么要状态机而不是两页常驻换 z 序</b>:渲染区的 <see cref="RenderHost"/> 是 Win32 子窗口
/// (airspace 之上),恒压在 WPF 呈现内容之上——列表页若只靠 z 序盖住会话视图,会被渲染区的黑色子窗口整个
/// 遮死。窗口把两页可见性从本状态的唯一事件推导(列表可见 ⇔ 列表态;会话视图可见 ⇔ 会话态,离开会话态即
/// <see cref="System.Windows.Visibility.Hidden"/> 保布局),HwndHost 随 IsVisible 收放原生子窗口、保持已建状态
/// (拨号缝在列表页之下仍拿得到有效句柄)。</para>
/// </summary>
internal sealed class HostNavigator
{
    /// <summary>当前页;初始为设备列表(打开窗口先看列表)。</summary>
    public HostPage Current { get; private set; } = HostPage.DeviceList;

    /// <summary>页面切换(切换线程上同步引发;订阅者据此一并推导两页可见性)。</summary>
    public event Action<HostPage>? PageChanged;

    /// <summary>进入会话视图(连接确立时);已在会话态则幂等(不重复发事件)。</summary>
    public void ShowSessionView()
    {
        if (Current == HostPage.SessionView)
        {
            return;
        }

        Current = HostPage.SessionView;
        PageChanged?.Invoke(Current);
    }

    /// <summary>返回设备列表(断开 / 会话结束后);已在列表态则幂等。</summary>
    public void ShowListPage()
    {
        if (Current == HostPage.DeviceList)
        {
            return;
        }

        Current = HostPage.DeviceList;
        PageChanged?.Invoke(Current);
    }
}
