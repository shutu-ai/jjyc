using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.Versioning;
using Qingniao.Core.Capture;
using Qingniao.Core.Encode;
using Qingniao.Core.Input;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;
using Qingniao.SessionHelper;
using Xunit.Sdk;

namespace Qingniao.Tests;

/// <summary>M2-T8 worker 测试共用的时间上限:真实管道 + 后台循环的异步到达,一律带上限等待。</summary>
internal static class WorkerTestSupport
{
    public static readonly TimeSpan Short = TimeSpan.FromSeconds(15);
}

/// <summary>
/// 测试侧的「假服务」(M2-T8):一条<b>真实</b>命名管道的服务端——内核的缓冲、断开与 EOF 语义都是真的,
/// 只由测试按 T7 §5 的线上形状说话(收 HelperReady、发 SessionStart / InputBatch / SessionEnded、读上行帧)。
/// <para>缓冲取与 T7 生产服务端相同的显式建议值(入 256 KiB / 出 64 KiB)。实测(2026-12-20 探针):默认(0)缓冲下
/// 客户端的首个写入就会阻塞到对端读取为止,显式值让背压类用例有确定的容量可依。</para>
/// <para>收尾与 T7 的 <c>HelperConnection</c> 同式:先 <c>Disconnect</c> 再释放——实测服务端先关端会丢弃
/// 客户端尚未读走的缓冲数据,所以正常关停一律先写 SessionEnded 再关。</para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FakeServicePipe : IAsyncDisposable
{
    private const int InBufferBytes = 256 * 1024;

    private const int OutBufferBytes = 64 * 1024;

    private readonly NamedPipeServerStream _pipe;

    private readonly HelperPipeCodec _codec;

    private readonly Task _listening;

    private FakeServicePipe(NamedPipeServerStream pipe, string pipeName)
    {
        _pipe = pipe;
        _codec = new HelperPipeCodec(pipe);
        PipeName = pipeName;
        _listening = pipe.WaitForConnectionAsync();
    }

    /// <summary>管道名(不含 <c>\\.\pipe\</c> 前缀);每次唯一,测试类并行互不干扰。</summary>
    public string PipeName { get; }

    /// <summary>创建并开始监听(助手随后连入)。</summary>
    public static FakeServicePipe Create()
    {
        var pipeName = "qingniao-helper-test-" + Guid.NewGuid().ToString("N")[..12];
        var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: InBufferBytes,
            outBufferSize: OutBufferBytes);
        return new FakeServicePipe(pipe, pipeName);
    }

    /// <summary>等助手连上(带上限)。</summary>
    public Task AwaitConnectionAsync() => _listening.WaitAsync(WorkerTestSupport.Short);

    /// <summary>直接读一条上行消息(与 <see cref="UplinkRecorder"/> 互斥:管道读侧只能有一个读者)。</summary>
    public Task<HelperPipeMessage> ReadRawAsync(CancellationToken cancellationToken) => _codec.ReadAsync(cancellationToken);

    public Task WriteControlAsync(HelperControlMessage message, CancellationToken cancellationToken) =>
        _codec.WriteControlAsync(message, cancellationToken);

    /// <summary>绕过编解码器直接写管道(制造协议违例)。</summary>
    public Task WriteRawAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken) =>
        _pipe.WriteAsync(bytes, cancellationToken).AsTask();

    /// <summary>按 T7 服务的真实路径下发一个输入批次:查看端输入信封 → 强制 type=InputBatch 的管道控制行。</summary>
    public Task SendInputBatchAsync(ushort seq, long tick, params InputEvent[] events) =>
        WriteControlAsync(HelperControlMessage.FromInputEnvelope(InputBatchEnvelope.Encode(seq, tick, events)), CancellationToken.None);

    /// <summary>协议违例:服务只应下行控制行,这里故意把一帧视频下行给助手。</summary>
    public Task WriteFrameDownAsync(FrameHeader header, byte[] h264Nals) =>
        _codec.WriteFrameAsync(header, h264Nals, CancellationToken.None);

    public Task SendSessionEndedAsync(string reason) =>
        WriteControlAsync(new HelperSessionEnded(reason).ToMessage(), CancellationToken.None);

    /// <summary>不发 SessionEnded 直接关端:助手读到 EOF(服务进程退出 / 崩溃的等价物)。</summary>
    public void Disconnect()
    {
        try
        {
            if (_pipe.IsConnected)
                _pipe.Disconnect();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // 已断开:目标状态一致
        }

        _pipe.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Disconnect();
        Observe(_listening); // 从未有客户端连上时,在途的监听等待以异常收场:不让它成为未被观察的异常
        return ValueTask.CompletedTask;
    }

    private static void Observe(Task task) =>
        _ = task.ContinueWith(
            completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}

