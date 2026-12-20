namespace Qingniao.ViewerCore.Present;

/// <summary>
/// 帧呈现器(M2-T9):把解码出的 NV12 GPU 纹理显示到宿主窗口。实现与测试替身共同遵守:
/// <list type="bullet">
/// <item><see cref="Present"/> 取得 <paramref name="frame"/> 的<b>所有权</b>:无论成功、丢弃还是抛出,返回前都会释放该帧
/// (绑定层不经终结器释放,调用方不得再使用)。</item>
/// <item><see cref="EnsureSize"/> 设定输出尺寸(像素,通常取宿主渲染区的客户区);尺寸为 0(窗口最小化)或尚未设定时不呈现,
/// <see cref="Present"/> 丢弃帧而不抛。</item>
/// <item>呈现失败(交换链 / 设备失效等)抛 <see cref="PresenterException"/>,调用方按会话级故障处理。</item>
/// <item><see cref="Dispose"/> 幂等;释放后任何调用抛 <see cref="ObjectDisposedException"/>。</item>
/// </list>
/// </summary>
public interface IFramePresenter : IDisposable
{
    /// <summary>确保输出尺寸为 <paramref name="width"/> × <paramref name="height"/>(像素);尺寸变化时重建交换链。</summary>
    void EnsureSize(int width, int height);

    /// <summary>呈现一帧(取走帧所有权并在返回前释放)。</summary>
    void Present(DecodedFrame frame);
}

/// <summary>
/// 呈现错误:交换链创建 / 呈现失败、视频处理器转换失败、设备失效;携带原生结果码(HRESULT / DXGI_*)。
/// 消息只含结果码与尺寸类信息,不含任何屏幕内容。
/// </summary>
public sealed class PresenterException : Exception
{
    /// <summary>原生结果码(HRESULT),无法取得时为 0。</summary>
    public int ResultCode { get; }

    /// <summary>创建呈现错误。</summary>
    /// <param name="message">诊断信息。</param>
    /// <param name="resultCode">原生结果码。</param>
    /// <param name="innerException">底层异常。</param>
    public PresenterException(string message, int resultCode = 0, Exception? innerException = null)
        : base(message, innerException)
    {
        ResultCode = resultCode;
    }
}
