using System.Diagnostics;
using System.Runtime.Versioning;
using Qingniao.Core.Capture;
using Qingniao.Core.Logging;
using SharpGen.Runtime;
using Vortice.DXGI;
using Vortice.Direct3D11;

namespace Qingniao.Core.Encode;

/// <summary>
/// 已绑定编码会话实际生效的设置(每一项都经 ICodecAPI 回读校验;见 <see cref="MediaFoundationH264Encoder.Settings"/>)。
/// </summary>
/// <param name="RateControlMode">码率控制模式:<see cref="Cbr"/>(eAVEncCommonRateControlMode_CBR = 0)。</param>
/// <param name="BitrateBps">实际生效的目标码率(bit/s;驱动取整在 1% 以内)。</param>
/// <param name="GopSize">GOP 长度(两个关键帧之间的最大帧数),本实现恒为 30。</param>
/// <param name="BFrameCountSetToZero">驱动提供 B 帧数属性(CODECAPI_AVEncMPVDefaultBPictureCount)且已置 0;
/// <c>false</c> 表示驱动没有该属性,无 B 帧仅靠低延迟模式保证。</param>
/// <param name="CanForceKeyFrame">是否可按需强制关键帧(CODECAPI_AVEncVideoForceKeyFrame)。</param>
public sealed record EncoderSettings(
    uint RateControlMode,
    int BitrateBps,
    uint GopSize,
    bool BFrameCountSetToZero,
    bool CanForceKeyFrame)
{
    /// <summary>eAVEncCommonRateControlMode_CBR = 0(恒定码率;codecapi.h 里的 1 是 PeakConstrainedVBR,不是 CBR)。</summary>
    public const uint Cbr = 0;
}

