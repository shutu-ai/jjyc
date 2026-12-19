// 采集测试的共用夹具(M2-T5):WARP 软件渲染设备上的真实 NV12 测试纹理、记录型日志、可控时钟、
// 假桌面复制会话、视频处理器能力探测与按需跳过的测试特性。除显式需要视频处理器的测试外都不依赖
// 硬件 GPU,全部不触碰桌面;被 CaptureFakeTests、DesktopDuplicationCaptureTests、BgraToNv12ConverterTests
// 与 CaptureLiveTests 共用。
using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Qingniao.Core.Capture;
using Qingniao.Core.Logging;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.DXGI;
using DxgiResultCode = Vortice.DXGI.ResultCode;
using Vortice.Direct3D11;

namespace Qingniao.Tests;

/// <summary>
/// 测试用 WARP(Microsoft Basic Render Driver,纯软件渲染)D3D11 设备上的真实 NV12 纹理:不依赖硬件 GPU、
/// 不触碰桌面,让假采集源产出的帧携带可释放、可查询描述的真实 GPU 纹理包装器。WARP 不提供视频设备
/// (实测 <c>ID3D11VideoDevice</c> → E_NOINTERFACE),故只用于纹理生命周期,不做 BGRA→NV12 转换。
/// 设备按进程惰性创建一次,随测试进程退出回收;产出的每张纹理由使用方(帧)负责释放。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class TestGpu
{
    private const int TextureWidth = 16;
    private const int TextureHeight = 16;

    private static readonly Lazy<ID3D11Device> LazyDevice = new(CreateDevice, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>新建一张 16×16 NV12 GPU 纹理(调用方负责 Dispose;绑定标志与生产转换器一致)。</summary>
    public static ID3D11Texture2D CreateNv12Texture() => LazyDevice.Value.CreateTexture2D(new Texture2DDescription(
        Format.NV12,
        TextureWidth,
        TextureHeight,
        1,
        1,
        BindFlags.RenderTarget | BindFlags.VideoEncoder,
        ResourceUsage.Default,
        CpuAccessFlags.None,
        1,
        0,
        ResourceOptionFlags.None));

    private static ID3D11Device CreateDevice()
    {
        var result = D3D11.D3D11CreateDevice(
            IntPtr.Zero,
            DriverType.Warp,
            DeviceCreationFlags.None,
            new[] { FeatureLevel.Level_11_0 },
            out ID3D11Device? device,
            out ID3D11DeviceContext? context);
        result.CheckError();
        context?.Dispose(); // 立即归还创建时返回的上下文引用(后续只借用 device.ImmediateContext)
        return device!;
    }
}

/// <summary>测试帧工厂:元数据取入参,纹理为 WARP 上的真实 NV12 小纹理。</summary>
[SupportedOSPlatform("windows")]
internal static class TestFrames
{
    public static CaptureFrame Create(
        int width = 1920,
        int height = 1080,
        long captureTimestampTicks = 0,
        bool isKeyframeCandidate = false) =>
        new(TestGpu.CreateNv12Texture(), width, height, captureTimestampTicks, isKeyframeCandidate);
}

/// <summary>记录型日志:线程安全地收集 Warn / Error 行并计数,供断言"超时路径安静、无 Error"。</summary>
internal sealed class RecordingLog : ILog
{
    private readonly ConcurrentQueue<string> _warnings = new();
    private readonly ConcurrentQueue<string> _errors = new();

    public IReadOnlyList<string> Warnings => _warnings.ToArray();

    public IReadOnlyList<string> Errors => _errors.ToArray();

    public int WarnCount => _warnings.Count;

    public int ErrorCount => _errors.Count;

    public int InfoCount => _infoCount;

    public int DebugCount => _debugCount;

    private int _infoCount;
    private int _debugCount;

    public void Debug(string message) => Interlocked.Increment(ref _debugCount);

    public void Info(string message) => Interlocked.Increment(ref _infoCount);

    public void Warn(string message) => _warnings.Enqueue(message);

    public void Error(string message, Exception? exception = null) => _errors.Enqueue(exception is null ? message : $"{message}: {exception}");
}

/// <summary>可控时钟:刻度频率 10 MHz(与 Windows Stopwatch 同量级),测试可显式推进。</summary>
internal sealed class FakeClock : TimeProvider
{
    public const long TicksPerSecond = 10_000_000;

    private long _now;

    public override long TimestampFrequency => TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _now);

    public long Now => Interlocked.Read(ref _now);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _now, (long)(by.TotalSeconds * TicksPerSecond));
}

