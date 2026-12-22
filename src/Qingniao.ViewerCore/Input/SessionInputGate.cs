using Qingniao.Core.Input;

namespace Qingniao.ViewerCore.Input;

/// <summary>
/// 会话输入闸(M3A-T11 审批修订③):追踪查看端已按下未抬起的键(扫描码 + 扩展位,修饰键同权)与鼠标键;
/// 查看端窗口失焦(切窗 / 最小化)即<b>释放全部按下态并暂停注入</b>,重新聚焦恢复——杜绝远端卡键卡标
/// (失焦后本地收不到对应的抬起事件,远端按键会一直保持按下)。
/// <para><b>用法</b>:界面的每条键鼠事件先过 <see cref="Observe"/>(活跃期原样放行并记账,暂停期丢弃);
/// <see cref="Deactivated"/> 处调 <see cref="Suspend"/>(返回的释放事件逐条发送)并丢弃后续输入;
/// <see cref="Activated"/> 处调 <see cref="Resume"/>。线程安全(界面线程为主,加锁保底)。</para>
/// </summary>
public sealed class SessionInputGate
{
    private readonly object _gate = new();

    private readonly SortedSet<(ushort ScanCode, bool Extended)> _pressedKeys = new();

    private readonly SortedSet<byte> _pressedButtons = new();

    private bool _suspended;

    /// <summary>是否处于暂停注入(失焦)状态。</summary>
    public bool IsSuspended
    {
        get
        {
            lock (_gate)
            {
                return _suspended;
            }
        }
    }

    /// <summary>当前按下未释放的键 + 鼠标键总数(0 = 无卡键风险)。</summary>
    public int PressedCount
    {
        get
        {
            lock (_gate)
            {
                return _pressedKeys.Count + _pressedButtons.Count;
            }
        }
    }

    /// <summary>
    /// 处理一条界面输入事件:暂停期间一律丢弃(返回空);活跃期记下按下 / 抬起并原样放行。
    /// 返回应发送的事件(活跃期恰为一条,空事件数组不该出现——入参 null 即拒)。
    /// </summary>
    public IReadOnlyList<InputEvent> Observe(InputEvent inputEvent)
    {
        ArgumentNullException.ThrowIfNull(inputEvent);
        lock (_gate)
        {
            if (_suspended)
            {
                return []; // 失焦期间不见键鼠:一切事件丢弃,不注入
            }

            switch (inputEvent)
            {
                case KeyScan key:
                    if (key.Up)
                    {
                        _pressedKeys.Remove((key.ScanCode, key.Extended));
                    }
                    else
                    {
                        _pressedKeys.Add((key.ScanCode, key.Extended));
                    }

                    break;
                case MouseButton button:
                    if (button.Down)
                    {
                        _pressedButtons.Add(button.Button);
                    }
                    else
                    {
                        _pressedButtons.Remove(button.Button);
                    }

                    break;
            }

            return [inputEvent];
        }
    }

    /// <summary>
    /// 窗口失焦:生成并返回<b>全部</b>按下态的释放事件(先按键按扫描码序、扩展位原样,后鼠标键按键码序),
    /// 清空记账并进入暂停注入状态。调用方把返回的事件逐条发出(它们必须先于暂停期被丢弃的任何事件到达远端)。
    /// </summary>
    public IReadOnlyList<InputEvent> Suspend()
    {
        lock (_gate)
        {
            _suspended = true;
            IReadOnlyList<InputEvent> releases = [
                .. _pressedKeys.Select(key => (InputEvent)new KeyScan(key.ScanCode, up: true, key.Extended)),
                .. _pressedButtons.Select(button => (InputEvent)new MouseButton(button, down: false)),
            ];
            _pressedKeys.Clear();
            _pressedButtons.Clear();
            return releases;
        }
    }

    /// <summary>重新聚焦:恢复注入(按下态在失焦时已清零,不存在残留)。</summary>
    public void Resume()
    {
        lock (_gate)
        {
            _suspended = false;
        }
    }

    /// <summary>
    /// 会话收场:清空按下态记账并退出暂停。会话结束即远端输入域已关闭,失焦窗口的记账若不清,
    /// 会把「会话结束那一刻仍按着」的键泄漏进下一次会话;Reset 由窗口在会话释放<b>之后</b>调用。
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            _pressedKeys.Clear();
            _pressedButtons.Clear();
            _suspended = false;
        }
    }
}