/// <summary>
/// 助手上行的唯一读者(M2-T8):持续读管道并把控制行 / 帧按到达顺序排队,读到干净 EOF 时置位 <see cref="Closed"/>;
/// EOF 之外的收场(协议违例、管道故障)记入 <see cref="Failure"/>——上行若把字节流弄乱(如半截帧),这里会留下证据。
/// 测试经它等「第 N 帧到达」「某类型控制行到达」,全是带上限的条件等待。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class UplinkRecorder(FakeServicePipe service) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();

    private Task _loop = Task.CompletedTask;

    private int _started;

    private Exception? _failure;

    public ConcurrentQueue<HelperPipeMessage> Messages { get; } = new();

    /// <summary>读循环结束(助手关端、协议违例或测试收尾)后完成。</summary>
    public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>EOF 之外的读循环收场异常;干净 EOF 为 null。</summary>
    public Exception? Failure
    {
        get => Volatile.Read(ref _failure);
        private set => Volatile.Write(ref _failure, value);
    }

    public bool IsClosed => Closed.Task.IsCompleted;

    /// <summary>启动读循环(此后管道读侧归它独占)。测试要先手工读几条时,读完再启动。</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
            _loop = Task.Run(ReadLoopAsync);
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
                Messages.Enqueue(await service.ReadRawAsync(_stop.Token));
        }
        catch (Exception exception) when (exception is EndOfStreamException or HelperPipeProtocolException or IOException or ObjectDisposedException or FormatException)
        {
            if (exception is not EndOfStreamException)
                Failure = exception;
            Closed.TrySetResult();
        }
        catch (OperationCanceledException)
        {
            // 测试收尾
        }
    }

    public IReadOnlyList<HelperVideoFrame> Frames() => [.. Messages.OfType<HelperVideoFrame>()];

    public IReadOnlyList<HelperControlMessage> Controls() => [.. Messages.OfType<HelperControlLine>().Select(line => line.Message)];

    /// <summary>等第 <paramref name="index"/> 个上行帧(自 0 起)到达并返回之。</summary>
    public Task<HelperVideoFrame> WaitFrameAsync(int index) => WaitUntilAsync(() => Frames().ElementAtOrDefault(index));

    /// <summary>等第一条指定类型的上行控制行。</summary>
    public Task<HelperControlMessage> WaitControlAsync(string type) =>
        WaitUntilAsync(() => Controls().FirstOrDefault(message => message.Type == type));

    /// <summary>等助手关闭管道端(服务读到干净 EOF)。</summary>
    public Task AwaitClosedAsync() => Closed.Task.WaitAsync(WorkerTestSupport.Short);

    private async Task<T> WaitUntilAsync<T>(Func<T?> probe) where T : class
    {
        var deadline = DateTime.UtcNow + WorkerTestSupport.Short;
        while (true)
        {
            if (Failure is { } failure)
                throw new XunitException($"助手上行读循环以异常结束:{failure.GetType().Name}:{failure.Message}");
            if (probe() is { } value)
                return value;
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("等待助手上行消息在时限内未满足。");
            await Task.Delay(10);
        }
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// <see cref="IDesktopCapture"/> 的计数与钩子包装(M2-T8):内层是 T5 的 <see cref="FakeCaptureSource"/>(脚本化出帧),
/// 本层把「worker 实际调用了几次」与可编排的故障 / 阻塞点暴露给测试——既有替身只保证自身幂等,无法证明
/// worker 没有重复释放,所以这里按<b>调用次数</b>计数。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ProbeCapture(FakeCaptureSource inner) : IDesktopCapture
{
    private int _startCalls;

    private int _disposeCalls;

    private int _disposeCompleted;

    /// <summary>非空时 <see cref="StartAsync"/> 抛出(模拟桌面复制不可用)。</summary>
    public Exception? StartFailure { get; set; }

    /// <summary>每次取到帧、交还给 worker 之前的钩子——镜像 T5:Resized 在返回一帧之前于调用线程派发。</summary>
    public Action<CaptureFrame>? AfterFrameReturned { get; set; }

    /// <summary>非空时 <see cref="DisposeAsync"/> 在该闸门放行前不返回(模拟慢资源的收尾)。</summary>
    public ManualResetEventSlim? DisposeGate { get; set; }

    public int StartCalls => Volatile.Read(ref _startCalls);

    /// <summary>DisposeAsync 被调用的次数(每次调用都计,不做幂等折叠)。</summary>
    public int DisposeCalls => Volatile.Read(ref _disposeCalls);

    /// <summary>DisposeAsync 实际走完的次数。</summary>
    public int DisposeCompleted => Volatile.Read(ref _disposeCompleted);

    /// <summary>最近一次交还给 worker 的帧(供断言「不进编码器的帧被就地释放」)。</summary>
    public CaptureFrame? LastFrame { get; private set; }

    public event EventHandler<CaptureResizedEventArgs>? Resized
    {
        add => inner.Resized += value;
        remove => inner.Resized -= value;
    }

    public void RaiseResized(int width, int height) => inner.RaiseResized(width, height);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _startCalls);
        if (StartFailure is { } failure)
            throw failure;
        await inner.StartAsync(cancellationToken);
    }

    public async ValueTask<CaptureFrame?> WaitFrameAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var frame = await inner.WaitFrameAsync(timeout, cancellationToken);
        if (frame is not null)
        {
            LastFrame = frame;
            AfterFrameReturned?.Invoke(frame);
        }

        return frame;
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCalls);
        DisposeGate?.Wait();
        await inner.DisposeAsync();
        Interlocked.Increment(ref _disposeCompleted);
    }
}

