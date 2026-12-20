using System.Runtime.Versioning;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

/// <summary>
/// 控制台信任询问的输入时序(审查修复波 I-2)。成因:旧实现每轮询问各起一个 <c>Console.In.ReadLineAsync</c>,而控制台读取
/// 不可取消、<c>Console.In</c> 是同步化的读取器——超时被协调器放弃的那次读取仍挂在输入上,吞掉下一次询问的应答
/// (N 次超时后操作者得多敲 N+1 行;每次被放弃的读取还长期占着一个线程池线程)。
/// 现实现:进程内唯一的读取任务持续把行按序号送进缓冲,询问只从缓冲取「开题之后」读到的行——被放弃的询问不再占用输入,
/// 迟到的应答与其它陈旧输入不会被错配给下一台设备。这里用不可取消读取的假标准输入钉死这些时序。
/// </summary>
[SupportedOSPlatform("windows")]
public class ConsoleTrustPromptTests : IDisposable
{
    private const string Fingerprint = "0123456789abcdef";

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(5);

    private readonly FakeLineSource _stdin = new();

    private readonly ConsoleTrustPrompt _prompt;

    public ConsoleTrustPromptTests() => _prompt = new ConsoleTrustPrompt(_stdin, new RecordingWriter());

    public void Dispose()
    {
        _stdin.Complete();
        _prompt.Dispose();
    }

    private static TrustPromptRequest Request() => new(Fingerprint, "设备-01234567", TimeSpan.FromSeconds(60));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Short;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("等待条件在时限内未满足。");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Answers_ReachTheirOwnPrompts_AtMostOneReadInFlight()
    {
        var first = _prompt.AskAsync(Request(), CancellationToken.None);
        await WaitUntilAsync(() => _prompt.PromptsIssued >= 1);
        _stdin.Enqueue("Y");
        Assert.True(await first.WaitAsync(Short));

        var second = _prompt.AskAsync(Request(), CancellationToken.None);
        await WaitUntilAsync(() => _prompt.PromptsIssued >= 2);
        _stdin.Enqueue("n");
        Assert.False(await second.WaitAsync(Short));

        Assert.Equal(1, _stdin.MaxConcurrentReads); // 进程内同一时刻至多一个读在途
    }

    [Fact]
    public async Task StaleLineTypedBeforePrompt_IsDiscarded_NotAppliedToIt()
    {
        _stdin.Enqueue("Y"); // 上一轮询问超时之后才敲下的「同意」(或任何陈旧输入)
        await WaitUntilAsync(() => _prompt.AnswerWatermark >= 1); // 读取任务已把它取走
        var asking = _prompt.AskAsync(Request(), CancellationToken.None);
        await WaitUntilAsync(() => _prompt.PromptsIssued >= 1);

        await Task.Delay(150); // 负空间:陈旧的「同意」不得被当成本轮的应答
        Assert.False(asking.IsCompleted);

        _stdin.Enqueue("N");
        Assert.False(await asking.WaitAsync(Short));
    }

    [Fact]
    public async Task AnswerForNextPrompt_IsNotSwallowedByAbandonedRead()
    {
        using var abandoned = new CancellationTokenSource();
        var first = _prompt.AskAsync(Request(), abandoned.Token);
        await WaitUntilAsync(() => _prompt.PromptsIssued >= 1);
        abandoned.Cancel(); // 协调器放弃第一轮(超时 / 查看端断开)
        Assert.False(await first.WaitAsync(Short)); // 被放弃的询问须自行了结,不悬挂在输入上

        var second = _prompt.AskAsync(Request(), CancellationToken.None);
        await WaitUntilAsync(() => _prompt.PromptsIssued >= 2);
        _stdin.Enqueue("Y"); // 操作者对第二台设备的「同意」
        Assert.True(await second.WaitAsync(Short)); // 必须到达第二轮,不被第一轮遗留的读取吞掉
    }

    [Fact]
    public async Task CancelledPrompt_CompletesWithoutAnswer_ReaderStaysForNextPrompt()
    {
        using var cancelled = new CancellationTokenSource();
        var asking = _prompt.AskAsync(Request(), cancelled.Token);
        await WaitUntilAsync(() => _prompt.PromptsIssued >= 1);
        cancelled.Cancel();
        Assert.False(await asking.WaitAsync(Short)); // 被取消的询问按「无应答」了结

        var next = _prompt.AskAsync(Request(), CancellationToken.None);
        await WaitUntilAsync(() => _prompt.PromptsIssued >= 2);
        _stdin.Enqueue("Y");
        Assert.True(await next.WaitAsync(Short));
        Assert.Equal(1, _stdin.MaxConcurrentReads);
    }

    [Fact]
    public async Task InputEnded_EveryPromptDeniesPromptly_WithoutSpinning()
    {
        _stdin.Enqueue(null); // 输入结束(没有控制台 / 输入被关闭)

        Assert.False(await _prompt.AskAsync(Request(), CancellationToken.None).WaitAsync(Short));
        Assert.False(await _prompt.AskAsync(Request(), CancellationToken.None).WaitAsync(Short));
        await WaitUntilAsync(() => !_prompt.IsReading); // 读取任务在输入结束处退出,不空转

        Assert.Equal(1, _stdin.Reads); // 只读了一次:之后的询问立即得到「无应答」
    }
}
