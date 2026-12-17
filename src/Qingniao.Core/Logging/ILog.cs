namespace Qingniao.Core.Logging;

/// <summary>
/// 组件日志的统一入口接口(M2 T1)。四方法固定分级;输出仅落本地、不含屏幕内容(§9)。
/// 获取实例走 <see cref="Log.ForComponent"/>,分级由环境变量 QNG_LOG_LEVEL 控制。
/// </summary>
public interface ILog
{
    /// <summary>调试信息,仅 QNG_LOG_LEVEL=Debug 时输出。</summary>
    void Debug(string message);

    /// <summary>常规运行信息,默认级别输出。</summary>
    void Info(string message);

    /// <summary>异常但可继续的警告。</summary>
    void Warn(string message);

    /// <summary>错误;<paramref name="exception"/> 可空(仅消息无异常对象时传 null)。</summary>
    void Error(string message, Exception? exception = null);
}