/// <summary>
/// 假桌面复制会话(<see cref="IDuplicationSession"/>):按脚本出帧 / 超时 / 抛失效异常 / 阻塞直到放行,
/// 并记录每次 Acquire 请求的切片时长、在途并发峰值与释放次数。超时行为可配:假时钟下推进时钟
/// (确定性,脚本可按时长编排,不依赖切片个数),真实时钟下按切片休眠(验证切片有界)。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FakeDuplicationSession : IDuplicationSession
{
    private enum StepKind
    {
        Frame,
        TimeoutOnce,
        TimedOutUntil,
        Lose,
        BlockThenFrame,
    }

    private readonly record struct Step(StepKind Kind, bool Keyframe, Exception? Exception, ManualResetEventSlim? Release, long UntilTicks);

    private static readonly Step TimeoutOnceStep = new(StepKind.TimeoutOnce, false, null, null, 0);

    private readonly ConcurrentQueue<Step> _script = new();
    private readonly Action<TimeSpan> _onTimeout;
    private readonly Func<long> _now;
    private readonly long _ticksPerSecond;
    private int _inside;

    public FakeDuplicationSession(FakeClock clock, int width, int height)
        : this(width, height, timeout => clock.Advance(timeout), () => clock.Now, FakeClock.TicksPerSecond)
    {
    }

    public FakeDuplicationSession(TimeProvider realClock, int width, int height)
        : this(width, height, timeout => Thread.Sleep(timeout), () => realClock.GetTimestamp(), realClock.TimestampFrequency)
    {
    }

    private FakeDuplicationSession(int width, int height, Action<TimeSpan> onTimeout, Func<long> now, long ticksPerSecond)
    {
        Width = width;
        Height = height;
        _onTimeout = onTimeout;
        _now = now;
        _ticksPerSecond = ticksPerSecond;
    }

    public int Width { get; }

    public int Height { get; }

    public int DisposeCount { get; private set; }

    public int ConcurrentPeak { get; private set; }

    public ConcurrentQueue<TimeSpan> Slices { get; } = new();

    public TaskCompletionSource FirstAcquireStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>阻塞步骤放行时创建的帧(供断言迟到帧是否被释放)。</summary>
    public CaptureFrame? CreatedFrame { get; private set; }

    public FakeDuplicationSession ThenFrame(bool keyframe = false)
    {
        _script.Enqueue(new Step(StepKind.Frame, keyframe, null, null, 0));
        return this;
    }

    /// <summary>下一次 Acquire 立即超时(单次)。</summary>
    public FakeDuplicationSession ThenTimeout()
    {
        _script.Enqueue(TimeoutOnceStep);
        return this;
    }

    /// <summary>自此刻起在 <paramref name="duration"/> 内持续超时,时限到达后进入下一步(须配合假时钟)。</summary>
    public FakeDuplicationSession TimedOutFor(TimeSpan duration)
    {
        var until = _now() + (long)(duration.TotalSeconds * _ticksPerSecond);
        _script.Enqueue(new Step(StepKind.TimedOutUntil, false, null, null, until));
        return this;
    }

    public FakeDuplicationSession ThenLose(Exception exception)
    {
        _script.Enqueue(new Step(StepKind.Lose, false, exception, null, 0));
        return this;
    }

    /// <summary>阻塞直到 <paramref name="release"/> 放行后返回一帧(忽略切片上限,模拟不可中断的原生等待)。</summary>
    public FakeDuplicationSession ThenBlockUntil(ManualResetEventSlim release)
    {
        _script.Enqueue(new Step(StepKind.BlockThenFrame, false, null, release, 0));
        return this;
    }

    public CaptureFrame? AcquireFrame(TimeSpan timeout)
    {
        FirstAcquireStarted.TrySetResult();
        var inside = Interlocked.Increment(ref _inside);
        if (inside > ConcurrentPeak)
        {
            ConcurrentPeak = inside;
        }

        Slices.Enqueue(timeout);
        try
        {
            while (true)
            {
                // 时限型超时步骤:未到时限则一直超时(步骤保留),不依赖切片个数
                if (_script.TryPeek(out var pending) && pending.Kind == StepKind.TimedOutUntil && _now() < pending.UntilTicks)
                {
                    _onTimeout(timeout);
                    return null;
                }

                // 脚本耗尽后默认"超时"
                if (!_script.TryDequeue(out var step))
                {
                    step = TimeoutOnceStep;
                }

                if (step.Kind == StepKind.TimedOutUntil)
                {
                    continue; // 时限已到:进入下一步
                }

                switch (step.Kind)
                {
                    case StepKind.Frame:
                        return NewFrame(step.Keyframe);
                    case StepKind.TimeoutOnce:
                        _onTimeout(timeout);
                        return null;
                    case StepKind.Lose:
                        throw step.Exception!;
                    case StepKind.BlockThenFrame:
                        step.Release!.Wait();
                        CreatedFrame = NewFrame(keyframe: false);
                        return CreatedFrame;
                    default:
                        throw new InvalidOperationException("未知步骤");
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _inside);
        }
    }

    public void Dispose() => DisposeCount++;

    private CaptureFrame NewFrame(bool keyframe) => TestFrames.Create(Width, Height, _now(), keyframe);
}

/// <summary>
/// 本机是否有可用的视频处理器(<see cref="ID3D11VideoDevice"/>)。WARP 等软件渲染器不实现视频接口
/// (本机实测 <c>ID3D11VideoDevice</c> → E_NOINTERFACE,带 VideoSupport 的 WARP 设备创建报
/// DXGI_ERROR_UNSUPPORTED),因此视频转换类测试只能在硬件显示适配器上运行;没有时按原因跳过,提交门保持全绿。
/// 探测结果进程内缓存;只在存在非软件适配器时才真正创建设备。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class VideoProcessorCapability
{
    private static readonly Lazy<string?> LazyUnavailableReason = new(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>null 表示可用;否则为不可用的原因文本(同时用作测试的跳过原因)。</summary>
    public static string? UnavailableReason => LazyUnavailableReason.Value;

    private static string? Probe()
    {
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint index = 0; ; index++)
            {
                var result = factory.EnumAdapters1(index, out IDXGIAdapter1? adapter);
                if (result == DxgiResultCode.NotFound)
                {
                    return "本机没有硬件显示适配器(仅软件渲染),D3D11 视频处理器不可用";
                }

                if (result.Failure)
                {
                    return $"枚举显示适配器失败:{result.ApiCode},D3D11 视频处理器不可用";
                }

                using (adapter)
                {
                    if (adapter!.Description1.Flags.HasFlag(AdapterFlags.Software))
                    {
                        continue;
                    }

                    var created = D3D11.D3D11CreateDevice(
                        adapter,
                        DriverType.Unknown,
                        DesktopDuplicationSession.DeviceFlags,
                        [FeatureLevel.Level_11_0],
                        out ID3D11Device? device,
                        out ID3D11DeviceContext? immediateContext);
                    immediateContext?.Dispose();
                    if (created.Failure || device is null)
                    {
                        return $"在 {adapter.Description1.Description} 上创建 D3D11 设备失败:{created.ApiCode}";
                    }

                    using (device)
                    using (var videoDevice = device.QueryInterfaceOrNull<ID3D11VideoDevice>())
                    {
                        return videoDevice is null
                            ? $"{adapter.Description1.Description} 的 D3D11 设备不提供 ID3D11VideoDevice"
                            : null;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "探测 D3D11 视频处理器失败:" + ex.Message;
        }
    }
}

/// <summary>
/// 需要真实视频处理器的测试:本机没有时在发现期即以可见原因跳过(而不是失败或空过),有硬件时照常运行。
/// 仅用于合成纹理、不触碰桌面的转换测试。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class VideoProcessorFactAttribute : FactAttribute
{
    public VideoProcessorFactAttribute()
    {
        var reason = VideoProcessorCapability.UnavailableReason;
        if (reason is not null)
        {
            Skip = reason;
        }
    }
}

