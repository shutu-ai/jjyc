using System.Runtime.Versioning;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.DXGI;
using Vortice.Direct3D11;

namespace Qingniao.Core.Capture;

/// <summary>
/// GPU 侧 BGRA8 → NV12 转换器(M2-C):用 <see cref="ID3D11VideoProcessor"/> 在 GPU 上完成色彩空间转换与平面重排,
/// 全程纹理 GPU 常驻、不回读 CPU。采集管线把复制出的桌面图像拷入自有的 BGRA 源纹理后调用本转换器,
/// 输出的 NV12 纹理直接交给编码器。
/// </summary>
/// <remarks>
/// <para><b>输出色彩</b>:BT.709 矩阵、limited range(Y 16–235),输入按 RGB 全范围处理。呈现端须用互逆假设
/// (NV12 BT.709 limited → RGB full)还原,两端一致才能色彩往返。</para>
/// <para><b>所有权</b>:借用 <c>device</c>(不释放)与其立即上下文包装器;自行 QueryInterface 并持有视频设备、视频上下文,
/// 连同枚举器、处理器、输入视图各持一份独立引用,<see cref="Dispose"/> 逆序释放。输出视图按帧创建、转换提交完即释放;
/// 输出纹理归调用方(由 <see cref="CaptureFrame"/> 持有)。构造中途失败时已取得的对象就地逆序释放,不外漏。</para>
/// <para><b>转换延迟</b>:未在采集任务内测量。CPU 侧调用只是提交 GPU 命令,真实耗时须用 GPU 时间戳查询测得,
/// 留给 T6 的 Live 实测(以合成纹理循环调用 <see cref="Convert"/>)。</para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class BgraToNv12Converter : IDisposable
{
    /// <summary>输入格式:桌面复制输出的 BGRA8。</summary>
    public const Format SourceFormat = Format.B8G8R8A8_UNorm;

    /// <summary>输出格式:编码器输入的 NV12。</summary>
    public const Format OutputFormat = Format.NV12;

    /// <summary>
    /// 输出(帧)纹理的绑定标志。RenderTarget 是创建视频处理器输出视图的硬性要求;VideoEncoder 供硬件 MFT 直接消费。
    /// </summary>
    public const BindFlags FrameTextureBindFlags = BindFlags.RenderTarget | BindFlags.VideoEncoder;

    /// <summary>输入(BGRA 源)纹理的绑定标志:创建视频处理器输入视图要求 RenderTarget 绑定。</summary>
    public const BindFlags SourceTextureBindFlags = BindFlags.RenderTarget;

    /// <summary>输入色彩空间:RGB 全范围(0–255),BT.709 原色。</summary>
    private static VideoProcessorColorSpace InputColorSpace => new()
    {
        Usage = 0,
        RGB_Range = 0,
        YCbCr_Matrix = 1,
        YCbCr_xvYCC = 0,
        Nominal_Range = 1,
    };

    /// <summary>输出色彩空间:YCbCr limited range(16–235),BT.709。</summary>
    private static VideoProcessorColorSpace OutputColorSpace => new()
    {
        Usage = 0,
        RGB_Range = 0,
        YCbCr_Matrix = 1,
        YCbCr_xvYCC = 0,
        Nominal_Range = 0,
    };

    private readonly ID3D11Device _device;
    private readonly ID3D11VideoDevice _videoDevice;
    private readonly ID3D11VideoContext _videoContext;
    private readonly ID3D11VideoProcessorEnumerator _enumerator;
    private readonly ID3D11VideoProcessor _processor;
    private readonly ID3D11VideoProcessorInputView _inputView;
    private readonly VideoProcessorStream[] _stream;
    private bool _disposed;

    /// <summary>画面宽度(像素,可为奇数)。</summary>
    public int PictureWidth { get; }

    /// <summary>画面高度(像素,可为奇数)。</summary>
    public int PictureHeight { get; }

    /// <summary>NV12 输出纹理宽度(偶数对齐)。</summary>
    public int TextureWidth { get; }

    /// <summary>NV12 输出纹理高度(偶数对齐)。</summary>
    public int TextureHeight { get; }

    /// <summary>
    /// 创建转换器:绑定到固定的 BGRA 源纹理(<paramref name="bgraSource"/>,由调用方持有并负责释放)。
    /// </summary>
    /// <param name="device">创建源纹理的设备;借用,不释放。</param>
    /// <param name="bgraSource">BGRA8 源纹理,须为 <see cref="SourceFormat"/>、以 <see cref="SourceTextureBindFlags"/> 创建。</param>
    /// <param name="pictureWidth">画面像素宽度。</param>
    /// <param name="pictureHeight">画面像素高度。</param>
    /// <exception cref="NotSupportedException">视频处理器不支持 BGRA8 输入或 NV12 输出。</exception>
    public BgraToNv12Converter(ID3D11Device device, ID3D11Texture2D bgraSource, int pictureWidth, int pictureHeight)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(bgraSource);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pictureWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pictureHeight);
        if (bgraSource.Description.Format != SourceFormat)
        {
            throw new ArgumentException($"源纹理须为 {SourceFormat},实际 {bgraSource.Description.Format}。", nameof(bgraSource));
        }

        _device = device;
        PictureWidth = pictureWidth;
        PictureHeight = pictureHeight;
        TextureWidth = (pictureWidth + 1) & ~1;
        TextureHeight = (pictureHeight + 1) & ~1;

        // 取得顺序即所有权顺序;移交字段前若失败,按逆序就地释放,不向调用方泄漏任何引用
        var owned = new List<IDisposable>(5);
        try
        {
            var videoDevice = device.QueryInterface<ID3D11VideoDevice>();
            owned.Add(videoDevice);
            var videoContext = device.ImmediateContext.QueryInterface<ID3D11VideoContext>();
            owned.Add(videoContext);
            var enumerator = videoDevice.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription
            {
                InputFrameFormat = VideoFrameFormat.Progressive,
                InputFrameRate = new Rational(60, 1),
                InputWidth = (uint)pictureWidth,
                InputHeight = (uint)pictureHeight,
                OutputFrameRate = new Rational(60, 1),
                OutputWidth = (uint)TextureWidth,
                OutputHeight = (uint)TextureHeight,
                Usage = VideoUsage.OptimalSpeed,
            });
            owned.Add(enumerator);

            var inputSupport = enumerator.CheckVideoProcessorFormat(SourceFormat);
            var outputSupport = enumerator.CheckVideoProcessorFormat(OutputFormat);
            if (!inputSupport.HasFlag(VideoProcessorFormatSupport.Input) || !outputSupport.HasFlag(VideoProcessorFormatSupport.Output))
            {
                throw new NotSupportedException(
                    $"视频处理器不支持 {SourceFormat}→{OutputFormat} 转换(输入 {inputSupport}、输出 {outputSupport})。");
            }

            var processor = videoDevice.CreateVideoProcessor(enumerator, 0);
            owned.Add(processor);
            var inputView = videoDevice.CreateVideoProcessorInputView(
                bgraSource,
                enumerator,
                new VideoProcessorInputViewDescription { ViewDimension = VideoProcessorInputViewDimension.Texture2D });
            owned.Add(inputView);

            videoContext.VideoProcessorSetStreamFrameFormat(processor, 0, VideoFrameFormat.Progressive);
            videoContext.VideoProcessorSetStreamColorSpace(processor, 0, InputColorSpace);
            videoContext.VideoProcessorSetStreamAutoProcessingMode(processor, 0, false);
            videoContext.VideoProcessorSetOutputColorSpace(processor, OutputColorSpace);
            videoContext.VideoProcessorSetOutputTargetRect(processor, false, null); // 输出覆盖整个目标纹理

            // 所有权移交字段
            _videoDevice = videoDevice;
            _videoContext = videoContext;
            _enumerator = enumerator;
            _processor = processor;
            _inputView = inputView;
            _stream =
            [
                new VideoProcessorStream
                {
                    Enable = true,
                    InputFrameOrField = 0,
                    InputSurface = inputView,
                },
            ];
        }
        catch
        {
            CaptureDisposal.DisposeInReverse(owned.ToArray());
            throw;
        }
    }

    /// <summary>新建一张作为转换输出的 NV12 GPU 纹理(调用方负责释放)。</summary>
    public ID3D11Texture2D CreateFrameTexture()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _device.CreateTexture2D(new Texture2DDescription(
            OutputFormat,
            (uint)TextureWidth,
            (uint)TextureHeight,
            1,
            1,
            FrameTextureBindFlags,
            ResourceUsage.Default,
            CpuAccessFlags.None,
            1,
            0,
            ResourceOptionFlags.None));
    }

    /// <summary>
    /// 把源纹理的内容转换写入 <paramref name="nv12Target"/>(须为 <see cref="CreateFrameTexture"/> 所建的纹理)。
    /// 只提交 GPU 命令,不同步等待;同设备的后续消费者按提交序看到转换结果。
    /// </summary>
    public void Convert(ID3D11Texture2D nv12Target)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(nv12Target);

        using var outputView = _videoDevice.CreateVideoProcessorOutputView(
            nv12Target,
            _enumerator,
            new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
        _videoContext.VideoProcessorBlt(_processor, outputView, 0, _stream).CheckError();
    }

    /// <summary>逆序释放持有的接口引用;幂等。不释放借用的设备与源纹理。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CaptureDisposal.DisposeInReverse(_videoDevice, _videoContext, _enumerator, _processor, _inputView);
    }
}
