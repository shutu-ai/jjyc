using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Qingniao.Core.Logging;

namespace Qingniao.Core.Capture;

/// <summary>
/// 桌面采集错误:桌面复制不可用、会话创建失败或帧占用释放失败;携带原生结果码(HRESULT / DXGI_ERROR_*)便于诊断。
/// 消息只含结果码与尺寸类信息,不含任何屏幕内容。
/// </summary>
public sealed class DesktopCaptureException : Exception
{
    /// <summary>原生结果码(HRESULT;DXGI_ERROR_* 同为 HRESULT 形态),无法取得时为 0。</summary>
    public int ResultCode { get; }

    /// <summary>创建错误。</summary>
    /// <param name="message">诊断信息。</param>
    /// <param name="resultCode">原生结果码。</param>
    /// <param name="innerException">底层异常(如绑定层异常)。</param>
    public DesktopCaptureException(string message, int resultCode, Exception? innerException = null)
        : base(message, innerException)
    {
        ResultCode = resultCode;
    }
}

/// <summary>
/// DXGI Desktop Duplication 桌面采集(M2-T5):主显示器 → BGRA8 复制 → GPU 侧 BGRA→NV12 转换 → 归调用方所有的
/// NV12 帧纹理。超时返回 null 不抛;连续 <see cref="TimeoutWarnInterval"/> 全超时发一条 Warn 日志;
/// 桌面分辨率变化重建复制接口与转换器并触发 <see cref="Resized"/>。
/// </summary>
/// <remarks>
/// <para><b>线程模型</b>:全部原生调用都在一条专用采集线程(<see cref="CaptureExecutor"/>)上串行执行——创建、
/// Acquire/Release、拷贝与转换、释放均不跨线程。调用方的等待被切成不超过 <see cref="MaxAcquireSlice"/> 的切片,
/// 因此取消与释放至多延迟一个切片即可响应,且不阻塞线程池线程;距截止不足 <see cref="MinAcquireSlice"/> 的零头
/// 直接按超时返回(最多提前不足 1ms)。</para>
/// <para><b>降级路径</b>:超时 → null + <see cref="TimeoutCount"/> 计数;会话失效(AccessLost 等,含分辨率变化)→
/// 释放旧会话并立即重建,尺寸变化时经 <see cref="Resized"/> 通知;重建失败或连续"未出帧即失效"→ null + 限速告警,
/// 并在 <see cref="MinRebuildInterval"/> 冷却后再试(锁屏、显示输出暂时不可用期间保持可用,不抛、不崩)。
/// 启动失败(<see cref="StartAsync"/>)属真故障,抛 <see cref="DesktopCaptureException"/>。</para>
/// <para><b>所有权</b>:本类只持有一个活跃的 <see cref="IDuplicationSession"/>(其内部原生对象的生命周期见
/// <see cref="DesktopDuplicationSession"/>);会话更换或释放时旧会话恰好释放一次。<see cref="CaptureFrame"/>
/// 移交调用方,取消或停止时未交付的帧由本类释放。设备级对象随会话释放,无其它常驻原生资源。</para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class DesktopDuplicationCapture : IDesktopCapture
{
    /// <summary>日志组件名。</summary>
    public const string ComponentName = "capture";

    /// <summary>连续全超时达到该时长发一条 Warn(不抛);出帧后重新累计。</summary>
    public static readonly TimeSpan TimeoutWarnInterval = TimeSpan.FromSeconds(5);

    /// <summary>单次 AcquireNextFrame 的最长阻塞切片:决定取消与释放的响应上限。</summary>
    internal static readonly TimeSpan MaxAcquireSlice = TimeSpan.FromMilliseconds(50);

    /// <summary>距截止不足这个零头时不再发起获取,直接按超时返回(每次等待至少获取一次)。</summary>
    internal static readonly TimeSpan MinAcquireSlice = TimeSpan.FromMilliseconds(1);

    /// <summary>重建失败(或会话连续未出帧即失效)后的冷却期:期内不重试,避免重建风暴。</summary>
    internal static readonly TimeSpan MinRebuildInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>单次等待内最多重建次数(防"建好即失效"的会话空转)。</summary>
    internal const int MaxRebuildsPerWait = 2;

    /// <summary>连续"未出过帧就失效"的会话达到该个数即进入冷却(首次失效仍立即重建,不给正常的模式切换加延迟)。</summary>
    internal const int LossStreakCooldownThreshold = 2;

    private static readonly TimeSpan ThreadJoinTimeout = TimeSpan.FromSeconds(5);

    private static readonly WaitOutcome StoppedOutcome = new(null, Stopped: true);

    private readonly ILog _log;
    private readonly TimeProvider _timeProvider;
    private readonly Func<IDuplicationSession> _sessionFactory;

    // 以下两个仅作同步原语使用、不带 OS 句柄,有意不 Dispose:释放后仍可能有在途调用触碰它们
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stopCts = new();
    private readonly TaskCompletionSource _disposeCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CaptureExecutor? _executor; // 仅在持闸期间读写
    private IDuplicationSession? _session; // 仅采集线程访问
    private CaptureResizedEventArgs? _pendingResized; // 采集线程写,调用线程交换取走
    private long? _streakStartTicks; // 仅采集线程
    private long _rebuildNotBeforeTicks; // 仅采集线程
    private bool _sessionProducedFrame; // 仅采集线程:当前会话是否已出过帧
    private int _sessionsLostWithoutFrame; // 仅采集线程:连续未出帧即失效的会话数
    private long _nextRebuildFailureLogTicks; // 仅采集线程
    private int _reportedWidth; // 仅采集线程
    private int _reportedHeight; // 仅采集线程
    private int _started; // 采集线程置位,调用线程持闸读取
    private int _disposed;
    private long _frameCount;
    private long _timeoutCount;
    private long _timeoutWarnCount;
    private long _rebuildCount;
    private long _rebuildFailureCount;

    /// <summary>创建主显示器的桌面采集。使用系统时钟(<c>Stopwatch</c> 刻度域)记录采集时间戳。</summary>
    /// <param name="log">日志;null 时取组件 <see cref="ComponentName"/>。</param>
    /// <param name="timeProvider">时钟(决定 <see cref="CaptureFrame.CaptureTimestampTicks"/> 的刻度域);null 时用系统时钟。</param>
    public DesktopDuplicationCapture(ILog? log = null, TimeProvider? timeProvider = null)
    {
        _log = log ?? Log.ForComponent(ComponentName);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _sessionFactory = () => DesktopDuplicationSession.Create(_log, _timeProvider);
    }

    /// <summary>测试缝:注入会话工厂(可用假会话驱动状态机,不创建真实 D3D 设备)。</summary>
    internal DesktopDuplicationCapture(ILog log, TimeProvider timeProvider, Func<IDuplicationSession> sessionFactory)
    {
        _log = log;
        _timeProvider = timeProvider;
        _sessionFactory = sessionFactory;
    }

    /// <summary>已交付的帧数。</summary>
    public long FrameCount => Interlocked.Read(ref _frameCount);

    /// <summary>因超时返回 null 的等待次数(含重建失败导致的 null)。</summary>
    public long TimeoutCount => Interlocked.Read(ref _timeoutCount);

    /// <summary>已发出的"连续 <see cref="TimeoutWarnInterval"/> 全超时"Warn 条数。</summary>
    public long TimeoutWarnCount => Interlocked.Read(ref _timeoutWarnCount);

    /// <summary>会话失效后成功重建的次数(不含首次启动)。</summary>
    public long RebuildCount => Interlocked.Read(ref _rebuildCount);

    /// <summary>重建失败的次数。</summary>
    public long RebuildFailureCount => Interlocked.Read(ref _rebuildFailureCount);

    /// <inheritdoc />
    public event EventHandler<CaptureResizedEventArgs>? Resized;

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(IsDisposed(), this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed(), this);
            if (_started != 0)
            {
                return;
            }

            var executor = _executor ??= new CaptureExecutor("qn-" + ComponentName);
            var task = executor.Run(StartCore);
            try
            {
                await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ObserveLate(task, "桌面采集启动以失败结束(调用方已取消)");
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<CaptureFrame?> WaitFrameAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        ValidateTimeout(timeout);
        ObjectDisposedException.ThrowIf(IsDisposed(), this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        WaitOutcome outcome;
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed(), this);
            if (_started == 0)
            {
                throw new InvalidOperationException("采集尚未启动:请先调用 StartAsync。");
            }

            // 采集线程随首次启动建立,未启动已在上一步被拒
            var executor = _executor ?? throw new InvalidOperationException("采集线程尚未建立。");
            var task = executor.Run(() => WaitFrameCore(timeout, cancellationToken));
            try
            {
                outcome = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Abandon(task); // 工作项仍在采集线程上(至多一个切片),完成时自行丢弃并释放帧
                throw;
            }
        }
        finally
        {
            // 先离闸再派发事件:订阅方在处理器里同步/异步释放采集都不会与调用闸互锁
            _gate.Release();
        }

        if (outcome.Frame is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        try
        {
            RaisePendingResized();
        }
        catch
        {
            outcome.Frame?.Dispose(); // 订阅方处理器抛出:帧不会交到调用方手里,就地释放
            throw;
        }

        return outcome.Frame;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            await _disposeCompleted.Task.ConfigureAwait(false); // 重复/并发释放:等待首次释放完成
            return;
        }

        try
        {
            _stopCts.Cancel(); // 在途等待至多一个切片后自行退出
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_executor is { } executor)
                {
                    try
                    {
                        await executor.Run(DisposeSessionCore).ConfigureAwait(false); // 原生对象在采集线程上释放
                    }
                    finally
                    {
                        // 会话释放即使抛出也要收线程,不遗留后台采集线程
                        if (!executor.Stop(ThreadJoinTimeout))
                        {
                            _log.Error("采集线程未在限时内退出,放弃等待线程结束", null);
                        }
                    }
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            _disposeCompleted.TrySetResult();
        }
    }

    private void StartCore()
    {
        if (_started != 0)
        {
            return;
        }

        var session = _sessionFactory();
        if (session is null)
        {
            throw new InvalidOperationException("桌面复制会话工厂返回 null。");
        }

        _session = session;
        _reportedWidth = session.Width;
        _reportedHeight = session.Height;
        _sessionProducedFrame = false;
        _started = 1;
        _log.Info($"桌面采集已启动:主显示器 {session.Width}x{session.Height}");
    }

    private WaitOutcome WaitFrameCore(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var infinite = timeout == Timeout.InfiniteTimeSpan;
        var waitStart = NowTicks();
        var deadline = infinite ? long.MaxValue : AddTicks(waitStart, timeout);
        var rebuilds = 0;
        var attempts = 0;

        while (true)
        {
            if (_stopCts.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            {
                return StoppedOutcome;
            }

            var session = _session;
            if (session is null)
            {
                // 重建预算耗尽/冷却期内不再立即返回 null:分片阻塞等待到冷却到期或调用方截止
                // (2026-12-21 锁屏验收实测:立即 null 会让调用方以 ~5000 次/秒空转烧 CPU);
                // 无限等待调用方保持既有语义——冷却边界即返回 null(调用方自行决定重试节奏)。
                if (rebuilds >= MaxRebuildsPerWait)
                {
                    if (infinite || NowTicks() >= deadline || BlockUntil(deadline, cancellationToken))
                    {
                        return RecordTimeout(waitStart);
                    }

                    continue; // 到达冷却/截止边界:回到循环重试或按超时收口
                }

                var cooldownRemainingTicks = _rebuildNotBeforeTicks - NowTicks();
                if (cooldownRemainingTicks > 0)
                {
                    var blockUntilTicks = infinite
                        ? _rebuildNotBeforeTicks
                        : (deadline < _rebuildNotBeforeTicks ? deadline : _rebuildNotBeforeTicks);
                    if (infinite || BlockUntil(blockUntilTicks, cancellationToken))
                    {
                        return RecordTimeout(waitStart);
                    }

                    continue; // 冷却到期:重试重建
                }

                rebuilds++;
                session = TryRebuild();
                if (session is null)
                {
                    return RecordTimeout(waitStart);
                }
            }

            // 每次等待至少获取一次;此后距截止不足 MinAcquireSlice 的零头不再获取,避免在亚毫秒区间空转
            var remaining = infinite ? Timeout.InfiniteTimeSpan : ToTimeSpan(deadline - NowTicks());
            if (!infinite && attempts > 0 && remaining < MinAcquireSlice)
            {
                return RecordTimeout(waitStart);
            }

            attempts++;
            var slice = infinite ? MaxAcquireSlice : Min(MaxAcquireSlice, remaining);
            CaptureFrame? frame;
            try
            {
                frame = session.AcquireFrame(slice);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                OnSessionFailure(ex);
                continue; // 下一步重建(次数受 MaxRebuildsPerWait 限制)
            }

            if (frame is not null)
            {
                if (_stopCts.IsCancellationRequested || cancellationToken.IsCancellationRequested)
                {
                    frame.Dispose(); // 调用方已取消或采集正在停止:帧就地丢弃,不计入出帧
                    return StoppedOutcome;
                }

                _streakStartTicks = null;
                _sessionProducedFrame = true;
                _sessionsLostWithoutFrame = 0;
                Interlocked.Increment(ref _frameCount);
                return new WaitOutcome(frame, Stopped: false);
            }
        }
    }

    /// <summary>
    /// 分片阻塞等待到目标时刻(目标与当前时钟差值按时长处理,FakeClock 下同样成立):
    /// 每片不超过 <see cref="MaxAcquireSlice"/>,停止/取消即时响应。返回 true = 时长耗尽(到达目标),
    /// false = 停止或取消被请求(调用方走停止/取消收口)。
    /// </summary>
    private bool BlockUntil(long targetTicks, CancellationToken cancellationToken)
    {
        var remainingTicks = targetTicks - NowTicks();
        if (remainingTicks <= 0)
        {
            return true;
        }

        var remaining = ToTimeSpan(remainingTicks);
        while (remaining > TimeSpan.Zero)
        {
            if (_stopCts.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            var slice = Min(MaxAcquireSlice, remaining);
            var signaled = WaitHandle.WaitAny(
                [_stopCts.Token.WaitHandle, cancellationToken.WaitHandle],
                slice);
            if (signaled is 0 or 1)
            {
                return false; // 停止/取消:由调用点收口
            }

            remaining -= slice;
        }

        return true;
    }

    private WaitOutcome RecordTimeout(long waitStart)
    {
        var now = NowTicks();
        Interlocked.Increment(ref _timeoutCount);
        _streakStartTicks ??= waitStart;
        if (now - _streakStartTicks.Value < TicksOf(TimeoutWarnInterval))
        {
            return WaitOutcome.TimedOut;
        }

        _streakStartTicks = now; // 重新累计:每个连续 5s 窗口只告警一次
        var warnNumber = Interlocked.Increment(ref _timeoutWarnCount);
        _log.Warn(
            $"桌面采集连续 {TimeoutWarnInterval.TotalSeconds:F0}s 无帧(累计超时 {Interlocked.Read(ref _timeoutCount)} 次," +
            $"第 {warnNumber} 次告警);可能画面静止、已锁屏或显示输出暂不可用");
        return WaitOutcome.TimedOut;
    }

    private IDuplicationSession? TryRebuild()
    {
        IDuplicationSession session;
        try
        {
            session = _sessionFactory();
            if (session is null)
            {
                throw new InvalidOperationException("桌面复制会话工厂返回 null。");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var now = NowTicks();
            _rebuildNotBeforeTicks = now + TicksOf(MinRebuildInterval);
            var failures = Interlocked.Increment(ref _rebuildFailureCount);
            var message = $"重建桌面复制会话失败(累计 {failures} 次):{ex.GetType().Name}:{ex.Message}";
            if (now >= _nextRebuildFailureLogTicks)
            {
                _nextRebuildFailureLogTicks = now + TicksOf(TimeoutWarnInterval); // 告警限速:冷却持续期间每 5s 至多一条
                _log.Warn(message);
            }
            else
            {
                _log.Debug(message);
            }

            return null;
        }

        _session = session;
        _sessionProducedFrame = false;
        _rebuildNotBeforeTicks = 0;
        Interlocked.Increment(ref _rebuildCount);
        if (session.Width == _reportedWidth && session.Height == _reportedHeight)
        {
            _log.Info("桌面复制会话已重建(尺寸未变)");
            return session;
        }

        _reportedWidth = session.Width;
        _reportedHeight = session.Height;
        Interlocked.Exchange(ref _pendingResized, new CaptureResizedEventArgs(session.Width, session.Height));
        _log.Info($"桌面分辨率变化为 {session.Width}x{session.Height},已重建桌面复制与转换器");
        return session;
    }

    private void OnSessionFailure(Exception exception)
    {
        var broken = _session;
        _session = null;
        try
        {
            broken?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Error("释放失效的桌面复制会话时出错", ex);
        }

        // 出过帧的会话失效多半是正常的模式切换,下一次重建立即进行;
        // "建好即失效"连续出现则视为系统性不可用(如锁屏、显示输出中断),进入冷却退避
        _sessionsLostWithoutFrame = _sessionProducedFrame ? 1 : _sessionsLostWithoutFrame + 1;
        _sessionProducedFrame = false;
        if (_sessionsLostWithoutFrame >= LossStreakCooldownThreshold)
        {
            _rebuildNotBeforeTicks = NowTicks() + TicksOf(MinRebuildInterval);
        }

        if (exception is DesktopCaptureException)
        {
            _log.Debug($"桌面复制会话失效,准备重建:{exception.Message}");
        }
        else
        {
            _log.Warn($"桌面复制会话异常,准备重建:{exception.GetType().Name}:{exception.Message}");
        }
    }

    private void DisposeSessionCore()
    {
        var session = _session;
        _session = null;
        session?.Dispose();
    }

    private void RaisePendingResized()
    {
        var pending = Interlocked.Exchange(ref _pendingResized, null);
        if (pending is not null)
        {
            Resized?.Invoke(this, pending);
        }
    }

    private void Abandon(Task<WaitOutcome> task) =>
        _ = task.ContinueWith(
            t =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    t.Result.Frame?.Dispose(); // 调用方已离开:迟到帧就地释放,不泄漏 GPU 纹理
                }
                else
                {
                    _log.Error("被取消的采集等待以异常结束", t.Exception);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private void ObserveLate(Task task, string message) =>
        _ = task.ContinueWith(
            t =>
            {
                if (t.IsFaulted)
                {
                    _log.Error(message, t.Exception);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private bool IsDisposed() => Volatile.Read(ref _disposed) != 0;

    private long NowTicks() => _timeProvider.GetTimestamp();

    private long TicksOf(TimeSpan span) => (long)(span.TotalSeconds * _timeProvider.TimestampFrequency);

    private long AddTicks(long start, TimeSpan span)
    {
        var sum = (double)start + span.TotalSeconds * _timeProvider.TimestampFrequency;
        return sum >= long.MaxValue ? long.MaxValue : (long)sum;
    }

    private TimeSpan ToTimeSpan(long ticks)
    {
        if (ticks <= 0)
        {
            return TimeSpan.Zero;
        }

        var value = (double)ticks / _timeProvider.TimestampFrequency * TimeSpan.TicksPerSecond;
        return value >= TimeSpan.MaxValue.Ticks ? TimeSpan.FromDays(1) : TimeSpan.FromTicks((long)value);
    }

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left < right ? left : right;

    private static void ValidateTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "超时须为非负,或 Timeout.InfiniteTimeSpan。");
        }
    }

    private readonly record struct WaitOutcome(CaptureFrame? Frame, bool Stopped)
    {
        public static readonly WaitOutcome TimedOut = new(null, Stopped: false);
    }

    /// <summary>
    /// 串行专用线程执行器:工作项按入队顺序在采集线程上执行,原生调用的线程亲和由此保证。
    /// 线程意外退出时,排队与后续工作项一律立即失败,调用方不会挂死。
    /// </summary>
    private sealed class CaptureExecutor
    {
        private readonly BlockingCollection<WorkItem> _queue = new();
        private readonly Thread _thread;
        private Exception? _failure;

        public CaptureExecutor(string threadName)
        {
            _thread = new Thread(Loop) { IsBackground = true, Name = threadName };
            _thread.Start();
        }

        public Task<T> Run<T>(Func<T> work)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var item = new WorkItem(
                () =>
                {
                    try
                    {
                        completion.SetResult(work());
                    }
                    catch (Exception ex)
                    {
                        completion.SetException(ex);
                    }
                },
                ex => completion.TrySetException(ex));
            try
            {
                _queue.Add(item);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or ArgumentException)
            {
                completion.SetException(new InvalidOperationException("采集线程已退出,无法执行采集操作。", ex));
            }

            return completion.Task;
        }

        public Task Run(Action work) => Run(() => { work(); return true; });

        public bool Stop(TimeSpan joinTimeout)
        {
            _queue.CompleteAdding(); // 线程排空队列后自然退出
            return _thread.Join(joinTimeout);
        }

        private void Loop()
        {
            try
            {
                foreach (var item in _queue.GetConsumingEnumerable())
                {
                    item.Run();
                }
            }
            catch (Exception ex)
            {
                _failure = ex;
            }
            finally
            {
                _queue.CompleteAdding();
                while (_queue.TryTake(out var pending))
                {
                    pending.Fail(_failure ?? new InvalidOperationException("采集线程已退出。"));
                }
            }
        }

        private readonly record struct WorkItem(Action Run, Action<Exception> Fail);
    }
}
