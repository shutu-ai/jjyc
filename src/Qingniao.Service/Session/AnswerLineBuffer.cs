using System.Threading.Channels;

namespace Qingniao.Service.Session;

/// <summary>
/// 控制台应答的行缓冲(审查修复波 I-2):进程内<b>唯一</b>的读取任务持续从行源读行、按递增序号送入队列,
/// 与「当前有没有询问在等」解耦——询问超时被协调器放弃时只是它自己的等待结束,读取任务原地待命:
/// 不会有悬挂在输入上的读取去吞掉下一次询问的应答,也不再每放弃一次就长期多占一个线程池线程。
/// <para><b>水位</b>:每次询问开题后记下「截至目前已读到的行数」,取应答时只接受序号大于水位的行——
/// 上一轮超时后迟到的应答、以及其它在本次开题之前就敲下的输入一律丢弃,不会被错配给这一轮
/// (否则给设备 A 的迟到「同意」会批准设备 B)。</para>
/// <para>输入结束(行源返回 null)或输入不可用(读失败)后读取任务退出,之后的每次询问立即得到「无应答」,
/// 按拒绝处理,不空转。</para>
/// <para>同一时刻至多一个询问在等(单会话闸保证);被取消的等待者自行退出,不带走队列里的行。</para>
/// </summary>
internal sealed class AnswerLineBuffer : IDisposable
{
    private readonly IAnswerLineSource _source;
    private readonly Channel<(long Sequence, string? Line)> _lines = Channel.CreateUnbounded<(long, string?)>(
        new UnboundedChannelOptions { SingleWriter = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _reader;
    private long _read;
    private volatile bool _inputEnded;

    public AnswerLineBuffer(IAnswerLineSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        _reader = Task.Run(ReadLoopAsync);
    }

    /// <summary>截至目前已读到的行数(含输入结束标记):询问开题时的水位。</summary>
    public long Watermark => Volatile.Read(ref _read);

    /// <summary>读取任务是否仍在待命(输入结束 / 不可用后为 false)。</summary>
    public bool IsReading => !_reader.IsCompleted;

    /// <summary>
    /// 等一条水位之后读到的行;水位及之前的行一律丢弃。返回 null = 输入已结束。
    /// 取消时抛 <see cref="OperationCanceledException"/>(询问被协调器放弃)。
    /// </summary>
    public async Task<string?> ReadAnswerAsync(long watermark, CancellationToken cancellationToken)
    {
        while (true)
        {
            while (_lines.Reader.TryRead(out var entry))
            {
                if (entry.Sequence > watermark)
                    return entry.Line;
            }

            if (_inputEnded)
                return null;

            var next = await _lines.Reader.ReadAsync(cancellationToken);
            if (next.Sequence > watermark)
                return next.Line;
        }
    }

    public void Dispose() => _stop.Cancel(); // 在途等待者各按自己的令牌结束;行源若不理会取消,读取任务随输入结束退出

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var line = await _source.ReadLineAsync(_stop.Token);
                Publish(line);
                if (line is null)
                    return; // 输入结束:不再读(再读只会立即返回 null 空转)
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // 释放
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Publish(null); // 输入不可用(如没有控制台 / 句柄被关闭):等同输入结束,并唤醒正在等的询问
        }
    }

    private void Publish(string? line)
    {
        if (line is null)
            _inputEnded = true;
        _lines.Writer.TryWrite((Interlocked.Increment(ref _read), line));
    }
}
