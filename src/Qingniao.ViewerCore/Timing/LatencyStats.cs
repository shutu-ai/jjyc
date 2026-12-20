using System.Diagnostics;

namespace Qingniao.ViewerCore.Timing;

/// <summary>
/// 延迟统计(M2-L):P50 / P95 / P99(毫秒)与样本数,分位数用<b>最近秩法</b>(秩 = ceil(p × n),取升序第「秩 − 1」个样本;
/// 无样本时四项全为 0)。M2 只"测得并记录"这些数字,<b>不附带任何阈值</b>。
/// </summary>
public readonly record struct LatencyStats(double P50Ms, double P95Ms, double P99Ms, int Count);

/// <summary>
/// 有界的延迟样本窗口(各计量器的共用引擎):环形缓冲只保留最近 <c>Capacity</c> 个样本,快照时对副本排序求最近秩分位数。
/// 线程安全。窗口有界:长会话不会无限制积累样本,统计反映的是最近一段时间的状况。
/// </summary>
internal sealed class LatencyWindow
{
    private readonly double[] _samples;
    private readonly object _gate = new();
    private int _count;
    private int _head;

    /// <summary>样本窗口的默认容量:最近 4096 个样本。</summary>
    public const int DefaultCapacity = 4096;

    /// <summary>创建窗口;<paramref name="capacity"/> 为保留的最近样本数(至少 1)。</summary>
    public LatencyWindow(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _samples = new double[capacity];
    }

    /// <summary>最多保留的样本数。</summary>
    public int Capacity => _samples.Length;

    /// <summary>当前保留的样本数(不超过 <see cref="Capacity"/>)。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    /// <summary>加入一个样本(毫秒)。</summary>
    public void Add(double milliseconds)
    {
        lock (_gate)
        {
            _samples[_head] = milliseconds;
            _head = (_head + 1) % _samples.Length;
            _count = Math.Min(_count + 1, _samples.Length);
        }
    }

    /// <summary>取当前窗口的分位数快照。</summary>
    public LatencyStats Snapshot()
    {
        lock (_gate)
        {
            if (_count == 0)
            {
                return new LatencyStats(0, 0, 0, 0);
            }

            // 环形缓冲:未满时有效样本恰在 [0, _count),满时整圈有效——两种情形都只需拷贝前 _count 个,随后排序
            var ordered = new double[_count];
            Array.Copy(_samples, ordered, _count);
            Array.Sort(ordered);
            return new LatencyStats(NearestRank(ordered, 50), NearestRank(ordered, 95), NearestRank(ordered, 99), ordered.Length);
        }
    }

    /// <summary>最近秩法:秩 = ceil(n × p / 100),取升序数组第「秩 − 1」个(秩夹在 1..n 之间)。</summary>
    private static double NearestRank(double[] ordered, int percent) =>
        ordered[Math.Clamp((ordered.Length * percent + 99) / 100, 1, ordered.Length) - 1];
}

/// <summary>
/// 查看端本机单调时钟(M2-G):所有"查看端域"的时间差——输入响应 RTT、呈现段、重排缺口超时——都在这一台时钟上求差。
/// 抽象出来是为了测试可控(测试以手动时钟推进读数,期望值可手算);生产用 <see cref="System"/>(<c>Stopwatch</c>)。
/// <para>发送端域的 captureTicks <b>不</b>经过本时钟:<see cref="JitterMeter"/> 只在发送端域内部求差。</para>
/// </summary>
public abstract class MonotonicClock
{
    /// <summary>系统单调时钟:<c>Stopwatch.GetTimestamp()</c>,Windows 上每秒 10^7 刻度。</summary>
    public static MonotonicClock System { get; } = new SystemClock();

    /// <summary>创建时钟,刻度频率为每秒 <paramref name="ticksPerSecond"/> 刻度。</summary>
    protected MonotonicClock(long ticksPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ticksPerSecond);
        TicksPerSecond = ticksPerSecond;
    }

    /// <summary>刻度频率(每秒刻度数)。</summary>
    public long TicksPerSecond { get; }

    /// <summary>当前单调读数(不减)。</summary>
    public abstract long Timestamp();

    /// <summary>把刻度差换算成毫秒。</summary>
    public double ToMilliseconds(long ticks) => ticks * 1000.0 / TicksPerSecond;

    /// <summary>把刻度差换算成 <see cref="TimeSpan"/>(不足一个 TimeSpan 刻度的部分舍去)。</summary>
    public TimeSpan ToTimeSpan(long ticks) => TimeSpan.FromTicks(ticks * TimeSpan.TicksPerSecond / TicksPerSecond);

    private sealed class SystemClock() : MonotonicClock(Stopwatch.Frequency)
    {
        public override long Timestamp() => Stopwatch.GetTimestamp();
    }
}
