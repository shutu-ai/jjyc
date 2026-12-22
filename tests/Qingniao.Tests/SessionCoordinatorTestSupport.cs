using System.Collections.Concurrent;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Channels;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;
using Qingniao.Service;
using Qingniao.Service.Ipc;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

/// <summary>
/// 会话协调器测试的假传输端(M2-T7「Fake 传输注入」):一个可编程的接受器与查看端连接。
/// 假连接记录服务发来的控制消息与视频帧,可由测试推送入站控制消息 / 输入批次,或「断开」
/// (在途读以失败结束,模拟对端关闭连接),并记录 DisposeAsync 次数。不触碰任何网络。
/// </summary>
internal sealed class FakeSessionAcceptor : ISessionAcceptor
{
    private readonly Channel<object> _incoming = Channel.CreateUnbounded<object>();

    private Exception? _listenFailure;

    /// <summary>让随后的 WaitForListenAsync 抛出(模拟端口被占等监听失败)。</summary>
    public void FailListen(Exception exception) => _listenFailure = exception;

    /// <summary>排入一条待接受的查看端连接。</summary>
    public void Enqueue(ISessionConnection connection) => _incoming.Writer.TryWrite(connection);

    /// <summary>排入一次接受失败(模拟握手失败 / 身份被拒等由传输层抛出的异常)。</summary>
    public void FailNextAccept(Exception exception) => _incoming.Writer.TryWrite(exception);

    public Task WaitForListenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _listenFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
    }

    public async Task<ISessionConnection> AcceptAsync(CancellationToken cancellationToken)
    {
        var item = await _incoming.Reader.ReadAsync(cancellationToken);
        return item is Exception exception ? throw exception : (ISessionConnection)item;
    }

    public ValueTask DisposeAsync()
    {
        _incoming.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}

/// <summary>假查看端连接:实现 <see cref="ISessionConnection"/>,行为由测试驱动。</summary>
internal sealed class FakeSessionConnection : ISessionConnection
{
    private readonly Channel<ControlMessage> _controlIn = Channel.CreateUnbounded<ControlMessage>();

    private readonly Channel<byte[]> _inputIn = Channel.CreateUnbounded<byte[]>();

    private Exception? _failure;

    private int _disposeCount;

    public FakeSessionConnection(string remoteFingerprint) => RemoteFingerprint = remoteFingerprint;

    public string RemoteFingerprint { get; }

    /// <summary>服务发给查看端的控制消息(按发送序)。</summary>
    public ConcurrentQueue<ControlMessage> SentControls { get; } = new();

    /// <summary>服务发给查看端的视频帧(按发送序):帧头 + 载荷副本。</summary>
    public ConcurrentQueue<(FrameHeader Header, byte[] Payload)> SentFrames { get; } = new();

    /// <summary>DisposeAsync 实际执行的次数。</summary>
    public int DisposeCount => Volatile.Read(ref _disposeCount);

    /// <summary>注入 DisposeAsync 的故障(R14 失败路径测试):非 null 时 DisposeAsync 在释放任何状态<b>之前</b>抛出
    /// (连接存活,终止未完成)。null = 正常释放。</summary>
    public Exception? DisposeFailure { get; set; }

    /// <summary>查看端 → 服务:推送一条控制消息。</summary>
    public void PushControl(ControlMessage message) => _controlIn.Writer.TryWrite(message);

    /// <summary>查看端 → 服务:推送一个输入批次(QUIC 输入流上的不透明记录)。</summary>
    public void PushInput(byte[] batch) => _inputIn.Writer.TryWrite(batch);

    /// <summary>查看端断开:在途读立即以连接故障失败(默认 IOException),之后的读同样失败。</summary>
    public void Disconnect(Exception? reason = null)
    {
        _failure = reason ?? new IOException("对端已关闭连接(测试)");
        _controlIn.Writer.TryComplete(_failure);
        _inputIn.Writer.TryComplete(_failure);
    }

