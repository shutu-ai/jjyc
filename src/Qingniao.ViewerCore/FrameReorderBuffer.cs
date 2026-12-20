using Qingniao.Core.Transport;
using Qingniao.ViewerCore.Timing;

namespace Qingniao.ViewerCore;

/// <summary>
/// 帧重排缓冲(M2-T9):按 <see cref="FrameHeader.FrameId"/> 把后发先至的帧放回顺序,只在按序可呈现时放行。
/// <para><b>为什么要重排</b>:T4 载体每帧一条 QUIC 流,按"帧流读取完成"的次序交付——T7 在真实 QUIC 上实测相邻两帧
/// (40KB 分三块 vs 6 字节)后发先至。解码器要求按码流顺序喂入,所以查看端必须自己保序。</para>
/// <para><b>起点</b>:会话的第一个输出是关键帧(编码器侧保证),解码器也只有拿到关键帧才能起步。未同步时非关键帧先缓冲,
/// 直到关键帧到达:以其 FrameId 为起点放行,起点之前缓冲的帧按陈旧丢弃。</para>
/// <para><b>有界,泵永不死锁</b>:缓冲的乱序帧最多 <see cref="Capacity"/> 个(默认 <see cref="DefaultCapacity"/>,30 fps 下约 1 秒的量),
/// 缺口最多等 <see cref="GapTimeout"/>(默认 <see cref="DefaultGapTimeout"/>)。等待的理由只有一个:迟到的帧还在路上
/// (QUIC 重传,局域网内几毫秒、广域网几十毫秒量级);帧若真丢了(T4 拒收并丢弃该帧流),它永远不会来——
/// 超时或溢出即放弃缺口、从最老的已缓冲帧起重新同步(<see cref="ResyncCount"/> / <see cref="SkippedFrameCount"/>),
/// 其后迟到的帧按陈旧丢弃。重同步后解码器靠错误隐藏撑到下一个关键帧(发送端 GOP = 30)。</para>
/// <para>时间一律取查看端时钟,只用于超时,不与任何发送端 tick 相减(M2-G)。</para>
/// </summary>
internal sealed class FrameReorderBuffer
{
    /// <summary>乱序缓冲的默认容量:32 帧(30 fps 下约 1 秒的量;远大于 T7 实测的"相邻一帧互换")。</summary>
    public const int DefaultCapacity = 32;

    /// <summary>缺口的默认超时:100 ms——覆盖广域网上一次重传的量级;再长只会给真丢了的帧平添延迟。</summary>
    public static readonly TimeSpan DefaultGapTimeout = TimeSpan.FromMilliseconds(100);

    private readonly MonotonicClock _clock;
    private readonly SortedList<ulong, (FrameHeader Header, byte[] Payload)> _pending = [];

    private ulong? _next;
    private long _gapOpenedAt;
    private long _droppedCount;
    private long _resyncCount;
    private long _skippedFrameCount;

