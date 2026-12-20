using System.Runtime.Versioning;
using Qingniao.Core.Transport;
using Qingniao.Service;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

/// <summary>
/// 会话协调器的审查修复波回归(修复轮 1/5,I-1 与 I-2;各自的成因见提交正文)。
/// <list type="bullet">
/// <item><b>I-1 助手不守规矩时仍须收尾</b>:Active 期间助手上行一条非法行(非 JSON / SessionEnded 缺 reason),
/// 会话必须 teardown——回到 Idle、通知并回收助手、告知查看端原因、可再连;关停排空阶段才到的坏行同样不得让回收半途而废。</item>
/// <item><b>I-2 控制台询问的应答错位</b>:超时被放弃的询问不得吞掉下一次询问的应答;迟到的「同意」不得批准下一台设备。</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public class SessionCoordinatorReviewFixTests
{
    private const string FingerprintA = "0123456789abcdef";

    private const string FingerprintB = "fedcba9876543210";

    private const string FingerprintC = "aaaaaaaaaaaaaaaa";

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    private static async Task<InProcessFakeHelper> SingleHelperAsync(CoordinatorHarness harness) =>
        await harness.WaitUntilAsync(() => harness.HelperLauncher.Helpers.SingleOrDefault());

    private static InProcessHelperProcess SingleProcess(CoordinatorHarness harness) =>
        Assert.IsType<InProcessHelperProcess>(Assert.Single(harness.HelperLauncher.Processes));

    /// <summary>从磁盘重新加载信任列表(协调器持有的是它自己的实例)。</summary>
    private static TrustList Reloaded(CoordinatorHarness harness) => new(harness.TrustListPath);

    // ---------------------------------------------------------------- I-1:助手不守规矩时仍须收尾

    [Theory]
    [InlineData("{ 这不是 JSON")]                  // 非 JSON 的控制行:编解码器抛 FormatException
    [InlineData("""{"type":"SessionEnded"}""")]   // SessionEnded 缺 reason:具名消息解析抛 FormatException
    public async Task MalformedHelperLine_WhileActive_TearsDown_HelperStopped_Idle_Reconnectable(string rawLine)
    {
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"));
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        await helper.SendRawLineAsync(rawLine); // 助手上行了一条不守规矩的行

        await harness.NextStateAsync(SessionState.Idle, TimeSpan.FromSeconds(3)); // 不得卡在 Active
        await helper.Ended.Task.WaitAsync(Short);
        Assert.Equal(SessionEndReasons.HelperClosed, helper.EndReason); // 仍按关停次序:先通知……
        Assert.True(SingleProcess(harness).Stopped);                      // ……再回收
        Assert.Equal(1, viewer.DisposeCount);
        var ended = await harness.WaitControlAsync(viewer, SessionControlMessages.SessionEndedType); // 查看端被告知原因
        Assert.Equal(SessionEndReasons.HelperClosed, SessionControlMessages.ReadEndReason(ended));
        Assert.Contains(harness.Log.Warnings, line => line.Contains(SessionEndReasons.HelperClosed, StringComparison.Ordinal));

        var again = harness.Connect(FingerprintA); // 回到 Idle 后可再连,不叠加助手
        await harness.NextStateAsync(SessionState.Active);
        Assert.Equal(2, harness.HelperLauncher.LaunchCount);
    }

    [Fact]
    public async Task MalformedHelperLine_DuringShutdownDrain_StillReapsHelper()
    {
        var launcher = new InProcessFakeHelperLauncher(configure: helper => helper.OnSessionEnded = async (h, _) =>
        {
            await h.SendRawLineAsync("{ 关停排空阶段才到的坏行"); // 助手收到 SessionEnded 后不干净地退出:先吐一条坏行
            h.ClosePipe();
        });
        await using var harness = CoordinatorHarness.Start(seed: trust => trust.Trust(FingerprintA, "pc"), launcher: launcher);
        var viewer = harness.Connect(FingerprintA);
        await harness.NextStateAsync(SessionState.Active);
        var helper = await SingleHelperAsync(harness);
        await helper.Started.Task.WaitAsync(Short);

        viewer.Disconnect();

        await harness.NextStateAsync(SessionState.Idle, TimeSpan.FromSeconds(3));
        await helper.Ended.Task.WaitAsync(Short);
        Assert.Equal(SessionEndReasons.ViewerDisconnected, helper.EndReason);
        Assert.True(SingleProcess(harness).Stopped); // 排空时读到的坏行不得让回收半途而废
        Assert.Empty(harness.Log.Errors);            // 也不是靠「异常一路抛到会话处理」才收的场
    }

    // ---------------------------------------------------------------- I-2:控制台询问的应答错位

    [Fact]
    public async Task ConsolePrompt_AnswerForNextDevice_ReachesItsPrompt_NotSwallowedByAbandonedRead()
    {
        var stdin = new FakeLineSource();
        using var console = new ConsoleTrustPrompt(stdin, new RecordingWriter());
        await using var harness = CoordinatorHarness.Start(
            options: new SessionCoordinatorOptions { PromptTimeout = TimeSpan.FromMilliseconds(400), RefusalGracePeriod = TimeSpan.FromMilliseconds(150) },
            promptOverride: console.AskAsync); // 真实的控制台询问 + 不可取消读取的假标准输入

        // 第一台未知设备:无人应答 → 超时默认拒绝;这一轮询问被协调器放弃
        harness.Connect(FingerprintA);
        await harness.WaitUntilAsync(() => console.PromptsIssued >= 1 ? console : null);
        await harness.NextStateAsync(SessionState.Idle);
        Assert.Equal(TrustState.Unknown, Reloaded(harness).Classify(FingerprintA));

        // 第二台未知设备:操作者答「同意」——必须到达这一轮询问。
        // 旧实现里这个「同意」被上一轮遗留的读取吞掉,第二台只能等到超时被拒(操作者得再敲一行)。
        var second = harness.Connect(FingerprintB);
        await harness.WaitUntilAsync(() => console.PromptsIssued >= 2 ? console : null);
        stdin.Enqueue("Y");
        await harness.NextStateAsync(SessionState.Active);
        Assert.Equal(TrustState.Trusted, Reloaded(harness).Classify(FingerprintB));

        // 会话结束后第三台未知设备:答「拒绝」照常到达
        second.Disconnect();
        await harness.NextStateAsync(SessionState.Idle);
        harness.Connect(FingerprintC);
        await harness.WaitUntilAsync(() => console.PromptsIssued >= 3 ? console : null);
        stdin.Enqueue("N");
        await harness.NextStateAsync(SessionState.Idle);
        Assert.Equal(TrustState.Unknown, Reloaded(harness).Classify(FingerprintC));
        Assert.Equal(1, stdin.MaxConcurrentReads);

        stdin.Complete(); // 让唯一的读取任务退出(假标准输入不理会取消)
    }
}
