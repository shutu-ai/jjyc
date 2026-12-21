using System.Net.NetworkInformation;

namespace Qingniao.LinkManager;

/// <summary>
/// 网卡变更监督(M3A-T4):把 <see cref="NetworkChange"/> 的两个静态事件
/// (<see cref="NetworkChange.NetworkAddressChanged"/> / <see cref="NetworkChange.NetworkAvailabilityChanged"/>)
/// 合并为单一节流事件源 <see cref="NetworkChanged"/>,供 T5(服务侧 mesh 重试后重通告)与
/// T10(查看端重建 mDNS 实例——库限制 Stop→Start 失效,一律新建)共同消费。
/// </summary>
/// <remarks>
/// <para><b>事件源口径(实证裁定)</b>:计划文本写作
/// <c>NetworkChange.NetworkAddressChanged/NetworkInterfaceChanged</c>,但 net10.0 参考程序集
/// (10.0.15)实测 NetworkChange 仅有 NetworkAddressChanged 与 NetworkAvailabilityChanged 两个事件,
/// NetworkInterfaceChanged 在 BCL 中不存在(.NET Framework 时代 API,未移植)。取现存两事件为源:
/// 地址变化(IP 变更/网卡启停均伴随)与接口可用性变化(连断/Wi-Fi 漫游)——恰为 T5/T10 需要感知的
/// 两类变化。</para>
/// <para><b>节流口径(简报「≥2s 节流合并」留白,取最简一致形:前沿节流)</b>:窗口外的首个事件
/// 立即触发 <see cref="NetworkChanged"/> 并开启 ≥2s(<see cref="ThrottleWindow"/>)抑制窗;窗内
/// 后续事件全部并入丢弃;窗关闭后下一个事件再次触发。窗内被丢弃的尾部事件由网络变化 API 的
/// 后续触发兜底(T10 重建的 mDNS 实例自带 NetworkInterfaceDiscovered 重浏览,接口迟到的落网
/// 仍会被浏览到),不设尾沿补偿定时器。</para>
/// <para><b>线程模型</b>:源事件在系统回调线程上同步触发,处理器不得阻塞。生命周期:Start 一次
/// (重复 Start 抛 <see cref="InvalidOperationException"/>);Stop 幂等;Dispose = Stop + 置释放标志。</para>
/// <para><b>测试缝</b>:静态事件需真实网卡变更才能触发,单测中不可行——internal 构造注入
/// 订阅/退订委托捕获事件处理器后手动触发;生产构造走真实静态事件接线(两事件委托类型
/// 与 EventHandler 不可互转,故各持一次性包装实例,订阅/退订同实例)。真实系统事件路径
/// 留 Live/人工验证。</para>
/// </remarks>
public sealed class NetworkChangeSupervisor : IDisposable
{
    /// <summary>节流窗:距上次触发的 ≥2s 内,源事件并入(丢弃)。</summary>
    internal static readonly TimeSpan ThrottleWindow = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly EventHandler _systemChange;
    private readonly Action _subscribe;
    private readonly Action _unsubscribe;
    private DateTimeOffset _lastFired;
    private bool _started;
    private bool _disposed;

    /// <summary>网卡变更(地址或接口可用性变化,节流合并后)触发;在系统回调线程上同步触发。</summary>
    public event EventHandler? NetworkChanged;

    /// <summary>构造监督器(生产):订阅真实 NetworkChange 静态事件。</summary>
    /// <param name="clock">时钟:节流窗计时取自它;null = <see cref="TimeProvider.System"/>(测试注入假时钟)。</param>
    public NetworkChangeSupervisor(TimeProvider? clock = null)
        : this(wireReal: true, seamSubscribe: null, seamUnsubscribe: null, clock: clock)
    {
    }

    /// <summary>构造监督器(测试缝):订阅/退订可替换,静态事件本身不经单测。</summary>
    internal NetworkChangeSupervisor(
        Action<EventHandler> seamSubscribe,
        Action<EventHandler> seamUnsubscribe,
        TimeProvider? clock = null)
        : this(wireReal: false, seamSubscribe, seamUnsubscribe, clock)
    {
    }

    private NetworkChangeSupervisor(
        bool wireReal,
        Action<EventHandler>? seamSubscribe,
        Action<EventHandler>? seamUnsubscribe,
        TimeProvider? clock)
    {
        _clock = clock ?? TimeProvider.System;
        _systemChange = OnSystemChange;
        if (wireReal)
        {
            // 两事件委托类型(NetworkAddressChangedEventHandler / NetworkAvailabilityChangedEventHandler)
            // 与 EventHandler 不可互转:各持一次性包装实例,订阅与退订必须同一实例才可退净。
            var addressWire = new NetworkAddressChangedEventHandler(OnSystemChange);
            var availabilityWire = new NetworkAvailabilityChangedEventHandler(OnSystemChange);
            _subscribe = () =>
            {
                NetworkChange.NetworkAddressChanged += addressWire;
                NetworkChange.NetworkAvailabilityChanged += availabilityWire;
            };
            _unsubscribe = () =>
            {
                NetworkChange.NetworkAddressChanged -= addressWire;
                NetworkChange.NetworkAvailabilityChanged -= availabilityWire;
            };
        }
        else
        {
            _subscribe = () => seamSubscribe!(_systemChange);
            _unsubscribe = () => seamUnsubscribe!(_systemChange);
        }
    }

    /// <summary>
    /// 启动监督:订阅两个系统事件(任一变化即进入节流判定)。只允许调用一次。
    /// </summary>
    /// <exception cref="InvalidOperationException">已启动过。</exception>
    /// <exception cref="ObjectDisposedException">已释放。</exception>
    public void StartAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_gate)
        {
            if (_started)
            {
                throw new InvalidOperationException("NetworkChangeSupervisor 已启动,不可重复 StartAsync。");
            }

            _started = true;
            _lastFired = DateTimeOffset.MinValue; // 重启后首个事件立即触发
            _subscribe();
        }
    }

    /// <summary>停止监督:退订系统事件。幂等;未启动或已释放时直接返回。</summary>
    public void StopAsync()
    {
        lock (_gate)
        {
            if (!_started || _disposed)
            {
                return;
            }

            _started = false;
            _unsubscribe();
        }
    }

    /// <summary>停止并释放。幂等;无异步资源,同步收尾。</summary>
    public void Dispose()
    {
        StopAsync();
        lock (_gate)
        {
            _disposed = true;
        }
    }

    /// <summary>系统事件回调(任一来源):锁内做节流判定,窗外的首个事件触发 NetworkChanged。</summary>
    private void OnSystemChange(object? sender, EventArgs e)
    {
        bool due;
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            due = _started && now - _lastFired >= ThrottleWindow;
            if (due)
            {
                _lastFired = now;
            }
        }

        if (due)
        {
            NetworkChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
