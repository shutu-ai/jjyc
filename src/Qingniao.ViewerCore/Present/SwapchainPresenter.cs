using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Qingniao.Core.Logging;
using SharpGen.Runtime;
using Vortice;
using Vortice.DXGI;
using Vortice.Direct3D11;

namespace Qingniao.ViewerCore.Present;

/// <summary>
/// waitable 交换链呈现器(M2-T9):NV12 解码纹理经 <see cref="ID3D11VideoProcessor"/> 在 GPU 上转成 RGB 画进交换链后缓冲
/// (YUV 转换不入 CPU),再 <c>Present</c>。低延迟的两道闸:
/// <list type="number">
/// <item><b>最大帧延迟 = 1</b>(<c>IDXGISwapChain2.MaximumFrameLatency</c>,写入后回读校验):交换链里至多排 1 帧。</item>
/// <item><b>帧延迟等待对象</b>(<c>IDXGISwapChain2.FrameLatencyWaitableObject</c>,创建标志 <c>FrameLatencyWaitableObject</c>,
/// 需 flip 模型):每帧呈现<b>之前</b>先等它——它在上一帧被显示端取走时发出信号(与 VBlank 同步),所以画面内容取的是此刻
/// 最新解出的帧,而不是先提交再干等;<c>Present(0)</c> 同步间隔 0,不入垂直同步队列(设计 §8.4)。
/// 等待有上限(<see cref="FrameWaitTimeout"/>):窗口被遮挡 / 最小化时显示端不来取帧,泵也不能被卡死。</item>
/// </list>
/// <para><b>画面</b>:输入按 NV12、BT.709、有限范围 16–235 解读(与 T5 采集转换器的输出契约互逆),输出 RGB 全范围、BT.709
/// (与 T5 的输入契约互逆)。取样矩形 = 解码帧的画面尺寸(显示光圈,裁掉宏块补边),拉伸到整个后缓冲——不保持宽高比,
/// 与 T8 的鼠标映射(相对被采集屏幕归一化)保持一致。</para>
/// <para><b>尺寸</b>:构造时按窗口当前客户区建交换链;<see cref="EnsureSize"/> 尺寸变化即<b>重建</b>交换链(简报要求的做法;
/// 不用 ResizeBuffers——尖刺实测持有过引用后它返回 E_INVALIDARG,重建简单且确定)。</para>
/// <para><b>COM 生命周期</b>(每个包装器恰好释放一次;绑定层不经终结器释放,漏释放即永久泄漏):
/// <list type="bullet">
/// <item>设备:独占构造(单参构造自建,归本类释放)或借用(双参构造,调用方持有);全程只借用 <c>ImmediateContext</c> 包装器。</item>
/// <item>构造期取得:IDXGIFactory2 → ID3D11VideoDevice / ID3D11VideoContext(各 QueryInterface 一次,独占引用)→ 首个交换链。
/// 中途失败:已取得的逆序就地释放,自建设备一并释放。</item>
/// <item>每套(源尺寸 × 目标尺寸)一个 <see cref="VideoProcessorSet"/>(枚举器 + 处理器,独占引用):尺寸变化即释放旧的建新的。</item>
/// <item>每帧:后缓冲 <c>GetBuffer</c>(每次调用返回独占引用,尖刺实测引用计数 +1)→ 输入视图 → 输出视图,用毕即释放;
/// <see cref="DecodedFrame"/> 随 Present 释放。</item>
/// <item>交换链重建 / <see cref="Dispose"/>:等待句柄的包装器(不拥有句柄——帧延迟等待对象的句柄归交换链所有,不得关闭)→
/// 交换链 → 处理器套 → 视频上下文 → 视频设备 → 工厂 →(自建的)设备。</item>
/// </list></para>
/// <para>DPI 感知(per-monitor v2)由宿主声明(WPF 的 app.manifest);本类只认像素。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SwapchainPresenter : IFramePresenter
{
    /// <summary>日志组件名。</summary>
    public const string ComponentName = "presenter";

    /// <summary>交换链里至多排队的帧数(低延迟:至多 1 帧)。</summary>
    public const uint MaximumFrameLatency = 1;

    /// <summary>等帧延迟等待对象的上限:约两个刷新周期(60 Hz);显示端不来取帧(窗口被遮挡)时不再干等,照常提交。</summary>
    public static readonly TimeSpan FrameWaitTimeout = TimeSpan.FromMilliseconds(50);

    /// <summary>后缓冲格式(8 位 BGRA,DXGI flip 模型的常规格式)。</summary>
    public const Format BackBufferFormat = Format.B8G8R8A8_UNorm;

    private const uint BufferCount = 2;

    private readonly ILog _log;
    private IntPtr _windowHandle;
    private readonly ID3D11Device _device;
    private readonly bool _ownsDevice;
    private readonly object _gate = new();

    private IDXGIFactory2? _factory;
    private ID3D11VideoDevice? _videoDevice;
    private ID3D11VideoContext? _videoContext;
    private VideoProcessorSet? _processorSet;
    private IDXGISwapChain2? _swapChain;
    private WaitHandle? _frameLatencyWait;
    private int _width;
    private int _height;
    private int _rebuildCount;
    private long _presentedCount;
    private long _droppedCount;
    private bool _disposed;

    /// <summary>创建呈现器并自建 D3D11 设备(查看端通常用双参构造与解码器共用一台设备)。</summary>
    /// <param name="windowHandle">宿主窗口句柄(渲染区的 HWND)。</param>
    /// <param name="log">日志;null 时用 <see cref="Log.ForComponent"/>(组件名 <see cref="ComponentName"/>)。</param>
    public SwapchainPresenter(IntPtr windowHandle, ILog? log = null)
    {
        _log = log ?? Log.ForComponent(ComponentName);
        _ownsDevice = true;
        _device = ViewerGraphicsDevice.Create(_log);
        try
        {
            Initialize(windowHandle);
        }
        catch
        {
            Release();
            throw;
        }
    }

    /// <summary>创建呈现器,借用 <paramref name="device"/>(须与解码器是同一台设备;调用方持有并负责释放)。</summary>
    /// <param name="windowHandle">宿主窗口句柄(渲染区的 HWND)。</param>
    /// <param name="device">D3D11 设备(借用,不释放)。</param>
    /// <param name="log">日志;null 时用 <see cref="Log.ForComponent"/>(组件名 <see cref="ComponentName"/>)。</param>
    public SwapchainPresenter(IntPtr windowHandle, ID3D11Device device, ILog? log = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        _log = log ?? Log.ForComponent(ComponentName);
        _ownsDevice = false;
        _device = device;
        try
        {
            Initialize(windowHandle);
        }
        catch
        {
            Release();
            throw;
        }
    }

    /// <summary>当前输出尺寸(像素;尚无交换链时为 0)。</summary>
    public int Width => _width;

    /// <summary>当前输出高度(像素;尚无交换链时为 0)。</summary>
    public int Height => _height;

    /// <summary>是否有可呈现的交换链(尺寸非 0)。</summary>
    public bool HasSwapChain => _swapChain is not null;

    /// <summary>已呈现的帧数。</summary>
    public long PresentedCount => Interlocked.Read(ref _presentedCount);

    /// <summary>因尚无交换链而丢弃的帧数。</summary>
    public long DroppedCount => Interlocked.Read(ref _droppedCount);

    /// <summary>交换链被创建 / 重建的次数(含初次)。</summary>
    public int RebuildCount => Volatile.Read(ref _rebuildCount);

    /// <inheritdoc />
    public void EnsureSize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_swapChain is not null && width == _width && height == _height)
            {
                return; // 尺寸不变:不重建
            }

            RebuildSwapChain(width, height);
        }
    }

    /// <inheritdoc />
    public void Present(DecodedFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (_gate)
        {
            ThrowIfDisposed();
            using (frame) // 所有权归本方法:任何出口都释放
            {
                PresentCore(frame);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Release();
        }
    }

    // ---------------------------------------------------------------- 初始化

    private void Initialize(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero)
        {
            throw new ArgumentException("宿主窗口句柄不能为 0(无窗运行请用 ViewClient 的无窗构造)。", nameof(windowHandle));
        }

        _windowHandle = windowHandle;
        using var videoProbe = _device.QueryInterfaceOrNull<ID3D11VideoDevice>();
        if (videoProbe is null)
        {
            // 实测:WARP 等没有视频能力的设备没有 ID3D11VideoDevice——NV12 → RGB 无处可转;不做 CPU 转换兜底(设计 §8.4)
            throw new NotSupportedException("这台 D3D11 设备没有视频处理器(无 ID3D11VideoDevice),无法在 GPU 上把 NV12 转成 RGB 呈现(软件渲染设备不支持查看端呈现)。");
        }

        _videoDevice = _device.QueryInterface<ID3D11VideoDevice>();
        _videoContext = _device.ImmediateContext.QueryInterface<ID3D11VideoContext>(); // 立即上下文包装器是借用引用,不释放;QueryInterface 的结果是独占引用
        _factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);

        // 按窗口当前客户区建首个交换链;客户区还是 0(窗口未排版)则等宿主调 EnsureSize
        var (width, height) = QueryClientSize(windowHandle);
        if (width > 0 && height > 0)
        {
            RebuildSwapChain(width, height);
        }
    }

    private void RebuildSwapChain(int width, int height)
    {
        ReleaseSwapChain();
        if (width == 0 || height == 0)
        {
            _width = 0; // 窗口最小化 / 收起:不呈现,直到宿主再次给出非零尺寸
            _height = 0;
            _log.Debug("呈现器:输出尺寸为 0,交换链已释放");
            return;
        }

        var description = new SwapChainDescription1
        {
            Width = (uint)width,
            Height = (uint)height,
            Format = BackBufferFormat,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = BufferCount,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential, // flip 模型是帧延迟等待对象的前提
            AlphaMode = AlphaMode.Ignore,
            Flags = SwapChainFlags.FrameLatencyWaitableObject,
        };
        using var chain = _factory!.CreateSwapChainForHwnd(_device, _windowHandle, description);
        var swapChain = chain.QueryInterface<IDXGISwapChain2>();
        try
        {
            swapChain.MaximumFrameLatency = MaximumFrameLatency;
            if (swapChain.MaximumFrameLatency != MaximumFrameLatency)
            {
                throw new PresenterException($"交换链最大帧延迟写入后回读值不是 {MaximumFrameLatency}(实际 {swapChain.MaximumFrameLatency}),设置未生效。");
            }

            var waitHandle = swapChain.FrameLatencyWaitableObject;
            if (waitHandle == IntPtr.Zero)
            {
                throw new PresenterException("交换链没有帧延迟等待对象(需 flip 模型 + FrameLatencyWaitableObject 标志)。");
            }

            _frameLatencyWait = new NativeWaitHandle(waitHandle);
            _swapChain = swapChain;
            _width = width;
            _height = height;
            Interlocked.Increment(ref _rebuildCount);
            _log.Info($"交换链已{(RebuildCount == 1 ? "创建" : "重建")}:{width}x{height},最大帧延迟 {MaximumFrameLatency}");
        }
        catch (SharpGenException exception)
        {
            swapChain.Dispose();
            throw new PresenterException($"创建交换链失败({width}x{height}):{Describe(exception.ResultCode.Code)}", exception.ResultCode.Code, exception);
        }
        catch
        {
            swapChain.Dispose();
            throw;
        }
    }

    // ---------------------------------------------------------------- 呈现

    private void PresentCore(DecodedFrame frame)
    {
        var swapChain = _swapChain;
        if (swapChain is null)
        {
            Interlocked.Increment(ref _droppedCount); // 尚无尺寸:丢弃这一帧,不抛
            return;
        }

        // 1. 等上一帧被显示端取走(至多排 1 帧);有上限,窗口被遮挡时也不卡死
        _frameLatencyWait?.WaitOne(FrameWaitTimeout);

        try
        {
            // 2. 后缓冲(独占引用,随 using 释放)
            using var backBuffer = swapChain.GetBuffer<ID3D11Texture2D>(0);

            // 3. 视频处理器:源画面矩形(显示光圈)→ 整个后缓冲
            var set = EnsureProcessorSet(frame.Width, frame.Height); // 套内的枚举器 / 处理器构造成功后非空
            using var inputView = _videoDevice!.CreateVideoProcessorInputView(
                frame.Texture,
                set.Enumerator!,
                new VideoProcessorInputViewDescription
                {
                    ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                    Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = (uint)frame.ArraySlice },
                });
            using var outputView = _videoDevice.CreateVideoProcessorOutputView(
                backBuffer,
                set.Enumerator!,
                new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
            _videoContext!.VideoProcessorSetStreamSourceRect(set.Processor!, 0, true, new RawRect(0, 0, frame.Width, frame.Height));
            var streams = new[]
            {
                new VideoProcessorStream { Enable = true, InputFrameOrField = 0, InputSurface = inputView },
            };
            var blt = _videoContext.VideoProcessorBlt(set.Processor!, outputView, 0, streams);
            if (blt.Failure)
            {
                throw new PresenterException($"视频处理器 NV12 → RGB 转换失败:{Describe(blt.Code)}", blt.Code);
            }

            // 4. 同步间隔 0:不入垂直同步队列,节拍由上面的帧延迟等待对象把关
            var present = swapChain.Present(0, PresentFlags.None);
            if (present.Failure)
            {
                throw new PresenterException($"IDXGISwapChain::Present 失败:{Describe(present.Code)}", present.Code);
            }

            Interlocked.Increment(ref _presentedCount);
        }
        catch (SharpGenException exception)
        {
            throw new PresenterException($"呈现失败:{Describe(exception.ResultCode.Code)}", exception.ResultCode.Code, exception);
        }
    }

    /// <summary>取与(源画面尺寸 × 目标尺寸)对应的处理器套;尺寸变了就换一套。</summary>
    private VideoProcessorSet EnsureProcessorSet(int sourceWidth, int sourceHeight)
    {
        if (_processorSet is null || !_processorSet.Matches(sourceWidth, sourceHeight, _width, _height))
        {
            _processorSet?.Dispose();
            _processorSet = new VideoProcessorSet(_videoDevice!, _videoContext!, sourceWidth, sourceHeight, _width, _height);
        }

        return _processorSet;
    }

    private void ReleaseSwapChain()
    {
        _frameLatencyWait?.Dispose(); // 不拥有句柄:只回收包装器
        _frameLatencyWait = null;
        _swapChain?.Dispose();
        _swapChain = null;
    }

    /// <summary>释放次序见类注释;幂等;单个释放失败记日志后继续。</summary>
    private void Release()
    {
        TryRelease(ReleaseSwapChain);
        if (_processorSet is not null)
        {
            TryRelease(_processorSet.Dispose);
        }

        _processorSet = null;
        if (_videoContext is not null)
        {
            TryRelease(_videoContext.Dispose);
        }

        if (_videoDevice is not null)
        {
            TryRelease(_videoDevice.Dispose);
        }

        if (_factory is not null)
        {
            TryRelease(_factory.Dispose);
        }

        if (_ownsDevice)
        {
            TryRelease(_device.Dispose);
        }

        _videoContext = null;
        _videoDevice = null;
        _factory = null;
        _width = 0;
        _height = 0;
    }

    private void TryRelease(Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Warn($"释放呈现器原生对象时出错:{exception.GetType().Name}:{exception.Message}");
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private static string Describe(int resultCode)
    {
        var apiCode = new Result(resultCode).ApiCode;
        return apiCode.Length > 0 ? $"0x{resultCode:X8}({apiCode})" : $"0x{resultCode:X8}";
    }

    private static (int Width, int Height) QueryClientSize(IntPtr windowHandle)
    {
        if (!GetClientRect(windowHandle, out var rect))
        {
            return (0, 0);
        }

        return (Math.Max(0, rect.Right - rect.Left), Math.Max(0, rect.Bottom - rect.Top));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr window, out NativeRect rect);

    /// <summary>
    /// 包着一个不拥有的内核等待句柄的 <see cref="WaitHandle"/>(只能等,不关闭句柄):交换链的帧延迟等待对象的句柄归交换链所有。
    /// </summary>
    private sealed class NativeWaitHandle : WaitHandle
    {
        public NativeWaitHandle(IntPtr handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: false);
    }

    /// <summary>
    /// 一套视频处理器(枚举器 + 处理器),对应固定的源画面尺寸 × 目标尺寸。
    /// <see cref="D3D11_VIDEO_PROCESSOR_COLOR_SPACE"/> 各字段的取值与 d3d11.h 的位域逐位对应(与 T5 的 BgraToNv12Converter 同一组名字):
    /// Usage 位 0、RGB_Range 位 1、YCbCr_Matrix 位 2、YCbCr_xvYCC 位 3、Nominal_Range 位 4–5。
    /// </summary>
    private sealed class VideoProcessorSet : IDisposable
    {
        private const uint UsagePlayback = 0;            // D3D11_VIDEO_PROCESSOR_USAGE_PLAYBACK
        private const uint RgbFullRange0To255 = 0;       // RGB_Range:全范围 0–255(仅对 RGB 侧有意义)
        private const uint MatrixBt709 = 1;              // YCbCr_Matrix:BT.709
        private const uint XvYccDisabled = 0;
        private const uint NominalRange16To235 = 1;      // D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235
        private const uint NominalRange0To255 = 2;       // D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255

        private readonly int _sourceWidth;
        private readonly int _sourceHeight;
        private readonly int _targetWidth;
        private readonly int _targetHeight;

        public VideoProcessorSet(
            ID3D11VideoDevice videoDevice,
            ID3D11VideoContext videoContext,
            int sourceWidth,
            int sourceHeight,
            int targetWidth,
            int targetHeight)
        {
            _sourceWidth = sourceWidth;
            _sourceHeight = sourceHeight;
            _targetWidth = targetWidth;
            _targetHeight = targetHeight;
            try
            {
                Enumerator = videoDevice.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription
                {
                    InputFrameFormat = VideoFrameFormat.Progressive,
                    InputFrameRate = new Rational(60, 1),
                    InputWidth = (uint)sourceWidth,
                    InputHeight = (uint)sourceHeight,
                    OutputFrameRate = new Rational(60, 1),
                    OutputWidth = (uint)targetWidth,
                    OutputHeight = (uint)targetHeight,
                    Usage = VideoUsage.OptimalSpeed,
                });
                var inputSupport = Enumerator.CheckVideoProcessorFormat(Format.NV12);
                var outputSupport = Enumerator.CheckVideoProcessorFormat(BackBufferFormat);
                if (!inputSupport.HasFlag(VideoProcessorFormatSupport.Input) || !outputSupport.HasFlag(VideoProcessorFormatSupport.Output))
                {
                    throw new NotSupportedException($"视频处理器不支持 NV12 → {BackBufferFormat} 转换(输入 {inputSupport}、输出 {outputSupport})。");
                }

                Processor = videoDevice.CreateVideoProcessor(Enumerator, 0);
                videoContext.VideoProcessorSetStreamFrameFormat(Processor, 0, VideoFrameFormat.Progressive);
                videoContext.VideoProcessorSetStreamAutoProcessingMode(Processor, 0, false); // 不做驱动自作主张的增强,画面如实
                videoContext.VideoProcessorSetStreamColorSpace(Processor, 0, new VideoProcessorColorSpace
                {
                    Usage = UsagePlayback,
                    RGB_Range = RgbFullRange0To255,
                    YCbCr_Matrix = MatrixBt709,
                    YCbCr_xvYCC = XvYccDisabled,
                    Nominal_Range = NominalRange16To235, // 解码纹理:NV12、BT.709、有限范围(T5 / T6 的色彩契约)
                });
                videoContext.VideoProcessorSetOutputColorSpace(Processor, new VideoProcessorColorSpace
                {
                    Usage = UsagePlayback,
                    RGB_Range = RgbFullRange0To255,
                    YCbCr_Matrix = MatrixBt709,
                    YCbCr_xvYCC = XvYccDisabled,
                    Nominal_Range = NominalRange0To255, // 后缓冲:RGB 全范围(与 T5 的桌面输入契约互逆)
                });
                videoContext.VideoProcessorSetStreamDestRect(Processor, 0, false, null); // 拉伸到整个输出
                videoContext.VideoProcessorSetOutputTargetRect(Processor, false, null);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>枚举器(独占引用;构造成功后非空)。</summary>
        public ID3D11VideoProcessorEnumerator? Enumerator { get; private set; }

        /// <summary>处理器(独占引用;构造成功后非空)。</summary>
        public ID3D11VideoProcessor? Processor { get; private set; }

        public bool Matches(int sourceWidth, int sourceHeight, int targetWidth, int targetHeight) =>
            sourceWidth == _sourceWidth && sourceHeight == _sourceHeight && targetWidth == _targetWidth && targetHeight == _targetHeight;

        public void Dispose()
        {
            Processor?.Dispose();
            Enumerator?.Dispose();
            Processor = null;
            Enumerator = null;
        }
    }
}
