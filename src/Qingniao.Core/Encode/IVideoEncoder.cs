using Qingniao.Core.Capture;

namespace Qingniao.Core.Encode;

/// <summary>
/// 视频编码器(M2-T6):NV12 GPU 纹理进、H.264 NAL 字节出。实现(<see cref="MediaFoundationH264Encoder"/> 与测试替身)共同遵守:
/// <list type="bullet">
/// <item>须先 <see cref="ConfigureAsync"/>;未配置即编码抛 <see cref="InvalidOperationException"/>。</item>
/// <item><see cref="EncodeAsync"/> 取得<paramref name="frame"/> 的<b>所有权</b>:无论成功、返回 null 还是抛出,返回前都会释放该帧
/// (绑定层不经终结器释放原生对象,调用方不得再使用该帧)。</item>
/// <item>返回 <c>null</c> 表示"这一帧暂无输出"(编码器管线深度大于 1,输出会随之后的帧到达),不是错误;
/// 调用方取消抛 <see cref="OperationCanceledException"/>,已提交的输入不受影响。</item>
/// <item>编码失败抛 <see cref="EncoderException"/>(携带原生结果码);分辨率变化在 MVP 结束会话——
/// 帧尺寸与配置不符抛 <see cref="InvalidOperationException"/>,不做中途重配置。</item>
/// <item>实现自行把调用串行化(真实实现内部有闸),调用方不必外加锁;同一次会话内的帧须按采集顺序提交。</item>
/// <item><see cref="DisposeAsync"/> 幂等;释放后任何调用抛 <see cref="ObjectDisposedException"/>。</item>
/// </list>
/// </summary>
public interface IVideoEncoder : IAsyncDisposable
{
    /// <summary>按配置准备编码器(重复以相同配置调用为空操作;以不同配置调用抛 <see cref="InvalidOperationException"/>)。</summary>
    /// <param name="config">编码配置。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="EncoderException">本机没有任何 H.264 编码器候选。</exception>
    Task ConfigureAsync(EncodeConfig config, CancellationToken cancellationToken);

    /// <summary>编码一帧:返回这一帧(或此前积压的某帧)的 H.264 输出;暂无输出返回 <c>null</c>。帧在本调用内被释放。</summary>
    /// <param name="frame">归本方法所有的采集帧(NV12 GPU 纹理)。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="InvalidOperationException">尚未配置,或帧尺寸与配置不符。</exception>
    /// <exception cref="EncoderException">编码器不可用或编码失败。</exception>
    ValueTask<EncodedFrame?> EncodeAsync(CaptureFrame frame, CancellationToken cancellationToken);
}
