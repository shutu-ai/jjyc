// 主控端核心的纯逻辑单元测试(M2-T9 Step 1):RttMeter(可控时钟下的精确 P50/P95/P99)、JitterMeter(发送端域帧间隔与抖动)、
// 分位数引擎、按 FrameId 的帧重排缓冲(T7 实测帧跨流后发先至)。全部确定性:时钟由测试显式推进,期望值手算,不设任何阈值(M2-L)。
using System.Diagnostics;
using System.Text.Json;
using Qingniao.Core.Input;
using Qingniao.Core.Transport;
using Qingniao.ViewerCore;
using Qingniao.ViewerCore.Timing;

namespace Qingniao.Tests;

/// <summary>
/// 分位数统计与 <see cref="RttMeter"/> / <see cref="JitterMeter"/>(M2-G 口径:查看端本机单调钟计 RTT;
/// 发送端域内只做 captureTicks 差)。分位数用最近秩法:秩 = ceil(p × n),取排序后第「秩 − 1」个样本。
/// </summary>
public class ViewerCoreTests
{
    private static readonly double Tolerance = 1e-9;

    // ---------------------------------------------------------------- 分位数引擎(LatencyWindow)

    [Fact]
    public void LatencyWindow_NearestRankPercentiles_AreExact()
    {
        var window = new LatencyWindow(capacity: 16);
        foreach (var sample in new double[] { 10, 20, 30, 40, 50, 60, 70, 80, 90, 100 })
        {
            window.Add(sample);
        }

        // n = 10:P50 → ceil(5) = 第 5 个 = 50;P95 → ceil(9.5) = 第 10 个 = 100;P99 → ceil(9.9) = 第 10 个 = 100
        Assert.Equal(new LatencyStats(50, 100, 100, 10), window.Snapshot());
    }

    [Fact]
    public void LatencyWindow_NearestRankPercentiles_TwoHundredSamples()
    {
        var window = new LatencyWindow(capacity: 256);
        for (var sample = 1; sample <= 200; sample++)
        {
            window.Add(sample);
        }

        // n = 200:P50 → 第 100 个 = 100;P95 → ceil(190) = 第 190 个 = 190;P99 → ceil(198) = 第 198 个 = 198
        Assert.Equal(new LatencyStats(100, 190, 198, 200), window.Snapshot());
    }

    [Fact]
    public void LatencyWindow_IgnoresSampleOrder()
    {
        var window = new LatencyWindow(capacity: 16);
        foreach (var sample in new double[] { 100, 10, 60, 20, 90, 30, 80, 40, 70, 50 })
        {
            window.Add(sample);
        }

        Assert.Equal(new LatencyStats(50, 100, 100, 10), window.Snapshot());
    }

    [Fact]
    public void LatencyWindow_Empty_ReportsZeroCount()
    {
        Assert.Equal(new LatencyStats(0, 0, 0, 0), new LatencyWindow(capacity: 4).Snapshot());
    }

    [Fact]
    public void LatencyWindow_SingleSample_AllPercentilesEqualTheSample()
    {
        var window = new LatencyWindow(capacity: 4);
        window.Add(7.5);
        Assert.Equal(new LatencyStats(7.5, 7.5, 7.5, 1), window.Snapshot());
    }

    [Fact]
    public void LatencyWindow_Bounded_KeepsOnlyTheNewestSamples()
    {
        var window = new LatencyWindow(capacity: 4);
        for (var sample = 1; sample <= 10; sample++)
        {
            window.Add(sample);
        }

        // 只留最近 4 个(7, 8, 9, 10):P50 → ceil(2) = 第 2 个 = 8;P95 → ceil(3.8) = 第 4 个 = 10;P99 → 第 4 个 = 10
        Assert.Equal(new LatencyStats(8, 10, 10, 4), window.Snapshot());
    }

    // ---------------------------------------------------------------- RttMeter(查看端本机单调钟)

