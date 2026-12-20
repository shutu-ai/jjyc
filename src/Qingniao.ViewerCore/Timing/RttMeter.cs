namespace Qingniao.ViewerCore.Timing;

/// <summary>
/// 往返时延计量(M2-T9,口径 M2-G):<b>全部在查看端本机单调时钟上求差</b>——发出时记一个读数、回执到达时再记一个,
/// 两者相减;任何发送端的 tick 都不参与。
/// <list type="bullet">
/// <item><b>输入响应 RTT</b>(<see cref="OnInputSent"/> → <see cref="OnInputAck"/>,<see cref="Snapshot"/>):输入批次从查看端发出,
/// 到助手的 <c>InputAck</c> 回到查看端的时间,覆盖网络往返 + 服务 / 助手转发 + 注入。回执按批次序号配对,乱序 / 重复 / 未知序号
/// 的回执不产生样本(只计数)。</item>
/// <item><b>网络 RTT</b>(<see cref="OnPing"/>,<see cref="NetworkSnapshot"/>):发 ping 时调用一次、收到对应 pong 时再调用一次,
/// 两次调用构成一个样本。M2 的控制协议没有 ping / pong 消息(T7 的服务忽略查看端上行控制消息),本计量在 M2 没有载体,
/// 数字留空。</item>
/// </list>
/// 在途(未回执)的输入有界:最多 <see cref="MaxOutstandingInputs"/> 个,超出丢最老的(注入失败时助手不回执,样本不该被这些
/// 悬空项拖成无界内存)。
/// </summary>
public sealed class RttMeter
{
    /// <summary>样本窗口默认容量(最近 4096 个样本)。</summary>
    public const int DefaultCapacity = LatencyWindow.DefaultCapacity;

    /// <summary>在途未回执输入的上限。</summary>
    public const int MaxOutstandingInputs = 256;

    private readonly MonotonicClock _clock;
    private readonly LatencyWindow _inputRtt;
    private readonly LatencyWindow _networkRtt;
    private readonly object _gate = new();

    // 在途输入:按发送序的最老在前(链表),序号 → 节点(同号重发时把旧节点挪到最后)
    private readonly LinkedList<(ushort Sequence, long SentAt)> _pending = new();
    private readonly Dictionary<ushort, LinkedListNode<(ushort Sequence, long SentAt)>> _pendingBySequence = new();

    private long _unmatchedAcks;
    private long _evictedPending;
    private long _pingSentAt;
    private bool _pingOutstanding;

    /// <summary>用系统单调时钟创建计量器。</summary>
    public RttMeter()
        : this(MonotonicClock.System, DefaultCapacity)
    {
    }

    /// <summary>用指定时钟与窗口容量创建计量器(测试注入可控时钟)。</summary>
    public RttMeter(MonotonicClock clock, int capacity = DefaultCapacity)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        _inputRtt = new LatencyWindow(capacity);
        _networkRtt = new LatencyWindow(capacity);
    }

    /// <summary>在途(已发出、尚未回执)的输入批次数。</summary>
    public int OutstandingInputs
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count;
            }
        }
    }

    /// <summary>收到的无法配对的回执数(未知序号或重复回执)。</summary>
    public long UnmatchedAcks
    {
        get
        {
            lock (_gate)
            {
                return _unmatchedAcks;
            }
        }
    }

    /// <summary>因超出在途上限而被丢弃的在途输入数。</summary>
    public long EvictedPendingInputs
    {
        get
        {
            lock (_gate)
            {
                return _evictedPending;
            }
        }
    }

    /// <summary>记下输入批次 <paramref name="sequence"/> 的发出时刻(查看端时钟)。</summary>
    public void OnInputSent(ushort sequence)
    {
        var now = _clock.Timestamp();
        lock (_gate)
        {
            if (_pendingBySequence.Remove(sequence, out var existing))
            {
                _pending.Remove(existing); // 同号重发:以最后一次发送为准
            }

            _pendingBySequence[sequence] = _pending.AddLast((sequence, now));
            while (_pending.Count > MaxOutstandingInputs)
            {
                var oldest = _pending.First!;
                _pending.RemoveFirst();
                _pendingBySequence.Remove(oldest.Value.Sequence);
                _evictedPending++;
            }
        }
    }

    /// <summary>记下输入批次 <paramref name="sequence"/> 的回执到达时刻,并计入输入响应 RTT;无法配对的回执只计数。</summary>
    public void OnInputAck(ushort sequence)
    {
        var now = _clock.Timestamp();
        lock (_gate)
        {
            if (!_pendingBySequence.Remove(sequence, out var node))
            {
                _unmatchedAcks++;
                return;
            }

            _pending.Remove(node);
            _inputRtt.Add(_clock.ToMilliseconds(now - node.Value.SentAt));
        }
    }

    /// <summary>
    /// 网络往返探测:发 ping 时调用一次(记下查看端时钟读数),收到对应 pong 时再调用一次(计入一个网络 RTT 样本)。
    /// 两次调用才构成一个样本;没有在途 ping 时的调用视为又一次发出。
    /// </summary>
    public void OnPing()
    {
        var now = _clock.Timestamp();
        lock (_gate)
        {
            if (_pingOutstanding)
            {
                _networkRtt.Add(_clock.ToMilliseconds(now - _pingSentAt));
                _pingOutstanding = false;
            }
            else
            {
                _pingSentAt = now;
                _pingOutstanding = true;
            }
        }
    }

    /// <summary>输入响应 RTT 的分位数快照(查看端时钟)。</summary>
    public LatencyStats Snapshot()
    {
        lock (_gate)
        {
            return _inputRtt.Snapshot();
        }
    }

    /// <summary>网络 RTT(ping / pong)的分位数快照(查看端时钟)。</summary>
    public LatencyStats NetworkSnapshot()
    {
        lock (_gate)
        {
            return _networkRtt.Snapshot();
        }
    }
}
