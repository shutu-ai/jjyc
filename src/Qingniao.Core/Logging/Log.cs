using Microsoft.Extensions.Logging;

namespace Qingniao.Core.Logging;

/// <summary>
/// 组件日志入口:按组件名取 <see cref="ILog"/>,分级由环境变量 <see cref="EnvVarName"/>
/// (QNG_LOG_LEVEL ∈ {Debug,Info,Warn,Error},大小写不敏感)控制,缺失或非法值回落
/// <see cref="DefaultLevel"/>(Info)。输出走 <see cref="FileConsoleLoggerProvider"/>:
/// 默认控制台,<paramref name="logFilePath"/> 指定时同步落文件。
/// </summary>
public static class Log
{
    /// <summary>分级环境变量名。</summary>
    public const string EnvVarName = "QNG_LOG_LEVEL";

    /// <summary>环境变量缺失或非法值时的回落分级。</summary>
    public const LogLevel DefaultLevel = LogLevel.Information;

    /// <summary>按组件名取日志(仅控制台落点)。</summary>
    /// <param name="name">组件名,随每行日志输出,便于定位来源。</param>
    public static ILog ForComponent(string name) => ForComponent(name, logFilePath: null);

    /// <summary>按组件名取日志(控制台 + 文件双落点)。</summary>
    /// <param name="name">组件名,随每行日志输出,便于定位来源。</param>
    /// <param name="logFilePath">日志文件路径;目录不存在时自动创建,达 5MB 上限截断保留后半。</param>
    public static ILog ForComponent(string name, string? logFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var provider = new FileConsoleLoggerProvider(logFilePath, minimumLevel: ResolveLevel());
        return new ComponentLog(provider.CreateLogger(name));
    }

    /// <summary>读取 QNG_LOG_LEVEL 并映射到 MEL 级别;缺失或非法回落 Info(不抛)。</summary>
    private static LogLevel ResolveLevel() =>
        Environment.GetEnvironmentVariable(EnvVarName)?.Trim().ToUpperInvariant() switch
        {
            "DEBUG" => LogLevel.Debug,
            "INFO" => LogLevel.Information,
            "WARN" => LogLevel.Warning,
            "ERROR" => LogLevel.Error,
            _ => DefaultLevel,
        };

    /// <summary>把 MEL <see cref="ILogger"/> 适配为项目统一入口 <see cref="ILog"/>。</summary>
    private sealed class ComponentLog(ILogger logger) : ILog
    {
        public void Debug(string message) => logger.LogDebug("{Message}", message);

        public void Info(string message) => logger.LogInformation("{Message}", message);

        public void Warn(string message) => logger.LogWarning("{Message}", message);

        public void Error(string message, Exception? exception = null) =>
            logger.LogError(exception, "{Message}", message);
    }
}
