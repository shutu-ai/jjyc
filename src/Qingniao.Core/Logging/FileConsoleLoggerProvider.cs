using System.Text;
using Microsoft.Extensions.Logging;

namespace Qingniao.Core.Logging;

/// <summary>
/// 文件+控制台双落点日志 provider:基于 Microsoft.Extensions.Logging.Abstractions 的
/// <see cref="ILoggerProvider"/>(仅抽象包,自带落盘与轮替,不引第三方日志框架)。
/// 每条日志写 Console.Error;配置了 <paramref name="filePath"/> 时同步追加文件,
/// 文件达 <paramref name="maxFileBytes"/>(默认 5MB)上限时截断保留后半。无遥测,仅落本地。
/// </summary>
public sealed class FileConsoleLoggerProvider : ILoggerProvider
{
    /// <summary>单文件字节上限默认 5MB;超出即截断保留后半。</summary>
    public const long DefaultMaxFileBytes = 5 * 1024 * 1024;

    private readonly string? _filePath;
    private readonly long _maxFileBytes;
    private readonly LogLevel _minimumLevel;

    /// <summary>同 provider 内多个 logger 并发写文件时的互斥锁。</summary>
    private readonly object _fileLock = new();

    /// <summary>创建 provider。</summary>
    /// <param name="filePath">日志文件路径;null(默认)= 仅控制台。目录不存在时自动创建。</param>
    /// <param name="maxFileBytes">单文件字节上限,默认 <see cref="DefaultMaxFileBytes"/>,≥1。</param>
    /// <param name="minimumLevel">最低输出级别(含),低于此级的日志不落任何落点。</param>
    public FileConsoleLoggerProvider(
        string? filePath = null,
        long maxFileBytes = DefaultMaxFileBytes,
        LogLevel minimumLevel = LogLevel.Information)
    {
        if (maxFileBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFileBytes), maxFileBytes, "文件上限必须 ≥1 字节");
        }

        _filePath = filePath;
        _maxFileBytes = maxFileBytes;
        _minimumLevel = minimumLevel;
    }

    /// <summary>为组件创建 logger;每次写入即开即关文件句柄,无常驻资源。</summary>
    public ILogger CreateLogger(string categoryName)
    {
        ArgumentNullException.ThrowIfNull(categoryName);
        return new SinkLogger(this, categoryName);
    }

    public void Dispose()
    {
        // 每次写入即开即关文件句柄,无常驻资源可释放
    }

    /// <summary>判断该级别是否输出(≥ 最低级别且非 None)。</summary>
    private bool IsEnabled(LogLevel logLevel) => logLevel is not LogLevel.None && logLevel >= _minimumLevel;

    /// <summary>写一行:控制台必达;配置了文件时追加,达上限先截断保留后半。</summary>
    private void Write(LogLevel logLevel, string category, string message, Exception? exception)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [{LevelName(logLevel)}] [{category}] {message}";
        if (exception is not null)
        {
            line = $"{line}{Environment.NewLine}{exception}";
        }

        Console.Error.WriteLine(line);
        if (_filePath is not null)
        {
            AppendToFileSync(line);
        }
    }

    /// <summary>加锁追加一行;写入失败降级为控制台警告(日志故障不得打断业务)。</summary>
    private void AppendToFileSync(string line)
    {
        lock (_fileLock)
        {
            var path = _filePath!;
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory); // 已存在时为幂等空操作
                }

                if (new FileInfo(path) is { Exists: true, Length: var length } && length >= _maxFileBytes)
                {
                    // 上限触发:读入现文件,截断保留后半,整文件回写
                    var all = File.ReadAllBytes(path);
                    File.WriteAllBytes(path, all[(all.Length / 2)..]);
                }

                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"[WARN] [log] 文件日志写入失败: {ex.Message}");
            }
        }
    }

    private static string LevelName(LogLevel logLevel) => logLevel switch
    {
        LogLevel.Trace => "TRACE",
        LogLevel.Debug => "DEBUG",
        LogLevel.Information => "INFO",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERROR",
        LogLevel.Critical => "FATAL",
        _ => logLevel.ToString().ToUpperInvariant(),
    };

    /// <summary>单组件 logger:格式化消息后交给 provider 落控制台与文件。</summary>
    private sealed class SinkLogger(FileConsoleLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => owner.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            owner.Write(logLevel, category, formatter(state, exception), exception);
        }
    }
}
