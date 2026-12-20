using System.Runtime.Versioning;
using Qingniao.Core.Encode;
using Vortice.Direct3D11;

namespace Qingniao.ViewerCore;

/// <summary>
/// 视频解码器(M2-T9):H.264 码流帧进(<see cref="EncodedFrame"/>,与 T6 同构),NV12 GPU 纹理出。实现与测试替身共同遵守:
/// <list type="bullet">
/// <item>按码流顺序提交帧(SPS / PPS 在关键帧处带内,解码器从码流自己取画面尺寸,<see cref="EncodedFrame.Width"/> / <see cref="EncodedFrame.Height"/>
/// 可为 0)。会话的第一个输入应是关键帧;不是的话解码器不出帧、不报错。</item>
/// <item>返回 <c>null</c> 表示"这一帧暂无输出":无效 / 非法的 NAL、没有参考帧的差分帧、或解码器管线深度大于 1。不是错误;
/// 无效输入<b>不抛异常</b>,解码器保持可用,随后合法的关键帧到达即恢复。</item>
/// <item><see cref="DecodedFrame"/> 的纹理归返回的帧所有,调用方用毕必须 <see cref="DecodedFrame.Dispose"/>(绑定层不经终结器释放,
/// 漏释放即永久泄漏显存)。</item>
/// <item>解码器级故障(不可恢复的原生错误)抛 <see cref="DecoderException"/>;调用方取消抛 <see cref="OperationCanceledException"/>,
/// 已提交的输入不受影响。</item>
/// <item><see cref="DisposeAsync"/> 幂等;释放后任何调用抛 <see cref="ObjectDisposedException"/>。</item>
/// </list>
/// </summary>
public interface IVideoDecoder : IAsyncDisposable
{
    /// <summary>解码一帧:返回这一帧(或此前积压的某帧)的 NV12 输出;暂无输出返回 <c>null</c>。</summary>
    /// <param name="frame">码流帧(Annex B 字节,发送端域采集时间戳原样透传)。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="DecoderException">解码器不可用或遇到不可恢复的原生错误。</exception>
    ValueTask<DecodedFrame?> DecodeAsync(EncodedFrame frame, CancellationToken cancellationToken);
}

/// <summary>
/// 解码出的一帧(M2-T9):NV12 GPU 纹理 + 发送端域采集时间戳 + 画面尺寸。
/// </summary>
/// <remarks>
/// <para><b>所有权</b>:帧持有纹理包装器的唯一引用,随帧移交调用方,用毕必须 <see cref="Dispose"/>;释放后再取
/// <see cref="Texture"/> 抛 <see cref="ObjectDisposedException"/>,避免调用方碰到已失效的 COM 包装器。</para>
/// <para><b>画面与纹理</b>:<see cref="Width"/> × <see cref="Height"/> 是<b>画面</b>尺寸(解码器输出媒体类型的显示光圈,
/// 裁掉宏块对齐的补边),<see cref="Texture"/> 可以比画面大;呈现端按画面矩形取样。<see cref="ArraySlice"/> 是画面在纹理里的
/// 数组切片(硬解输出是解码器的表面环,一个数组纹理的多个切片;软件路径是独立纹理,切片恒为 0)。</para>
/// <para><see cref="CaptureTimestampTicks"/> 仅发送端域内使用(帧间隔 / 抖动),禁止跨机求差(M2-G)。</para>
/// <para><see cref="ToString"/> 刻意不输出纹理:record 默认实现会碰 COM 包装器。</para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed record DecodedFrame : IDisposable
{
    private ID3D11Texture2D? _texture;

    /// <summary>创建解码帧,接管 <paramref name="texture"/> 的唯一引用。</summary>
    /// <param name="texture">NV12 GPU 纹理(可为纹理数组,画面位于 <paramref name="arraySlice"/>)。</param>
    /// <param name="width">画面宽度(像素,不超过纹理宽度)。</param>
    /// <param name="height">画面高度(像素,不超过纹理高度)。</param>
    /// <param name="captureTimestampTicks">对应输入帧的采集时间戳(发送端域,原样透传)。</param>
    /// <param name="arraySlice">画面所在的数组切片。</param>
    /// <param name="isKeyFrame">是否关键帧(输出样本带 MFSampleExtension_CleanPoint)。</param>
    public DecodedFrame(
        ID3D11Texture2D texture,
        int width,
        int height,
        long captureTimestampTicks,
        int arraySlice = 0,
        bool isKeyFrame = false)
    {
        ArgumentNullException.ThrowIfNull(texture);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegative(arraySlice);
        _texture = texture;
        Width = width;
        Height = height;
        CaptureTimestampTicks = captureTimestampTicks;
        ArraySlice = arraySlice;
        KeyFrame = isKeyFrame;
    }

    /// <summary>NV12 GPU 纹理(画面位于 <see cref="ArraySlice"/>;纹理可比画面大)。帧释放后访问抛
    /// <see cref="ObjectDisposedException"/>。</summary>
    public ID3D11Texture2D Texture => _texture
        ?? throw new ObjectDisposedException(nameof(DecodedFrame), "解码帧已释放,纹理不可再用。");

    /// <summary>画面宽度(像素)。</summary>
    public int Width { get; }

    /// <summary>画面高度(像素)。</summary>
    public int Height { get; }

    /// <summary>采集时刻的刻度(发送端域,原样透传;禁止跨机求差,M2-G)。</summary>
    public long CaptureTimestampTicks { get; }

    /// <summary>画面所在的纹理数组切片。</summary>
    public int ArraySlice { get; }

    /// <summary>是否关键帧。</summary>
    public bool KeyFrame { get; }

    /// <summary>帧是否已释放。</summary>
    public bool IsDisposed => _texture is null;

    /// <summary>不含纹理包装器的描述(防止 record 默认的 ToString 触碰 COM 包装器)。</summary>
    public override string ToString() =>
        $"DecodedFrame {{ {Width}x{Height}, slice {ArraySlice}{(KeyFrame ? ", 关键帧" : string.Empty)}, CaptureTimestampTicks = {CaptureTimestampTicks}{(IsDisposed ? ", 已释放" : string.Empty)} }}";

    /// <summary>释放纹理引用;幂等。</summary>
    public void Dispose()
    {
        var texture = Interlocked.Exchange(ref _texture, null);
        texture?.Dispose();
    }
}

/// <summary>
/// 解码器错误:本机没有内置解码器、类型协商失败、设备管理器被拒、或解码中遇到不可恢复的原生错误;携带原生结果码(HRESULT)。
/// 消息只含结果码与尺寸类信息,不含任何屏幕内容。
/// </summary>
public sealed class DecoderException : Exception
{
    /// <summary>原生结果码(HRESULT),无法取得时为 0。</summary>
    public int ResultCode { get; }

    /// <summary>创建解码错误。</summary>
    /// <param name="message">诊断信息。</param>
    /// <param name="resultCode">原生结果码。</param>
    /// <param name="innerException">底层异常(如绑定层异常)。</param>
    public DecoderException(string message, int resultCode = 0, Exception? innerException = null)
        : base(message, innerException)
    {
        ResultCode = resultCode;
    }
}
