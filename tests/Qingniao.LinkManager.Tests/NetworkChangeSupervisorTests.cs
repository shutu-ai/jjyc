using System.Net.NetworkInformation;

namespace Qingniao.LinkManager.Tests;

/// <summary>
/// 网卡变更监督(NetworkChangeSupervisor,M3A-T4 Step 1)单元测试:
/// <list type="item">
/// <item>(g) 连发 5 次地址变更事件 → 节流合并为 1 次 NetworkChanged;</item>
/// <item>节流窗(≥2s)过后,下一个事件再次触发;</item>
/// <item>未启动时源事件不触发;StopAsync 退订后源事件不再触发。</item>
/// </list>
/// 真实 System.Net.NetworkInformation.NetworkChange 静态事件无法在测试中触发(需真实网卡变更),
/// 故经 internal 构造缝注入订阅/退订委托捕获事件处理器,再手动触发——被测的是
/// 「订阅接线 + 节流合并」这套真实逻辑,静态事件本身留在 Live/人工验证。
/// </summary>
public class NetworkChangeSupervisorTests
{
    private readonly FakeClock _clock = new();

    /// <summary>假事件源:捕获监督器注册的处理器,测试手动触发(替代 NetworkChange 静态事件)。</summary>
    private sealed class FakeChangeSource
    {
        public EventHandler? Handler { get; private set; }

        public int SubscribeCount { get; private set; }

        public int UnsubscribeCount { get; private set; }

        public void Subscribe(EventHandler handler)
        {
            Handler = handler;
            SubscribeCount++;
        }

        public void Unsubscribe(EventHandler handler)
        {
            if (ReferenceEquals(Handler, handler))
            {
                Handler = null;
            }

            UnsubscribeCount++;
        }

        public void Raise(int times)
        {
            for (var i = 0; i < times; i++)
            {
                Handler?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private (NetworkChangeSupervisor Supervisor, FakeChangeSource Source) NewSupervisor()
    {
        var source = new FakeChangeSource();
        var supervisor = new NetworkChangeSupervisor(
            seamSubscribe: source.Subscribe,
            seamUnsubscribe: source.Unsubscribe,
            clock: _clock);
        return (supervisor, source);
    }

    [Fact]
    public void FiveRapidChangeEvents_CoalesceToOneNetworkChanged()
    {
        var (supervisor, source) = NewSupervisor();
        var fired = 0;
        supervisor.NetworkChanged += (_, _) => fired++;
        supervisor.StartAsync();

        source.Raise(5); // 连发 5 次:首发达出,余 4 次在 2s 节流窗内合并

        Assert.Equal(1, fired);
        supervisor.Dispose();
    }

    [Fact]
    public void NextEventAfterThrottleWindow_FiresAgain()
    {
        var (supervisor, source) = NewSupervisor();
        var fired = 0;
        supervisor.NetworkChanged += (_, _) => fired++;
        supervisor.StartAsync();

        source.Raise(3); // 一次突发 → 1 次
        _clock.Advance(TimeSpan.FromSeconds(2));
        source.Raise(1); // 窗已过 → 再次触发

        Assert.Equal(2, fired);
        supervisor.Dispose();
    }

    [Fact]
    public void EventsBeforeStart_DoNotFire()
    {
        var (supervisor, source) = NewSupervisor();
        var fired = 0;
        supervisor.NetworkChanged += (_, _) => fired++;

        source.Raise(2); // 未 StartAsync:未订阅,事件无从触发

        Assert.Equal(0, fired);
        supervisor.Dispose();
    }

    [Fact]
    public void StopAsync_Unsubscribes_SourceEventsNoLongerFire()
    {
        var (supervisor, source) = NewSupervisor();
        var fired = 0;
        supervisor.NetworkChanged += (_, _) => fired++;
        supervisor.StartAsync();
        source.Raise(1);
        Assert.Equal(1, fired);

        supervisor.StopAsync();
        source.Raise(3);

        Assert.Equal(1, fired);
        Assert.Null(source.Handler); // 处理器已退订,无悬挂订阅
        Assert.Equal(1, source.UnsubscribeCount);
        supervisor.Dispose();
    }

    [Fact]
    public void StartAsync_Twice_Throws_NoDoubleSubscription()
    {
        var (supervisor, source) = NewSupervisor();
        supervisor.StartAsync();

        Assert.Throws<InvalidOperationException>(supervisor.StartAsync);
        Assert.Equal(1, source.SubscribeCount);
        supervisor.Dispose();
    }

    [Fact]
    public void StopAsync_Idempotent_DisposeStopsToo()
    {
        var (supervisor, source) = NewSupervisor();
        supervisor.StartAsync();

        supervisor.StopAsync();
        supervisor.StopAsync(); // 幂等
        supervisor.Dispose();
        Assert.Equal(1, source.UnsubscribeCount);

        // Dispose 后资源清理不再二次退订(StopAsync 已退订)
        Assert.Equal(1, source.UnsubscribeCount);
    }

    /// <summary>虚拟时钟(仅 GetUtcNow):驱动 ≥2s 节流窗的确定性测试。</summary>
    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan delta) => _utcNow += delta;

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }
}
