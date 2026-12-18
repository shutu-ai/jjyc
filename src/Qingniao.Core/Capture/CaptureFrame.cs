using Vortice.Direct3D11;

namespace Qingniao.Core.Capture;

/// <summary>
/// 采集帧(M2-T5):NV12 GPU 纹理 + 元数据。采集→转换→编码全程纹理 GPU 常驻,不回读 CPU。
/// </summary>
/// <remarks>
/// <para><b>所有权</b>:帧持有纹理包装器的唯一引用,随帧移交调用方,用毕必须 <see cref="Dispose"/>——
/// 绑定层(Vortice/SharpGen)不经终结器释放原生对象,漏释放即永久泄漏显存。释放后再取
/// <see cref="Texture"/> 抛 <see cref="ObjectDisposedException"/>,避免调用方碰到已失效的 COM 包装器。</para>
/// <para><b>尺寸</b>:<see cref="Width"/>×<see cref="Height"/> 为桌面像素尺寸(即画面尺寸);NV12 纹理尺寸为
/// 偶数对齐(桌面为奇数尺寸时纹理比画面宽/高 1 像素,以 <see cref="Texture"/> 的描述为准)。</para>
/// <para><b>同设备约束</b>:编码器必须使用创建该纹理的 D3D11 设备(可经 <c>Texture.Device</c> 取得)。</para>
/// </remarks>
/// <param name="texture">NV12 GPU 纹理(由 <see cref="BgraToNv12Converter"/> 产出),所有权移交本帧。</param>
/// <param name="width">桌面像素宽度。</param>
/// <param name="height">桌面像素高度。</param>
/// <param name="captureTimestampTicks">采集时刻的 <c>Stopwatch.GetTimestamp()</c> 刻度(Desktop Duplication 返回该帧时取);
/// 仅发送端域内使用(帧间隔/抖动/采集→编码耗时),禁止跨机求差(M2-G)。</param>
/// <param name="isKeyframeCandidate">是否建议按关键帧编码:会话(含重建后)首帧,或本次更新覆盖了整屏。</param>
public sealed record CaptureFrame : IDisposable
{
    private ID3D11Texture2D? _texture;

    public CaptureFrame(
        ID3D11Texture2D texture,
        int width,
        int height,
        long captureTimestampTicks,
        bool isKeyframeCandidate)
    {
        ArgumentNullException.ThrowIfNull(texture);
        _texture = texture;
        Width = width;
        Height = height;
        CaptureTimestampTicks = captureTimestampTicks;
        IsKeyframeCandidate = isKeyframeCandidate;
    }

    /// <summary>NV12 GPU 纹理(Default 用法,RenderTarget | VideoEncoder 绑定)。帧释放后访问抛
    /// <see cref="ObjectDisposedException"/>。</summary>
    public ID3D11Texture2D Texture => _texture
        ?? throw new ObjectDisposedException(nameof(CaptureFrame), "采集帧已释放,纹理不可再用。");

    /// <summary>桌面像素宽度(画面尺寸)。</summary>
    public int Width { get; }

    /// <summary>桌面像素高度(画面尺寸)。</summary>
    public int Height { get; }

    /// <summary>采集时刻的 <c>Stopwatch.GetTimestamp()</c> 刻度;仅发送端域内使用(M2-G)。</summary>
    public long CaptureTimestampTicks { get; }

    /// <summary>是否建议按关键帧编码(会话首帧 / 整屏更新)。</summary>
    public bool IsKeyframeCandidate { get; }

    /// <summary>帧是否已释放。</summary>
    public bool IsDisposed => _texture is null;

    /// <summary>释放 GPU 纹理;幂等。</summary>
    public void Dispose()
    {
        var texture = Interlocked.Exchange(ref _texture, null);
        texture?.Dispose();
    }
}

/// <summary>
/// COM 引用的批量释放:按与取得相反的顺序逐个释放,某个释放抛出不跳过其余;有失败则在末尾聚合重抛。
/// 绑定层不经终结器释放原生对象,释放路径必须走完。
/// </summary>
internal static class CaptureDisposal
{
    /// <summary>逆序释放 <paramref name="items"/>(按取得顺序传入)。</summary>
    internal static void DisposeInReverse(params IDisposable[] items)
    {
        List<Exception>? failures = null;
        for (var index = items.Length - 1; index >= 0; index--)
        {
            try
            {
                items[index].Dispose();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                (failures ??= new()).Add(ex);
            }
        }

        if (failures is not null)
        {
            throw new AggregateException("释放采集管线持有的原生接口时出错", failures);
        }
    }
}