    /// <summary>创建重排缓冲。</summary>
    /// <param name="clock">查看端单调时钟(只用于缺口超时)。</param>
    /// <param name="gapTimeout">缺口超时:等迟迟不到的帧最多这么久。</param>
    /// <param name="capacity">乱序缓冲容量(最多缓冲的乱序帧数,至少 1)。</param>
    public FrameReorderBuffer(MonotonicClock clock, TimeSpan gapTimeout, int capacity = DefaultCapacity)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (gapTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(gapTimeout), gapTimeout, "缺口超时须为正。");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _clock = clock;
        GapTimeout = gapTimeout;
        Capacity = capacity;
    }

    /// <summary>缺口超时。</summary>
    public TimeSpan GapTimeout { get; }

    /// <summary>乱序缓冲容量。</summary>
    public int Capacity { get; }

    /// <summary>当前缓冲的乱序帧数(不超过 <see cref="Capacity"/>)。</summary>
    public int BufferedCount => _pending.Count;

    /// <summary>是否有缓冲的乱序帧(泵据此决定要不要设超时)。</summary>
    public bool HasPending => _pending.Count > 0;

    /// <summary>是否已同步(已见到起点关键帧)。</summary>
    public bool IsSynchronized => _next is not null;

    /// <summary>下一帧应收到的 FrameId;未同步时为 null。</summary>
    public ulong? NextFrameId => _next;

    /// <summary>被丢弃的帧数:重复 / 已越过的陈旧帧、未同步期间超时或溢出的缓冲帧。</summary>
    public long DroppedCount => _droppedCount;

    /// <summary>重新同步的次数(缺口超时或缓冲溢出)。</summary>
    public long ResyncCount => _resyncCount;

    /// <summary>重新同步时跳过的 FrameId 个数(真丢了的帧)。</summary>
    public long SkippedFrameCount => _skippedFrameCount;

    /// <summary>距缺口到期的剩余时间;没有缓冲帧时为 <see cref="Timeout.InfiniteTimeSpan"/>。</summary>
    public TimeSpan TimeUntilFlush()
    {
        if (_pending.Count == 0)
        {
            return Timeout.InfiniteTimeSpan;
        }

        var remaining = GapTimeout - _clock.ToTimeSpan(_clock.Timestamp() - _gapOpenedAt);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>
    /// 收到一帧:按 FrameId 归位,返回此刻可以按序呈现的帧(可能 0 个、1 个或多个——补齐缺口时连带放行其后连续的缓冲帧)。
    /// <b>任何输入都不抛</b>:已越过 / 已放行的陈旧帧、重复帧丢弃并计入 <see cref="DroppedCount"/>;缺口未补时重复到达的帧
    /// 以最新一次收到的为准(旧的一份同样计入丢弃数)。
    /// </summary>
    public IReadOnlyList<(FrameHeader Header, byte[] Payload)> Push(FrameHeader header, byte[] payload)
    {
        var frameId = header.FrameId;
        if (_next is null)
        {
            return BufferUnsynchronized(header, payload);
        }

        var next = _next.Value;

        if (frameId < next)
        {
            _droppedCount++; // 重复或已被越过的陈旧帧:绝不回退呈现
            return [];
        }

        if (frameId > next)
        {
            // 缺口还没补上时同一帧可能再次到达(T4 的交付语义不排除重复):已在缓冲里的同号帧丢旧的一份、以最新一次收到的为准,
            // 计入丢弃数——绝不让它变成异常(审查修复波 I-2:首版在此对同号键 Add 会抛 ArgumentException)
            if (_pending.Remove(frameId))
            {
                _droppedCount++;
            }
            else if (_pending.Count == 0)
            {
                _gapOpenedAt = _clock.Timestamp(); // 新缺口:从此刻开始计时(重复帧不重新开始计时)
            }

            _pending.Add(frameId, (header, payload));
            return _pending.Count > Capacity ? Resync() : [];
        }

        // 正是等的那一帧:连同其后连续的缓冲帧一并放行
        var released = new List<(FrameHeader, byte[])> { (header, payload) };
        _next = next + 1;
        ReleaseContiguous(released);
        RestartGapClockIfPending();
        return released;
    }

    /// <summary>
    /// 检查缺口是否到期:到期即放弃等待、跳到最老的已缓冲帧重新同步(返回随之可按序呈现的帧);未到期返回空。
    /// 未同步时到期的缓冲帧直接丢弃(没有起点,呈现不了)。
    /// </summary>
    public IReadOnlyList<(FrameHeader Header, byte[] Payload)> FlushExpired()
    {
        if (_pending.Count == 0 || TimeUntilFlush() > TimeSpan.Zero)
        {
            return [];
        }

        if (_next is null)
        {
            _droppedCount += _pending.Count;
            _pending.Clear();
            return [];
        }

        return Resync();
    }

    /// <summary>未同步期间(还没有起点关键帧)的收帧:缓冲非关键帧;关键帧到达即以它为起点,返回随之可按序呈现的帧。</summary>
    private IReadOnlyList<(FrameHeader Header, byte[] Payload)> BufferUnsynchronized(FrameHeader header, byte[] payload)
    {
        if (header.IsKeyFrame)
        {
            _next = header.FrameId;
            var released = new List<(FrameHeader, byte[])> { (header, payload) };
            DropStale(); // 起点之前缓冲的帧:已越过
            _next = header.FrameId + 1;
            ReleaseContiguous(released);
            RestartGapClockIfPending();
            return released;
        }

        if (_pending.Remove(header.FrameId))
        {
            _droppedCount++; // 同号重复:以最新一次收到的为准
        }

        _pending.Add(header.FrameId, (header, payload));
        if (_pending.Count > Capacity)
        {
            _pending.RemoveAt(0); // 等不到关键帧:丢最老的,内存有界
            _droppedCount++;
        }

        if (_pending.Count == 1)
        {
            _gapOpenedAt = _clock.Timestamp(); // 第一帧开始计时(等不到关键帧就整体丢弃)
        }

        return [];
    }

    /// <summary>放弃等待当前的缺口:以最老的已缓冲帧为新起点,放行其后连续的缓冲帧。</summary>
    private IReadOnlyList<(FrameHeader Header, byte[] Payload)> Resync()
    {
        var previous = _next!.Value;
        _next = _pending.Keys[0];
        _resyncCount++;
        _skippedFrameCount += unchecked((long)(_next.Value - previous)); // previous..新起点之间:真丢了的帧
        var released = new List<(FrameHeader, byte[])>(_pending.Count);
        ReleaseContiguous(released);
        RestartGapClockIfPending();
        return released;
    }

    /// <summary>把缓冲里从 <c>_next</c> 起连续的帧依次取出放行。</summary>
    private void ReleaseContiguous(List<(FrameHeader Header, byte[] Payload)> released)
    {
        while (_next is { } next && _pending.TryGetValue(next, out var frame))
        {
            _pending.Remove(next);
            released.Add(frame);
            _next = next + 1;
        }
    }

    /// <summary>放行后若还有缓冲帧,说明紧跟着就是一个新缺口:从此刻重新计时。</summary>
    private void RestartGapClockIfPending()
    {
        if (_pending.Count > 0)
        {
            _gapOpenedAt = _clock.Timestamp();
        }
    }

    /// <summary>丢掉起点之前的缓冲帧(已越过)。</summary>
    private void DropStale()
    {
        var next = _next!.Value;
        foreach (var stale in _pending.Keys.Where(key => key < next).ToArray())
        {
            _pending.Remove(stale);
            _droppedCount++;
        }
    }
}
