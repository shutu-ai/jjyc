// 主控端输入桥(M2-T10)的单元测试,全部不需要 Live:鼠标坐标归一化(位置 ÷ 渲染区尺寸)、Win32 键鼠消息到位事件的解码、
// 有序且合并连续鼠标移动的输入批发送器。不碰 WPF / 真实窗口 / 网络。
using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Qingniao.Core.Input;
using Qingniao.ViewerCore.Input;

namespace Qingniao.Tests;

[SupportedOSPlatform("windows")]
public class InputBridgeTests
{
    private const double Tolerance = 1e-12;

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(5);

    // ---------------------------------------------------------------- 坐标归一化

    [Theory]
    [InlineData(0, 0, 800, 600, 0, 0)]
    [InlineData(400, 300, 800, 600, 0.5, 0.5)]
    [InlineData(200, 150, 400, 300, 0.5, 0.5)] // 半尺寸、同一相对位置:与像素密度 / 单位无关
    [InlineData(800, 600, 800, 600, 1, 1)] // 右下边界外一格:夹进 [0,1]
    [InlineData(-50, 700, 800, 600, 0, 1)] // 捕获拖动期间坐标可以落在渲染区之外
    [InlineData(10, 20, 0, 0, 0, 0)] // 渲染区尚未排版(尺寸 0)
    [InlineData(10, 20, -1, 100, 0, 0)]
    public void Normalize_DividesByTheRenderAreaSize_AndClampsToTheUnitSquare(
        double x, double y, double width, double height, double expectedNx, double expectedNy)
    {
        var (nx, ny) = PointerNormalizer.Normalize(x, y, width, height);

        Assert.Equal(expectedNx, nx, Tolerance);
        Assert.Equal(expectedNy, ny, Tolerance);
    }

    [Fact]
    public void Normalize_KeepsFullPrecision_AndNeverEscapesTheUnitSquare()
    {
        var (nx, ny) = PointerNormalizer.Normalize(800.0 / 3, 600, 800, 600);

        Assert.Equal(1.0 / 3, nx, Tolerance);
        Assert.Equal(1.0, ny, Tolerance);
        Assert.Equal((0.0, 0.05), PointerNormalizer.Normalize(double.NaN, 30, 800, 600)); // NaN 按 0
        Assert.Equal((1.0, 1.0), PointerNormalizer.Normalize(double.PositiveInfinity, 600, 800, 600)); // 越界夹到边界
        Assert.Equal((0.0, 0.0), PointerNormalizer.Normalize(10, 20, double.NaN, 600)); // 渲染区尺寸非有限:没有可除的尺寸
        Assert.Equal((0.0, 0.0), PointerNormalizer.Normalize(10, 20, double.PositiveInfinity, 600));
    }

    // ---------------------------------------------------------------- Win32 键鼠消息 → 输入事件

    [Fact]
    public void DecodeKeyMessage_TakesTheScanCodeAndExtendedFlag_FromLParam()
    {
        // winuser.h:位 16–23 扫描码,位 24 扩展键标志,位 30 先前状态,位 31 过渡状态(按下 0 / 抬起 1);后两位不参与解码
        Assert.Equal(new KeyScan(0x1E, up: false), Win32MessageDecoder.DecodeKeyMessage(KeyMessage(0x1E), keyUp: false)); // A
        Assert.Equal(new KeyScan(0x1E, up: true), Win32MessageDecoder.DecodeKeyMessage(RaisedKeyMessage(0x1E), keyUp: true));
        Assert.Equal(new KeyScan(0x4D, up: false, extended: true), Win32MessageDecoder.DecodeKeyMessage(KeyMessage(0x4D, extended: true), keyUp: false)); // 方向键 →
        Assert.Equal(new KeyScan(0x1C, up: false, extended: true), Win32MessageDecoder.DecodeKeyMessage(KeyMessage(0x1C, extended: true), keyUp: false)); // 小键盘 Enter
        Assert.Equal(new KeyScan(0x5A, up: false, extended: true), Win32MessageDecoder.DecodeKeyMessage(KeyMessage(0x5A, extended: true), keyUp: false)); // 右 Shift(E0 5A)
        Assert.Equal(new KeyScan(0x2A, up: false), Win32MessageDecoder.DecodeKeyMessage(KeyMessage(0x2A), keyUp: false)); // 左 Shift
    }

