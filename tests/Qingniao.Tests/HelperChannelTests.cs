using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using Qingniao.Core.Capture;
using Qingniao.Core.Input;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;
using Qingniao.Service.Ipc;
using Qingniao.SessionHelper;
using static Qingniao.Tests.NoiseTestSupport;

namespace Qingniao.Tests;

/// <summary>
/// 会话助手侧的管道客户端 <see cref="HelperChannel"/>(M2-T8;裁定 R-P4:助手侧管道客户端封装在 T8 内实现并命名)、
/// 它与 T7 真实管道服务端的对接,以及助手进程入口的命令行。与 worker 的生命周期测试(HelperWorkerTests)分文件:
/// 合在一起超过 800 行上限。
/// <list type="bullet">
/// <item><b>连接</b>:默认构造的 <see cref="NamedPipeClientStream"/>(不指定模拟级别)——T7 §5 的硬性要求,否则服务端首条消息后的
/// 模拟复核会拒绝;对尚不存在的管道会等到出现或超时(BCL 已内置,不自建重试)。</item>
/// <item><b>与 T7 的真实 ServiceIpcServer 对接</b>:进程 PID 核验、模拟复核、HelperReady → SessionStart → 上行帧 →
/// 下行 InputBatch → 上行回执 → SessionEnded → EOF,全部在真实管道上按真实协议走。</item>
/// <item><b>命令行</b>:<c>--pipe &lt;name&gt;</c>;参数错误在任何初始化之前以退出码 2 报出。</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public class HelperChannelTests
{
    private const string AckType = "InputAck";

    // ---------------------------------------------------------------- 与 T7 真实服务端的全链路握手

    [Fact]
    public async Task RealChannel_PassesServiceIpcServerIdentityChecks_AndRunsTheFullSession()
    {
        // T7 §5:助手须用 NamedPipeClientStream 的默认构造(不指定模拟级别),否则服务端首条消息后的模拟复核会拒绝。
        // 被测 HelperChannel 连 T7 的真实 ServiceIpcServer:进程 PID 核验、模拟复核、HelperReady → SessionStart →
        // 上行帧 → 下行 InputBatch → 上行回执 → SessionEnded → EOF,全部按真实协议走一遍。
        await using var server = new ServiceIpcServer("qingniao-helper-" + Guid.NewGuid().ToString("N")[..16], new RecordingLog());
        var parts = new WorkerParts();
        parts.Source.EnqueueFrame(640, 360, keyframe: true).EnqueuePendingUntilCanceled();
        var channel = new HelperChannel(server.PipeName);
        await using var worker = new HelperSessionWorker(channel, parts.Capture, parts.Encoder, parts.Injector, parts.Log);
        using var stop = new CancellationTokenSource();

        var run = worker.RunAsync(stop.Token);
        await using var connection = await Within(server.WaitForConnectionAsync(Environment.ProcessId, WorkerTestSupport.Short, CancellationToken.None));

        var first = await Within(connection.ReadAsync(CancellationToken.None)); // 服务端首读即触发模拟复核
        Assert.True(first is HelperControlLine ready && HelperReadyMessage.Is(ready.Message));
        Assert.Equal(0, server.RejectedConnectionCount);

        await connection.WriteControlAsync(new HelperSessionStart("session-real", 0, 0, 30, 8000).ToMessage(), CancellationToken.None);
        var frame = Assert.IsType<HelperVideoFrame>(await Within(connection.ReadAsync(CancellationToken.None)));
        Assert.Equal(0UL, frame.Header.FrameId);
        Assert.True(frame.Header.IsKeyFrame);

        await connection.WriteControlAsync(
            HelperControlMessage.FromInputEnvelope(InputBatchEnvelope.Encode(3, 77, [new KeyScan(0x1E, up: false)])),
            CancellationToken.None);
        var ack = Assert.IsType<HelperControlLine>(await Within(connection.ReadAsync(CancellationToken.None)));
        Assert.Equal(AckType, ack.Message.Type);

        await connection.WriteControlAsync(new HelperSessionEnded("viewerDisconnected").ToMessage(), CancellationToken.None); // T7 的关停次序:先写通知,再把管道读到 EOF

        var result = await Within(run);

        Assert.Equal(HelperSessionEnd.ServiceEnded, result.End);
        Assert.Equal(1, result.FramesSent);
        await Assert.ThrowsAsync<EndOfStreamException>(() => connection.ReadAsync(CancellationToken.None));
        Assert.Equal(0, server.RejectedConnectionCount);
        Assert.Equal(1, parts.Capture.DisposeCalls);
        Assert.Equal(1, parts.Encoder.DisposeCalls);
    }

    // ---------------------------------------------------------------- HelperChannel(助手侧管道客户端,R-P4)

    [Fact]
    public async Task Channel_ConnectsEvenWhenThePipeIsCreatedAfterwards()
    {
        // 实测(2026-12-20):NamedPipeClientStream.ConnectAsync(timeout) 对尚不存在的管道会一直等到它出现或超时,
        // BCL 已内置等待,HelperChannel 不必自建重试。本用例把这条依赖钉住。
        var pipeName = "qingniao-helper-test-" + Guid.NewGuid().ToString("N")[..12];
        var channel = new HelperChannel(pipeName);

        var connecting = channel.ConnectAsync(WorkerTestSupport.Short, CancellationToken.None);
        await Task.Delay(300); // 此刻管道还不存在
        await using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 256 * 1024, 64 * 1024);

        await Within(connecting);
        await Within(server.WaitForConnectionAsync());
        Assert.True(channel.IsConnected);
        Assert.Equal(pipeName, channel.PipeName);
        await channel.DisposeAsync();
    }

    [Fact]
    public async Task Channel_ConnectTimesOut_WhenNoPipeEverAppears()
    {
        var channel = new HelperChannel("qingniao-helper-test-missing-" + Guid.NewGuid().ToString("N")[..12]);
        var elapsed = Stopwatch.StartNew();

        await Assert.ThrowsAsync<TimeoutException>(() => channel.ConnectAsync(TimeSpan.FromMilliseconds(300), CancellationToken.None));

        Assert.False(channel.IsConnected);
        Assert.InRange(elapsed.ElapsedMilliseconds, 250, 10_000); // 等满时限才判失败,不是一扑空就退
        await channel.DisposeAsync(); // 连接失败的通道照常可释放
        Assert.True(channel.IsDisposed);
    }

    [Fact]
    public async Task Channel_DisposeClosesThePipe_PeerSeesEof_AndFurtherUseThrows()
    {
        await using var service = FakeServicePipe.Create();
        var channel = new HelperChannel(service.PipeName);
        await channel.ConnectAsync(WorkerTestSupport.Short, CancellationToken.None);
        await service.AwaitConnectionAsync();

        await channel.DisposeAsync();
        await channel.DisposeAsync(); // 幂等

        Assert.True(channel.IsDisposed);
        Assert.False(channel.IsConnected);
        await Assert.ThrowsAsync<EndOfStreamException>(() => service.ReadRawAsync(CancellationToken.None)); // 对端读到干净 EOF
        await Assert.ThrowsAsync<ObjectDisposedException>(() => channel.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Channel_ConnectingTwice_IsRejected()
    {
        await using var service = FakeServicePipe.Create();
        var channel = new HelperChannel(service.PipeName);
        await channel.ConnectAsync(WorkerTestSupport.Short, CancellationToken.None);
        await service.AwaitConnectionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.ConnectAsync(WorkerTestSupport.Short, CancellationToken.None));
    }

    // ---------------------------------------------------------------- 进程入口:命令行(--pipe <name>)

    [Fact]
    public void CommandLine_ParsesPipeName()
    {
        Assert.Equal("qingniao-helper-0f1e2d3c4b5a6978", HelperCommandLine.Parse(["--pipe", "qingniao-helper-0f1e2d3c4b5a6978"]));
        Assert.Equal("qingniao-helper-0f1e2d3c4b5a6978", HelperCommandLine.Parse(["--pipe=qingniao-helper-0f1e2d3c4b5a6978"]));
    }

    // 集合初始化器里的 [ … ] 会被解析成索引器初始化,须写成显式数组
    public static TheoryData<string[]> InvalidCommandLines => new()
    {
        Array.Empty<string>(),                  // 没有参数
        new[] { "--pipe" },                     // 缺值
        new[] { "--pipe", "" },                 // 空名
        new[] { "--pipe", "   " },              // 空白名
        new[] { "--pipe", "a", "--pipe", "b" }, // 重复
        new[] { "extra", "--pipe", "a" },       // 多余的位置参数
        new[] { "--help" },                     // 不支持的开关
    };

    [Theory]
    [MemberData(nameof(InvalidCommandLines))]
    public void CommandLine_RejectsInvalidArguments_WithUsageExitCode(string[] args)
    {
        var exception = Assert.Throws<CommandLineException>(() => HelperCommandLine.Parse(args));

        Assert.Equal(2, CommandLineException.ProcessExitCode); // 与服务进程的参数错误同口径
        Assert.NotEmpty(exception.Message);
    }
}
