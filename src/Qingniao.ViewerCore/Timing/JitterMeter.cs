using System.Diagnostics;

namespace Qingniao.ViewerCore.Timing;

/// <summary>
/// 帧间隔与抖动计量(M2-T9,口径 M2-G):输入只有<b>发送端域</b>的 <c>captureTicks</c>(帧头原样透传的采集时刻),
/// 内部只做<b>相邻两帧 captureTicks 之差</b>——这些读数同属发送端一台时钟,差值有意义;查看端的时钟从不与之相减。
/// <list type="bullet">
/// <item><b>帧间隔</b>(<see cref="Snapshot"/>):第 n 帧与第 n−1 帧的采集间隔(毫秒)的 P50 / P95 / P99。</item>
/// <item><b>抖动</b>(<see cref="JitterSnapshot"/>):相邻两个帧间隔之差的绝对值 |Iₙ − Iₙ₋₁|(毫秒)的分布;
/// <see cref="SmoothedJitterMs"/> 是它的平滑估计(RFC 3550 式递推,J ← J + (|D| − J) / 16)。</item>
/// </list>
/// captureTicks 换算成毫秒要除以发送端的刻度频率:取构造给定的 <c>ticksPerSecond</c>(默认 <see cref="Stopwatch.Frequency"/>——
/// Windows 上 .NET 的 Stopwatch 恒为每秒 10^7 刻度,与被控端 T5 取时间戳的时钟同域)。时间戳回退(发送端时钟不连续)不计间隔、只计数,
/// 并以新读数为基准继续。
/// </summary>
public sealed class JitterMeter
{
    /// <summary>样本窗口默认容量(最近 4096 个间隔 / 抖动样本)。</summary>
    public const int DefaultCapacity = LatencyWindow.DefaultCapacity;

    /// <summary>平滑抖动的递推增益的倒数(RFC 3550:J += (|D| − J) / 16)。</summary>
    public const double SmoothingDivisor = 16;

    private readonly double _ticksPerSecond;
    private readonly LatencyWindow _intervals;
    private readonly LatencyWindow _jitter;
    private readonly object _gate = new();
    private long _frameCount;
    private long _nonMonotonicCount;
    private long _reference;
    private bool _hasReference;
    private bool _hasInterval;
    private double _lastIntervalMs;
    private double _smoothedJitterMs;

    /// <summary>按系统刻度频率(Stopwatch)创建计量器。</summary>
    public JitterMeter()
        : this(Stopwatch.Frequency, DefaultCapacity)
    {
    }

    /// <summary>按发送端刻度频率与窗口容量创建计量器。</summary>
    /// <param name="ticksPerSecond">captureTicks 的刻度频率(每秒刻度数)。</param>
    /// <param name="capacity">样本窗口容量。</param>
    public JitterMeter(long ticksPerSecond, int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ticksPerSecond);
        _ticksPerSecond = ticksPerSecond;
        _intervals = new LatencyWindow(capacity);
        _jitter = new LatencyWindow(capacity);
    }

    /// <summary>已收到的帧数。</summary>
    public long FrameCount
    {
        get
        {
            lock (_gate)
            {
                return _frameCount;
            }
        }
    }

    /// <summary>时间戳回退(比上一帧还早)的帧数:这些帧不计间隔。</summary>
    public long NonMonotonicCount
    {
        get
        {
            lock (_gate)
            {
                return _nonMonotonicCount;
            }
        }
    }

    /// <summary>平滑抖动(毫秒):对 |Iₙ − Iₙ₋₁| 的递推平均;没有样本时为 0。</summary>
    public double SmoothedJitterMs
    {
        get
        {
            lock (_gate)
            {
                return _smoothedJitterMs;
            }
        }
    }

    /// <summary>记一帧:captureTicks 为发送端域的采集时刻(帧头原样透传),按呈现顺序调用。</summary>
    public void OnFrame(long captureTicks)
    {
        lock (_gate)
        {
            _frameCount++;
            if (!_hasReference)
            {
                _reference = captureTicks;
                _hasReference = true;
                return; // 第一帧:没有间隔
            }

            if (captureTicks < _reference)
            {
                // 发送端时钟回退:跨时钟不连续点求差没有意义,只计数并以新读数为基准
                _nonMonotonicCount++;
                _reference = captureTicks;
                return;
            }

            var intervalMs = (captureTicks - _reference) * 1000.0 / _ticksPerSecond;
            _reference = captureTicks;
            _intervals.Add(intervalMs);
            if (_hasInterval)
            {
                var change = Math.Abs(intervalMs - _lastIntervalMs);
                _jitter.Add(change);
                _smoothedJitterMs += (change - _smoothedJitterMs) / SmoothingDivisor;
            }

            _lastIntervalMs = intervalMs;
            _hasInterval = true;
        }
    }

    /// <summary>帧间隔(发送端域)的分位数快照,单位毫秒。</summary>
    public LatencyStats Snapshot()
    {
        lock (_gate)
        {
            return _intervals.Snapshot();
        }
    }

    /// <summary>抖动(相邻帧间隔之差的绝对值,发送端域)的分位数快照,单位毫秒。</summary>
    public LatencyStats JitterSnapshot()
    {
        lock (_gate)
        {
            return _jitter.Snapshot();
        }
    }
}
