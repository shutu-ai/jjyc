using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Qingniao.Core.Logging;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace Qingniao.Core.Encode;

/// <summary>
/// 绑定到一个具体 MFT 的 H.264 编码会话(M2-T6 内部实现):<see cref="Bind"/> 逐候选执行
/// 激活 → 解锁 / 低延迟属性 → 设备管理器 → ICodecAPI 低延迟配置 → NV12→H264 媒体类型协商,任一步失败即否决该候选
/// (全部对象就地释放)并试下一个;首个成功者胜出(裁定 MFT-R1)。随后逐帧 <c>ProcessInput</c> / <c>ProcessOutput</c>。
/// </summary>
/// <remarks>
/// <para><b>设备共享</b>:硬编必须用创建帧纹理的那台 D3D11 设备——会话经 QueryInterface 持有该设备的独占引用
/// (保活指针身份;<c>Texture.Device</c> 只是纹理包装器缓存的借用引用,不能持有),
/// <see cref="IMFDXGIDeviceManager"/> 绑定到它并经 <c>MFT_MESSAGE_SET_D3D_MANAGER</c> 交给 MFT;不另建设备。
/// 帧来自别的设备时(采集会话重建)须整体重建会话:实测给运行中的硬编喂另一台设备的纹理会触发 MEError 并使会话失效,
/// 而原样 <c>ResetDevice</c> + 重发设备管理器消息被拒(E_FAIL)。</para>
/// <para><b>COM 生命周期</b>(每个包装器恰好释放一次;绑定层不经终结器释放,漏释放即永久泄漏):
/// <list type="number">
/// <item>取得:绑定设备的独占引用(QueryInterface)→ <see cref="IMFTransform"/>(IMFActivate::ActivateObject)→ <see cref="IMFDXGIDeviceManager"/>
/// (仅硬编)→ ICodecAPI 引用(QueryInterface)→ 事件泵(含 IMFMediaEventGenerator 引用与托管回调,仅异步 MFT);
/// 软编另有一张回读中转纹理(绑定时创建)。枚举句柄(IMFActivate)归会话所有。
/// 取属性存储、可用类型等的包装器都是独占引用(每次取用 AddRef),用毕即释放,不跨方法持有。</item>
/// <item>释放(<see cref="Dispose"/>,构造中途失败同一路径):事件泵回调先失效 → <c>IMFActivate::ShutdownObject</c>
/// (同时完成在途的 BeginGetEvent)→ <c>IMFShutdown::Shutdown</c> → 逆序释放回读纹理 / ICodecAPI / 设备管理器 / 变换 / 设备,
/// 最后释放枚举句柄。每一步单独捕获,单个失败不跳过其余。</item>
/// <item>逐帧:DXGI 表面缓冲在加入样本后即释放;输入样本提交后即释放;输出样本读完即释放;
/// <c>ProcessOutput</c> 附带的事件集合逐元素释放;每个 MFT 事件处理完即释放。</item>
/// </list></para>
/// <para><b>时间戳</b>:输入样本的带内时间是按帧率生成的连续时间线(供编码器做码率控制);采集时间戳走带外——
/// 每个输出按样本时间找回对应输入帧的 <c>CaptureTimestampTicks</c>,原样透传(M2-G)。</para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class H264EncoderSession : IDisposable
{
    /// <summary>MF_E_BUFFERTOOSMALL(mferror.h):自建输出缓冲不够大。</summary>
    internal const int MfEBufferTooSmall = unchecked((int)0xC00D36B1);

    /// <summary>MF_E_TRANSFORM_STREAM_CHANGE(mferror.h):须重新协商输出类型后才有输出(编码器首帧后定型输出类型)。</summary>
    internal const int MfETransformStreamChange = unchecked((int)0xC00D6D61);

    /// <summary>MF_E_TRANSFORM_NEED_MORE_INPUT(mferror.h):暂无输出。</summary>
    internal const int MfETransformNeedMoreInput = unchecked((int)0xC00D6D72);

    /// <summary>MF_E_NO_MORE_TYPES(mferror.h):可用类型已枚举完。</summary>
    internal const int MfENoMoreTypes = unchecked((int)0xC00D36B9);

    /// <summary>短 GOP:每 30 帧一个关键帧(30 fps 下 1 秒),作为确定性的解码恢复点。</summary>
    internal const uint GopSize = 30;

    /// <summary>非自备样本的 MFT 需调用方给输出缓冲:声明尺寸之外的兜底下限。</summary>
    private const int MinimumOutputBuffer = 256 * 1024;

    /// <summary>H.264 profile 的协商顺序(codecapi.h eAVEncH264VProfile):Base = 66、Main = 77。</summary>
    private static readonly uint[] Profiles = [66, 77];

    private readonly ILog _log;
    private readonly EncodeConfig _config;
    private readonly IEncoderActivation _activation;
    private readonly ID3D11Device _device;
    private readonly TimeSpan _waitTimeout;
    private readonly CancellationToken _lifetimeToken;
    private readonly List<PendingFrame> _pending = [];

    private IMFTransform? _transform;
    private IMFDXGIDeviceManager? _deviceManager;
    private CodecApi? _codecApi;
    private EncoderEventPump? _pump;
    private Nv12GpuReadback? _readback;
    private bool _providesOutputSamples;
    private int _outputBufferCapacity;
    private bool _canForceKeyFrame;
    private uint _profile;
    private int _codedWidth;
    private int _codedHeight;
    private bool _acceptsInput;
    private bool _firstOutputDelivered;
    private long _nextInputTime;
    private PendingFrame? _lastSubmitted;
    private Exception? _fault;
    private bool _disposed;

    private H264EncoderSession(ILog log, EncodeConfig config, IEncoderActivation activation, ID3D11Texture2D texture, TimeSpan waitTimeout, CancellationToken lifetimeToken)
    {
        _log = log;
        _config = config;
        _activation = activation;
        _device = AcquireDeviceReference(texture); // 独占引用:保活绑定设备的指针身份(地址不被复用),释放时归还
        _waitTimeout = waitTimeout;
        _lifetimeToken = lifetimeToken;
    }

    private sealed record PendingFrame(long InBandTime, long CaptureTimestampTicks);

    /// <summary>被绑定的候选。</summary>
    public EncoderCandidate Candidate => _activation.Candidate;

    /// <summary>是否硬件编码器。</summary>
    public bool IsHardware => _activation.Candidate.IsHardware;

    /// <summary>码流宽度(像素,以协商定型的输出类型为准)。</summary>
    public int CodedWidth => _codedWidth;

    /// <summary>码流高度(像素)。</summary>
    public int CodedHeight => _codedHeight;

    /// <summary>本会话是否支持按需强制关键帧(CODECAPI_AVEncVideoForceKeyFrame)。</summary>
    public bool CanForceKeyFrame => _canForceKeyFrame;

    /// <summary>实际生效的设置。</summary>
    public EncoderSettings Settings { get; private set; } = new(EncoderSettings.Cbr, 0, GopSize, false, false);

    /// <summary>本会话已提交的输入帧数。</summary>
    public int InputCount { get; private set; }

    /// <summary>已提交但尚无对应输出的输入帧数(编码器管线深度)。</summary>
    public int PendingCount => _pending.Count;

    /// <summary>会话是否绑定在创建 <paramref name="texture"/> 的那台 D3D11 设备上(按 COM 对象身份比较)。</summary>
    public bool IsBoundTo(ID3D11Texture2D texture)
    {
        if (_disposed)
        {
            return false;
        }

        // Texture.Device 是纹理包装器缓存的借用引用(不 AddRef,随纹理包装器一起失效):只读指针,不释放、不持有
        return texture.Device.NativePointer == _device.NativePointer;
    }

    /// <summary>
    /// 取设备的一份独占引用。不能用 <c>Texture.Device</c> 直接持有:实测它是纹理包装器缓存的<b>借用</b>包装器——
    /// 取用不 AddRef、帧释放后指针归零、对它调用 Dispose 会多释放一次设备引用(引用计数 4 → 3)。
    /// 故经 QueryInterface 另取一份归会话所有的引用(同时保活指针身份,地址不被复用)。
    /// </summary>
    private static ID3D11Device AcquireDeviceReference(ID3D11Texture2D texture) => texture.Device.QueryInterface<ID3D11Device>();

    /// <summary>
    /// 按顺序逐候选绑定到创建 <paramref name="texture"/> 的那台 D3D11 设备(会话自己另持一份设备引用),首个成功者胜出。
    /// 返回的会话拥有被选中候选的句柄;其余句柄(失败的与未尝试的)在本方法返回或抛出前全部释放。
    /// </summary>
    /// <exception cref="EncoderException">全部候选失败;消息与 <see cref="EncoderException.CandidateFailures"/> 列出每个候选的原因。</exception>
    public static H264EncoderSession Bind(
        ILog log,
        EncodeConfig config,
        IReadOnlyList<IEncoderActivation> activations,
        ID3D11Texture2D texture,
        TimeSpan waitTimeout,
        CancellationToken lifetimeToken,
        List<EncoderCandidateFailure> failures)
    {
        MediaFoundationPlatform.EnsureStarted();
        H264EncoderSession? bound = null;
        try
        {
            foreach (var activation in activations)
            {
                try
                {
                    bound = TryBind(log, config, activation, texture, waitTimeout, lifetimeToken);
                    log.Info(
                        $"H264 编码会话已绑定:{EncoderCapabilities.Describe(bound.Candidate)};码流 {bound.CodedWidth}x{bound.CodedHeight}" +
                        $" @{config.Fps}fps {config.BitrateKbps}kbps;profile={bound._profile};GOP={GopSize}" +
                        $";按需关键帧={(bound._canForceKeyFrame ? "可用" : "不可用")}");
                    return bound;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    var failure = new EncoderCandidateFailure(activation.Candidate, DescribeFailure(ex));
                    failures.Add(failure);
                    log.Warn($"编码候选被否决:{EncoderCapabilities.Describe(activation.Candidate)} —— {failure.Error}");
                }
            }
        }
        finally
        {
            foreach (var activation in activations)
            {
                if (!ReferenceEquals(activation, bound?._activation))
                {
                    activation.Dispose();
                }
            }
        }

        var summary = failures.Count == 0
            ? "没有可用的 H.264 编码器候选(枚举为空)"
            : $"没有可用的 H.264 编码器({failures.Count} 个候选均被否决):" + string.Join("; ", failures.Select(failure => $"{failure.Candidate.Name}——{failure.Error}"));
        throw new EncoderException(summary, 0, null, failures);
    }

    /// <summary>
    /// 编码一帧:提交纹理,收集随后到达的输出并立即返回(编码器管线深度大于 1 时可能暂无输出,输出随之后的帧到达)。
    /// 首帧与 <paramref name="forceKeyFrame"/> 为真时按需强制关键帧。
    /// </summary>
    /// <exception cref="EncoderException">编码器报错、超时或原生调用失败;此后会话保持失效,再调用仍抛。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> 被取消,或会话所属编码器已释放。</exception>
    public async Task<IReadOnlyList<EncodedFrame>> EncodeAsync(ID3D11Texture2D texture, long captureTimestampTicks, bool forceKeyFrame, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_fault is not null)
        {
            throw new EncoderException($"编码会话已因先前的错误失效:{_fault.Message}", 0, _fault);
        }

        var transform = _transform!;
        var outputs = new List<EncodedFrame>(1);
        var inputTime = _nextInputTime;
        _nextInputTime += _config.FrameDuration100ns;
        try
        {
            if (forceKeyFrame && _canForceKeyFrame)
            {
                _codecApi!.SetUInt32(CodecApiProperties.AVEncVideoForceKeyFrame, 1, nameof(CodecApiProperties.AVEncVideoForceKeyFrame));
            }

            // 异步 MFT:须等它请求输入;其间到达的输出先收下
            while (_pump is not null && !_acceptsInput)
            {
                await WaitNextEventAsync(outputs, cancellationToken).ConfigureAwait(false);
            }

            Submit(transform, texture, inputTime, captureTimestampTicks); // 提交成功后才登记待结输入(取消于提交前不留幽灵)
            InputCount++;

            if (_pump is null)
            {
                // 同步 MFT:输入后立即取输出,直到它报告需要更多输入
                while (PullOutput(transform, outputs))
                {
                }
            }
            else
            {
                // 异步 MFT:拿到首个输出即返回;若先来的是"请求输入"(管线深度 > 1)则本帧暂无输出
                while (outputs.Count == 0 && !_acceptsInput)
                {
                    await WaitNextEventAsync(outputs, cancellationToken).ConfigureAwait(false);
                }
            }

            return outputs;
        }
        catch (EncoderException ex)
        {
            _fault = ex;
            throw;
        }
        catch (SharpGenException ex)
        {
            _fault = new EncoderException($"编码器原生调用失败:{DescribeFailure(ex)}", ex.ResultCode.Code, ex);
            throw _fault;
        }
    }

    /// <summary>释放会话持有的全部原生对象(次序见类注释);幂等;单个释放失败不跳过其余,失败逐条记入日志。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Release(_log);
    }

    private static H264EncoderSession TryBind(ILog log, EncodeConfig config, IEncoderActivation activation, ID3D11Texture2D texture, TimeSpan waitTimeout, CancellationToken lifetimeToken)
    {
        var session = new H264EncoderSession(log, config, activation, texture, waitTimeout, lifetimeToken);
        try
        {
            session.BindToActivation();
            return session;
        }
        catch
        {
            session.Abandon();
            throw;
        }
    }

    /// <summary>逐候选的激活路径:激活 → 属性 → 设备管理器 → 低延迟配置 → 媒体类型协商 → 起流。</summary>
    private void BindToActivation()
    {
        _transform = _activation.Activate();

        using var attributes = _transform.Attributes;
        var isAsync = attributes.GetUInt32(TransformAttributeKeys.TransformAsync, out var asyncValue).Success && asyncValue == 1;
        if (isAsync)
        {
            // 异步 MFT 在解锁前拒绝一切类型协商(MF_E_TRANSFORM_ASYNC_LOCKED)
            attributes.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u).CheckError();
        }

        // MF_LOW_LATENCY = 1:写入后回读校验(返回成功不等于生效)
        attributes.Set(EncoderCapabilities.MfLowLatency, 1u).CheckError();
        if (!attributes.GetUInt32(EncoderCapabilities.MfLowLatency, out var lowLatency).Success || lowLatency != 1)
        {
            throw new EncoderException("MF_LOW_LATENCY=1 写入后回读值不是 1,设置未生效。");
        }

        if (IsHardware)
        {
            // 设备共享:设备管理器绑定到创建帧纹理的那台设备(不另建设备)
            _deviceManager = MediaFactory.MFCreateDXGIDeviceManager();
            _deviceManager.ResetDevice(_device).CheckError();
            _transform.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)_deviceManager.NativePointer);
        }
        else
        {
            // 软编不支持 D3D 设备管理器:输入经 GPU 回读成系统内存 NV12
            _readback = new Nv12GpuReadback(_device, _config.CodedWidth, _config.CodedHeight);
        }

        _codecApi = CodecApi.QueryInterface(_transform);
        ApplyLowLatencySettings();
        NegotiateTypes();
        _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);

        var outputInfo = _transform.GetOutputStreamInfo(0);
        _providesOutputSamples = (outputInfo.Flags & (int)OutputStreamInfoFlags.OutputStreamProvidesSamples) != 0;
        _outputBufferCapacity = Math.Max(outputInfo.Size, MinimumOutputBuffer);
        if (isAsync)
        {
            _pump = new EncoderEventPump(_transform.QueryInterface<IMFMediaEventGenerator>());
        }
    }

    /// <summary>
    /// 低延迟配置(全部设置,失败即抛—— SetValue 失败或回读不符都否决该候选):
    /// <list type="bullet">
    /// <item><c>MF_LOW_LATENCY = 1</c>(MFT 属性存储,见 <see cref="BindToActivation"/>)与 <c>CODECAPI_AVLowLatencyMode = 1</c>:
    /// 驱动据此关闭 B 帧与前瞻。</item>
    /// <item>无 B 帧:驱动提供 <c>AVEncMPVDefaultBPictureCount</c> 时置 0。</item>
    /// <item>CBR:<c>AVEncCommonRateControlMode = eAVEncCommonRateControlMode_CBR(0)</c> + 平均码率。
    /// (计划文本写的"=1"实为 PeakConstrainedVBR,codecapi.h 的 CBR 值是 0。)</item>
    /// <item>GOP = 30:周期性关键帧是确定性的解码恢复点。</item>
    /// </list>
    /// <b>不启用 intra-refresh(渐进式帧内刷新)</b>:它的可支持性无法经 ICodecAPI 可靠判定——本机实测 Intel 硬编
    /// <c>AVEncVideoGradualIntraRefresh</c> IsSupported / IsModifiable 都成功、写入 1 成功且回读为 1,但码流与未开启时逐字节相同
    /// (它把这个值当作周期,写 2 才改变码流);内置软编接受写入 1 却 IsModifiable = E_NOTIMPL、效果未知。
    /// 按不可靠的信号开启一个改变码流结构的驱动特性风险大于收益,故 M2 一律走确定性的 GOP=30;intra-refresh 留作后续的厂商适配项。
    /// </summary>
    private void ApplyLowLatencySettings()
    {
        var codecApi = _codecApi!;
        codecApi.SetNumber(CodecApiProperties.AVLowLatencyMode, nameof(CodecApiProperties.AVLowLatencyMode), 1);

        var bFrameCountSetToZero = codecApi.IsSupported(CodecApiProperties.AVEncMPVDefaultBPictureCount);
        if (bFrameCountSetToZero)
        {
            codecApi.SetNumber(CodecApiProperties.AVEncMPVDefaultBPictureCount, nameof(CodecApiProperties.AVEncMPVDefaultBPictureCount), 0);
        }

        codecApi.SetNumber(CodecApiProperties.AVEncCommonRateControlMode, nameof(CodecApiProperties.AVEncCommonRateControlMode), EncoderSettings.Cbr);
        codecApi.SetNumber(
            CodecApiProperties.AVEncCommonMeanBitRate,
            nameof(CodecApiProperties.AVEncCommonMeanBitRate),
            (ulong)_config.BitrateBps,
            tolerance: (ulong)Math.Max(1, _config.BitrateBps / 100)); // 码率允许驱动取整到 1% 以内

        codecApi.SetNumber(CodecApiProperties.AVEncMPVGOPSize, nameof(CodecApiProperties.AVEncMPVGOPSize), GopSize);
        _canForceKeyFrame = codecApi.IsSupported(CodecApiProperties.AVEncVideoForceKeyFrame);
        _log.Info(
            $"低延迟配置已生效:MF_LOW_LATENCY=1;AVLowLatencyMode=1{(bFrameCountSetToZero ? ";B 帧数=0" : "(驱动无 B 帧数属性,无 B 帧靠低延迟模式)")}" +
            $";CBR {_config.BitrateBps} bit/s;GOP={GopSize};按需关键帧={(_canForceKeyFrame ? "可用" : "不可用")}");
        Settings = new EncoderSettings(EncoderSettings.Cbr, _config.BitrateBps, GopSize, bFrameCountSetToZero, _canForceKeyFrame);
    }

    /// <summary>
    /// 媒体类型协商(NV12→H264):输出类型按 Baseline、Main 依次尝试(测试后真正设置);输入类型 NV12 逐行,
    /// 先带 BT.709 / 有限范围的色彩元数据(码流 VUI 照此标注),被拒再退到不带元数据的类型并告警。
    /// </summary>
    private void NegotiateTypes()
    {
        var transform = _transform!;
        var negotiated = false;
        foreach (var profile in Profiles)
        {
            using var outputType = H264MediaTypes.CreateOutputType(_config, profile, GopSize);
            if (!TrySet(() => transform.SetOutputType(0, outputType, H264MediaTypes.SetTypeTestOnly)))
            {
                continue;
            }

            transform.SetOutputType(0, outputType, 0);
            _profile = profile;
            negotiated = true;
            break;
        }

        if (!negotiated)
        {
            throw new EncoderException(
                $"媒体类型协商失败:编码器不接受 {_config.CodedWidth}x{_config.CodedHeight}@{_config.Fps} 的 H.264 输出类型" +
                $"(Baseline / Main);可用输出子类型:{DescribeAvailableOutputSubtypes(transform)}");
        }

        var sizeText = $"{_config.CodedWidth}x{_config.CodedHeight}";
        using (var inputType = H264MediaTypes.CreateInputType(_config, withColorMetadata: true))
        {
            if (TrySet(() => transform.SetInputType(0, inputType, 0)))
            {
                (_codedWidth, _codedHeight) = ReadCodedSize(transform, _config);
                return;
            }
        }

        using var plainInput = H264MediaTypes.CreateInputType(_config, withColorMetadata: false);
        if (!TrySet(() => transform.SetInputType(0, plainInput, 0)))
        {
            throw new EncoderException($"媒体类型协商失败:编码器不接受 {sizeText} 的 NV12 输入类型。");
        }

        _log.Warn("编码器不接受带色彩元数据的 NV12 输入类型:码流不标注 BT.709 / 有限范围,呈现端按互逆假设还原");
        (_codedWidth, _codedHeight) = ReadCodedSize(transform, _config);
    }

    private static (int Width, int Height) ReadCodedSize(IMFTransform transform, EncodeConfig config)
    {
        using var current = transform.GetOutputCurrentType(0);
        return H264MediaTypes.TryReadFrameSize(current, out var width, out var height)
            ? (width, height)
            : (config.CodedWidth, config.CodedHeight);
    }

    private static string DescribeAvailableOutputSubtypes(IMFTransform transform)
    {
        var subtypes = new List<string>(4);
        for (var index = 0; index < 8; index++)
        {
            try
            {
                using var available = transform.GetOutputAvailableType(0, index);
                subtypes.Add(available.GetGUID(MediaTypeAttributeKeys.Subtype).ToString());
            }
            catch (SharpGenException ex) when (ex.ResultCode.Code == MfENoMoreTypes)
            {
                break;
            }
            catch (SharpGenException)
            {
                break;
            }
        }

        return subtypes.Count > 0 ? string.Join(", ", subtypes) : "(无法枚举)";
    }

    private static bool TrySet(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (SharpGenException)
        {
            return false;
        }
    }

    private void Submit(IMFTransform transform, ID3D11Texture2D texture, long inputTime, long captureTimestampTicks)
    {
        using var sample = _readback is null
            ? EncoderSamples.CreateSurfaceSample(texture, inputTime, _config.FrameDuration100ns)
            : EncoderSamples.CreateMemorySample(_readback, texture, inputTime, _config.FrameDuration100ns);
        transform.ProcessInput(0, sample, 0);
        _acceptsInput = false;
        var pending = new PendingFrame(inputTime, captureTimestampTicks);
        _pending.Add(pending); // 带内时间 ↔ 采集时间戳的对应关系:输出按样本时间找回
        _lastSubmitted = pending;
    }

    /// <summary>
    /// 取一次输出(仅在收到 METransformHaveOutput 之后,或同步 MFT 输入之后调用)。拿到样本返回 true。
    /// 输出样本是独占引用(无论自建还是 MFT 给的),本方法内恰好释放一次。
    /// </summary>
    private bool PullOutput(IMFTransform transform, List<EncodedFrame> outputs)
    {
        var attempts = 0;
        while (true)
        {
            var dataBuffer = new OutputDataBuffer { StreamID = 0 };
            if (!_providesOutputSamples)
            {
                dataBuffer.Sample = EncoderSamples.CreateOutputSample(_outputBufferCapacity);
            }

            var result = transform.ProcessOutput(ProcessOutputFlags.None, 1, ref dataBuffer, out _);
            var sample = dataBuffer.Sample;
            dataBuffer.Sample = null;
            try
            {
                EncoderSamples.ReleaseEventCollection(dataBuffer.Events);

                // 编码器首帧后定型输出类型(实测 Intel 硬编与内置软编):重新协商,输出随后到达
                var formatChange = (dataBuffer.Status & (int)OutputDataBufferFlags.OutputDataBufferFormatChange) != 0;
                if (result.Code == MfETransformStreamChange || formatChange)
                {
                    RenegotiateOutputType(transform);
                    return false;
                }

                if (result.Code == MfETransformNeedMoreInput)
                {
                    return false;
                }

                if (result.Code == MfEBufferTooSmall && attempts++ < 4)
                {
                    _outputBufferCapacity *= 2; // MFT 声明的尺寸偏小:加倍重试
                    continue;
                }

                if (result.Failure)
                {
                    throw new EncoderException($"IMFTransform::ProcessOutput 失败:{CodecApi.Describe(result.Code)}", result.Code);
                }

                if (sample is null || sample.BufferCount == 0 || sample.TotalLength == 0)
                {
                    return false; // 没有样本,或空样本(序列头已写入媒体类型)
                }

                var cleanPoint = sample.GetUInt32(SampleAttributeKeys.CleanPoint, out var clean).Success && clean != 0;
                var keyFrame = cleanPoint || !_firstOutputDelivered; // 会话首个输出必为关键帧
                _firstOutputDelivered = true;
                var data = EncoderSamples.ReadSampleBytes(sample);
                outputs.Add(new EncodedFrame(data, keyFrame, ResolveCaptureTimestamp(sample.SampleTime), _codedWidth, _codedHeight));
                return true;
            }
            finally
            {
                sample?.Dispose();
            }
        }
    }

    /// <summary>按带内样本时间找回对应输入帧的采集时间戳(找不到时归最早未结的输入,再不行归最后一次提交)。</summary>
    private long ResolveCaptureTimestamp(long sampleTime)
    {
        for (var index = 0; index < _pending.Count; index++)
        {
            if (_pending[index].InBandTime == sampleTime)
            {
                var ticks = _pending[index].CaptureTimestampTicks;
                _pending.RemoveAt(index);
                return ticks;
            }
        }

        if (_pending.Count > 0)
        {
            var oldest = _pending[0];
            _pending.RemoveAt(0);
            return oldest.CaptureTimestampTicks;
        }

        return _lastSubmitted?.CaptureTimestampTicks ?? 0;
    }

    private void RenegotiateOutputType(IMFTransform transform)
    {
        using var settled = transform.GetOutputAvailableType(0, 0);
        transform.SetOutputType(0, settled, 0);
        (_codedWidth, _codedHeight) = ReadCodedSize(transform, _config);
    }

    private async Task WaitNextEventAsync(List<EncodedFrame> outputs, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        linked.CancelAfter(_waitTimeout);
        IMFMediaEvent mediaEvent;
        try
        {
            mediaEvent = await _pump!.NextAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_lifetimeToken.IsCancellationRequested)
        {
            throw new EncoderException($"编码器在 {_waitTimeout.TotalSeconds:F0} 秒内无响应(等待 MFT 事件超时)。");
        }

        using (mediaEvent)
        {
            switch (mediaEvent.EventType)
            {
                case MediaEventTypes.TransformNeedInput:
                    _acceptsInput = true;
                    break;
                case MediaEventTypes.TransformHaveOutput:
                    PullOutput(transform: _transform!, outputs);
                    break;
                case MediaEventTypes.Error:
                    throw new EncoderException($"编码器错误事件:{CodecApi.Describe(mediaEvent.Status.Code)}", mediaEvent.Status.Code);
                default:
                    _log.Debug($"编码器事件 {mediaEvent.EventType}(忽略)");
                    break;
            }
        }
    }

    /// <summary>构造中途失败:释放已取得的对象;次要失败只记日志(主异常照常抛出)。</summary>
    private void Abandon()
    {
        _disposed = true;
        Release(_log);
    }

    /// <summary>释放次序(见类注释);每步单独捕获,失败记入日志后继续。</summary>
    private void Release(ILog log)
    {
        TryRelease(log, () => _pump?.Dispose());

        // 关闭 MFT:ShutdownObject 同时完成在途的 BeginGetEvent(实测 Intel 硬编如此);其它驱动若不完成,
        // 回调对象仍被原生引用——保活到进程结束,避免迟到回调落在已回收的托管对象上
        if (_pump is { } pump && pump.RequestOutstanding)
        {
            EncoderEventPump.KeepAlive(pump);
            log.Debug("关闭编码器时仍有在途的事件请求,回调对象保活到进程结束");
        }

        if (_transform is not null)
        {
            TryRelease(log, () =>
            {
                var result = _activation.Shutdown();
                if (result.Failure)
                {
                    log.Debug($"IMFActivate::ShutdownObject 失败:{CodecApi.Describe(result.Code)}");
                }
            });

            TryRelease(log, () =>
            {
                using var shutdown = _transform.QueryInterfaceOrNull<IMFShutdown>();
                shutdown?.Shutdown();
            });
        }

        foreach (var disposable in new IDisposable?[] { _readback, _codecApi, _deviceManager, _transform, _device, _activation })
        {
            if (disposable is not null)
            {
                TryRelease(log, disposable.Dispose);
            }
        }

        _pump = null;
        _readback = null;
        _codecApi = null;
        _deviceManager = null;
        _transform = null;
        _pending.Clear();
    }

    private static void TryRelease(ILog log, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.Warn($"释放编码器原生对象时出错:{ex.GetType().Name}:{ex.Message}");
        }
    }

    private static string DescribeFailure(Exception exception) => exception switch
    {
        EncoderException encoder => encoder.Message,
        SharpGenException sharpGen => $"绑定层调用失败:{CodecApi.Describe(sharpGen.ResultCode.Code)} {FirstLine(sharpGen.Message)}",
        _ => $"{exception.GetType().Name}:{exception.Message}",
    };

    private static string FirstLine(string message)
    {
        var lineBreak = message.IndexOf('\n');
        return lineBreak < 0 ? message : message[..lineBreak];
    }
}