    public Task SendControlAsync(ControlMessage message, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeCount) != 0, this);
        SentControls.Enqueue(message);
        return Task.CompletedTask;
    }

    public async Task<ControlMessage> ReceiveControlAsync(CancellationToken cancellationToken) =>
        await ReadInboundAsync(_controlIn.Reader, cancellationToken);

    public Task SendVideoFrameAsync(FrameHeader header, ReadOnlyMemory<byte> h264Nals, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeCount) != 0, this);
        SentFrames.Enqueue((header, h264Nals.ToArray()));
        return Task.CompletedTask;
    }

    public async Task<byte[]> ReceiveInputAsync(CancellationToken cancellationToken) =>
        await ReadInboundAsync(_inputIn.Reader, cancellationToken);

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCount);
        if (DisposeFailure is not null)
            throw DisposeFailure; // 同步抛出:await 侧照常捕获(R14 失败路径注入)
        var disposed = new ObjectDisposedException(nameof(FakeSessionConnection), "会话已释放(测试)。");
        _controlIn.Writer.TryComplete(disposed);
        _inputIn.Writer.TryComplete(disposed);
        return ValueTask.CompletedTask;
    }

    private async Task<T> ReadInboundAsync<T>(ChannelReader<T> reader, CancellationToken cancellationToken)
    {
        try
        {
            return await reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException exception)
        {
            throw _failure ?? new IOException("查看端连接已关闭(测试)。", exception);
        }
    }
}

