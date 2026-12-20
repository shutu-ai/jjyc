using System.Runtime.Versioning;

namespace Qingniao.Service.Session;

/// <summary>控制台应答的行源:生产为标准输入,测试以假标准输入注入。读取不可取消(与控制台一致),由 <see cref="AnswerLineBuffer"/> 独占调用。</summary>
internal interface IAnswerLineSource
{
    /// <summary>读下一行;输入结束时返回 null。</summary>
    Task<string?> ReadLineAsync(CancellationToken cancellationToken);
}

internal sealed class ConsoleLineSource : IAnswerLineSource
{
    public Task<string?> ReadLineAsync(CancellationToken cancellationToken) => Console.In.ReadLineAsync(cancellationToken).AsTask();
}

/// <summary>
/// 信任询问的生产实现(M2-T7):控制台 Y/N。M2 的服务以控制台形态运行(dev / Live),询问打到标准输出、
/// 应答读自标准输入;输入结束(无控制台,如将来的 session 0 服务)、读失败或任何无法识别的应答一律视为拒绝
/// (fail-closed)。超时由协调器施加,这里不自行计时——被放弃的询问只是结束它自己的等待。
/// M3 换托盘,本类届时退居兜底。
/// <para><b>输入时序</b>(审查修复波 I-2):进程内一个实例、一个读取任务(<see cref="AnswerLineBuffer"/>),
/// 不再每轮询问各起一个读取——控制台读取不可取消,被放弃的读取会挂在输入上吞掉下一次询问的应答。
/// 开题时记水位,只采纳开题之后读到的行:迟到的应答不会被错配给下一台设备。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ConsoleTrustPrompt : IDisposable
{
    private readonly AnswerLineBuffer _answers;
    private readonly Func<TextWriter> _output;
    private int _promptsIssued;

    /// <summary>生产用:标准输入 / 标准输出。</summary>
    public ConsoleTrustPrompt() : this(source: null, output: null)
    {
    }

    /// <summary>测试用:注入行源与输出。</summary>
    internal ConsoleTrustPrompt(IAnswerLineSource? source, TextWriter? output)
    {
        _answers = new AnswerLineBuffer(source ?? new ConsoleLineSource());
        _output = output is null ? static () => Console.Out : () => output;
    }

    /// <summary>已开题的询问数(水位已记)。测试同步用。</summary>
    internal int PromptsIssued => Volatile.Read(ref _promptsIssued);

    /// <summary>截至目前读取任务已取走的行数。测试同步用。</summary>
    internal long AnswerWatermark => _answers.Watermark;

    /// <summary>读取任务是否仍在待命。</summary>
    internal bool IsReading => _answers.IsReading;

    /// <summary>停止读取任务。进程生命周期内通常不调用;询问实例被替换或进程退出时使用。</summary>
    public void Dispose() => _answers.Dispose();

    /// <summary>询问委托:打印询问并等一行开题之后的应答。</summary>
    public async Task<bool> AskAsync(TrustPromptRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Print(request); // 先出题
        var watermark = _answers.Watermark; // 再记水位:开题之前就已读到的输入都算陈旧
        Interlocked.Increment(ref _promptsIssued);
        try
        {
            var answer = await _answers.ReadAnswerAsync(watermark, cancellationToken);
            Write(answer is null ? "  (输入结束,按拒绝处理)" : $"  已应答:{answer}");
            return ParseAnswer(answer);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false; // 询问被放弃(超时 / 查看端已断开):按无应答了结,结局由协调器记录与告知
        }
    }

    /// <summary>应答解析:Y / y / yes / 是 = 信任;其余(含空行、EOF 的 null、含糊回答)= 拒绝。</summary>
    public static bool ParseAnswer(string? line)
    {
        var trimmed = line?.Trim().ToLowerInvariant();
        return trimmed is "y" or "yes" or "是";
    }

    private void Print(TrustPromptRequest request) => Write($"""

            ┌─ 信任询问 ─────────────────────────────────────────────────────
            │ 一台未知设备请求连接到本机。
            │   设备指纹:{request.Fingerprint}
            │   批准后记为:{request.ProposedDisplayName}
            │ 是否信任它并允许其查看 / 控制本机?
            │   输入 Y 允许、N 拒绝({request.Timeout.TotalSeconds:0} 秒内无应答视为拒绝)
            │ >

            """);

    private void Write(string line)
    {
        try
        {
            _output().WriteLine(line);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // 标准输出不可用(重定向到已关闭的句柄等):询问无法呈现,结果只会是拒绝
        }
    }
}
