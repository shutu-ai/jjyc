using System.Runtime.Versioning;
using Qingniao.Core.Capture;
using Vortice.DXGI;

namespace Qingniao.Tests;

/// <summary>
/// <see cref="IDesktopCapture"/> 契约与 <see cref="FakeCaptureSource"/>(M2-T5 Step 1):用可编程的假采集源钉死 T8
/// worker 循环将依赖的语义——超时返回 null 不抛且采集仍可用、帧字段原样透出、Resized 把新尺寸送达订阅方、
/// 调用方取消抛 OperationCanceledException、DisposeAsync 幂等、释放后拒用;另验证帧对象的真实 GPU 纹理生命周期
/// (Dispose 释放纹理、幂等、释放后 <see cref="CaptureFrame.Texture"/> 抛而非访问已失效的 COM 包装器)。
/// 全程不触碰真实桌面:帧纹理来自 WARP 软件渲染设备(见 <see cref="TestGpu"/>)。
/// </summary>
[SupportedOSPlatform("windows")]
public class CaptureFakeTests
{
    // ---------------------------------------------------------------- 接口契约(经 FakeCaptureSource)

    [Fact]
    public async Task WaitFrameAsync_ScriptedFrame_ReturnsFrameWithFieldsIntact()
    {
        var capture = new FakeCaptureSource().EnqueueFrame(2560, 1440, keyframe: true);
        await capture.StartAsync(CancellationToken.None);

        using var frame = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);