/// <summary>
/// <see cref="IVideoEncoder"/> 的计数与钩子包装(M2-T8):内层是 T6 的 <see cref="FakeEncoder"/>,本层提供可编排的
/// 配置失败、配置期阻塞与输出放大(背压用例),并按调用次数计 DisposeAsync。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ProbeEncoder : IVideoEncoder
{
    private readonly FakeEncoder _inner;

    private int _configureCalls;

    private int _disposeCalls;

    public ProbeEncoder(FakeEncoder inner) => _inner = inner;

    public FakeEncoder Inner => _inner;

    /// <summary>非空时 <see cref="ConfigureAsync"/> 抛出(模拟没有可用的编码器)。</summary>
    public Exception? ConfigureFailure { get; set; }

    /// <summary>非空时 <see cref="ConfigureAsync"/> 等它放行后才返回(模拟首帧绑定期间)。</summary>
    public TaskCompletionSource? ConfigureGate { get; set; }

    /// <summary>大于 0 时把每个输出的 H.264 载荷替换成该字节数的确定性图案(随输入帧序号变化)。</summary>
    public int OutputBytes { get; set; }

    public int ConfigureCalls => Volatile.Read(ref _configureCalls);

    /// <summary>DisposeAsync 被调用的次数(每次调用都计,不做幂等折叠)。</summary>
    public int DisposeCalls => Volatile.Read(ref _disposeCalls);

    public async Task ConfigureAsync(EncodeConfig config, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _configureCalls);
        if (ConfigureFailure is { } failure)
            throw failure;
        if (ConfigureGate is { } gate)
            await gate.Task.WaitAsync(cancellationToken);
        await _inner.ConfigureAsync(config, cancellationToken);
    }

    public async ValueTask<EncodedFrame?> EncodeAsync(CaptureFrame frame, CancellationToken cancellationToken)
    {
        var output = await _inner.EncodeAsync(frame, cancellationToken);
        return output is null || OutputBytes <= 0 ? output : output with { Data = Pattern(_inner.InputCount - 1, OutputBytes) };
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCalls);
        await _inner.DisposeAsync();
    }

    /// <summary>背压用例的确定性载荷(测试用同一公式重算,核对帧内容逐字节完整)。</summary>
    public static byte[] Pattern(int frameIndex, int size)
    {
        var data = new byte[size];
        for (var index = 0; index < size; index++)
            data[index] = (byte)(index * 31 + frameIndex * 7);
        return data;
    }
}

/// <summary>记录型注入器:按批记录收到的全部事件与调用次数;可脚本化注入失败。</summary>
[SupportedOSPlatform("windows")]
internal sealed class RecordingInjector : IInputInjector
{
    private readonly ConcurrentQueue<InputEvent[]> _batches = new();

    private int _callCount;

    /// <summary>收到的各批次(按到达序),每批内部保持事件顺序。</summary>
    public IReadOnlyList<IReadOnlyList<InputEvent>> Batches => [.. _batches.ToArray().Select(batch => (IReadOnlyList<InputEvent>)batch)];

    /// <summary>非空时 <see cref="Inject"/> 抛出(模拟 SendInput 被拒)。</summary>
    public Exception? Failure { get; set; }

    public int CallCount => Volatile.Read(ref _callCount);

    public void Inject(ReadOnlySpan<InputEvent> events)
    {
        Interlocked.Increment(ref _callCount);
        if (Failure is { } failure)
            throw failure;
        _batches.Enqueue(events.ToArray());
    }
}

/// <summary>装配一台 worker 所用的全部替身(测试在启动前编排)。</summary>
[SupportedOSPlatform("windows")]
internal sealed class WorkerParts
{
    public FakeCaptureSource Source { get; } = new();

    public ProbeCapture Capture { get; }

    /// <summary>编码器可在启动前替换(如带脚本化异常 / 丢帧的 <see cref="FakeEncoder"/>)。</summary>
    public ProbeEncoder Encoder { get; set; } = new(new FakeEncoder());

    public RecordingInjector Injector { get; } = new();

