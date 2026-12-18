using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using Qingniao.Core.Capture;
using Qingniao.Core.Logging;

namespace Qingniao.Tests;

/// <summary>
/// <see cref="DesktopDuplicationCapture"/> 状态机单元测试(M2-T5,非 Live):经会话工厂缝注入
/// <see cref="FakeDuplicationSession"/>,不创建真实 D3D 设备、不触碰桌面,验证
/// <see cref="DesktopDuplicationCapture"/> 自身的语义——超时返回 null 不抛并计数、连续 5s 全超时每个窗口只发一条 Warn
/// 且绝不抛、会话失效(分辨率变化)重建 duplication 与转换器并触发 Resized、重建失败降级为 null 并限速告警、
/// 调用方取消后迟到帧被释放不泄漏、DisposeAsync 幂等且在途等待期间也能收尾。
/// 真实 DXGI 路径由 <c>CaptureLiveTests</c>(Category=Live)手工验证。
/// </summary>
[SupportedOSPlatform("windows")]
public class DesktopDuplicationCaptureTests
{
    private const int AccessLost = unchecked((int)0x887A000D);

    private static readonly TimeSpan Slice = DesktopDuplicationCapture.MaxAcquireSlice;

    // ---------------------------------------------------------------- 启动

    [Fact]
    public async Task StartAsync_SessionFactoryFails_ThrowsWithResultCode_NoSessionLeaked()
    {
        var log = new RecordingLog();
        var factoryCalls = 0;
        var capture = new DesktopDuplicationCapture(log, new FakeClock(), () =>
        {
            factoryCalls++;
            throw new DesktopCaptureException("显示适配器不支持桌面复制", unchecked((int)0x887A0004));
        });

        var error = await Assert.ThrowsAsync<DesktopCaptureException>(() => capture.StartAsync(CancellationToken.None));

        Assert.Equal(unchecked((int)0x887A0004), error.ResultCode);
        Assert.Equal(1, factoryCalls);
        await capture.DisposeAsync(); // 启动失败后仍可直接释放,不抛
        await capture.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_CalledTwice_BuildsSessionOnce()
    {
        var clock = new FakeClock();
        var session = new FakeDuplicationSession(clock, 1920, 1080);
        var factoryCalls = 0;
        var capture = new DesktopDuplicationCapture(new RecordingLog(), clock, () => { factoryCalls++; return session; });

        await capture.StartAsync(CancellationToken.None);
        await capture.StartAsync(CancellationToken.None);

        Assert.Equal(1, factoryCalls);
        await capture.DisposeAsync();
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task WaitFrameAsync_BeforeStart_ThrowsInvalidOperation()
    {
        var capture = new DesktopDuplicationCapture(
            new RecordingLog(), new FakeClock(), () => new FakeDuplicationSession(new FakeClock(), 1920, 1080));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => capture.WaitFrameAsync(TimeSpan.FromMilliseconds(10), CancellationToken.None).AsTask());
        await capture.DisposeAsync();
    }

    // ---------------------------------------------------------------- 出帧

    [Fact]
    public async Task WaitFrameAsync_SessionProducesFrame_ReturnsFrameWithSessionSizeAndClockTimestamp()
    {
        var clock = new FakeClock();
        clock.Advance(TimeSpan.FromSeconds(3));
        var session = new FakeDuplicationSession(clock, 1920, 1080).ThenFrame(keyframe: true);
        var capture = new DesktopDuplicationCapture(new RecordingLog(), clock, () => session);

        await capture.StartAsync(CancellationToken.None);
        using var frame = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);

        Assert.NotNull(frame);
        Assert.Equal(1920, frame.Width);
        Assert.Equal(1080, frame.Height);
        Assert.True(frame.IsKeyframeCandidate);
        Assert.Equal(clock.Now, frame.CaptureTimestampTicks); // 采集时间戳取自会话层 Acquire 返回时刻
        Assert.Equal(1, capture.FrameCount);
        Assert.Equal(0, capture.TimeoutCount);
        await capture.DisposeAsync();
    }

