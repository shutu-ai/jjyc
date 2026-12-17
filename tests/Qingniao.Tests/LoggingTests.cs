using Microsoft.Extensions.Logging;
using Qingniao.Core.Logging;

namespace Qingniao.Tests;

/// <summary>
/// 触碰进程级全局状态的日志测试集合(QNG_LOG_LEVEL 环境变量、Console.Error 重定向)。
/// <c>DisableParallelization</c>:本集合成员在其余并行测试全部结束后串行运行,
/// 环境变量与控制台重定向不会与任何并行测试互相串扰。
/// </summary>
[CollectionDefinition("qng-logging-env", DisableParallelization = true)]
public sealed class LoggingEnvCollectionDefinition;

/// <summary>
/// <see cref="Log.ForComponent"/> 分级行为(QNG_LOG_LEVEL ∈ {Debug,Info,Warn,Error},
/// 缺失或非法回落 Info;Error 级时 Info/Warn/Debug 全部不出、Error 出)。
/// </summary>
[Collection("qng-logging-env")]
public class LoggingTests
{
    [Fact]
    public void QngLogLevelError_InfoWarnDebugSuppressed_ErrorEmitted()
    {
        using var level = new LogLevelScope("Error");
        using var console = ConsoleCapture.Begin();

        var log = Log.ForComponent("TestComp");
        log.Info("info-应被过滤");
        log.Warn("warn-应被过滤");
        log.Debug("debug-应被过滤");
        log.Error("error-应输出", null);

        Assert.DoesNotContain("info-应被过滤", console.Text);
        Assert.DoesNotContain("warn-应被过滤", console.Text);
        Assert.DoesNotContain("debug-应被过滤", console.Text);
        Assert.Contains("error-应输出", console.Text);
        Assert.Contains("[ERROR]", console.Text);
        Assert.Contains("TestComp", console.Text); // 组件名随行输出
    }

    [Theory]
    [InlineData("Debug")]
    [InlineData("debug")]
    [InlineData("DEBUG")]
    public void QngLogLevelDebug_MostVerboseLevel_NothingFiltered(string envValue)
    {
        using var level = new LogLevelScope(envValue);
        using var console = ConsoleCapture.Begin();

        var log = Log.ForComponent("TestComp");
        log.Debug("debug-应输出");
        log.Info("info-也应输出"); // Debug 是最细级别:不低于阈值的 Info 照常出

        Assert.Contains("debug-应输出", console.Text);
        Assert.Contains("[DEBUG]", console.Text);
        Assert.Contains("info-也应输出", console.Text);
    }

    [Fact]
    public void QngLogLevelWarn_DebugSuppressed_WarnAndErrorEmitted()
    {
        using var level = new LogLevelScope("Warn");
        using var console = ConsoleCapture.Begin();

        var log = Log.ForComponent("TestComp");
        log.Debug("debug-应被过滤");
        log.Warn("warn-应输出");
        log.Error("error-应输出", new InvalidOperationException("根因"));

        Assert.Contains("warn-应输出", console.Text);
        Assert.Contains("[WARN]", console.Text);
        Assert.DoesNotContain("debug-应被过滤", console.Text);
        Assert.Contains("error-应输出", console.Text);
        Assert.Contains("根因", console.Text); // 异常详情随 Error 行一并输出
    }

    [Theory]
    [InlineData("")] // 空值 = 未设置
    [InlineData("banana")]
    [InlineData("INFO ")]
    public void QngLogLevelMissingOrInvalid_FallsBackToInfo(string envValue)
    {
        using var level = new LogLevelScope(envValue);
        using var console = ConsoleCapture.Begin();

        var log = Log.ForComponent("TestComp");
        log.Info("info-应输出");
        log.Debug("debug-应被过滤");

        Assert.Contains("info-应输出", console.Text);
        Assert.Contains("[INFO]", console.Text);
        Assert.DoesNotContain("debug-应被过滤", console.Text);
    }

    /// <summary>临时设置 QNG_LOG_LEVEL,用毕还原,防止进程级状态泄漏到后续测试。</summary>
    private sealed class LogLevelScope : IDisposable
    {
        private readonly string? _previous;

