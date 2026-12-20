using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Qingniao.Core.Encode;
using Qingniao.Core.Logging;
using SharpGen.Runtime;
using Vortice.DXGI;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace Qingniao.ViewerCore.Decode;

/// <summary>
/// Media Foundation H.264 解码器(M2-T9):激活 in-box <c>Microsoft H264 Video Decoder MFT</c>(经 MFTEnumEx 按 CLSID 认领),
/// 软 / 硬自动——解码不需要像编码那样探查:设备有视频能力(<see cref="ID3D11VideoDevice"/>)就送出 D3D 设备管理器,MFT 据此走
/// DXVA 硬解并输出解码器表面上的 DXGI 纹理(零拷贝);设备没有视频能力(如 WARP)则不送,MFT 走软件解码,输出系统内存 NV12,
/// 本类把它上传成设备上的独立 NV12 纹理。<b>输出形态以 MFT 的输出流信息为准</b>(是否自备样本,
/// <see cref="UsesHardwareDecode"/>),不以"是否送出了设备管理器"为准:送出而被拒时按软件输出路径处理,诊断不宣称硬解。
/// <para><b>流式输入</b>(Step 3):逐帧 <c>ProcessInput</c>(SPS / PPS 在关键帧处带内,T6 已在两种编码器上实证,无需带外的序列头);
/// 每次输入后把全部输出取尽(输出聚合):第一个输出随本次调用返回,多出的留给后续调用;一次输入带来多个输出时,新到的帧先进积压队列
/// (攒帧,有界),按码流顺序继续喂。解码器内部另有线程处理输入,输出偶尔比输入晚约 1 ms 就绪——取输出时短暂重试,不让画面等到下一帧。首帧后 MFT 报 <c>MF_E_TRANSFORM_STREAM_CHANGE</c>:重新协商输出类型,从中读出画面尺寸
/// (显示光圈,裁掉宏块对齐的补边)后立即再取。</para>
/// <para><b>COM 生命周期</b>(每个包装器恰好释放一次;绑定层不经终结器释放,漏释放即永久泄漏):
/// <list type="number">
/// <item>取得:枚举句柄 IMFActivate(独占引用,数组内存随即释放)→ IMFTransform(ActivateObject,归枚举句柄的 ShutdownObject 关闭)→
/// IMFDXGIDeviceManager(仅硬解;借用调用方的设备,不持有设备引用)。取属性存储 / 可用类型 / 当前类型的包装器都是独占引用,用毕即释放。</item>
/// <item>逐帧:输入样本(含内存缓冲,提交后即释放)→ 输出样本(读完即释放;软解时是自建样本,硬解时是 MFT 自备的样本)→
/// 输出缓冲(随样本释放)→ 硬解帧纹理:从样本的 IMFDXGIBuffer 取独占引用,交给 <see cref="DecodedFrame"/>,由调用方释放;
/// 软解帧纹理:本类新建,交给 <see cref="DecodedFrame"/>。ProcessOutput 附带的事件集合逐元素释放。</item>
/// <item>释放(<see cref="DisposeAsync"/>,构造中途失败同一路径):IMFActivate::ShutdownObject → 变换 → 设备管理器 → 枚举句柄;
/// 仍在输出队列里的帧随队列释放。每步单独捕获,单个失败记日志后继续。</item>
/// </list></para>
/// <para><b>时间戳</b>:输入样本的带内时间是按帧率生成的连续序列(供 MFT 关联),采集时间戳走带外——每个输出按样本时间找回对应
/// 输入帧的 <c>CaptureTimestampTicks</c>,原样透传(发送端域,M2-G)。</para>
/// <para><b>硬解帧的寿命</b>:硬解输出是解码器表面环(一个数组纹理的多个切片,实测 9 片循环复用)。返回的 <see cref="DecodedFrame"/>
/// 须在下一次 <see cref="DecodeAsync"/> 之前消费完(呈现 / 读回),之后解码器可能覆写该片。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MediaFoundationH264Decoder : IVideoDecoder
{
    /// <summary>日志组件名。</summary>
    public const string ComponentName = "decoder";

    /// <summary>单次取输出时允许的最大轮数(输出 + 流变化 + 缓冲扩容合计)。</summary>
    private const int MaxOutputRounds = 8;

    /// <summary>输入积压队列的容量:一次输入带来多个输出时,新帧先排队;超出丢最老的。</summary>
    private const int InputBacklogCapacity = 16;

    /// <summary>输入样本的带内时长(100 ns,按 30 fps;只用于 MFT 关联,不参与任何延迟计量)。</summary>
    private const long SampleDuration100ns = 10_000_000 / 30;

    /// <summary>自备输出样本时的兜底容量(MFT 声明的尺寸之外的余量)。</summary>
    private const int MinimumOutputBuffer = 256 * 1024;

    /// <summary>
    /// "输入已提交却暂无输出"时的重试等待(毫秒;0 = 让出时间片),合计至多 7 ms。见 <see cref="DrainOutputs"/>。
    /// </summary>
    private static readonly int[] OutputRetryDelaysMilliseconds = [0, 0, 1, 2, 4];

    private readonly ILog _log;
    private readonly ID3D11Device _device; // 借用(调用方持有),不释放
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<(long InBandTime, long CaptureTimestampTicks, bool KeyFrame)> _submitted = [];
    private readonly Queue<DecodedFrame> _readyOutputs = new();
    private readonly Queue<EncodedFrame> _backlog = new();

    private IMFActivate? _activate;
    private IMFTransform? _transform;
    private IMFDXGIDeviceManager? _deviceManager;
    private DecoderOutputPath _outputPath;
    private int _outputBufferCapacity;
    private int _outputStride;
    private PictureGeometry _geometry;
    private long _nextSampleTime;
    private long _inputCount;
    private long _outputCount;
    private long _droppedBacklogCount;
    private int _disposed;
    private DecoderException? _fault;

    /// <summary>创建解码器并立即激活、协商(任何失败都不留下半成品)。</summary>
    /// <param name="device">输出纹理所在的 D3D11 设备(借用,不释放;须与呈现器共用同一台)。</param>
    /// <param name="log">日志;null 时用 <see cref="Log.ForComponent"/>(组件名 <see cref="ComponentName"/>)。</param>
    /// <exception cref="DecoderException">本机没有内置解码器、类型协商失败或设备管理器被拒。</exception>
    public MediaFoundationH264Decoder(ID3D11Device device, ILog? log = null)
        : this(device, log, H264DecodePrimitives.FindInBoxDecoder)
    {
    }

    /// <summary>创建解码器,<paramref name="enumerate"/> 为枚举缝(生产包装真实枚举;测试以假件给出"没有解码器"等情形)。</summary>
    internal MediaFoundationH264Decoder(ID3D11Device device, ILog? log, Func<IMFActivate?> enumerate)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(enumerate);
        _device = device;
        _log = log ?? Log.ForComponent(ComponentName);
        H264DecodePrimitives.EnsurePlatformStarted();
        var activate = enumerate() ?? throw new DecoderException(
            "本机经 MFTEnumEx 找不到内置 Microsoft H264 Video Decoder MFT(CLSID_CMSH264DecoderMFT),无法解码 H.264。");
        try
        {
            _activate = activate;
            Bind();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Release();
            if (exception is DecoderException decoder)
            {
                throw decoder;
            }

            var code = exception is SharpGenException sharpGen ? sharpGen.ResultCode.Code : 0;
            throw new DecoderException($"解码器初始化失败:{H264DecodePrimitives.DescribeFailure(exception)}", code, exception);
        }
    }

    /// <summary>
    /// 解码器是否自备输出样本(解码器表面上的 DXGI 纹理,硬解路径);false = 系统内存输出 + 纹理上传(软件路径)。
    /// <b>以 MFT 的输出流信息为准</b>(<c>OutputStreamProvidesSamples</c>),不以"是否送出了设备管理器"为准:
    /// 设备管理器被 MFT 拒绝时这里为 false,诊断不会宣称硬解(审查修复波 I-1)。
    /// </summary>
    public bool UsesHardwareDecode => _outputPath == DecoderOutputPath.DecoderSurfaces;

    /// <summary>画面宽度(像素;首帧输出前为 0)。</summary>
    public int PictureWidth => _geometry.Width;

    /// <summary>画面高度(像素;首帧输出前为 0)。</summary>
    public int PictureHeight => _geometry.Height;

    /// <summary>已提交给 MFT 的输入帧数(空输入不计)。</summary>
    public long InputCount => Interlocked.Read(ref _inputCount);

    /// <summary>已产出的解码帧数。</summary>
    public long OutputCount => Interlocked.Read(ref _outputCount);

    /// <summary>因积压队列溢出而丢弃的输入帧数。</summary>
    public long DroppedBacklogCount => Interlocked.Read(ref _droppedBacklogCount);

    /// <inheritdoc />
    public async ValueTask<DecodedFrame?> DecodeAsync(EncodedFrame frame, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_fault is not null)
        {
            throw new DecoderException($"解码器已因先前的错误失效:{_fault.Message}", _fault.ResultCode, _fault);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return DecodeCore(frame);
        }
        catch (SharpGenException exception)
        {
            var code = exception.ResultCode.Code;
            _fault = new DecoderException($"IMFTransform 调用失败:{H264DecodePrimitives.Describe(code)}", code, exception);
            _log.Error(_fault.Message, exception);
            throw _fault;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false); // 等在途的 DecodeAsync 收场,再释放原生对象
        try
        {
            Release();
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- 绑定

    /// <summary>激活 → 低延迟 → 设备管理器(软 / 硬自动)→ H.264 输入类型 → NV12 输出类型 → 起流。</summary>
    private void Bind()
    {
        _transform = _activate!.ActivateObject<IMFTransform>();
        using var attributes = _transform.Attributes;
        if (attributes.GetUInt32(TransformAttributeKeys.TransformAsync, out var asyncValue).Success && asyncValue == 1)
        {
            // 实测 CLSID_CMSH264DecoderMFT 是同步 MFT;异步 MFT 需要事件泵编排,不在本实现之内——响亮失败而不是错用
            throw new DecoderException("内置 H.264 解码器报告为异步 MFT,与实测(同步 MFT)不符,无法按同步方式编排。");
        }

        // MF_LOW_LATENCY = 1:写入后回读校验(返回成功不等于生效)
        attributes.Set(H264DecodePrimitives.MfLowLatency, 1u).CheckError();
        if (!attributes.GetUInt32(H264DecodePrimitives.MfLowLatency, out var lowLatency).Success || lowLatency != 1)
        {
            throw new DecoderException("MF_LOW_LATENCY=1 写入后回读值不是 1,设置未生效。");
        }

        var deviceManagerSent = false;
        if (ViewerGraphicsDevice.HasVideoSupport(_device))
        {
            // 实测:没有视频能力的设备(如 WARP)在 SET_D3D_MANAGER 这一步得到 E_NOINTERFACE——所以先查能力,再绑。
            // Vortice 3.9.0 的 ProcessMessage / SetInputType / SetOutputType 是 void 绑定,失败即抛 SharpGenException
            // (尖刺:WARP 上 ProcessMessage 抛 0x80004002;T6 靠捕获 SetOutputType 的异常否决候选),没有可被丢弃的 Result;
            // 构造函数把它们统一包装成 DecoderException——设备管理器被拒不在这里被吞掉。
            _deviceManager = MediaFactory.MFCreateDXGIDeviceManager();
            _deviceManager.ResetDevice(_device).CheckError();
            _transform.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)_deviceManager.NativePointer);
            deviceManagerSent = true;
        }
        else
        {
            _log.Warn("设备没有视频能力(无 ID3D11VideoDevice):解码器不绑 D3D 设备管理器,走软件解码 + 纹理上传(呈现器不可用)");
        }

        using var inputType = H264DecodePrimitives.CreateH264InputType();
        _transform.SetInputType(0, inputType, 0);
        NegotiateOutputType();
        _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
        RefreshStreamInfo();

        // 输出形态与日志都以 MFT 实际声明的为准:送出了设备管理器不等于它被接受
        if (deviceManagerSent && !UsesHardwareDecode)
        {
            _log.Warn("解码器收到了 D3D 设备管理器,但输出流信息仍是调用方提供样本:按系统内存输出 + 纹理上传(软件路径)处理");
        }

        _log.Info($"H264 解码器已就绪:MF_LOW_LATENCY=1;{(UsesHardwareDecode ? "解码器接受了 D3D 设备管理器,输出解码器表面纹理(硬解路径)" : "系统内存输出 + 纹理上传(软件路径)")}");
    }

    /// <summary>
    /// 在可用输出类型里找 NV12 并设置(首帧前是默认尺寸;流变化后是码流的实际尺寸),随即读出画面几何与默认行距。
    /// 没有 NV12 输出类型即失败。类型包装器是独占引用,设置与读取都在它的作用域内完成后才释放。
    /// </summary>
    private void NegotiateOutputType()
    {
        for (var index = 0; index < 8; index++)
        {
            IMFMediaType available;
            try
            {
                available = _transform!.GetOutputAvailableType(0, index);
            }
            catch (SharpGenException exception) when (exception.ResultCode.Code == H264DecodePrimitives.MfENoMoreTypes)
            {
                break;
            }

            using (available)
            {
                if (available.GetGUID(MediaTypeAttributeKeys.Subtype) != VideoFormatGuids.NV12)
                {
                    continue;
                }

                _transform.SetOutputType(0, available, 0);
                using var current = _transform.GetOutputCurrentType(0);
                _geometry = H264DecodePrimitives.ReadPictureGeometry(current);
                _outputStride = H264DecodePrimitives.ReadDefaultStride(current);
                if (_outputStride == 0)
                {
                    _outputStride = _geometry.FrameWidth;
                }

                return;
            }
        }

        throw new DecoderException("内置 H.264 解码器没有 NV12 输出类型,无法协商。");
    }

    private void RefreshStreamInfo()
    {
        var outputInfo = _transform!.GetOutputStreamInfo(0);
        _outputPath = H264DecodePrimitives.ResolveOutputPath((OutputStreamInfoFlags)outputInfo.Flags);
        if (_outputPath == DecoderOutputPath.UploadedTexture)
        {
            // 软件路径:输出样本由调用方提供(MFT 声明的尺寸偏小时按 BUFFERTOOSMALL 加倍)
            _outputBufferCapacity = Math.Max(outputInfo.Size, MinimumOutputBuffer);
        }
    }

    // ---------------------------------------------------------------- 解码

    private DecodedFrame? DecodeCore(EncodedFrame frame)
    {
        if (frame.Data.Length == 0 && _readyOutputs.Count == 0 && _backlog.Count == 0)
        {
            return null; // 空输入:不碰 MFT
        }

        if (_readyOutputs.Count > 0 || _backlog.Count > 0)
        {
            // 还有更早的输入 / 输出在途:新帧排到队尾,保持码流顺序
            EnqueueBacklog(frame);
            if (_readyOutputs.Count > 0)
            {
                return _readyOutputs.Dequeue();
            }

            frame = _backlog.Dequeue();
        }

        var output = Submit(frame);
        while (output is null && _backlog.Count > 0)
        {
            output = Submit(_backlog.Dequeue()); // 攒帧:继续喂到出帧或喂完
        }

        return output;
    }

    private void EnqueueBacklog(EncodedFrame frame)
    {
        if (frame.Data.Length == 0)
        {
            return;
        }

        if (_backlog.Count >= InputBacklogCapacity)
        {
            _backlog.Dequeue();
            Interlocked.Increment(ref _droppedBacklogCount);
            _log.Warn($"解码输入积压超过 {InputBacklogCapacity} 帧:丢弃最老的一帧");
        }

        _backlog.Enqueue(frame);
    }

    /// <summary>提交一帧输入并取尽输出;返回第一个输出(没有则 null),多出的留在输出队列里。</summary>
    private DecodedFrame? Submit(EncodedFrame frame)
    {
        if (frame.Data.Length == 0)
        {
            return null;
        }

        var inBandTime = _nextSampleTime;
        _nextSampleTime += SampleDuration100ns;
        using (var sample = H264DecodePrimitives.CreateInputSample(frame.Data, inBandTime, SampleDuration100ns))
        {
            _transform!.ProcessInput(0, sample, 0);
        }

        _submitted.Add((inBandTime, frame.CaptureTimestampTicks, frame.KeyFrame));
        Interlocked.Increment(ref _inputCount);
        DrainOutputs();
        return _readyOutputs.Count > 0 ? _readyOutputs.Dequeue() : null;
    }

    /// <summary>
    /// 取尽当前可得的输出(输出聚合)。流变化 → 重新协商输出类型后接着取;自备缓冲偏小 → 加倍重试;
    /// 其它原生失败 → 抛 <see cref="DecoderException"/>(此后解码器不可再用)。
    /// <para><b>"暂无输出"的短暂重试</b>:实测(xunit 并行负载下约每 5 轮一次)内置解码器在 <c>ProcessInput</c> 返回后并不总是立刻
    /// 就绪——首帧输入后 <c>ProcessOutput</c> 先报 <c>MF_E_TRANSFORM_NEED_MORE_INPUT</c>,约 1 ms 后才给出流变化 / 输出:解码器内部
    /// 另有线程处理输入。若把这一次的"暂无输出"当真,画面就要等下一帧到来才出(静止画面时最后一帧迟迟不显示)。
    /// 所以输入刚提交、却一无所获时,按 <see cref="OutputRetryDelaysMilliseconds"/> 短暂等待后重试;重试耗尽才算真的没有输出
    /// (无效 NAL / 无参考帧的差分帧)。已经取到一个输出后不再等待第二个(一进一出;更晚到的输出随下次输入取回),
    /// 正常帧因此不多付任何等待。</para>
    /// </summary>
    private void DrainOutputs()
    {
        var retries = 0;
        for (var round = 0; round < MaxOutputRounds + OutputRetryDelaysMilliseconds.Length; round++)
        {
            var dataBuffer = new OutputDataBuffer { StreamID = 0 };
            if (_outputPath == DecoderOutputPath.UploadedTexture)
            {
                dataBuffer.Sample = H264DecodePrimitives.CreateOutputSample(_outputBufferCapacity); // MFT 不自备样本:调用方提供
            }

            var result = _transform!.ProcessOutput(ProcessOutputFlags.None, 1, ref dataBuffer, out _);
            var sample = dataBuffer.Sample;
            dataBuffer.Sample = null;
            try
            {
                H264DecodePrimitives.ReleaseEventCollection(dataBuffer.Events);
                var code = (int)result.Code;
                var formatChange = (dataBuffer.Status & (int)OutputDataBufferFlags.OutputDataBufferFormatChange) != 0;

                if (code == H264DecodePrimitives.MfETransformStreamChange || formatChange)
                {
                    // 首帧后定型输出类型(实测):重新协商——画面尺寸随之确定——然后立即再取
                    NegotiateOutputType();
                    RefreshStreamInfo();
                    continue;
                }

                if (code == H264DecodePrimitives.MfETransformNeedMoreInput)
                {
                    if (_readyOutputs.Count == 0 && retries < OutputRetryDelaysMilliseconds.Length)
                    {
                        Thread.Sleep(OutputRetryDelaysMilliseconds[retries++]); // 输入刚提交却一无所获:解码器可能还在处理,稍候再取
                        continue;
                    }

                    return; // 已有输出(不再等第二个),或重试耗尽:本帧确实没有输出
                }

                if (code == H264DecodePrimitives.MfEBufferTooSmall)
                {
                    _outputBufferCapacity = Math.Min(_outputBufferCapacity * 2, 1 << 30);
                    continue;
                }

                if (result.Failure)
                {
                    throw new DecoderException($"IMFTransform::ProcessOutput 失败:{H264DecodePrimitives.Describe(code)}", code);
                }

                if (sample is null || sample.BufferCount == 0 || sample.TotalLength == 0)
                {
                    return; // 空样本
                }

                _readyOutputs.Enqueue(TakeFrame(sample));
            }
            finally
            {
                sample?.Dispose();
            }
        }

        if (_readyOutputs.Count == 0)
        {
            _log.Warn($"解码器在 {MaxOutputRounds} 轮内没有给出输出(反复要求重新协商或扩大缓冲),本轮放弃");
        }
    }

    /// <summary>
    /// 把一个输出样本变成 <see cref="DecodedFrame"/>:MFT 自备样本(硬解路径)取样本自带的表面切片(零拷贝),
    /// 调用方提供样本(软件路径)上传为独立纹理——按 <see cref="_outputPath"/>(MFT 声明的输出流信息)选择,不按是否送出了设备管理器。
    /// </summary>
    private DecodedFrame TakeFrame(IMFSample sample)
    {
        var (captureTimestampTicks, keyFrame) = ResolveInput(sample.SampleTime);
        DecodedFrame frame;
        using var buffer = sample.ConvertToContiguousBuffer();
        if (_outputPath == DecoderOutputPath.DecoderSurfaces)
        {
            using var dxgiBuffer = buffer.QueryInterface<IMFDXGIBuffer>();
            var pointer = dxgiBuffer.GetResource(typeof(ID3D11Texture2D).GUID); // 独占引用,归返回的帧
            if (pointer == IntPtr.Zero)
            {
                throw new DecoderException("解码输出的 DXGI 表面缓冲取不到纹理资源。");
            }

            var texture = new ID3D11Texture2D(pointer);
            try
            {
                frame = new DecodedFrame(texture, _geometry.Width, _geometry.Height, captureTimestampTicks, (int)dxgiBuffer.SubresourceIndex, keyFrame);
            }
            catch
            {
                texture.Dispose();
                throw;
            }
        }
        else
        {
            var texture = UploadSoftwareOutput(buffer);
            try
            {
                frame = new DecodedFrame(texture, _geometry.Width, _geometry.Height, captureTimestampTicks, arraySlice: 0, keyFrame);
            }
            catch
            {
                texture.Dispose();
                throw;
            }
        }

        Interlocked.Increment(ref _outputCount);
        return frame;
    }

    /// <summary>软解路径:把样本里的系统内存 NV12(行距取输出类型的默认行距)上传为设备上的独立 NV12 纹理。</summary>
    private ID3D11Texture2D UploadSoftwareOutput(IMFMediaBuffer buffer)
    {
        var width = _geometry.FrameWidth;
        var height = _geometry.FrameHeight;
        if (width <= 0 || height <= 0)
        {
            throw new DecoderException($"解码输出类型的帧尺寸非法:{width}x{height}。");
        }

        var texture = _device.CreateTexture2D(new Texture2DDescription(
            Format.NV12,
            (uint)width,
            (uint)height,
            1,
            1,
            BindFlags.RenderTarget, // 视频处理器输入视图的文档要求
            ResourceUsage.Default,
            CpuAccessFlags.None,
            1,
            0,
            ResourceOptionFlags.None));
        try
        {
            buffer.Lock(out var pointer, out _, out var currentLength);
            try
            {
                var context = _device.ImmediateContext; // 设备包装器缓存的借用引用,不释放
                if (_outputStride == width)
                {
                    // 行距即宽度:NV12 的两个平面在内存里连续,直接整块上传
                    context.UpdateSubresource(texture, 0, null, pointer, (uint)width, 0);
                }
                else
                {
                    // 行距不同于宽度(含负行距 = 自下而上):逐行压紧后上传
                    var packed = PackNv12(pointer, currentLength, width, height, _outputStride);
                    var handle = GCHandle.Alloc(packed, GCHandleType.Pinned);
                    try
                    {
                        context.UpdateSubresource(texture, 0, null, handle.AddrOfPinnedObject(), (uint)width, 0);
                    }
                    finally
                    {
                        handle.Free();
                    }
                }
            }
            finally
            {
                buffer.Unlock();
            }

            return texture;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    private static byte[] PackNv12(IntPtr source, int sourceLength, int width, int height, int stride)
    {
        var rowPitch = Math.Abs(stride);
        var packed = new byte[checked(width * height * 3 / 2)];
        for (var plane = 0; plane < 2; plane++)
        {
            var rows = plane == 0 ? height : height / 2;
            var planeOffset = plane == 0 ? 0 : rowPitch * height;
            for (var row = 0; row < rows; row++)
            {
                var sourceRow = stride >= 0 ? row : rows - 1 - row;
                var offset = planeOffset + (sourceRow * rowPitch);
                if (offset + width > sourceLength)
                {
                    throw new DecoderException($"解码输出缓冲偏小:{sourceLength} 字节,不足 {width}x{height}(行距 {stride})的 NV12。");
                }

                Marshal.Copy(source + offset, packed, (plane == 0 ? 0 : width * height) + (row * width), width);
            }
        }

        return packed;
    }

    /// <summary>
    /// 按带内样本时间找回对应输入帧的采集时间戳与关键帧标记(找不到时归最早未结的输入,再不行归 0 / 非关键帧)。
    /// 关键帧标记取自输入帧而不是输出样本的 CleanPoint:尖刺实测解码器给每个输出样本都置了 CleanPoint,不能据此区分。
    /// </summary>
    private (long CaptureTimestampTicks, bool KeyFrame) ResolveInput(long sampleTime)
    {
        for (var index = 0; index < _submitted.Count; index++)
        {
            if (_submitted[index].InBandTime == sampleTime)
            {
                var found = _submitted[index];
                _submitted.RemoveAt(index);
                return (found.CaptureTimestampTicks, found.KeyFrame);
            }
        }

        if (_submitted.Count > 0)
        {
            var oldest = _submitted[0];
            _submitted.RemoveAt(0);
            return (oldest.CaptureTimestampTicks, oldest.KeyFrame);
        }

        return (0, false);
    }

    // ---------------------------------------------------------------- 释放

    /// <summary>释放次序见类注释;幂等;每步单独捕获,失败记日志后继续。</summary>
    private void Release()
    {
        foreach (var frame in _readyOutputs)
        {
            TryRelease(frame.Dispose);
        }

        _readyOutputs.Clear();
        _backlog.Clear();
        _submitted.Clear();

        if (_activate is not null)
        {
            TryRelease(() =>
            {
                var result = _activate.ShutdownObject();
                if (result.Failure)
                {
                    _log.Debug($"IMFActivate::ShutdownObject 失败:{H264DecodePrimitives.Describe(result.Code)}");
                }
            });
        }

        if (_transform is not null)
        {
            TryRelease(_transform.Dispose);
        }

        if (_deviceManager is not null)
        {
            TryRelease(_deviceManager.Dispose);
        }

        if (_activate is not null)
        {
            TryRelease(_activate.Dispose);
        }

        _transform = null;
        _deviceManager = null;
        _activate = null;
    }

    private void TryRelease(Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Warn($"释放解码器原生对象时出错:{exception.GetType().Name}:{exception.Message}");
        }
    }
}