    [Fact]
    public void RttMeter_InputRtt_ComputedOnViewerClock_AckOrderDoesNotMatter()
    {
        var clock = MillisecondClock.Create();
        var meter = new RttMeter(clock);

        clock.Set(0);
        meter.OnInputSent(1);
        clock.Set(10);
        meter.OnInputSent(2);
        clock.Set(20);
        meter.OnInputSent(3);

        clock.Set(15);
        meter.OnInputAck(2); // 15 − 10 = 5
        clock.Set(30);
        meter.OnInputAck(1); // 30 − 0 = 30
        clock.Set(23);
        meter.OnInputAck(3); // 23 − 20 = 3

        // 样本 {5, 30, 3} → 排序 [3, 5, 30]:P50 → ceil(1.5) = 第 2 个 = 5;P95 → 第 3 个 = 30;P99 → 第 3 个 = 30
        Assert.Equal(new LatencyStats(5, 30, 30, 3), meter.Snapshot());
        Assert.Equal(0, meter.OutstandingInputs);
    }

    [Fact]
    public void RttMeter_SubTickAndLargeIntervals_UseClockResolution()
    {
        // 10 MHz 时钟(与 Windows Stopwatch 同量级):3.5 个刻度 = 0.00035 ms;一百万刻度 = 100 ms
        var clock = new ManualMonotonicClock(10_000_000);
        var meter = new RttMeter(clock);
        clock.Set(1_000_000);
        meter.OnInputSent(1);
        clock.Set(1_000_003 + 1);
        meter.OnInputAck(1); // 4 刻度 = 0.0004 ms
        clock.Set(9_000_000);
        meter.OnInputSent(2);
        clock.Set(19_000_000);
        meter.OnInputAck(2); // 10^7 刻度 = 1000 ms

        var stats = meter.Snapshot();
        Assert.Equal(2, stats.Count);
        Assert.Equal(0.0004, stats.P50Ms, Tolerance);
        Assert.Equal(1000, stats.P95Ms, Tolerance);
        Assert.Equal(1000, stats.P99Ms, Tolerance);
    }

    [Fact]
    public void RttMeter_UnknownOrDuplicateAck_IsIgnoredAndCounted()
    {
        var clock = MillisecondClock.Create();
        var meter = new RttMeter(clock);

        meter.OnInputAck(9); // 从未发出:忽略
        clock.Set(5);
        meter.OnInputSent(1);
        clock.Set(9);
        meter.OnInputAck(1); // 4 ms
        meter.OnInputAck(1); // 重复回执:只计一次

        Assert.Equal(new LatencyStats(4, 4, 4, 1), meter.Snapshot());
        Assert.Equal(2, meter.UnmatchedAcks);
    }

    [Fact]
    public void RttMeter_SameSequenceResent_OverwritesTheSendTime()
    {
        var clock = MillisecondClock.Create();
        var meter = new RttMeter(clock);
        clock.Set(0);
        meter.OnInputSent(1);
        clock.Set(40);
        meter.OnInputSent(1); // 同号重发:以最后一次发送为准
        clock.Set(50);
        meter.OnInputAck(1); // 50 − 40 = 10

        Assert.Equal(new LatencyStats(10, 10, 10, 1), meter.Snapshot());
        Assert.Equal(0, meter.UnmatchedAcks);
    }

    [Fact]
    public void RttMeter_SequenceWrapsAroundUshortRange()
    {
        var clock = MillisecondClock.Create();
        var meter = new RttMeter(clock);
        clock.Set(0);
        meter.OnInputSent(ushort.MaxValue);
        meter.OnInputSent(0);
        clock.Set(6);
        meter.OnInputAck(0);
        clock.Set(11);
        meter.OnInputAck(ushort.MaxValue);

        // 样本 {6, 11} → P50 = 第 1 个 = 6;P95 → ceil(1.9) = 第 2 个 = 11
        Assert.Equal(new LatencyStats(6, 11, 11, 2), meter.Snapshot());
    }

    [Fact]
    public void RttMeter_UnackedInputs_AreBounded_OldestEvicted()
    {
        var clock = MillisecondClock.Create();
        var meter = new RttMeter(clock);
        for (ushort seq = 1; seq <= RttMeter.MaxOutstandingInputs + 10; seq++)
        {
            meter.OnInputSent(seq);
            Assert.True(meter.OutstandingInputs <= RttMeter.MaxOutstandingInputs);
        }

        Assert.Equal(RttMeter.MaxOutstandingInputs, meter.OutstandingInputs);
        Assert.Equal(10, meter.EvictedPendingInputs);

        // 被逐出的最早一批:迟到的回执不产生样本
        clock.Set(1000);
        meter.OnInputAck(1);
        meter.OnInputAck(10);
        Assert.Equal(0, meter.Snapshot().Count);
        Assert.Equal(2, meter.UnmatchedAcks);

        // 仍在册的最后一批:正常计入
        meter.OnInputAck(RttMeter.MaxOutstandingInputs + 10);
        Assert.Equal(1, meter.Snapshot().Count);
    }