    [Fact]
    public async Task WaitFrameAsync_InfiniteTimeout_WaitsUntilFrameArrives()
    {
        var clock = new FakeClock();
        var session = new FakeDuplicationSession(clock, 1920, 1080).TimedOutFor(TimeSpan.FromMilliseconds(120)).ThenFrame();
        var capture = new DesktopDuplicationCapture(new RecordingLog(), clock, () => session);

        await capture.StartAsync(CancellationToken.None);
        using var frame = await capture.WaitFrameAsync(Timeout.InfiniteTimeSpan, CancellationToken.None);

        Assert.NotNull(frame);
        // 无限等待按 50ms 切片轮询:120ms 时限落在第 3 个切片内,切片边界处出帧
        Assert.InRange(clock.Now / (FakeClock.TicksPerSecond / 1000), 120, Slice.Milliseconds * 3);
        Assert.Equal(0, capture.TimeoutCount); // 一次等待内的中间切片不计为调用方超时
        await capture.DisposeAsync();
    }

    [Fact]
    public async Task WaitFrameAsync_ZeroTimeout_PollsOnceImmediately()
    {
        var session = new FakeDuplicationSession(TimeProvider.System, 1920, 1080).ThenTimeout().ThenFrame(); // 真实时钟:单次立即超时
        var capture = new DesktopDuplicationCapture(new RecordingLog(), TimeProvider.System, () => session);
        await capture.StartAsync(CancellationToken.None);

        var first = await capture.WaitFrameAsync(TimeSpan.Zero, CancellationToken.None);
        using var second = await capture.WaitFrameAsync(TimeSpan.Zero, CancellationToken.None);

        Assert.Null(first);
        Assert.Equal([TimeSpan.Zero, TimeSpan.Zero], session.Slices.ToArray()); // 每次调用恰好一次零超时轮询
        Assert.NotNull(second);
        await capture.DisposeAsync();
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(-5000)]
    public async Task WaitFrameAsync_NegativeTimeoutOtherThanInfinite_ThrowsArgumentOutOfRange(int milliseconds)
    {
        var clock = new FakeClock();
        var session = new FakeDuplicationSession(clock, 1920, 1080);
        var capture = new DesktopDuplicationCapture(new RecordingLog(), clock, () => session);
        await capture.StartAsync(CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => capture.WaitFrameAsync(TimeSpan.FromMilliseconds(milliseconds), CancellationToken.None).AsTask());
        await capture.DisposeAsync();
    }

    // ---------------------------------------------------------------- 超时:返回 null、计数、切片

    [Fact]
    public async Task WaitFrameAsync_SessionTimesOut_ReturnsNull_CountsTimeout_AcquiresInBoundedSlices()
    {
        var session = new FakeDuplicationSession(TimeProvider.System, 1920, 1080); // 脚本耗尽:按切片真实等待后超时
        var capture = new DesktopDuplicationCapture(new RecordingLog(), TimeProvider.System, () => session);
        await capture.StartAsync(CancellationToken.None);
        var stopwatch = Stopwatch.StartNew();

        var frame = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(120), CancellationToken.None);