        public LogLevelScope(string? value)
        {
            _previous = Environment.GetEnvironmentVariable(Log.EnvVarName);
            Environment.SetEnvironmentVariable(Log.EnvVarName, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(Log.EnvVarName, _previous);
    }
}

/// <summary>
/// <see cref="FileConsoleLoggerProvider"/> 文件落点:消息写入配置路径且控制台同步可见;
/// 达到 5MB 上限时截断保留后半(T1 Step 1)。
/// </summary>
[Collection("qng-logging-env")]
public class FileSinkTests
{
    [Fact]
    public void FileSink_WritesMessagesToConfiguredFile_AndConsole()
    {
        using var console = ConsoleCapture.Begin();
        var path = NewTempLogPath();
        try
        {
            using (var provider = new FileConsoleLoggerProvider(path))
            {
                provider.CreateLogger("FileSink").LogInformation("文件落点标记");
            }

            var content = File.ReadAllText(path);
            Assert.Contains("文件落点标记", content);
            Assert.Contains("[FileSink]", content);
            Assert.Contains("[INFO]", content);
            Assert.Contains("文件落点标记", console.Text); // 双落点:控制台同步可见
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void FileSink_ExceedingFiveMegabyteCap_TruncatesKeepingLatterHalf()
    {
        using var console = ConsoleCapture.Begin(discard: true);
        var path = NewTempLogPath();
        try
        {
            const long maxBytes = FileConsoleLoggerProvider.DefaultMaxFileBytes;
            const int lineCount = 3_000; // 3k 行 × ~2KB ≈ 6MB > 5MB,至少触发一轮截断
            using (var provider = new FileConsoleLoggerProvider(path, maxBytes))
            {
                var logger = provider.CreateLogger("FileSink");
                for (var i = 1; i <= lineCount; i++)
                {
                    logger.LogInformation("L{Line:D6} {Fill}", i, new string('x', 2000));
                }
            }

            var length = new FileInfo(path).Length;
            Assert.True(length > maxBytes / 2, $"应保留后半(>{maxBytes / 2} 字节),实际 {length}");
            Assert.True(length <= maxBytes + 256, $"不得超过上限+单行余量({maxBytes + 256} 字节),实际 {length}");

            var content = File.ReadAllText(path);
            Assert.Contains($"L{lineCount:D6}", content); // 最后写入的行在后半,须保留
            Assert.DoesNotContain("L000001", content); // 前半已被截断丢弃
        }
        finally
        {
            TryDelete(path);
        }
    }

    private static string NewTempLogPath() => Path.Combine(
        Path.GetTempPath(),
        "qng-logging-tests-" + Path.GetRandomFileName(),
        "qng.log");

    private static void TryDelete(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响断言结果,留给系统临时目录回收
        }
    }
}

/// <summary>Console.Error 捕获缝:替换全局 Console.Error,用毕还原。还原后不 dispose 写入器,
/// 避免并行测试线程仍持旧引用时抛 ObjectDisposedException。</summary>
internal sealed class ConsoleCapture : IDisposable
{
    private readonly StringWriter _writer;
    private readonly TextWriter _original;

    private ConsoleCapture(bool discard)
    {
        _writer = discard ? new DiscardingStringWriter() : new StringWriter();
        _original = Console.Error;
        Console.SetError(_writer);
    }

    public static ConsoleCapture Begin(bool discard = false) => new(discard);

    /// <summary>捕获期间落进 Console.Error 的全部文本。</summary>
    public string Text => _writer.ToString();

    public void Dispose() => Console.SetError(_original);

    /// <summary>只吞不存的写入器:大批量输出(如 5MB 轮替测试)不占内存。</summary>
    private sealed class DiscardingStringWriter : StringWriter
    {
        public override void Write(char value)
        {
        }

        public override void Write(string? value)
        {
        }

        public override void Write(char[] buffer, int index, int count)
        {
        }

        public override void WriteLine(string? value)
        {
        }

        public override Task WriteAsync(string? value) => Task.CompletedTask;

        public override Task WriteLineAsync(string? value) => Task.CompletedTask;
    }
}