    [Fact]
    public void RttMeter_NetworkRtt_PairsConsecutiveOnPingCalls()
    {
        var clock = MillisecondClock.Create();
        var meter = new RttMeter(clock);

        // 一次探测 = 发 ping 时调用一次、收到 pong 时再调用一次;两次调用才构成一个样本
        clock.Set(0);
        meter.OnPing();
        clock.Set(7);
        meter.OnPing();
        clock.Set(20);
        meter.OnPing();
        clock.Set(29);
        meter.OnPing();

        // 样本 {7, 9}:P50 = 7;P95 → 第 2 个 = 9
        Assert.Equal(new LatencyStats(7, 9, 9, 2), meter.NetworkSnapshot());

        // 输入响应 RTT 与网络 RTT 各自独立计数
        Assert.Equal(0, meter.Snapshot().Count);
    }

    [Fact]
    public void RttMeter_DefaultClock_IsTheSystemMonotonicClock()
    {
        var meter = new RttMeter();
        meter.OnInputSent(1);
        meter.OnInputAck(1);

        var stats = meter.Snapshot();
        Assert.Equal(1, stats.Count);
        Assert.True(double.IsFinite(stats.P50Ms));
        Assert.True(stats.P50Ms >= 0);
    }

    [Fact]
    public void SystemMonotonicClock_IsNonDecreasing_WithStopwatchFrequency()
    {
        var clock = MonotonicClock.System;
        Assert.Equal(Stopwatch.Frequency, clock.TicksPerSecond);

        var first = clock.Timestamp();
        var second = clock.Timestamp();
        Assert.True(second >= first);
        Assert.True(Math.Abs(clock.ToMilliseconds(clock.TicksPerSecond) - 1000) < Tolerance);
    }

    // ---------------------------------------------------------------- JitterMeter(发送端域)

    [Fact]
    public void JitterMeter_FrameIntervals_ExactOnSenderDomainTimestamps()
    {
        // 发送端域 captureTicks,每秒 1000 刻度(读数即毫秒)
        var meter = new JitterMeter(ticksPerSecond: 1000);
        foreach (var ticks in new long[] { 0, 33, 66, 100, 133, 200 })
        {
            meter.OnFrame(ticks);
        }

        // 帧间隔 [33, 33, 34, 33, 67] → 排序 [33, 33, 33, 34, 67]:P50 → ceil(2.5) = 第 3 个 = 33;P95 → ceil(4.75) = 第 5 个 = 67
        Assert.Equal(new LatencyStats(33, 67, 67, 5), meter.Snapshot());
        Assert.Equal(6, meter.FrameCount);
    }

    [Fact]
    public void JitterMeter_Jitter_IsChangeBetweenConsecutiveIntervals()
    {
        var meter = new JitterMeter(ticksPerSecond: 1000);
        foreach (var ticks in new long[] { 0, 33, 66, 100, 133, 200 })
        {
            meter.OnFrame(ticks);
        }

        // 相邻间隔之差的绝对值 [|33−33|, |34−33|, |33−34|, |67−33|] = [0, 1, 1, 34] → P50 → ceil(2) = 第 2 个 = 1;P95 → 第 4 个 = 34
        Assert.Equal(new LatencyStats(1, 34, 34, 4), meter.JitterSnapshot());

        // 平滑抖动(RFC 3550 式递推,增益 1/16):J ← J + (|D| − J) / 16,逐项复算期望值
        var expected = 0.0;
        foreach (var change in new double[] { 0, 1, 1, 34 })
        {
            expected += (change - expected) / 16;
        }

        Assert.Equal(expected, meter.SmoothedJitterMs, Tolerance);
    }