    [Fact]
    public void DecodeClientPoint_UnpacksSignedSixteenBitCoordinates()
    {
        Assert.Equal((123, 456), Win32MessageDecoder.DecodeClientPoint((nint)((456u << 16) | 123u)));
        Assert.Equal((-5, -1), Win32MessageDecoder.DecodeClientPoint(unchecked((nint)(uint)((0xFFFFu << 16) | 0xFFFBu)))); // 捕获期间落在窗口左上方
        Assert.Equal((32767, -32768), Win32MessageDecoder.DecodeClientPoint(unchecked((nint)(uint)((0x8000u << 16) | 0x7FFFu))));
    }

    [Fact]
    public void DecodeWheelDelta_ReadsTheSignedHighWordOfWParam()
    {
        Assert.Equal(120, Win32MessageDecoder.DecodeWheelDelta((nint)(120u << 16))); // 向上一格
        Assert.Equal(-120, Win32MessageDecoder.DecodeWheelDelta(unchecked((nint)(uint)(0xFF88u << 16)))); // 向下一格
        Assert.Equal(240, Win32MessageDecoder.DecodeWheelDelta((nint)(240u << 16)));
        Assert.Equal(0, Win32MessageDecoder.DecodeWheelDelta(0));
    }

    [Fact]
    public void DecodeExtendedButton_MapsXButtonOneAndTwo_ToTheMouseButtonCodes()
    {
        Assert.Equal(3, Win32MessageDecoder.DecodeExtendedButton((nint)(1u << 16))); // XBUTTON1 → MouseButton.XButton1 == 3
        Assert.Equal(4, Win32MessageDecoder.DecodeExtendedButton((nint)(2u << 16))); // XBUTTON2 → MouseButton.XButton2 == 4
        Assert.Throws<ArgumentOutOfRangeException>(() => Win32MessageDecoder.DecodeExtendedButton(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Win32MessageDecoder.DecodeExtendedButton((nint)(3u << 16)));
    }

    /// <summary>拼一个 WM_KEYDOWN 的 lParam(重复次数 1,先前状态为抬起,过渡状态 = 按下)。</summary>
    private static nint KeyMessage(int scanCode, bool extended = false) =>
        (nint)((uint)scanCode << 16 | (extended ? 1u << 24 : 0u) | 1u);

    /// <summary>拼一个 WM_KEYUP 的 lParam(先前状态为按下,过渡状态 = 抬起)。</summary>
    private static nint RaisedKeyMessage(int scanCode) =>
        (nint)((uint)scanCode << 16 | 1u | (1u << 30) | (1u << 31));

    // ---------------------------------------------------------------- 输入批发送器

    [Fact]
    public async Task Sender_KeepsKeyAndButtonOrder_WithinABatchAndAcrossBatches()
    {
        var send = new RecordingSend();
        await using var sender = new InputBatchSender(send.SendAsync, new RecordingLog());
        sender.Enqueue(new KeyScan(0x1E, up: false)); // 第一批:被闸门挡住,直到后面的都已入队

        await send.FirstSendEntered.Task.WaitAsync(Short);
        sender.Enqueue(new KeyScan(0x1E, up: true)); // 按下必须先于抬起
        sender.Enqueue(new Wheel(120));
        sender.Enqueue(new MouseButton(0, down: true));
        send.FirstSendGate.SetResult();
        await sender.StopAsync();

        Assert.Equal(
            new[]
            {
                new InputEvent[] { new KeyScan(0x1E, up: false) },
                new InputEvent[] { new KeyScan(0x1E, up: true), new Wheel(120), new MouseButton(0, down: true) },
            },
            send.BatchArray);
        Assert.Equal(2, sender.BatchesSent);
    }

    [Fact]
    public async Task Sender_CoalescesConsecutiveMouseMoves_ToTheLatestPositionOnly()
    {
        var send = new RecordingSend();
        await using var sender = new InputBatchSender(send.SendAsync, new RecordingLog());
        sender.Enqueue(new Wheel(0)); // 第一批(闸门)

        await send.FirstSendEntered.Task.WaitAsync(Short);
        var first = new MouseAbsolute(0.10, 0.10);
        sender.Enqueue(first);
        sender.Enqueue(new KeyScan(0x1E, up: false));
        sender.Enqueue(new MouseAbsolute(0.20, 0.20));
        sender.Enqueue(new MouseAbsolute(0.30, 0.30));
        sender.Enqueue(new MouseAbsolute(0.40, 0.40));
        send.FirstSendGate.SetResult();
        await sender.StopAsync();

        // 中间的移动点没有意义:只发最新位置;按键之后的移动是另一次移动,不与按键之前的合并
        Assert.Equal(
            new[]
            {
                new InputEvent[] { new Wheel(0) },
                new InputEvent[] { first, new KeyScan(0x1E, up: false), new MouseAbsolute(0.40, 0.40) },
            },
            send.BatchArray);
        Assert.Equal(2, sender.BatchesSent);
    }

    [Fact]
    public async Task Sender_BoundsTheBatchSize_AndPreservesOrderAcrossBatches()
    {
        var send = new RecordingSend();
        await using var sender = new InputBatchSender(send.SendAsync, new RecordingLog());
        sender.Enqueue(new Wheel(0)); // 第一批(闸门)

        await send.FirstSendEntered.Task.WaitAsync(Short);
        for (ushort code = 1; code <= 100; code++)
        {
            sender.Enqueue(new KeyScan(code, up: false));
        }

        send.FirstSendGate.SetResult();
        await sender.StopAsync();

        var batches = send.BatchArray;
        Assert.Equal(
            new[] { 1, InputBatchSender.MaxBatchEvents, 100 - InputBatchSender.MaxBatchEvents },
            batches.Select(batch => batch.Length).ToArray());
        Assert.Equal(
            Enumerable.Range(1, 100).Select(code => (ushort)code),
            batches.Skip(1).SelectMany(batch => batch).Cast<KeyScan>().Select(key => key.ScanCode));
        Assert.Equal(3, sender.BatchesSent);
    }

    [Fact]
    public async Task Sender_OnSendFailure_LogsOnceWithoutEventContent_AndStopsAcceptingInput()
    {
        var send = new RecordingSend { FailOnCall = 1 };
        send.FirstSendGate.SetResult();
        var log = new RecordingLog();
        await using var sender = new InputBatchSender(send.SendAsync, log);
        Assert.True(sender.Enqueue(new KeyScan(0x1E, up: false)));

        await ViewerTestSupport.UntilAsync(() => sender.IsStopped, "输入通道在发送失败后停止", Short);

        Assert.False(sender.Enqueue(new KeyScan(0x1E, up: true))); // 之后的输入不再接受,也不积压
        var warning = Assert.Single(log.Warnings);
        Assert.Contains("InvalidOperationException", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("KeyScan", warning, StringComparison.Ordinal); // 日志不含事件内容(硬约束 #3)
        Assert.Single(send.BatchArray);
        await sender.StopAsync(); // 之后的收尾是空操作
    }

    [Fact]
    public async Task Sender_CompleteDrainsQueuedInput_ThenRefusesMore()
    {
        var send = new RecordingSend();
        await using var sender = new InputBatchSender(send.SendAsync, new RecordingLog());
        sender.Enqueue(new Wheel(0)); // 第一批(闸门)

        await send.FirstSendEntered.Task.WaitAsync(Short);
        sender.Enqueue(new KeyScan(0x1E, up: false));
        sender.Enqueue(new KeyScan(0x1E, up: true));
        sender.Complete(); // 不再有输入:已排队的仍要发出
        send.FirstSendGate.SetResult();
        await sender.StopAsync();

        Assert.Equal(3, send.BatchArray.SelectMany(batch => batch).Count());
        Assert.False(sender.Enqueue(new Wheel(1)));
    }

    [Fact]
    public async Task Sender_DisposeIsIdempotent()
    {
        var sender = new InputBatchSender((_, _) => Task.CompletedTask, new RecordingLog());
        sender.Complete();
        await sender.DisposeAsync();
        await sender.DisposeAsync();

        Assert.False(sender.Enqueue(new Wheel(1)));
    }

    // ---------------------------------------------------------------- 输入闸:失焦释放全部按下态并暂停注入(T11 审批修订③)

    [Fact]
    public void Gate_PassesEventsThrough_AndTracksPressedKeysAndButtons()
    {
        var gate = new SessionInputGate();
        var keyDown = new KeyScan(0x1E, up: false); // A
        var extendedDown = new KeyScan(0x5A, up: false, extended: true); // 右 Shift(扩展)
        var buttonDown = new MouseButton(MouseButton.Right, down: true);

        // 放行原样;按下态被追踪(含扩展键位:同一扫描码的普通键与扩展键是两个独立状态)
        Assert.Same(keyDown, gate.Observe(keyDown).Single());
        Assert.Same(extendedDown, gate.Observe(extendedDown).Single());
        Assert.Same(buttonDown, gate.Observe(buttonDown).Single());
        Assert.Equal(3, gate.PressedCount);

        var keyUp = new KeyScan(0x1E, up: true); // 抬起解除按下态(扩展位配对)
        Assert.Same(keyUp, gate.Observe(keyUp).Single());
        Assert.Equal(2, gate.PressedCount);
        Assert.False(gate.IsSuspended);
    }

    [Fact]
    public void Gate_SuspendReleasesAllPressedStates_InStableOrder_AndPausesInjection()
    {
        var gate = new SessionInputGate();
        gate.Observe(new KeyScan(0x2A, up: false)); // 左 Shift(修饰键)
        gate.Observe(new KeyScan(0x5A, up: false, extended: true)); // 右 Shift(扩展)
        gate.Observe(new MouseButton(MouseButton.Right, down: true));

        var releases = gate.Suspend();

        // 释放事件:先全部按键(按扫描码序,扩展位原样),后鼠标键(按键码序)——顺序稳定可断言
        Assert.Equal(
            new InputEvent[]
            {
                new KeyScan(0x2A, up: true),
                new KeyScan(0x5A, up: true, extended: true),
                new MouseButton(MouseButton.Right, down: false),
            },
            releases);
        Assert.Equal(0, gate.PressedCount); // 按下态已清零:不残留
        Assert.True(gate.IsSuspended);

        // 暂停期间:注入暂停,一切事件被丢弃(包括迟到的抬起——对应键已释放)
        Assert.Empty(gate.Observe(new KeyScan(0x1E, up: true)));
        Assert.Empty(gate.Observe(new MouseAbsolute(0.5, 0.5)));
    }

    [Fact]
    public void Gate_SuspendWithNothingPressed_ReleasesNothing()
    {
        var gate = new SessionInputGate();
        Assert.Empty(gate.Suspend());
        Assert.True(gate.IsSuspended);
    }

    [Fact]
    public void Gate_ResumeRestoresInjection_AfterFocusReturns()
    {
        var gate = new SessionInputGate();
        gate.Observe(new KeyScan(0x1E, up: false));
        var releases = gate.Suspend();
        Assert.Single(releases); // 失焦释放:唯一的按下键被解除
        Assert.True(gate.IsSuspended);
        Assert.Empty(gate.Observe(new KeyScan(0x1F, up: true))); // 暂停期事件被丢弃

        gate.Resume();
        Assert.False(gate.IsSuspended);

        var key = new KeyScan(0x1E, up: false);
        Assert.Same(key, gate.Observe(key).Single()); // 重新聚焦:注入恢复
        Assert.Equal(1, gate.PressedCount);
    }

    [Fact]
    public void Gate_ResetAfterSessionEnd_ClearsLedgerAndSuspension()
    {
        var gate = new SessionInputGate();
        gate.Observe(new KeyScan(0x1E, up: false));
        gate.Observe(new MouseButton(MouseButton.Left, down: true));
        gate.Suspend();
        Assert.True(gate.IsSuspended); // 失焦:释放已完成(Suspend 即清账),暂停注入

        gate.Reset(); // 会话收场(窗口在 DisposeAsync 之后调用):暂停态一并解除,不带入下一次会话

        Assert.Equal(0, gate.PressedCount);
        Assert.False(gate.IsSuspended);
        var key = new KeyScan(0x2A, up: false);
        Assert.Same(key, gate.Observe(key).Single()); // 下一次会话直接可用
    }

    [Fact]
    public void Gate_RejectsNullEvent()
    {
        var gate = new SessionInputGate();
        Assert.Throws<ArgumentNullException>(() => gate.Observe(null!));
    }

    /// <summary>记录型的发送委托:第一批被闸门挡住(让测试在泵发出第一批之前把后面的事件排进队列),可指定在某一批上失败。</summary>
    private sealed class RecordingSend
    {
        public ConcurrentQueue<InputEvent[]> Sent { get; } = new();

        public TaskCompletionSource FirstSendGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstSendEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>在第几批(从 1 起)上抛出「会话已收场」;0 = 不失败。</summary>
        public int FailOnCall { get; set; }

        public InputEvent[][] BatchArray => Sent.ToArray();

        private int _calls;

        /// <summary>泵只保证事件在调用期间有效:先拷贝,再做异步部分。</summary>
        public Task SendAsync(ReadOnlySpan<InputEvent> events, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
            Sent.Enqueue(events.ToArray());
            return call == 1 ? SendFirstAsync(cancellationToken) : FailOnCallAsync(call);
        }

        private async Task SendFirstAsync(CancellationToken cancellationToken)
        {
            FirstSendEntered.TrySetResult();
            await FirstSendGate.Task.WaitAsync(cancellationToken);
            FailIfRequested(1);
        }

        private Task FailOnCallAsync(int call)
        {
            FailIfRequested(call);
            return Task.CompletedTask;
        }

        private void FailIfRequested(int call)
        {
            if (call == FailOnCall)
            {
                throw new InvalidOperationException("会话已收场");
            }
        }
    }
}