/// <summary>
/// 进程内的「假助手」(M2-T7):通过真实命名管道连上被测服务建出的管道,按 T8 的约定行事——启动即发 HelperReady、
/// 等 SessionStart、随后循环接收下行控制消息,收到 SessionEnded 即结束并关闭管道。测试可在会话期内向服务上行帧 /
/// 控制行,或直接关闭管道模拟助手进程退出。会话期行为(如用 FakeCaptureSource/FakeEncoder 出帧)经构造注入,
/// 与接收循环并行运行;会话结束时的收尾(释放资源)经 <see cref="OnEnded"/> 注入,在循环的 finally 中执行。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class InProcessFakeHelper : IAsyncDisposable
{
    private readonly Func<HelperSessionStart, InProcessFakeHelper, CancellationToken, Task>? _onStarted;

    private readonly HelperPipeTestClient _client;

    private readonly CancellationTokenSource _loopCts;

    private readonly Task _loop;

    private Task? _sessionTask;

    private int _disposed;

    private InProcessFakeHelper(HelperPipeTestClient client, Func<HelperSessionStart, InProcessFakeHelper, CancellationToken, Task>? onStarted)
    {
        _client = client;
        _onStarted = onStarted;
        _loopCts = new CancellationTokenSource();
        _loop = Task.Run(ReceiveLoopAsync);
    }

    /// <summary>已收到的 SessionStart(服务 → 助手);收到后置位。</summary>
    public TaskCompletionSource<HelperSessionStart> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>助手循环结束(收到 SessionEnded / 管道 EOF / 取消)后置位;注入的会话期行为抛出时带异常结束。</summary>
    public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>服务发给助手的全部控制消息(按接收序)。</summary>
    public ConcurrentQueue<HelperControlMessage> Received { get; } = new();

    /// <summary>结束原因:SessionEnded 的 reason;管道直接关闭(EOF)则为 null。</summary>
    public string? EndReason { get; private set; }

    /// <summary>会话结束时的收尾动作(如释放采集 / 编码资源),在管道关闭前于循环的 finally 中执行。</summary>
    public Func<Task>? OnEnded { get; set; }

    /// <summary>true = 收到 SessionEnded 只记录、不退出(模拟不守规矩的助手):服务须在宽限期后强制回收。</summary>
    public bool IgnoreSessionEnded { get; set; }

    /// <summary>收到 SessionEnded 时的附加行为(如在关停排空阶段再上行一条坏行然后关管道),在退出循环之前执行。</summary>
    public Func<InProcessFakeHelper, HelperControlMessage, Task>? OnSessionEnded { get; set; }

    /// <summary>连接管道并发出 HelperReady(真实助手启动即连),随后进入接收循环。</summary>
    public static async Task<InProcessFakeHelper> ConnectAsync(
        string pipeName, Func<HelperSessionStart, InProcessFakeHelper, CancellationToken, Task>? onStarted, CancellationToken cancellationToken)
    {
        var client = await HelperPipeTestClient.ConnectAsync(pipeName, TimeSpan.FromSeconds(15));
        await client.WriteControlAsync(HelperReadyMessage.ToMessage(), cancellationToken);
        return new InProcessFakeHelper(client, onStarted);
    }

    /// <summary>助手 → 服务:上行一帧。</summary>
    public Task SendFrameAsync(FrameHeader header, byte[] h264Nals) =>
        _client.WriteFrameAsync(header, h264Nals, CancellationToken.None);

    /// <summary>助手 → 服务:上行一条控制行(如将来的 InputAck,或助手侧的 SessionEnded)。</summary>
    public Task SendControlAsync(HelperControlMessage message) =>
        _client.WriteControlAsync(message, CancellationToken.None);

    /// <summary>助手 → 服务:绕过编解码器写一行原始文本(制造协议违例:非 JSON 行、缺字段的消息等)。</summary>
    public Task SendRawLineAsync(string rawLine) =>
        _client.WriteRawAsync(Encoding.UTF8.GetBytes(rawLine + "\n"), CancellationToken.None);

    /// <summary>直接关闭管道端(模拟助手进程退出),不等待接收循环;可在循环内的钩子里调用。</summary>
    public void ClosePipe() => _client.Dispose();

    /// <summary>模拟助手进程退出:直接关闭管道端(服务读到 EOF)。返回后接收循环已结束。</summary>
    public async Task ExitAsync()
    {
        _loopCts.Cancel();
        _client.Dispose();
        await WaitLoopAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _loopCts.Cancel();
        _client.Dispose();
        await WaitLoopAsync();
    }

    private async Task WaitLoopAsync()
    {
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or EndOfStreamException or TimeoutException)
        {
            // 循环已随管道关闭 / 取消结束
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var token = _loopCts.Token;
        try
        {
            while (true)
            {
                var message = await _client.ReadAsync(token);
                if (message is HelperVideoFrame)
                    continue; // 服务不向助手下行帧;遇到即忽略
                var control = ((HelperControlLine)message).Message;
                Received.Enqueue(control);
                if (control.Type == HelperMessageTypes.SessionStart)
                {
                    var start = HelperSessionStart.FromMessage(control);
                    Started.TrySetResult(start);
                    if (_onStarted is { } onStarted)
                        _sessionTask = onStarted(start, this, token); // 与接收循环并行的会话期行为
                    continue;
                }

                if (control.Type == HelperMessageTypes.SessionEnded)
                {
                    EndReason = HelperSessionEnded.FromMessage(control).Reason;
                    if (OnSessionEnded is { } onSessionEnded)
                        await onSessionEnded(this, control);
                    if (!IgnoreSessionEnded)
                        break;
                }
            }
        }
        catch (Exception exception) when (exception is EndOfStreamException or OperationCanceledException or HelperPipeProtocolException or IOException or FormatException or ObjectDisposedException)
        {
            // 管道被服务端关闭(EOF)、被测试钩子关闭或取消:正常收尾
        }
        finally
        {
            await SettleAsync(_sessionTask); // 注入的会话期行为先行收尾(其异常经 Ended 透给测试)
            if (OnEnded is { } onEnded)
                await SettleAsync(onEnded());
            _client.Dispose(); // 循环结束 = 助手进程退出:关闭管道端,服务随即读到 EOF
            Ended.TrySetResult();
        }
    }

    private async Task SettleAsync(Task? task)
    {
        if (task is null)
            return;
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
            // 被 取消 / 超时:视为已收尾
        }
        catch (Exception exception)
        {
            Ended.TrySetException(exception);
        }
    }
}

/// <summary>进程内假助手的「进程」替身:Id 即本测试进程(服务按它核验管道客户端身份),停止 = 关闭假助手。</summary>
[SupportedOSPlatform("windows")]
internal sealed class InProcessHelperProcess(InProcessFakeHelper helper) : IHelperProcess
{
    public bool Stopped { get; private set; }

    public int Id => Environment.ProcessId;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Stopped = true;
        await helper.DisposeAsync();
    }

    public async ValueTask DisposeAsync() => await helper.DisposeAsync();
}