    [Fact]
    public void JitterMeter_PerfectlyRegularFrames_HaveZeroJitter()
    {
        var meter = new JitterMeter(ticksPerSecond: 10_000_000); // Windows Stopwatch 频率
        for (var frame = 0; frame < 31; frame++)
        {
            meter.OnFrame(frame * 333_333L); // 30 fps
        }

        var intervals = meter.Snapshot();
        Assert.Equal(30, intervals.Count);
        Assert.Equal(33.3333, intervals.P50Ms, 0.0001);
        Assert.Equal(new LatencyStats(0, 0, 0, 29), meter.JitterSnapshot());
        Assert.Equal(0, meter.SmoothedJitterMs);
        Assert.Equal(0, meter.NonMonotonicCount);
    }

    [Fact]
    public void JitterMeter_FirstFrame_OrIdenticalTimestamps_ProduceNoIntervals()
    {
        var meter = new JitterMeter(ticksPerSecond: 1000);
        meter.OnFrame(500);
        Assert.Equal(new LatencyStats(0, 0, 0, 0), meter.Snapshot());
        Assert.Equal(1, meter.FrameCount);

        meter.OnFrame(500); // 时间戳原地不动:间隔 0 是合法样本
        Assert.Equal(new LatencyStats(0, 0, 0, 1), meter.Snapshot());
    }

    [Fact]
    public void JitterMeter_TimestampsGoingBackwards_AreCountedAndSkipped()
    {
        var meter = new JitterMeter(ticksPerSecond: 1000);
        foreach (var ticks in new long[] { 0, 50, 20, 70 })
        {
            meter.OnFrame(ticks);
        }

        // 20 比 50 早:发送端时间戳回退,不算间隔、只计数;随后以 20 为新基准,70 − 20 = 50
        Assert.Equal(new LatencyStats(50, 50, 50, 2), meter.Snapshot());
        Assert.Equal(1, meter.NonMonotonicCount);
        Assert.Equal(4, meter.FrameCount);
    }

    [Fact]
    public void JitterMeter_DefaultTicksPerSecond_IsStopwatchFrequency()
    {
        var meter = new JitterMeter();
        meter.OnFrame(0);
        meter.OnFrame(Stopwatch.Frequency); // 一个系统刻度秒 = 1000 ms

        Assert.Equal(1000, meter.Snapshot().P50Ms, Tolerance);
    }

    [Fact]
    public void JitterMeter_BoundedWindow_KeepsNewestIntervals()
    {
        var meter = new JitterMeter(ticksPerSecond: 1000, capacity: 3);
        foreach (var ticks in new long[] { 0, 10, 20, 30, 40, 50 })
        {
            meter.OnFrame(ticks);
        }

        // 5 个间隔全是 10,窗口只留最近 3 个
        Assert.Equal(new LatencyStats(10, 10, 10, 3), meter.Snapshot());
    }

    // ---------------------------------------------------------------- 帧重排缓冲(按 FrameId)

    private static FrameReorderBuffer CreateReorder(ManualMonotonicClock? clock = null, int capacity = FrameReorderBuffer.DefaultCapacity, TimeSpan? gapTimeout = null) =>
        new(clock ?? MillisecondClock.Create(), gapTimeout ?? TimeSpan.FromMilliseconds(100), capacity);

    private static FrameHeader Frame(ulong frameId, bool keyFrame = false) => new()
    {
        FrameId = frameId,
        CaptureTimestampTicks = (long)frameId * 33,
        Flags = keyFrame ? FrameHeader.FlagKeyFrame : (byte)0,
    };

    private static ulong[] Ids(IReadOnlyList<(FrameHeader Header, byte[] Payload)> frames) => frames.Select(frame => frame.Header.FrameId).ToArray();

    [Fact]
    public void Reorder_InOrderFrames_AreReleasedImmediately()
    {
        var reorder = CreateReorder();

        Assert.Equal(new ulong[] { 0 }, Ids(reorder.Push(Frame(0, keyFrame: true), [0])));
        Assert.Equal(new ulong[] { 1 }, Ids(reorder.Push(Frame(1), [1])));
        Assert.Equal(new ulong[] { 2 }, Ids(reorder.Push(Frame(2), [2])));
        Assert.False(reorder.HasPending);
        Assert.Equal(0, reorder.DroppedCount);
        Assert.True(reorder.IsSynchronized);
        Assert.Equal(3ul, reorder.NextFrameId);
    }

