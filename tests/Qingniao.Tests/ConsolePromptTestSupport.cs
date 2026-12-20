using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Channels;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

/// <summary>
/// 假的标准输入(<see cref="IAnswerLineSource"/> 的测试替身,审查修复波 I-2):按入队顺序交出整行,
/// 入队 null = 输入结束。<b>与真实控制台一致:读取不可取消</b>——被放弃的读取照样在原地等着下一行
/// (正因如此,每次询问各起一个读取的旧实现会让被放弃的读取吞掉下一次询问的应答)。
/// 同时统计在途读数,用来断言「进程内同一时刻只有一个读在途」。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FakeLineSource : IAnswerLineSource
{
    private readonly Channel<string?> _lines = Channel.CreateUnbounded<string?>();

    private int _inFlight;

    private int _maxInFlight;

    private int _reads;

    /// <summary>观测到的最大在途读数。</summary>
    public int MaxConcurrentReads => Volatile.Read(ref _maxInFlight);

    /// <summary>累计发起的读数。</summary>
    public int Reads => Volatile.Read(ref _reads);

    /// <summary>操作者敲入一行(null = 输入结束)。</summary>
    public void Enqueue(string? line) => _lines.Writer.TryWrite(line);

    /// <summary>输入结束(等价于之后一直返回 null)。</summary>
    public void Complete() => _lines.Writer.TryComplete();

    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        var inFlight = Interlocked.Increment(ref _inFlight);
        UpdateMax(inFlight);
        Interlocked.Increment(ref _reads);
        try
        {
            return await _lines.Reader.ReadAsync(CancellationToken.None); // 刻意不理会取消:模拟控制台读取
        }
        catch (ChannelClosedException)
        {
            return null; // Complete() 之后等价于输入结束
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private void UpdateMax(int value)
    {
        int max;
        do
        {
            max = Volatile.Read(ref _maxInFlight);
        }
        while (value > max && Interlocked.CompareExchange(ref _maxInFlight, value, max) != max);
    }
}

/// <summary>记录 <see cref="ConsoleTrustPrompt"/> 写出的每一行的输出替身(不让询问文本混进测试输出)。</summary>
internal sealed class RecordingWriter : TextWriter
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyList<string> Lines => _lines.ToArray();

    public override Encoding Encoding => Encoding.UTF8;

    public override void WriteLine(string? value) => _lines.Enqueue(value ?? string.Empty);
}