    public RecordingLog Log { get; } = new();

    public WorkerParts() => Capture = new ProbeCapture(Source);
}

/// <summary>
/// 把被测 <see cref="HelperSessionWorker"/> 接到「假服务」的真实管道上并启动(M2-T8):管道服务端 → <see cref="HelperChannel"/>
/// → worker,随后按 T7 §5 完成握手(等 HelperReady、发 SessionStart),上行由 <see cref="UplinkRecorder"/> 持续读取。
/// 默认参数即一台「会话进行中」的 worker,测试只管驱动采集脚本与下行消息。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WorkerHarness : IAsyncDisposable
{
    private readonly FakeServicePipe _service;

    private readonly UplinkRecorder _uplink;

    private readonly HelperSessionWorker _worker;

    private readonly CancellationTokenSource _stop;

    private bool _disposed;

    private WorkerHarness(FakeServicePipe service, UplinkRecorder uplink, HelperSessionWorker worker, CancellationTokenSource stop, WorkerParts parts)
    {
        _service = service;
        _uplink = uplink;
        _worker = worker;
        _stop = stop;
        Parts = parts;
    }

    /// <summary>默认的 SessionStart:桌面原生尺寸(0 × 0)、30 fps、8 Mbps。</summary>
    public static HelperSessionStart DefaultStart { get; } = new("0f1e2d3c4b5a6978", HelperSessionStart.NativeSize, HelperSessionStart.NativeSize, 30, 8000);

    public WorkerParts Parts { get; }

    public FakeServicePipe Service => _service;

    /// <summary>被测 worker(供 DisposeAsync / 重复调用类用例直接触碰)。</summary>
    public HelperSessionWorker Worker => _worker;

    public HelperChannel Channel { get; private init; } = null!;

    public UplinkRecorder Uplink => _uplink;

    /// <summary>worker 的运行任务(会话结束并释放全部资源后完成)。异常原样透给测试。</summary>
    public Task<HelperSessionResult> Run { get; private set; } = null!;

    /// <param name="configure">启动前编排替身(出帧脚本、故障注入)。</param>
    /// <param name="start">握手时下发的 SessionStart;null 取 <see cref="DefaultStart"/>。</param>
    /// <param name="handshake">false = 只连管道、不自动下发 SessionStart(由测试自己控制首条下行消息)。</param>
    /// <param name="readUplink">false = 不自动开始读上行(背压类用例:先让助手的写入堵住,再开始读)。</param>
    public static async Task<WorkerHarness> StartAsync(
        Action<WorkerParts>? configure = null,
        HelperSessionStart? start = null,
        bool handshake = true,
        bool readUplink = true)
    {
        var parts = new WorkerParts();
        configure?.Invoke(parts);
        var service = FakeServicePipe.Create();
        var channel = new HelperChannel(service.PipeName);
        var worker = new HelperSessionWorker(channel, parts.Capture, parts.Encoder, parts.Injector, parts.Log);
        var harness = new WorkerHarness(service, new UplinkRecorder(service), worker, new CancellationTokenSource(), parts)
        {
            Channel = channel,
        };
        try
        {
            harness.Run = worker.RunAsync(harness._stop.Token);
            await service.AwaitConnectionAsync();
            if (readUplink)
            {
                harness.Uplink.Start();
                await harness.Uplink.WaitControlAsync(HelperMessageTypes.HelperReady); // 首条消息必为 HelperReady
            }

            if (handshake)
                await service.WriteControlAsync((start ?? DefaultStart).ToMessage(), CancellationToken.None);
            return harness;
        }
        catch
        {
            await harness.DisposeAsync(); // 启动中途失败:不留管道与在途的 worker
            throw;
        }
    }

    /// <summary>轮询直到条件成立(负空间 / 异步到达的等待统一走这里,带上限)。</summary>
    public async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + WorkerTestSupport.Short;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("等待条件在时限内未满足。");
            await Task.Delay(10);
        }
    }

    /// <summary>取消交给 worker 的令牌(宿主停止 / Ctrl+C 的等价物):worker 应报告 shutdown 并优雅收尾。</summary>
    public void CancelRun() => _stop.Cancel();

    /// <summary>
    /// 收尾:先关服务端管道(仍在会话中的 worker 随即读到 EOF 而自行收尾),等它结束,再兜底释放 worker 与读循环。幂等。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await _service.DisposeAsync();
        try
        {
            await Run.WaitAsync(WorkerTestSupport.Short);
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException or IOException or ObjectDisposedException or HelperPipeProtocolException)
        {
            // 被取消、读循环随管道关闭而收场,或 worker 卡住(测试自身会以超时失败):这里只负责不留残余
        }

        await _worker.DisposeAsync();
        await _uplink.DisposeAsync();
        _stop.Cancel();
    }
}