    [Fact]
    public void Reorder_AdjacentFramesSwapped_AreReleasedInFrameIdOrder()
    {
        var reorder = CreateReorder();

        // T7 实测:相邻两帧后发先至——帧 1 先到时还没有可呈现的起点(未同步),先缓冲
        Assert.Empty(reorder.Push(Frame(1), [1]));
        Assert.True(reorder.HasPending);
        Assert.Equal(1, reorder.BufferedCount);

        // 关键帧(帧 0)到达即同步,连同已缓冲的帧 1 一并按序放行
        Assert.Equal(new ulong[] { 0, 1 }, Ids(reorder.Push(Frame(0, keyFrame: true), [0])));
        Assert.False(reorder.HasPending);
        Assert.Equal(0, reorder.DroppedCount);
    }

    [Fact]
    public void Reorder_StragglerArrivesBeforeGapTimeout_BufferedFramesFollowInOrder()
    {
        var clock = MillisecondClock.Create();
        var reorder = CreateReorder(clock);

        Assert.Equal(new ulong[] { 0 }, Ids(reorder.Push(Frame(0, keyFrame: true), [0])));
        Assert.Empty(reorder.Push(Frame(2), [2]));
        Assert.Empty(reorder.Push(Frame(3), [3]));
        Assert.Equal(2, reorder.BufferedCount);
        Assert.Equal(TimeSpan.FromMilliseconds(100), reorder.TimeUntilFlush());

        clock.Advance(40);
        Assert.Equal(TimeSpan.FromMilliseconds(60), reorder.TimeUntilFlush());
        Assert.Empty(reorder.FlushExpired()); // 未到期:继续等

        Assert.Equal(new ulong[] { 1, 2, 3 }, Ids(reorder.Push(Frame(1), [1]))); // 迟到者在超时内补齐缺口
        Assert.False(reorder.HasPending);
        Assert.Equal(TimeSpan.FromMilliseconds(-1), reorder.TimeUntilFlush()); // 无缺口:无限期(Timeout.InfiniteTimeSpan)
        Assert.Equal(0, reorder.ResyncCount);
    }

    [Fact]
    public void Reorder_GapTimeout_SkipsTheMissingFrameAndReleasesTheRest()
    {
        var clock = MillisecondClock.Create();
        var reorder = CreateReorder(clock);

        reorder.Push(Frame(0, keyFrame: true), [0]);
        reorder.Push(Frame(2), [2]);
        reorder.Push(Frame(3), [3]);

        clock.Advance(99);
        Assert.Empty(reorder.FlushExpired());
        Assert.Equal(2, reorder.BufferedCount);

        clock.Advance(1); // 恰到 100 ms
        Assert.Equal(new ulong[] { 2, 3 }, Ids(reorder.FlushExpired()));
        Assert.False(reorder.HasPending);
        Assert.Equal(1, reorder.ResyncCount);
        Assert.Equal(1, reorder.SkippedFrameCount); // 帧 1 永远没有到达
        Assert.Equal(4ul, reorder.NextFrameId);

        // 迟到的帧 1:已越过,按陈旧帧丢弃,绝不回退
        Assert.Empty(reorder.Push(Frame(1), [1]));
        Assert.Equal(1, reorder.DroppedCount);
        Assert.Equal(new ulong[] { 4 }, Ids(reorder.Push(Frame(4), [4])));
    }

    [Fact]
    public void Reorder_BufferOverflow_ResyncsAtTheOldestBufferedFrame()
    {
        var reorder = CreateReorder(capacity: 4);

        reorder.Push(Frame(0, keyFrame: true), [0]);
        foreach (var id in new ulong[] { 2, 3, 4, 5 })
        {
            Assert.Empty(reorder.Push(Frame(id), [(byte)id]));
        }

        Assert.Equal(4, reorder.BufferedCount); // 恰满:尚未溢出

        // 第 5 个乱序帧:超过容量,放弃等待帧 1,从最老的已缓冲帧起按序放行
        Assert.Equal(new ulong[] { 2, 3, 4, 5, 6 }, Ids(reorder.Push(Frame(6), [6])));
        Assert.False(reorder.HasPending);
        Assert.Equal(1, reorder.ResyncCount);
        Assert.Equal(1, reorder.SkippedFrameCount);
        Assert.Equal(7ul, reorder.NextFrameId);
    }

