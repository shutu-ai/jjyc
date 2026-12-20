using System.Runtime.InteropServices;
using System.Threading.Channels;
using Qingniao.Core.Input;
using Qingniao.Core.Logging;

namespace Qingniao.ViewerCore.Input;

/// <summary>
/// 输入批发送器(M2-T10 主控端输入桥):界面线程上的键鼠事件先入队,由唯一的一个泵按序成批发给被控端。
/// <list type="bullet">
/// <item><b>顺序</b>:单泵串行发送——「按下」永远先于「抬起」;并发地直接调 <c>ViewClient.SendInputAsync</c> 做不到这一点。</item>
/// <item><b>合并</b>:一次排空队列时<b>相邻</b>的鼠标移动只留最新位置(中间点没有意义);其它事件及其相对顺序原样保留。</item>
/// <item><b>批量上限</b>:<see cref="MaxBatchEvents"/> 个事件一批(与助手端 SendInput 的分次粒度一致),超出留给下一批。</item>
/// <item><b>失败</b>:发送失败(会话已收场、传输故障)记一条 <c>Warn</c> 后停止通道——之后的 <see cref="Enqueue"/> 返回 false,不积压。
/// 日志不含任何事件内容(硬约束 #3)。</item>
/// </list>
/// <see cref="Enqueue"/> 可从任意线程调用且不阻塞;<see cref="StopAsync"/> 等泵把已排队的发完(有上限)。
/// </summary>
public sealed class InputBatchSender : IAsyncDisposable
{
    /// <summary>一批里最多的事件数。</summary>
    public const int MaxBatchEvents = 64;

    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(5);

    private readonly Func<ReadOnlySpan<InputEvent>, CancellationToken, Task> _sendAsync;

    private readonly ILog _log;

    private readonly Channel<InputEvent> _queue = Channel.CreateUnbounded<InputEvent>(new UnboundedChannelOptions { SingleReader = true });

    private readonly CancellationTokenSource _stop = new();

    private readonly Task _pump;

    private long _batchesSent;

    private int _stopped;

    private int _completed;

    /// <summary>创建并启动泵。</summary>
    /// <param name="sendAsync">实际发送(通常是 <c>ViewClient.SendInputAsync</c>);抛出即视为通道终止。</param>
    /// <param name="log">日志。</param>
    public InputBatchSender(Func<ReadOnlySpan<InputEvent>, CancellationToken, Task> sendAsync, ILog log)
    {
        ArgumentNullException.ThrowIfNull(sendAsync);
        ArgumentNullException.ThrowIfNull(log);
        _sendAsync = sendAsync;
        _log = log;
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>已发出的批次数。</summary>
    public long BatchesSent => Interlocked.Read(ref _batchesSent);

    /// <summary>通道是否已停止(发送失败,或已 <see cref="Complete"/> / 收尾)。</summary>
    public bool IsStopped => Volatile.Read(ref _stopped) != 0 || _stop.IsCancellationRequested || Volatile.Read(ref _completed) != 0;

    /// <summary>入队一条输入事件;通道已停止或已完成时返回 false(事件被丢弃)。</summary>
    public bool Enqueue(InputEvent inputEvent)
    {
        ArgumentNullException.ThrowIfNull(inputEvent);
        return !IsStopped && _queue.Writer.TryWrite(inputEvent);
    }

    /// <summary>不再有输入:泵把已排队的发完即退出。</summary>
    public void Complete()
    {
        Volatile.Write(ref _completed, 1);
        _queue.Writer.TryComplete();
    }

    /// <summary>等泵把已排队的发完并退出(上限 <see cref="StopGrace"/>,超时则取消在途的发送);幂等。</summary>
    public async Task StopAsync()
    {
        _queue.Writer.TryComplete();
        try
        {
            await _pump.WaitAsync(StopGrace).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _stop.Cancel(); // 发送被堵住(会话已断):不再等
            await QuietlyAwaitAsync(_pump).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task PumpAsync()
    {
        var batch = new List<InputEvent>(MaxBatchEvents);
        try
        {
            while (true)
            {
                batch.Clear();
                batch.Add(await _queue.Reader.ReadAsync(_stop.Token).ConfigureAwait(false));
                while (batch.Count < MaxBatchEvents && _queue.Reader.TryRead(out var next))
                {
                    if (next is MouseAbsolute && batch[^1] is MouseAbsolute)
                    {
                        batch[^1] = next; // 连续的鼠标移动:只留最新位置
                    }
                    else
                    {
                        batch.Add(next);
                    }
                }

                var pending = _sendAsync(CollectionsMarshal.AsSpan(batch), _stop.Token); // 只在同步段使用列表的底层数组
                await pending.ConfigureAwait(false);
                Interlocked.Increment(ref _batchesSent);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ChannelClosedException)
        {
            // 收尾:已完成的队列或被取消的在途发送
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Interlocked.Exchange(ref _stopped, 1);
            _log.Warn($"输入通道停止:批次发送失败({exception.GetType().Name}:{exception.Message});之后的输入不再发送");
        }
    }

    private static async Task QuietlyAwaitAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 泵的失败已由泵自己记录
        }
    }
}