        stopwatch.Stop();
        Assert.Null(frame); // 超时 = null,不抛
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(112), $"提前返回:{stopwatch.Elapsed}"); // 至少等满调用方超时
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"等待过久:{stopwatch.Elapsed}");
        Assert.Equal(1, capture.TimeoutCount);
        Assert.Equal(0, capture.FrameCount);
        Assert.Equal(0, capture.TimeoutWarnCount);
        // 50 + ~50 + ~20:切片化等待,而非一次阻塞满 120ms。系统定时器精度较粗时 Thread.Sleep(50ms) 可能多睡
        // 一个时钟节拍(约 15.6ms),其后的零头不足 MinAcquireSlice 即按超时返回——切片数仍然很少,不会空转。
        var slices = session.Slices.ToArray();
        Assert.InRange(slices.Length, 2, 4);
        Assert.All(slices, slice => Assert.True(slice >= DesktopDuplicationCapture.MinAcquireSlice, $"切片 {slice} 低于下限(不应出现亚毫秒空转)"));
        Assert.InRange(slices[0], Slice - TimeSpan.FromMilliseconds(1), Slice + TimeSpan.FromMilliseconds(1));
        Assert.All(slices, slice => Assert.True(slice <= Slice + TimeSpan.FromMilliseconds(1), $"切片 {slice} 超过上限"));
        Assert.All(slices, slice => Assert.True(slice >= TimeSpan.Zero, "切片不得为负"));
        await capture.DisposeAsync();
    }

    [Fact]
    public async Task WaitFrameAsync_FiveSecondsOfConsecutiveTimeouts_WarnsOncePerWindow_NeverThrows()
    {
        var clock = new FakeClock();
        var log = new RecordingLog();
        var session = new FakeDuplicationSession(clock, 1920, 1080); // 每次超时推进假时钟
        var capture = new DesktopDuplicationCapture(log, clock, () => session);
        await capture.StartAsync(CancellationToken.None);
        var wait = TimeSpan.FromMilliseconds(100);
        var window = (int)(DesktopDuplicationCapture.TimeoutWarnInterval / wait);

        for (var i = 0; i < window - 1; i++)
        {
            Assert.Null(await capture.WaitFrameAsync(wait, CancellationToken.None));
        }

        Assert.Equal(window - 1, capture.TimeoutCount);
        Assert.Equal(0, capture.TimeoutWarnCount); // 差一次才满 5s:不发 Warn
        Assert.Equal(0, log.WarnCount);

        Assert.Null(await capture.WaitFrameAsync(wait, CancellationToken.None));

        Assert.Equal(window, capture.TimeoutCount);
        Assert.Equal(1, capture.TimeoutWarnCount); // 连续 5s 全超时:恰一条 Warn
        var warning = Assert.Single(log.Warnings);
        Assert.Contains("5", warning);
        Assert.Equal(0, log.ErrorCount); // 超时是降级路径,不是错误

        for (var i = 0; i < window - 1; i++)
        {
            Assert.Null(await capture.WaitFrameAsync(wait, CancellationToken.None));
        }

        Assert.Equal(1, capture.TimeoutWarnCount); // 新窗口未满:不重复告警
        Assert.Null(await capture.WaitFrameAsync(wait, CancellationToken.None));
        Assert.Equal(2, capture.TimeoutWarnCount); // 下一个完整 5s 窗口再告警一次
        Assert.Equal(2, log.WarnCount);
        Assert.Equal(0, log.ErrorCount);
        await capture.DisposeAsync();
    }

    [Fact]
    public async Task FrameDelivered_ResetsTimeoutWarnWindow()
    {
        var clock = new FakeClock();
        var log = new RecordingLog();
        var session = new FakeDuplicationSession(clock, 1920, 1080).TimedOutFor(TimeSpan.FromSeconds(3)).ThenFrame();
        var capture = new DesktopDuplicationCapture(log, clock, () => session);
        await capture.StartAsync(CancellationToken.None);
        var wait = TimeSpan.FromMilliseconds(100);
        var window = (int)(DesktopDuplicationCapture.TimeoutWarnInterval / wait);

        for (var i = 0; i < 30; i++)
        {
            Assert.Null(await capture.WaitFrameAsync(wait, CancellationToken.None));
        }

        using var frame = await capture.WaitFrameAsync(wait, CancellationToken.None);
        Assert.NotNull(frame); // 3s 超时后出帧:计时窗口清零

        for (var i = 0; i < window - 1; i++)
        {
            Assert.Null(await capture.WaitFrameAsync(wait, CancellationToken.None));
        }

        Assert.Equal(0, capture.TimeoutWarnCount); // 出帧后重新累计 4.9s:仍未满 5s
        Assert.Null(await capture.WaitFrameAsync(wait, CancellationToken.None));
        Assert.Equal(1, capture.TimeoutWarnCount);
        Assert.Equal(1, capture.FrameCount);
        await capture.DisposeAsync();
    }

    // ---------------------------------------------------------------- 会话失效与重建(分辨率变化)

    [Fact]
    public async Task SessionLost_WithNewSize_RaisesResizedOnce_AndRebuildsSession()
    {
        var clock = new FakeClock();
        var sessions = new List<FakeDuplicationSession>();
        var capture = new DesktopDuplicationCapture(new RecordingLog(), clock, () =>
        {
            var first = sessions.Count == 0;
            var session = new FakeDuplicationSession(clock, first ? 1920 : 2560, first ? 1080 : 1440);
            if (first)
            {
                session.ThenLose(new DesktopCaptureException("DXGI_ERROR_ACCESS_LOST", AccessLost));
            }
            else
            {
                session.ThenFrame();
            }

            sessions.Add(session);
            return session;
        });
        var resizes = new List<CaptureResizedEventArgs>();
        capture.Resized += (_, args) => resizes.Add(args);
        await capture.StartAsync(CancellationToken.None);

        using var frame = await capture.WaitFrameAsync(TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.NotNull(frame);
        Assert.Equal(2560, frame.Width); // 新会话的帧
        Assert.Equal(1440, frame.Height);
        var resize = Assert.Single(resizes); // Resized 恰一次,携带新尺寸
        Assert.Equal((2560, 1440), (resize.Width, resize.Height));
        Assert.Equal(1, capture.RebuildCount);
        Assert.Equal(2, sessions.Count);
        Assert.Equal(1, sessions[0].DisposeCount); // 旧 duplication 与转换器随旧会话释放
        Assert.Equal(0, sessions[1].DisposeCount); // 新会话仍在用
        await capture.DisposeAsync();
        Assert.Equal(1, sessions[1].DisposeCount);
    }

    [Fact]
    public async Task SessionLost_SameSize_RebuildsSilently_NoResizedEvent()
    {
        var clock = new FakeClock();
        var sessions = new List<FakeDuplicationSession>();
        var capture = new DesktopDuplicationCapture(new RecordingLog(), clock, () =>
        {
            var session = new FakeDuplicationSession(clock, 1920, 1080);
            if (sessions.Count == 0)
            {
                session.ThenLose(new DesktopCaptureException("DXGI_ERROR_ACCESS_LOST", AccessLost));
            }
            else
            {
                session.ThenFrame();
            }

            sessions.Add(session);
            return session;
        });
        var resizes = 0;
        capture.Resized += (_, _) => resizes++;
        await capture.StartAsync(CancellationToken.None);

        using var frame = await capture.WaitFrameAsync(TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.NotNull(frame);
        Assert.Equal(0, resizes); // 尺寸未变:只重建,不触发 Resized
        Assert.Equal(1, capture.RebuildCount);
        Assert.Equal(2, sessions.Count);
        await capture.DisposeAsync();
    }

    [Fact]
    public async Task ProductiveSessionLost_RebuildsImmediately_ReportsEachResizeOnce()
    {
        var clock = new FakeClock();
        var sessions = new List<FakeDuplicationSession>();
        var factoryCalls = 0;
        var capture = new DesktopDuplicationCapture(new RecordingLog(), clock, () =>
        {
            factoryCalls++;
            var session = new FakeDuplicationSession(clock, 1920 + 640 * sessions.Count, 1080);
            // 首个会话先出帧再失效(模拟正常运行中切换分辨率),其后每个会话先失效一次再出帧(再次切换)
            session.ThenFrame();
            if (sessions.Count < 2)
            {
                session.ThenLose(new DesktopCaptureException("DXGI_ERROR_ACCESS_LOST", AccessLost)).ThenFrame();
            }

            sessions.Add(session);
            return session;
        });
        var resizes = new List<CaptureResizedEventArgs>();
        capture.Resized += (_, args) => resizes.Add(args);
        await capture.StartAsync(CancellationToken.None);

        using var first = await capture.WaitFrameAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
        using var second = await capture.WaitFrameAsync(TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.Equal(1920, first!.Width); // 首会话正常运行
        Assert.NotNull(second); // 失效后立即重建,不等冷却:新尺寸 2560 的帧
        Assert.Equal(2560, second!.Width);
        Assert.Equal(2, factoryCalls);
        Assert.Equal(1, capture.RebuildCount);
        var firstResize = Assert.Single(resizes); // 每次分辨率变化恰一次事件
        Assert.Equal((2560, 1080), (firstResize.Width, firstResize.Height));
        await capture.DisposeAsync();
        Assert.Equal(1, sessions[0].DisposeCount);
        Assert.Equal(1, sessions[1].DisposeCount);
    }

    [Fact]
    public async Task RebuiltSessionLostBeforeProducingFrame_BacksOff_ThenReportsNextResize()
    {
        var clock = new FakeClock();
        var sessions = new List<FakeDuplicationSession>();
        var factoryCalls = 0;
        var capture = new DesktopDuplicationCapture(new RecordingLog(), clock, () =>
        {
            factoryCalls++;
            var session = new FakeDuplicationSession(clock, 1920 + 640 * sessions.Count, 1080);
            if (sessions.Count == 0)
            {
                // 首会话:出过帧后失效(正常运行中切换分辨率)→ 应立即重建
                session.ThenFrame().ThenLose(new DesktopCaptureException("DXGI_ERROR_ACCESS_LOST", AccessLost));
            }
            else if (sessions.Count == 1)
            {
                // 重建出的第 2 个会话:未出帧就再次失效(连续第二次切换)→ 应退避冷却
                session.ThenLose(new DesktopCaptureException("DXGI_ERROR_ACCESS_LOST", AccessLost)).ThenFrame();
            }
            else
            {
                session.ThenFrame();
            }

            sessions.Add(session);
            return session;
        });
        var resizes = new List<CaptureResizedEventArgs>();
        capture.Resized += (_, args) => resizes.Add(args);
        await capture.StartAsync(CancellationToken.None);

        using var first = await capture.WaitFrameAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
        var second = await capture.WaitFrameAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.Null(second); // 重建出的会话未出帧即失效:本次等待以 null 收尾,不空转
        Assert.Equal(2, factoryCalls);
        Assert.Equal(1, capture.RebuildCount);
        Assert.Equal((2560, 1080), (Assert.Single(resizes).Width, resizes[0].Height)); // 第一次变化仍被上报

        var cooled = await capture.WaitFrameAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.Null(cooled);
        Assert.Equal(2, factoryCalls); // 连续"未出帧即失效"后的冷却期内不重建

        clock.Advance(DesktopDuplicationCapture.MinRebuildInterval);
        using var recovered = await capture.WaitFrameAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.NotNull(recovered); // 冷却后重建成功
        Assert.Equal(3200, recovered!.Width);
        Assert.Equal(3, factoryCalls);
        Assert.Equal(2, capture.RebuildCount);
        Assert.Equal([(2560, 1080), (3200, 1080)], resizes.Select(args => (args.Width, args.Height)).ToArray());
        Assert.Equal(2, capture.FrameCount); // 首帧 + 恢复帧
        await capture.DisposeAsync();
    }

    [Fact]
    public async Task SessionAcquireThrowsUnexpectedException_TreatedAsLost_SessionRebuiltAndLogged()
    {
        var clock = new FakeClock();
        var sessions = new List<FakeDuplicationSession>();
        var log = new RecordingLog();
        var capture = new DesktopDuplicationCapture(log, clock, () =>
        {
            var session = new FakeDuplicationSession(clock, 1920, 1080);
            if (sessions.Count == 0)
            {
                session.ThenLose(new InvalidOperationException("驱动内部故障"));
            }
            else
            {
                session.ThenFrame();
            }

            sessions.Add(session);
            return session;
        });
        await capture.StartAsync(CancellationToken.None);

        using var frame = await capture.WaitFrameAsync(TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.NotNull(frame);
        Assert.Equal(1, capture.RebuildCount);
        Assert.Equal(1, log.WarnCount + log.ErrorCount); // 意外异常被记录,不静默
        await capture.DisposeAsync();
    }

    // ---------------------------------------------------------------- 重建失败降级

    [Fact]
    public async Task RebuildFails_ReturnsNullWithoutThrowing_WarnRateLimited_RecoversWhenFactorySucceeds()
    {
        var clock = new FakeClock();
        var log = new RecordingLog();
        var sessions = new List<FakeDuplicationSession>();
        var factoryCalls = 0;
        var capture = new DesktopDuplicationCapture(log, clock, () =>
        {
            factoryCalls++;
            if (factoryCalls == 2)
            {
                throw new DesktopCaptureException("锁定中,无法建立桌面复制", unchecked((int)0x887A0028));
            }

            var session = new FakeDuplicationSession(clock, 1920, 1080);
            if (factoryCalls == 1)
            {
                session.ThenLose(new DesktopCaptureException("DXGI_ERROR_ACCESS_LOST", AccessLost));
            }
            else
            {
                session.ThenFrame();
            }

            sessions.Add(session);
            return session;
        });
        await capture.StartAsync(CancellationToken.None);

        var lost = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        Assert.Null(lost); // 重建失败 = null,不抛
        Assert.Equal(2, factoryCalls);
        Assert.Equal(1, capture.RebuildFailureCount);
        Assert.Equal(1, capture.TimeoutCount);
        Assert.Equal(1, log.WarnCount);

        var throttled = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        Assert.Null(throttled);
        Assert.Equal(2, factoryCalls); // 重建失败后的冷却期内不再尝试(避免重建风暴)
        Assert.Equal(1, log.WarnCount); // 告警随之限速
        Assert.Equal(0, log.ErrorCount);

        clock.Advance(DesktopDuplicationCapture.MinRebuildInterval);
        using var recovered = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        Assert.NotNull(recovered); // 工厂恢复后照常出帧
        Assert.Equal(3, factoryCalls);
        Assert.Equal(1, capture.RebuildCount);
        Assert.Equal(1, capture.FrameCount);
        Assert.Equal(1, sessions[0].DisposeCount);
        await capture.DisposeAsync();
        Assert.Equal(1, sessions[1].DisposeCount);
    }

    [Fact]
    public async Task SessionsThatKeepLosing_BackOffAfterConsecutiveFailures_RecoverWhenHealthy()
    {
        var clock = new FakeClock();
        var factoryCalls = 0;
        var capture = new DesktopDuplicationCapture(new RecordingLog(), clock, () =>
        {
            factoryCalls++;
            var session = new FakeDuplicationSession(clock, 1920, 1080);
            if (factoryCalls < 4)
            {
                session.ThenLose(new DesktopCaptureException("DXGI_ERROR_ACCESS_LOST", AccessLost));
            }
            else
            {
                session.ThenFrame();
            }

            return session;
        });
        await capture.StartAsync(CancellationToken.None);

        // 首次失效立即重建;重建出的会话又"未出帧即失效"→ 进入冷却,本次等待返回 null 而不空转
        var first = await capture.WaitFrameAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Null(first);
        Assert.Equal(2, factoryCalls);
        Assert.Equal(1, capture.RebuildCount);

        // 冷却期内:每次等待都是 null,不再触碰会话工厂
        Assert.Null(await capture.WaitFrameAsync(TimeSpan.FromSeconds(30), CancellationToken.None));
        Assert.Equal(2, factoryCalls);

        // 冷却结束:再试一次(仍失效)→ 再次冷却
        clock.Advance(DesktopDuplicationCapture.MinRebuildInterval);
        Assert.Null(await capture.WaitFrameAsync(TimeSpan.FromSeconds(30), CancellationToken.None));
        Assert.Equal(3, factoryCalls);
        Assert.Equal(2, capture.RebuildCount);

        // 会话恢复健康:重建后照常出帧
        clock.Advance(DesktopDuplicationCapture.MinRebuildInterval);
        using var recovered = await capture.WaitFrameAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.NotNull(recovered);
        Assert.Equal(4, factoryCalls);
        Assert.Equal(3, capture.RebuildCount);
        Assert.Equal(3, capture.TimeoutCount); // 三次空手而归的等待
        await capture.DisposeAsync();
    }

    // ---------------------------------------------------------------- 事件线程与死锁

    [Fact]
    public async Task Resized_RaisedOutsideCaptureThread_HandlerMaySynchronouslyDisposeCaptureWithoutDeadlock()
    {
        var clock = new FakeClock();
        var sessions = new List<FakeDuplicationSession>();
        var capture = new DesktopDuplicationCapture(new RecordingLog(), clock, () =>
        {
            var first = sessions.Count == 0;
            var session = new FakeDuplicationSession(clock, first ? 1920 : 2560, first ? 1080 : 1440);
            if (first)
            {
                session.ThenLose(new DesktopCaptureException("DXGI_ERROR_ACCESS_LOST", AccessLost));
            }
            else
            {
                session.ThenFrame();
            }

            sessions.Add(session);
            return session;
        });
        var subscriber = new BlockingDisposeSubscriber(capture);
        capture.Resized += subscriber.OnResized;
        await capture.StartAsync(CancellationToken.None);

        // 事件在采集线程之外、调用闸之外派发:处理器内同步等待 DisposeAsync 不会与采集线程/调用闸互锁
        var frame = await NoiseTestSupport.Within(capture.WaitFrameAsync(TimeSpan.FromSeconds(2), CancellationToken.None).AsTask());
        frame?.Dispose();

        Assert.True(subscriber.Invoked);
        await NoiseTestSupport.Within(Assert.ThrowsAsync<ObjectDisposedException>(() => capture.StartAsync(CancellationToken.None)));
        Assert.All(sessions, session => Assert.Equal(1, session.DisposeCount));
    }

    // ---------------------------------------------------------------- 取消与释放

    [Fact]
    public async Task WaitFrameAsync_CallerCancelled_ReturnsPromptly_LateFrameIsReleasedNotLeaked()
    {
        var clock = new FakeClock();
        var release = new ManualResetEventSlim();
        var session = new FakeDuplicationSession(clock, 1920, 1080).ThenBlockUntil(release);
        var capture = new DesktopDuplicationCapture(new RecordingLog(), clock, () => session);
        await capture.StartAsync(CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var pending = capture.WaitFrameAsync(TimeSpan.FromSeconds(30), cts.Token).AsTask();
        await NoiseTestSupport.Within(session.FirstAcquireStarted.Task);

        cts.Cancel();

        // 不等会话层返回:调用方立即得到取消
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NoiseTestSupport.Within(pending));
        Assert.Null(session.CreatedFrame); // 工作项仍阻塞在采集线程上,尚未产出帧

        release.Set();
        await UntilAsync(() => session.CreatedFrame?.IsDisposed == true); // 迟到帧被采集侧释放,GPU 纹理不泄漏
        Assert.Equal(0, capture.FrameCount); // 取消的等待不产出帧
        Assert.Equal(0, capture.TimeoutCount);
        await capture.DisposeAsync();
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task DisposeAsync_DuringPendingWait_CompletesPromptly_PendingWaitEndsWithNull()
    {
        var session = new FakeDuplicationSession(TimeProvider.System, 1920, 1080); // 按切片真实等待(模拟 AcquireNextFrame)
        var capture = new DesktopDuplicationCapture(new RecordingLog(), TimeProvider.System, () => session);
        await capture.StartAsync(CancellationToken.None);
        var pending = capture.WaitFrameAsync(TimeSpan.FromSeconds(30), CancellationToken.None).AsTask();
        await NoiseTestSupport.Within(session.FirstAcquireStarted.Task);
        var stopwatch = Stopwatch.StartNew();

        await NoiseTestSupport.Within(capture.DisposeAsync().AsTask());

        stopwatch.Stop();
        Assert.Null(await NoiseTestSupport.Within(pending)); // 停止中的等待以 null 收尾,不抛、不挂死
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"释放耗时 {stopwatch.Elapsed}");
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task DisposeAsync_CalledRepeatedly_IsIdempotent_DisposesSessionExactlyOnce_RejectsFurtherUse()
    {
        var clock = new FakeClock();
        var session = new FakeDuplicationSession(clock, 1920, 1080).ThenFrame();
        var capture = new DesktopDuplicationCapture(new RecordingLog(), clock, () => session);
        await capture.StartAsync(CancellationToken.None);
        using var frame = await capture.WaitFrameAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.NotNull(frame);

        await Task.WhenAll(capture.DisposeAsync().AsTask(), capture.DisposeAsync().AsTask()); // 并发重复释放无害
        await capture.DisposeAsync();

        Assert.Equal(1, session.DisposeCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => capture.WaitFrameAsync(TimeSpan.FromMilliseconds(10), CancellationToken.None).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => capture.StartAsync(CancellationToken.None));
    }

    [Fact]
    public async Task DisposeAsync_WithoutStart_IsHarmless()
    {
        var factoryCalls = 0;
        var capture = new DesktopDuplicationCapture(new RecordingLog(), new FakeClock(), () => { factoryCalls++; return null!; });

        await capture.DisposeAsync();
        await capture.DisposeAsync();

        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public async Task Concurrent_WaitFrameAsync_Calls_AreSerialized_SingleAcquireInFlight()
    {
        var session = new FakeDuplicationSession(TimeProvider.System, 1920, 1080); // 每次按切片真实等待
        var capture = new DesktopDuplicationCapture(new RecordingLog(), TimeProvider.System, () => session);
        await capture.StartAsync(CancellationToken.None);

        var waits = Enumerable.Range(0, 5)
            .Select(_ => capture.WaitFrameAsync(TimeSpan.FromMilliseconds(60), CancellationToken.None).AsTask())
            .ToArray();
        var frames = await Task.WhenAll(waits);

        Assert.All(frames, Assert.Null);
        Assert.Equal(5, capture.TimeoutCount);
        Assert.Equal(1, session.ConcurrentPeak); // 同一时刻最多一个 Acquire 在途(串行化,不并发进入 D3D 上下文)
        await capture.DisposeAsync();
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(stopwatch.Elapsed < NoiseTestSupport.TestTimeout, "条件在上限内未满足");
            await Task.Delay(10);
        }
    }

    /// <summary>在 Resized 处理器里同步阻塞等待 DisposeAsync 的订阅方(验证事件不在采集线程/调用闸内派发)。</summary>
    private sealed class BlockingDisposeSubscriber(DesktopDuplicationCapture capture)
    {
        public bool Invoked { get; private set; }

        public void OnResized(object? sender, CaptureResizedEventArgs args)
        {
            Invoked = true;
            capture.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
