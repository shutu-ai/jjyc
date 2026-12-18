namespace Qingniao.Core.Capture;

/// <summary>
/// 桌面采集源(M2-T5):按需取出一帧已转换好的 NV12 GPU 纹理,供编码器零拷贝消费。
/// 语义约定(实现 <see cref="DesktopDuplicationCapture"/> 与测试替身一致):
/// <list type="bullet">
/// <item>须先 <see cref="StartAsync"/>;<see cref="WaitFrameAsync"/> 超时返回 <c>null</c> 而<b>不抛</b>
/// (画面静止、锁屏、显示输出暂不可用都属于这条降级路径)。</item>
/// <item>返回的 <see cref="CaptureFrame"/> 归调用方所有,用毕须 <see cref="CaptureFrame.Dispose"/>
/// 释放 GPU 纹理——绑定层不释放未 Dispose 的原生对象,漏释放即泄漏显存。</item>
/// <item>桌面分辨率中途变化触发 <see cref="Resized"/>;采集自身会重建并继续出帧,是否续会话由消费方决定。</item>
/// <item><see cref="DisposeAsync"/> 幂等;释放后任何调用抛 <see cref="ObjectDisposedException"/>。</item>
/// </list>
/// 本实现仅 Windows 可用(DXGI Desktop Duplication)。
/// </summary>
public interface IDesktopCapture : IAsyncDisposable
{
    /// <summary>
    /// 启动采集(建立桌面复制与转换器)。重复调用为空操作;失败抛
    /// <see cref="DesktopCaptureException"/>(携带原生结果码),此时采集保持可释放状态。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task StartAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 等待下一帧:在 <paramref name="timeout"/> 内取得帧则返回之,超时返回 <c>null</c>(不抛、计数;
    /// 连续 <see cref="DesktopDuplicationCapture.TimeoutWarnInterval"/> 全超时只发一条 Warn 日志)。
    /// <see cref="Timeout.InfiniteTimeSpan"/> 表示一直等到出帧或取消,<see cref="TimeSpan.Zero"/> 为立即轮询一次。
    /// </summary>
    /// <param name="timeout">最长等待时间。</param>
    /// <param name="cancellationToken">取消令牌;取消时抛 <see cref="OperationCanceledException"/>,不产出帧。</param>
    /// <returns>归调用方所有的帧,或超时时的 <c>null</c>。</returns>
    ValueTask<CaptureFrame?> WaitFrameAsync(TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// 采集会话中途桌面分辨率变化(每次成功重建到新尺寸恰触发一次,携带最新尺寸)。在调用线程(非采集线程)、
    /// 调用闸之外派发,处理器内可以同步或异步释放采集而不会互锁。
    /// </summary>
    event EventHandler<CaptureResizedEventArgs>? Resized;
}

/// <summary>桌面分辨率变化事件参数:变化后的桌面像素尺寸。</summary>
public sealed class CaptureResizedEventArgs : EventArgs
{
    /// <summary>创建事件参数。</summary>
    /// <param name="width">变化后的桌面宽度(像素)。</param>
    /// <param name="height">变化后的桌面高度(像素)。</param>
    public CaptureResizedEventArgs(int width, int height)
    {
        Width = width;
        Height = height;
    }

    /// <summary>变化后的桌面宽度(像素)。</summary>
    public int Width { get; }

    /// <summary>变化后的桌面高度(像素)。</summary>
    public int Height { get; }
}