/// <summary>
/// Media Foundation H.264 编码器(M2-T6):NV12 GPU 纹理进、单帧聚合的 H.264 NAL 字节出,采集时间戳原样透传。
/// </summary>
/// <remarks>
/// <para><b>选路(裁定 MFT-R1)</b>:<see cref="ConfigureAsync"/> 经枚举缝取候选——<c>MFTEnumEx</c> 无类型过滤的硬件枚举在前、
/// 内置软编 <c>H264 Encoder MFT</c> 兜底在后;真正绑定发生在首帧(那时才知道帧纹理所在的 D3D11 设备):
/// 逐候选激活后协商 NV12→H264 并应用低延迟配置,任一步失败即否决该候选并试下一个,首个成功者胜出;
/// 硬件候选全部被否决就用软编(<see cref="ActiveCandidate"/>/<see cref="IsHardwareEncoder"/> 可查)。
/// 被否决的候选及原因见 <see cref="CandidateFailures"/>,全部失败抛 <see cref="EncoderException"/>(列出每个候选的原因);
/// 绑定或编码失败后编码器不可再用,后续调用一律抛 <see cref="EncoderException"/>(携带同一原因)。</para>
/// <para><b>设备共享</b>:不另建设备。会话绑定到创建帧纹理的那台 D3D11 设备(经 QueryInterface 持有自己的引用),硬件 MFT 经
/// <see cref="MediaFoundation.IMFDXGIDeviceManager"/> 共享它。帧来自别的设备时(采集会话静默重建会换设备,尺寸不变时
/// 不触发 Resized)整体重建会话,新会话首帧为关键帧;见 <see cref="RebindCount"/>。</para>
/// <para><b>分辨率变化</b>:MVP 在 Resized 时结束会话,编码器不做中途重配置——帧尺寸与配置不符直接抛
/// <see cref="InvalidOperationException"/>;需要新分辨率就新建编码器。</para>
/// <para><b>低延迟配置</b>:<c>MF_LOW_LATENCY=1</c>、<c>CODECAPI_AVLowLatencyMode=1</c>、无 B 帧、CBR、GOP=30,
/// 每项写入后回读校验,失败即否决候选,绝不静默(详见 <c>H264EncoderSession</c>)。</para>
/// <para><b>时间戳</b>:<see cref="EncodedFrame.CaptureTimestampTicks"/> 原样透传;输出按输入顺序到达,
/// 编码器管线深度大于 1 时某次调用可能返回 <c>null</c>,对应输出随之后的帧到达。会话结束时仍在管线里的尾部帧不排空。</para>
/// <para><b>线程</b>:调用之间由闸串行化;事件等待是真正的异步等待,不占线程;<see cref="DisposeAsync"/> 会中断在途的编码调用
/// (抛 <see cref="ObjectDisposedException"/>)。日志只含候选名、结果码与尺寸,不含屏幕内容。</para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class MediaFoundationH264Encoder : IVideoEncoder
{
    /// <summary>日志组件名。</summary>
    public const string ComponentName = "encoder";

    /// <summary>等待 MFT 事件的上限:超时视为编码器失去响应,抛 <see cref="EncoderException"/>(不无限挂起)。</summary>
    public static readonly TimeSpan EventWaitTimeout = TimeSpan.FromSeconds(5);

    private readonly ILog _log;
    private readonly Func<IReadOnlyList<IEncoderActivation>> _enumerate;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new(); // 仅作同步原语,有意不 Dispose:释放后仍可能有在途调用读取它
    private readonly TaskCompletionSource _disposeCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Queue<EncodedFrame> _backlog = new();
    private IReadOnlyList<EncoderCandidateFailure> _candidateFailures = []; // 绑定结束后整体替换(不可变快照,读方无锁)

    private EncodeConfig? _configuration;
    private IReadOnlyList<EncoderCandidate> _candidates = [];
    private IReadOnlyList<IEncoderActivation> _activations = []; // 尚未激活的候选句柄:首帧绑定时消费,释放时归还
    private H264EncoderSession? _session; // 仅持闸期间读写
    private Exception? _fault; // 仅持闸期间读写:绑定或编码失败后,后续调用一律抛
    private int _disposed;
    private long _inputFrameCount;
    private long _outputFrameCount;
    private long _keyFrameCount;
    private long _rebindCount;

    /// <summary>创建编码器:候选来自真实枚举(无过滤硬件枚举 + 内置软编兜底)。</summary>
    /// <param name="log">日志;null 时取组件 <see cref="ComponentName"/>。</param>
    public MediaFoundationH264Encoder(ILog? log = null)
        : this(log ?? Log.ForComponent(ComponentName), EncoderCapabilities.EnumerateCandidates)
    {
    }

    /// <summary>测试缝(裁定 R-P5):注入枚举委托——真实实现包装 MFTEnumEx,单元测试以假枚举编排候选。</summary>
    internal MediaFoundationH264Encoder(ILog log, Func<IReadOnlyList<IEncoderActivation>> enumerate)
    {
        _log = log;
        _enumerate = enumerate;
    }

    /// <summary>当前配置;<see cref="ConfigureAsync"/> 成功前为 null。</summary>
    public EncodeConfig? Configuration => _configuration;

    /// <summary>配置时探测到的候选(硬件在前、软编在后)。候选 ≠ 可用:可用性以首帧绑定时的协商为准。</summary>
    public IReadOnlyList<EncoderCandidate> Candidates => _candidates;

    /// <summary>已绑定的编码器候选;首帧绑定成功前(或释放后)为 null。</summary>
    public EncoderCandidate? ActiveCandidate => Volatile.Read(ref _session)?.Candidate;

    /// <summary>已绑定的是否硬件编码器(软编兜底时为 false)。</summary>
    public bool IsHardwareEncoder => Volatile.Read(ref _session)?.IsHardware == true;

    /// <summary>当前会话实际生效的设置(全部经回读校验);首帧绑定成功前(或释放后)为 null。</summary>
    public EncoderSettings? Settings => Volatile.Read(ref _session)?.Settings;

    /// <summary>最近一次绑定中被否决的候选及原因(按尝试顺序;首个候选即成功时为空)。</summary>
    public IReadOnlyList<EncoderCandidateFailure> CandidateFailures => Volatile.Read(ref _candidateFailures);

    /// <summary>已提交的输入帧数(含尚未产出的)。</summary>
    public long InputFrameCount => Interlocked.Read(ref _inputFrameCount);

    /// <summary>已产出的编码帧数。</summary>
    public long OutputFrameCount => Interlocked.Read(ref _outputFrameCount);

    /// <summary>已产出的关键帧数。</summary>
    public long KeyFrameCount => Interlocked.Read(ref _keyFrameCount);

    /// <summary>因帧设备变化而重建编码会话的次数。</summary>
    public long RebindCount => Interlocked.Read(ref _rebindCount);

    /// <inheritdoc />
    public async Task ConfigureAsync(EncodeConfig config, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(IsDisposed(), this);
        ArgumentNullException.ThrowIfNull(config);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed(), this);
            if (_configuration is not null)
            {
                if (_configuration != config)
                {
                    throw new InvalidOperationException(
                        $"编码器已按 {_configuration.Width}x{_configuration.Height}@{_configuration.Fps}/{_configuration.BitrateKbps}kbps 配置;" +
                        "分辨率或参数变化在 MVP 结束会话后新建编码器,不支持中途重配置。");
                }

                return; // 相同配置重复调用:空操作
            }

            MediaFoundationPlatform.EnsureStarted();
            var activations = EncoderCapabilities.OrderHardwareFirst(_enumerate());
            if (activations.Count == 0)
            {
                _log.Error("没有可用的 H.264 编码器:硬件枚举为空,且本机没有内置软编 H264 Encoder MFT");
                throw new EncoderException("没有可用的 H.264 编码器候选:硬件枚举为空,且本机没有内置软编 H264 Encoder MFT。");
            }

            _candidates = activations.Select(activation => activation.Candidate).ToArray();
            _activations = activations; // 保留到首帧绑定
            _configuration = config;
            _log.Info(
                $"H264 编码候选 {activations.Count} 个(硬件优先):{string.Join(" | ", _candidates.Select(EncoderCapabilities.Describe))};" +
                $"配置 {config.Width}x{config.Height}(码流 {config.CodedWidth}x{config.CodedHeight})@{config.Fps}fps {config.BitrateKbps}kbps");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<EncodedFrame?> EncodeAsync(CaptureFrame frame, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(IsDisposed(), this);
        ArgumentNullException.ThrowIfNull(frame);
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await EncodeCoreAsync(frame, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(MediaFoundationH264Encoder), "编码器已释放,在途的编码调用被中断。");
        }
        finally
        {
            frame.Dispose(); // 契约:EncodeAsync 取得帧的所有权——成功、返回 null、抛出,一律在返回前释放
        }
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
            _lifetimeCts.Cancel(); // 让在途编码的事件等待立即结束
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                ReleaseSession();
                ReleaseActivations();
                _backlog.Clear();
                _candidates = [];
                _log.Info(
                    $"H264 编码器已释放:输入 {InputFrameCount} 输出 {OutputFrameCount} 关键帧 {KeyFrameCount} 重绑 {RebindCount}");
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

    private async ValueTask<EncodedFrame?> EncodeCoreAsync(CaptureFrame frame, CancellationToken cancellationToken)
    {
        if (_fault is { } fault)
        {
            throw new EncoderException($"编码器已因先前的失败不可用:{fault.Message}", 0, fault);
        }

        var config = _configuration ?? throw new InvalidOperationException("编码器尚未配置:请先调用 ConfigureAsync。");
        var texture = ValidateFrame(frame, config);

        var session = _session;
        if (session is null || !session.IsBoundTo(texture))
        {
            session = Rebind(texture, config);
        }

        // 以会话实际接受的输入计数:提交前失败(如等待超时)的帧不算输入
        var submittedBefore = session.InputCount;
        IReadOnlyList<EncodedFrame> outputs;
        try
        {
            outputs = await session
                .EncodeAsync(texture, frame.CaptureTimestampTicks, frame.IsKeyframeCandidate || session.InputCount == 0, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is EncoderException or SharpGenException)
        {
            _fault = ex; // 编码失败(会话已失效)同样使编码器不可再用
            throw;
        }
        finally
        {
            Interlocked.Add(ref _inputFrameCount, session.InputCount - submittedBefore);
        }

        Interlocked.Add(ref _outputFrameCount, outputs.Count);
        foreach (var output in outputs)
        {
            if (output.KeyFrame)
            {
                Interlocked.Increment(ref _keyFrameCount);
            }

            _backlog.Enqueue(output);
        }

        // 每次调用至多返回一帧;同次多出的输出由后续调用先于新帧输出返回
        return _backlog.Count > 0 ? _backlog.Dequeue() : null;
    }

    private static ID3D11Texture2D ValidateFrame(CaptureFrame frame, EncodeConfig config)
    {
        if (frame.Width != config.Width || frame.Height != config.Height)
        {
            throw new InvalidOperationException(
                $"帧尺寸 {frame.Width}x{frame.Height} 与配置 {config.Width}x{config.Height} 不符:" +
                "分辨率变化在 MVP 结束会话(采集 Resized 时由会话助手发 SessionEnded),编码器不支持中途重配置。");
        }

        var texture = frame.Texture;
        var description = texture.Description;
        if (description.Format != Format.NV12)
        {
            throw new ArgumentException($"帧纹理须为 NV12,实际为 {description.Format}。", nameof(frame));
        }

        if (description.Width != (uint)config.CodedWidth || description.Height != (uint)config.CodedHeight)
        {
            throw new ArgumentException(
                $"帧纹理为 {description.Width}x{description.Height},与配置的偶数对齐尺寸 {config.CodedWidth}x{config.CodedHeight} 不符。", nameof(frame));
        }

        return texture;
    }

    /// <summary>
    /// 首帧或帧设备变化时绑定会话:设备变化时先释放旧会话与旧候选句柄,再重新枚举。
    /// 任何失败(重新枚举出错、全部候选被否决)都使编码器不可再用——以 <see cref="EncoderException"/> 抛出,后续调用给出同一原因。
    /// </summary>
    private H264EncoderSession Rebind(ID3D11Texture2D texture, EncodeConfig config)
    {
        try
        {
            return RebindCore(texture, config);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _fault = ex;
            throw;
        }
    }

    private H264EncoderSession RebindCore(ID3D11Texture2D texture, EncodeConfig config)
    {
        var previous = _session;
        _session = null;
        if (previous is not null)
        {
            var count = Interlocked.Increment(ref _rebindCount);
            _log.Info($"帧来自另一台 D3D11 设备(采集会话重建后换设备):重建 H264 编码会话(第 {count} 次重绑)");
            ReleaseSession(previous);
            ReleaseActivations();
            try
            {
                _activations = EncoderCapabilities.OrderHardwareFirst(_enumerate());
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _log.Error("重新枚举编码器候选失败", ex);
                throw;
            }
        }

        // Bind 在返回或抛出前释放除被选中者之外的全部句柄
        var activations = _activations;
        _activations = [];
        Volatile.Write(ref _candidateFailures, []);

        // 绑定含候选激活与驱动加载:实测 Intel 硬编首帧约 0.4s(逐候选否决 VP9 / H265 后才绑上),记入日志供延迟口径(M2-L)参考
        var failures = new List<EncoderCandidateFailure>();
        var stopwatch = Stopwatch.StartNew();
        H264EncoderSession session;
        try
        {
            session = H264EncoderSession.Bind(_log, config, activations, texture, EventWaitTimeout, _lifetimeCts.Token, failures);
        }
        finally
        {
            Volatile.Write(ref _candidateFailures, failures.ToArray());
        }

        stopwatch.Stop();
        _log.Info($"H264 编码会话绑定耗时 {stopwatch.Elapsed.TotalMilliseconds:F0} ms(被否决候选 {failures.Count} 个)");
        Volatile.Write(ref _session, session);
        return session;
    }

    private void ReleaseSession(H264EncoderSession? session = null)
    {
        var current = session ?? Interlocked.Exchange(ref _session, null);
        if (current is null)
        {
            return;
        }

        try
        {
            current.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Error("释放 H264 编码会话失败", ex);
        }
    }

    private void ReleaseActivations()
    {
        var activations = _activations;
        _activations = [];
        foreach (var activation in activations)
        {
            activation.Dispose();
        }
    }

    private bool IsDisposed() => Volatile.Read(ref _disposed) != 0;
}
