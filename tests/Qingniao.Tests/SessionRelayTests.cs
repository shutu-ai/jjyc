using System.Runtime.Versioning;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;
using Qingniao.Service;
using Qingniao.Service.Ipc;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

/// <summary>
/// 助手上行泵的契约测试(审查修复波 I-1):<b>泵绝不向调用方抛异常</b>——助手关闭管道、管道协议违例、控制行不是合法 JSON、
/// 具名消息缺字段、乃至任何未预期的异常,一律转成「助手侧异常」的结束信号。协调器靠该信号才会进入关停次序;
/// 泵若把异常抛出去,会话就会悬在 Active、助手永远收不到 EOF。
/// </summary>
[SupportedOSPlatform("windows")]
public class SessionRelayTests
{
    private const string Fingerprint = "0123456789abcdef";

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(5);

    private static Exception FailureOf(string kind) => kind switch
    {
        "format" => new FormatException("管道控制消息不是合法 JSON。"),
        "protocol" => new HelperPipeProtocolException("管道消息首字节非法。"),
        "eof" => new EndOfStreamException("管道已关闭。"),
        _ => new InvalidOperationException("未预期的失败(测试)"),
    };

    [Theory]
    [InlineData("format")]      // 控制行不是合法 JSON:编解码器抛 FormatException
    [InlineData("protocol")]    // 管道协议违例
    [InlineData("eof")]         // 助手关闭管道
    [InlineData("unexpected")]  // 任何未预期的异常:同样不得外溢
    public async Task HelperUplink_NeverThrows_AnyReadFailureBecomesHelperClosed(string kind)
    {
        var failure = FailureOf(kind);
        var end = new SessionEndSignal();
        var relay = new SessionRelay(new FakeSessionConnection(Fingerprint), end, new CapturingLog());

        await relay.RunHelperUplinkAsync(new ScriptedHelperEndpoint(failure), CancellationToken.None).WaitAsync(Short); // 泵正常收场,不抛

        var ended = await end.Task.WaitAsync(Short);
        Assert.Equal(SessionEndReasons.HelperClosed, ended.Reason);
        Assert.Same(failure, ended.Exception);
    }

    [Fact]
    public async Task HelperUplink_SessionEndedWithoutReason_EndsSession_IsNotRelayedToViewer()
    {
        var viewer = new FakeSessionConnection(Fingerprint);
        var end = new SessionEndSignal();
        var relay = new SessionRelay(viewer, end, new CapturingLog());
        // 具名消息缺字段:形状上是 SessionEnded,解析时抛 FormatException
        var malformed = new HelperControlLine(HelperControlMessage.Parse("""{"type":"SessionEnded"}"""u8.ToArray()));

        await relay.RunHelperUplinkAsync(new ScriptedHelperEndpoint(malformed), CancellationToken.None).WaitAsync(Short);

        var ended = await end.Task.WaitAsync(Short);
        Assert.Equal(SessionEndReasons.HelperClosed, ended.Reason); // 按「助手侧异常」结束……
        Assert.Empty(viewer.SentControls);                           // ……且这条残缺的消息不转给查看端
    }

    [Fact]
    public async Task HelperUplink_WellFormedSessionEnded_IsRelayedAsHelperReported()
    {
        var viewer = new FakeSessionConnection(Fingerprint);
        var end = new SessionEndSignal();
        var relay = new SessionRelay(viewer, end, new CapturingLog());
        var reported = new HelperControlLine(new HelperSessionEnded("resized").ToMessage());

        await relay.RunHelperUplinkAsync(new ScriptedHelperEndpoint(reported), CancellationToken.None).WaitAsync(Short);

        Assert.Equal(SessionEndReasons.HelperReported, (await end.Task.WaitAsync(Short)).Reason);
        var relayed = Assert.Single(viewer.SentControls);
        Assert.Equal(SessionControlMessages.SessionEndedType, relayed.Type);
        Assert.Equal("resized", SessionControlMessages.ReadEndReason(relayed));
    }

    /// <summary>上行一条给定消息后关闭管道的假助手端点;也用于让首读即以指定异常失败。</summary>
    private sealed class ScriptedHelperEndpoint : IHelperEndpoint
    {
        private readonly Queue<Func<Task<HelperPipeMessage>>> _script = new();

        public ScriptedHelperEndpoint(Exception readFailure) => _script.Enqueue(() => Task.FromException<HelperPipeMessage>(readFailure));

        public ScriptedHelperEndpoint(HelperPipeMessage only)
        {
            _script.Enqueue(() => Task.FromResult(only));
            _script.Enqueue(() => Task.FromException<HelperPipeMessage>(new EndOfStreamException()));
        }

        public int? HelperProcessId => null;

        public Task<HelperPipeMessage> ReadAsync(CancellationToken cancellationToken) =>
            _script.TryDequeue(out var next) ? next() : Task.FromException<HelperPipeMessage>(new EndOfStreamException());

        public Task WriteControlAsync(HelperControlMessage message, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task EndAsync(string reason) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
