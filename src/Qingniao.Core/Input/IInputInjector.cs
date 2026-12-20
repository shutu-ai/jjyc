namespace Qingniao.Core.Input;

/// <summary>
/// 输入注入器(M2-T8):把一批输入事件按顺序注入<b>本进程所在的交互桌面</b>。生产实现 <see cref="SendInputInjector"/>;
/// 会话助手把查看端送来的每个 <see cref="InputBatch"/> 交给它。实现约定:
/// <list type="bullet">
/// <item>按顺序注入:同一批次内事件的前后次序必须保持(按下先于抬起)。</item>
/// <item>空批次(或不含任何可注入输入的批次)是空操作,不得调用任何系统 API。</item>
/// <item>失败不静默:系统拒绝了全部或部分输入即抛 <see cref="InputInjectionException"/>,不让调用方误以为整批已注入。</item>
/// <item>只对交互桌面有效:锁屏 / 安全桌面 / 被更高完整性窗口拦截(UIPI)属于注入失败,不是异常崩溃。</item>
/// </list>
/// </summary>
public interface IInputInjector
{
    /// <summary>按顺序注入 <paramref name="events"/>。</summary>
    /// <param name="events">待注入的事件(同批次内保序)。</param>
    /// <exception cref="InputInjectionException">系统未能注入全部事件。</exception>
    void Inject(ReadOnlySpan<InputEvent> events);
}

/// <summary>
/// 输入注入失败(M2-T8):<c>SendInput</c> 返回 0 或少于请求的个数。按 <c>SendInput</c> 文档,被 UIPI 拦截时
/// 返回 0 而<b>不</b>设置 last error,此时 <see cref="Win32Error"/> 为 0。
/// </summary>
public sealed class InputInjectionException : Exception
{
    /// <summary>创建注入失败。</summary>
    /// <param name="message">诊断信息(不含任何输入事件内容)。</param>
    /// <param name="win32Error">最后一次 <c>SendInput</c> 之后的 Win32 错误码;系统没有给出时为 0。</param>
    /// <param name="injectedCount">失败之前已成功注入的 INPUT 个数。</param>
    /// <param name="requestedCount">本批次原本要注入的 INPUT 总数。</param>
    /// <param name="innerException">底层异常。</param>
    public InputInjectionException(string message, int win32Error, int injectedCount, int requestedCount, Exception? innerException = null)
        : base(message, innerException)
    {
        Win32Error = win32Error;
        InjectedCount = injectedCount;
        RequestedCount = requestedCount;
    }

    /// <summary>Win32 错误码;<c>SendInput</c> 被拦截而不设置 last error 时为 0。</summary>
    public int Win32Error { get; }

    /// <summary>失败之前已成功注入的 INPUT 个数。</summary>
    public int InjectedCount { get; }

    /// <summary>本批次原本要注入的 INPUT 总数。</summary>
    public int RequestedCount { get; }
}