        Assert.NotNull(frame);
        Assert.Equal(2560, frame.Width);
        Assert.Equal(1440, frame.Height);
        Assert.True(frame.IsKeyframeCandidate);
        Assert.True(frame.CaptureTimestampTicks > 0);
        Assert.Equal(Format.NV12, frame.Texture.Description.Format); // 真实 NV12 GPU 纹理包装器
        Assert.Equal([TimeSpan.FromMilliseconds(100)], capture.RequestedTimeouts); // 调用方给的超时原样下传
    }

    [Fact]
    public async Task WaitFrameAsync_ScriptedTimeout_ReturnsNullWithoutThrowing_AndCaptureStaysUsable()
    {
        var capture = new FakeCaptureSource().EnqueueTimeout().EnqueueFrame();
        await capture.StartAsync(CancellationToken.None);

        var timedOut = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
        using var next = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);

        Assert.Null(timedOut); // 超时 = null,不是异常
        Assert.NotNull(next);  // 超时后会话不失效,后续帧照常到达
    }

    [Fact]
    public async Task WaitFrameAsync_ExhaustedScript_DefaultsToTimeout_NotThrow()
    {
        var capture = new FakeCaptureSource().EnqueueFrame();
        await capture.StartAsync(CancellationToken.None);
        var first = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(10), CancellationToken.None);
        first?.Dispose();

        var second = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(10), CancellationToken.None);

        Assert.Null(second);
    }

    [Fact]
    public async Task WaitFrameAsync_BeforeStart_ThrowsInvalidOperation()
    {
        var capture = new FakeCaptureSource();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => capture.WaitFrameAsync(TimeSpan.FromMilliseconds(10), CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task WaitFrameAsync_AfterDispose_ThrowsObjectDisposed()
    {
        var capture = new FakeCaptureSource();
        await capture.StartAsync(CancellationToken.None);
        await capture.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => capture.WaitFrameAsync(TimeSpan.FromMilliseconds(10), CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task WaitFrameAsync_CallerCancellation_ThrowsOperationCanceled()
    {
        var capture = new FakeCaptureSource().EnqueuePendingUntilCanceled();
        await capture.StartAsync(CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => capture.WaitFrameAsync(TimeSpan.FromSeconds(10), cts.Token).AsTask());
    }

    [Fact]
    public async Task Resized_RaisedBySource_DeliversNewSizeToSubscriber()
    {
        var capture = new FakeCaptureSource();
        var raised = new TaskCompletionSource<CaptureResizedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.Resized += (_, args) => raised.TrySetResult(args);

        capture.RaiseResized(3840, 2160);

        var args = await NoiseTestSupport.Within(raised.Task);
        Assert.Equal(3840, args.Width);
        Assert.Equal(2160, args.Height);
    }

    [Fact]
    public async Task DisposeAsync_CalledTwice_IsIdempotent()
    {
        var capture = new FakeCaptureSource();
        await capture.StartAsync(CancellationToken.None);

        await capture.DisposeAsync();
        await capture.DisposeAsync(); // 第二次必须是无害空操作

        Assert.Equal(1, capture.DisposeCount);
    }

    [Fact]
    public async Task DisposeAsync_WithoutStart_Succeeds()
    {
        var capture = new FakeCaptureSource();

        await capture.DisposeAsync();

        Assert.Equal(1, capture.DisposeCount);
    }

    // ---------------------------------------------------------------- T8 worker 消费循环语义

    /// <summary>
    /// T8 的 HelperSessionWorker 将采用的循环原型:取帧 → null 则重试 → 拿到帧处理后释放;
    /// 分辨率事件在循环进行中到达。断言帧按序到达、超时不打断循环、时间戳单调、Resized 恰达一次。
    /// </summary>
    [Fact]
    public async Task ConsumerLoop_OverScriptedSequence_ReceivesFramesInOrder_SurvivesTimeout_SeesResize()
    {
        var capture = new FakeCaptureSource()
            .EnqueueFrame(1920, 1080, keyframe: true)
            .EnqueueTimeout()
            .EnqueueFrame()
            .EnqueueFrame();
        await capture.StartAsync(CancellationToken.None);
        var resizes = new List<CaptureResizedEventArgs>();
        capture.Resized += (_, args) => resizes.Add(args);
        var received = new List<(int Width, long Ticks)>();
        var timeouts = 0;
        var iterations = 0;

        while (received.Count < 3 && iterations < 10)
        {
            iterations++;
            var frame = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
            if (frame is null)
            {
                timeouts++;
                continue;
            }

            using (frame)
            {
                received.Add((frame.Width, frame.CaptureTimestampTicks));
            }

            if (received.Count == 2)
            {
                capture.RaiseResized(2560, 1440);
            }
        }

        Assert.Equal(3, received.Count);
        Assert.Equal(1, timeouts);
        Assert.Equal(1920, received[0].Width);
        Assert.True(received[0].Ticks < received[1].Ticks && received[1].Ticks < received[2].Ticks); // 时间戳单调递增
        var resize = Assert.Single(resizes);
        Assert.Equal((2560, 1440), (resize.Width, resize.Height));
    }

    // ---------------------------------------------------------------- CaptureFrame(GPU 纹理生命周期)

    [Fact]
    public void CaptureFrame_Dispose_ReleasesTexture_AndIsIdempotent()
    {
        var frame = TestFrames.Create();
        Assert.False(frame.IsDisposed);

        frame.Dispose();

        Assert.True(frame.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => frame.Texture); // 不把已失效的 COM 包装器交给调用方
        frame.Dispose(); // 幂等
    }

    [Fact]
    public void CaptureFrame_CarriesRealNv12GpuTexture_WithDeviceReachableForSameDeviceConsumers()
    {
        using var frame = TestFrames.Create(320, 240, captureTimestampTicks: 12345, isKeyframeCandidate: true);

        var description = frame.Texture.Description;
        Assert.Equal(Format.NV12, description.Format);
        using var device = frame.Texture.Device; // T6 编码器取得"帧所属设备"的途径(零拷贝要求同设备)
        Assert.NotEqual(IntPtr.Zero, device.NativePointer);
        Assert.Equal(320, frame.Width);
        Assert.Equal(240, frame.Height);
        Assert.Equal(12345, frame.CaptureTimestampTicks);
        Assert.True(frame.IsKeyframeCandidate);
    }

    [Fact]
    public void CaptureFrame_RejectsNullTexture()
    {
        Assert.Throws<ArgumentNullException>(() => new CaptureFrame(null!, 1920, 1080, 1, false));
    }
}

/// <summary>
/// 可编程的假采集源(<see cref="IDesktopCapture"/>):按脚本顺序返回帧 / 超时 / 阻塞至取消,可随时触发 Resized;
/// 脚本耗尽后默认"超时"(立即返回 null)。帧携带 WARP 上的真实 NV12 纹理,语义与
/// <see cref="DesktopDuplicationCapture"/> 一致:未启动/已释放时抛异常、超时返回 null 不抛、DisposeAsync 幂等。
/// 供 T5 契约测试与 T8 worker 测试共用。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FakeCaptureSource : IDesktopCapture
{
    private enum StepKind
    {
        Frame,
        Timeout,
        PendingUntilCanceled,
    }

    private readonly record struct Step(StepKind Kind, int Width, int Height, bool Keyframe);

    private static readonly Step TimeoutStep = new(StepKind.Timeout, 0, 0, false);

    private readonly Queue<Step> _script = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<TimeSpan> _requestedTimeouts = new();
    private long _nextTicks = 1_000;
    private int _started;
    private int _disposed;

    public event EventHandler<CaptureResizedEventArgs>? Resized;

    /// <summary>StartAsync 实际执行的次数(重复调用只计一次)。</summary>
    public int StartCount { get; private set; }

    /// <summary>实际执行的释放次数(重复调用只计一次)。</summary>
    public int DisposeCount { get; private set; }

    /// <summary>已交付的帧数(每次调用内部递增,供 T8 测试断言全链路计数)。</summary>
    public int ProducedFrameCount { get; private set; }

    /// <summary>WaitFrameAsync 收到的超时值(按调用顺序)。</summary>
    public IReadOnlyList<TimeSpan> RequestedTimeouts
    {
        get
        {
            lock (_requestedTimeouts)
            {
                return _requestedTimeouts.ToArray();
            }
        }
    }

    /// <summary>脚本追加:下一次等待返回一帧(可选标记关键帧候选)。</summary>
    public FakeCaptureSource EnqueueFrame(int width = 1920, int height = 1080, bool keyframe = false)
    {
        _script.Enqueue(new Step(StepKind.Frame, width, height, keyframe));
        return this;
    }

    /// <summary>脚本追加:下一次等待立即返回 null(模拟超时,不实际等待)。</summary>
    public FakeCaptureSource EnqueueTimeout()
    {
        _script.Enqueue(TimeoutStep);
        return this;
    }

    /// <summary>脚本追加:下一次等待一直挂起直到调用方取消。</summary>
    public FakeCaptureSource EnqueuePendingUntilCanceled()
    {
        _script.Enqueue(new Step(StepKind.PendingUntilCanceled, 0, 0, false));
        return this;
    }

    /// <summary>触发 <see cref="Resized"/>(调用线程上同步派发)。</summary>
    public void RaiseResized(int width, int height) => Resized?.Invoke(this, new CaptureResizedEventArgs(width, height));

    public Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            StartCount++;
        }

        return Task.CompletedTask;
    }

    public async ValueTask<CaptureFrame?> WaitFrameAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (Volatile.Read(ref _started) == 0)
        {
            throw new InvalidOperationException("采集尚未启动:请先调用 StartAsync。");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            RecordTimeout(timeout); // 调用方给定的超时原样记录(无论本步是否出帧)
            var step = _script.Count > 0 ? _script.Dequeue() : TimeoutStep;
            if (step.Kind == StepKind.Frame)
            {
                var frame = TestFrames.Create(step.Width, step.Height, Interlocked.Increment(ref _nextTicks), step.Keyframe);
                ProducedFrameCount++;
                return frame;
            }

            if (step.Kind == StepKind.PendingUntilCanceled)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return null; // 超时:返回 null,不抛
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            DisposeCount++;
        }

        return ValueTask.CompletedTask;
    }

    private void RecordTimeout(TimeSpan timeout)
    {
        lock (_requestedTimeouts)
        {
            _requestedTimeouts.Add(timeout);
        }
    }
}