/// <summary>
/// 以进程内假助手实现 <see cref="IHelperLauncher"/>:每次拉起都真实地连上被测服务建出的命名管道
/// (身份核验、HelperReady → SessionStart、SessionEnded / EOF 关停全部按真实协议走),只是不真的创建进程。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class InProcessFakeHelperLauncher : IHelperLauncher
{
    private readonly Func<HelperSessionStart, InProcessFakeHelper, CancellationToken, Task>? _onStarted;

    public InProcessFakeHelperLauncher(
        Func<HelperSessionStart, InProcessFakeHelper, CancellationToken, Task>? onStarted = null,
        Func<Task>? onEnded = null,
        Action<InProcessFakeHelper>? configure = null)
    {
        _onStarted = onStarted;
        _onEnded = onEnded;
        _configure = configure;
    }

    private readonly Action<InProcessFakeHelper>? _configure;

    private readonly Func<Task>? _onEnded;

    /// <summary>非空时下一次拉起直接抛出(模拟助手 exe 缺失等拉起失败)。</summary>
    public Exception? LaunchFailure { get; set; }

    public ConcurrentQueue<InProcessFakeHelper> Helpers { get; } = new();

    /// <summary>每次拉起交出的「进程」替身(停止即回收)。</summary>
    public ConcurrentQueue<IHelperProcess> Processes { get; } = new();

    public int LaunchCount;

    public async Task<IHelperProcess> LaunchAsync(string pipeName, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref LaunchCount);
        if (LaunchFailure is { } failure)
            throw failure;
        var helper = await InProcessFakeHelper.ConnectAsync(pipeName, _onStarted, cancellationToken);
        helper.OnEnded = _onEnded;
        _configure?.Invoke(helper);
        Helpers.Enqueue(helper);
        var process = new InProcessHelperProcess(helper);
        Processes.Enqueue(process);
        return process;
    }
}

/// <summary>
/// 询问委托的脚本(M2-T7「询问缝」):记录每次询问的请求。应答可预先排定(<see cref="AnswerNext"/>);
/// 未排定的询问一直挂起并把它的「放行开关」放进 <see cref="Pending"/>,由测试在事后拨动——
/// 用来验证「人在决定之前会话保持休眠」、超时默认拒绝,以及挂起的询问不随连接取消而自作主张。
/// </summary>
internal sealed class PromptScript
{
    private readonly Queue<bool> _scripted = new();

    private readonly object _gate = new();

    private readonly Channel<TrustPromptRequest> _requestStream = Channel.CreateUnbounded<TrustPromptRequest>();

    /// <summary>每次询问收到的请求(按序)。</summary>
    public ConcurrentQueue<TrustPromptRequest> Requests { get; } = new();

    /// <summary>尚未排定应答的询问的放行开关(按序):SetResult(true) = 信任,false = 拒绝。</summary>
    public ConcurrentQueue<TaskCompletionSource<bool>> Pending { get; } = new();

    /// <summary>等到下一次询问的请求(带上限,由调用方经 WaitAsync 施加)。</summary>
    public Task<TrustPromptRequest> NextRequestAsync() => _requestStream.Reader.ReadAsync().AsTask();

    /// <summary>预先排定下一次询问的应答。</summary>
    public void AnswerNext(bool trust)
    {
        lock (_gate)
        {
            _scripted.Enqueue(trust);
        }
    }

    /// <summary>作为询问委托交给协调器。</summary>
    public async Task<bool> AskAsync(TrustPromptRequest request, CancellationToken cancellationToken)
    {
        bool scripted = false;
        TaskCompletionSource<bool>? gate = null;
        lock (_gate)
        {
            if (!_scripted.TryDequeue(out scripted))
            {
                // 真实的控制台读取不会因为连接取消而被打断:这里同样不理会 cancellationToken,由协调器自行放弃等待。
                // 放行开关先于请求公开:测试读到请求时一定能拿到对应的开关。
                gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Pending.Enqueue(gate);
            }
        }

        Requests.Enqueue(request);
        _requestStream.Writer.TryWrite(request);
        return gate is null ? scripted : await gate.Task;
    }
}