    [Fact]
    public void Reorder_DuplicateAndStaleFrames_AreDroppedAndCounted()
    {
        var reorder = CreateReorder();

        reorder.Push(Frame(0, keyFrame: true), [0]);
        reorder.Push(Frame(1), [1]);

        Assert.Empty(reorder.Push(Frame(0, keyFrame: true), [0])); // 重复
        Assert.Empty(reorder.Push(Frame(1), [1]));                  // 重复
        Assert.Equal(2, reorder.DroppedCount);
        Assert.Equal(0, reorder.ResyncCount);
        Assert.Equal(new ulong[] { 2 }, Ids(reorder.Push(Frame(2), [2])));
    }

    [Fact]
    public void Reorder_NonKeyFramesBeforeAnyKeyframe_AreBufferedThenDroppedOnTimeout()
    {
        var clock = MillisecondClock.Create();
        var reorder = CreateReorder(clock);

        // 没有关键帧就没有解码起点:非关键帧先缓冲,不呈现
        Assert.Empty(reorder.Push(Frame(7), [7]));
        Assert.Empty(reorder.Push(Frame(8), [8]));
        Assert.False(reorder.IsSynchronized);
        Assert.Equal(TimeSpan.FromMilliseconds(100), reorder.TimeUntilFlush());

        clock.Advance(100);
        Assert.Empty(reorder.FlushExpired()); // 等不到关键帧:丢弃,内存有界
        Assert.False(reorder.HasPending);
        Assert.Equal(2, reorder.DroppedCount);
        Assert.Equal(TimeSpan.FromMilliseconds(-1), reorder.TimeUntilFlush());
    }

    [Fact]
    public void Reorder_LaterKeyframe_SynchronizesAndSkipsEarlierStragglers()
    {
        var clock = MillisecondClock.Create();
        var reorder = CreateReorder(clock);

        // 帧 9、10 先到(非关键帧),随后关键帧 5 到达:从 5 起同步放行;其后的 6–8 没有到达,9、10 作为缺口继续等
        reorder.Push(Frame(9), [9]);
        reorder.Push(Frame(10), [10]);
        Assert.Equal(new ulong[] { 5 }, Ids(reorder.Push(Frame(5, keyFrame: true), [5])));
        Assert.True(reorder.HasPending);
        Assert.Equal(2, reorder.BufferedCount);

        clock.Advance(100);
        Assert.Equal(new ulong[] { 9, 10 }, Ids(reorder.FlushExpired()));
        Assert.Equal(1, reorder.ResyncCount);
        Assert.Equal(3, reorder.SkippedFrameCount); // 6、7、8
    }

    [Fact]
    public void Reorder_UnsyncedBuffer_IsBoundedByCapacity()
    {
        var reorder = CreateReorder(capacity: 2);

        Assert.Empty(reorder.Push(Frame(7), [7]));
        Assert.Empty(reorder.Push(Frame(8), [8]));
        Assert.Empty(reorder.Push(Frame(9), [9])); // 超出容量:丢最老的(7)
        Assert.Equal(2, reorder.BufferedCount);
        Assert.Equal(1, reorder.DroppedCount);
        Assert.False(reorder.IsSynchronized);

        // 关键帧 6 到达:从 6 起同步并放行;已缓冲的 8、9 之间缺 7,作为缺口继续等
        Assert.Equal(new ulong[] { 6 }, Ids(reorder.Push(Frame(6, keyFrame: true), [6])));
        Assert.True(reorder.HasPending);
        Assert.Equal(2, reorder.BufferedCount);
    }

    [Fact]
    public void Reorder_FrameDataIsCarriedThroughUnchanged()
    {
        var reorder = CreateReorder();
        var payload2 = new byte[] { 2, 20, 200 };
        var payload3 = new byte[] { 3, 30, 255 };

        reorder.Push(Frame(0, keyFrame: true), new byte[] { 9 });
        reorder.Push(Frame(2), payload2);
        reorder.Push(Frame(3), payload3);
        var released = reorder.Push(Frame(1), new byte[] { 1, 1 });

        Assert.Equal(new ulong[] { 1, 2, 3 }, Ids(released));
        Assert.Equal(new byte[] { 1, 1 }, released[0].Payload);
        Assert.Same(payload2, released[1].Payload);
        Assert.Same(payload3, released[2].Payload);
        Assert.Equal(66, released[1].Header.CaptureTimestampTicks);
        Assert.False(released[0].Header.IsKeyFrame);
    }

    // ---------------------------------------------------------------- 输入回执(T7 §5 钉死的形状;常量落在 Core,助手与查看端共用)

    [Fact]
    public void InputAckMessage_ParsesSequenceAndTickFromTheAckBody()
    {
        // 助手回执经 T7 原样转到查看端控制流:{"Type":"InputAck","Body":{"seq":7,"tick":12345}}
        var body = JsonDocument.Parse("""{"seq":7,"tick":12345}""").RootElement;
        Assert.Equal(((ushort)7, 12345L), InputAckMessage.Read(body));

        var limits = JsonDocument.Parse("""{"seq":65535,"tick":-5}""").RootElement;
        Assert.Equal(((ushort)65535, -5L), InputAckMessage.Read(limits));
    }

    [Theory]
    [InlineData("""{"tick":1}""")]                       // 缺 seq
    [InlineData("""{"seq":1}""")]                       // 缺 tick
    [InlineData("""{"seq":65536,"tick":1}""")]          // seq 超出 ushort
    [InlineData("""{"seq":-1,"tick":1}""")]
    [InlineData("""{"seq":1.5,"tick":1}""")]            // 不是整数
    [InlineData("""{"seq":"7","tick":1}""")]
    [InlineData("""{}""")]
    public void InputAckMessage_MalformedBodies_ThrowFormatException(string json)
    {
        Assert.Throws<FormatException>(() => InputAckMessage.Read(JsonDocument.Parse(json).RootElement));
    }

    [Fact]
    public void InputAckMessage_TypeName_IsSharedWithTheHelper()
    {
        // 两端引用同一个常量(本任务把 T8 的字面量上移到 Core):线上类型名不会漂移
        Assert.Equal("InputAck", InputAckMessage.MessageType);
        Assert.Equal(InputAckMessage.MessageType, Qingniao.SessionHelper.HelperUplinkMessageTypes.InputAck);
    }

    [Fact]
    public void Reorder_DuplicateOfABufferedFrame_DropsTheOldCopy_KeepsTheLatest_AndDoesNotRestartTheGapClock()
    {
        var clock = MillisecondClock.Create();
        var reorder = CreateReorder(clock);
        var first = new byte[] { 2, 0x0A };
        var latest = new byte[] { 2, 0x0B };

        Assert.Equal(new ulong[] { 0 }, Ids(reorder.Push(Frame(0, keyFrame: true), [0])));
        Assert.Empty(reorder.Push(Frame(2), first));
        clock.Advance(40);

        // 已在缓冲里的同号帧再次到达(T7 的"重复"在缺口未补时就会落在缓冲里):不抛,丢旧的一份、以最新一次收到的为准
        Assert.Empty(reorder.Push(Frame(2), latest));
        Assert.Equal(1, reorder.BufferedCount);
        Assert.Equal(1, reorder.DroppedCount);
        Assert.Equal(TimeSpan.FromMilliseconds(60), reorder.TimeUntilFlush()); // 缺口自第一次到达起计时,不因重复帧重新开始

        var released = reorder.Push(Frame(1), [1]);
        Assert.Equal(new ulong[] { 1, 2 }, Ids(released));
        Assert.Same(latest, released[1].Payload); // 放行的是最新的一份
        Assert.Equal(0, reorder.ResyncCount);
    }

    [Fact]
    public void Reorder_DuplicateFillingTheGap_BehavesLikeTheFirstArrival()
    {
        var reorder = CreateReorder();

        reorder.Push(Frame(0, keyFrame: true), [0]);
        Assert.Empty(reorder.Push(Frame(3), [3]));
        var released = reorder.Push(Frame(1), [1]);
        Assert.Equal(new ulong[] { 1 }, Ids(released)); // 放行 1;2 仍缺

        Assert.Empty(reorder.Push(Frame(1), [1])); // 已放行的 1 再到:陈旧帧
        Assert.Equal(1, reorder.DroppedCount);
        Assert.Equal(1, reorder.BufferedCount);
        Assert.Equal(new ulong[] { 2, 3 }, Ids(reorder.Push(Frame(2), [2])));
        Assert.False(reorder.HasPending);
    }
}
