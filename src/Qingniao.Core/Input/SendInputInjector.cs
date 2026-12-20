using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Qingniao.Core.Input;

/// <summary>
/// 基于 <c>SendInput</c> 的输入注入(M2-T8)。
/// <list type="bullet">
/// <item><b>鼠标绝对坐标</b>:<see cref="ToAbsoluteCoordinate"/> 把归一化 [0,1] 换算到 SendInput 的绝对坐标域
/// (<c>(ushort)(Nx × 65535)</c>,截断);带 <c>MOUSEEVENTF_ABSOLUTE</c> 而<b>不带</b> <c>MOUSEEVENTF_VIRTUALDESK</c>,
/// 即相对主显示器——与采集对象(主显示器)一致。</item>
/// <item><b>键盘</b>:扫描码(<c>KEYEVENTF_SCANCODE</c>,虚拟键码留空),不依赖被控端的键盘布局;
/// 扩展键带 <c>KEYEVENTF_EXTENDEDKEY</c>;Unicode 文本走 <c>KEYEVENTF_UNICODE</c>。</item>
/// <item><b>分次调用</b>:每次 <c>SendInput</c> 至多 <see cref="MaxInputsPerCall"/> 个 INPUT(封送缓冲有界);
/// 返回个数不足即失败,带着此前已注入的个数抛出。</item>
/// <item><b>零输入不调用</b>:实测 <c>SendInput(0, …)</c> 恒返回 0 且 last error = 87(与 cbSize 无关),
/// 以零个输入调用会被误判为失败。</item>
/// <item>原生调用收在 <see cref="ISendInputApi"/> 缝后:单元测试用替身,真实注入只在 Live 测试里发生。</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SendInputInjector : IInputInjector
{
    /// <summary>SendInput 绝对坐标域的上限(0–65535)。</summary>
    public const ushort MaxAbsoluteCoordinate = ushort.MaxValue;

    /// <summary>单次 <c>SendInput</c> 调用的 INPUT 个数上限(× 40 字节 = 2.5 KiB 封送缓冲)。</summary>
    internal const int MaxInputsPerCall = 64;

    private static readonly int InputSize = Marshal.SizeOf<NativeInput>();

    private readonly ISendInputApi _api;

    public SendInputInjector()
        : this(new WindowsSendInputApi())
    {
    }

    internal SendInputInjector(ISendInputApi api)
    {
        ArgumentNullException.ThrowIfNull(api);
        _api = api;
    }

    /// <summary>归一化坐标 → SendInput 绝对坐标:<c>(ushort)(normalized × 65535)</c>(0 → 0,1 → 65535;中间值截断)。</summary>
    /// <exception cref="ArgumentOutOfRangeException">坐标不在 [0,1] 内或为 NaN。</exception>
    public static ushort ToAbsoluteCoordinate(double normalized)
    {
        if (!(normalized >= 0 && normalized <= 1)) // NaN 与任何数比较都为假:一并拒绝
            throw new ArgumentOutOfRangeException(nameof(normalized), normalized, "归一化坐标须在 [0,1] 之内。");
        return (ushort)(normalized * MaxAbsoluteCoordinate);
    }

    /// <inheritdoc />
    public void Inject(ReadOnlySpan<InputEvent> events)
    {
        var requested = 0;
        foreach (var inputEvent in events)
            requested += CountInputs(inputEvent); // 先过一遍:未知类型在任何输入注入之前就拒绝

        if (requested == 0)
            return; // 没有可注入的输入:不得以零个 INPUT 调用 SendInput

        var buffer = new NativeInput[Math.Min(requested, MaxInputsPerCall)];
        var cursor = new InputCursor(events);
        var injected = 0;
        while (cursor.Next(out buffer[0]))
        {
            var count = 1 + Fill(ref cursor, buffer.AsSpan(1));
            var result = _api.Send(buffer.AsSpan(0, count), InputSize);
            injected += (int)Math.Min(result.Injected, (uint)count);
            if (result.Injected != (uint)count)
            {
                throw new InputInjectionException(
                    $"SendInput 只注入了 {injected}/{requested} 个输入(Win32={result.Win32Error});本批其余输入未送达。",
                    result.Win32Error,
                    injected,
                    requested);
            }
        }
    }

    /// <summary>把一批事件全部翻译为 INPUT(测试与 <see cref="Inject"/> 共用同一段翻译逻辑)。</summary>
    internal static NativeInput[] TranslateAll(ReadOnlySpan<InputEvent> events)
    {
        var inputs = new NativeInput[CountAll(events)];
        var cursor = new InputCursor(events);
        var count = 0;
        while (cursor.Next(out var first))
        {
            inputs[count++] = first;
            count += Fill(ref cursor, inputs.AsSpan(count));
        }

        return inputs;
    }

    /// <summary>从游标继续填满 <paramref name="destination"/>,返回写入的个数。</summary>
    private static int Fill(ref InputCursor cursor, Span<NativeInput> destination)
    {
        var count = 0;
        while (count < destination.Length && cursor.Next(out destination[count]))
            count++;
        return count;
    }

    private static int CountAll(ReadOnlySpan<InputEvent> events)
    {
        var total = 0;
        foreach (var inputEvent in events)
            total += CountInputs(inputEvent);
        return total;
    }

    private static int CountInputs(InputEvent? inputEvent) => inputEvent switch
    {
        null => throw Rejected(inputEvent),
        UnicodeText text => 2 * text.Text.Length, // 每个 UTF-16 码元一按一抬
        MouseAbsolute or MouseButton or Wheel or KeyScan => 1,
        _ => throw Rejected(inputEvent),
    };

    /// <summary>无法注入的事件:数组里有 null,或 <see cref="InputEvent"/> 的未知子类型。</summary>
    private static Exception Rejected(InputEvent? inputEvent) => inputEvent is null
        ? new ArgumentNullException(nameof(InputEvent), "输入事件数组里不能有 null。")
        : new NotSupportedException($"未知的输入事件类型「{inputEvent.GetType().Name}」,无法注入。");

    private static NativeInput Mouse(uint flags, int dx = 0, int dy = 0, uint data = 0) => new()
    {
        Type = InputMouse,
        Data = new NativeInputUnion
        {
            Mouse = new NativeMouseInput { Dx = dx, Dy = dy, MouseData = data, Flags = flags, Time = 0, ExtraInfo = 0 },
        },
    };

    private static NativeInput Keyboard(ushort scanCode, uint flags) => new()
    {
        Type = InputKeyboard,
        Data = new NativeInputUnion
        {
            Keyboard = new NativeKeyboardInput { VirtualKey = 0, ScanCode = scanCode, Flags = flags, Time = 0, ExtraInfo = 0 },
        },
    };

    // 常量取自 Windows SDK winuser.h(10.0.26100.0)。
    private const uint InputMouse = 0x0000;

    private const uint InputKeyboard = 0x0001;

    private const uint MouseEventMove = 0x0001;

    private const uint MouseEventLeftDown = 0x0002;

    private const uint MouseEventLeftUp = 0x0004;

    private const uint MouseEventRightDown = 0x0008;

    private const uint MouseEventRightUp = 0x0010;

    private const uint MouseEventMiddleDown = 0x0020;

    private const uint MouseEventMiddleUp = 0x0040;

    private const uint MouseEventXDown = 0x0080;

    private const uint MouseEventXUp = 0x0100;

    private const uint MouseEventWheel = 0x0800;

    private const uint MouseEventAbsolute = 0x8000;

    private const uint Xbutton1 = 0x0001;

    private const uint Xbutton2 = 0x0002;

    private const uint KeyEventExtendedKey = 0x0001;

    private const uint KeyEventKeyUp = 0x0002;

    private const uint KeyEventUnicode = 0x0004;

    private const uint KeyEventScanCode = 0x0008;

    /// <summary>逐个产出 INPUT 的游标:事件按序展开,Unicode 文本展开成「码元按下 / 码元抬起」交替。</summary>
    private ref struct InputCursor
    {
        private readonly ReadOnlySpan<InputEvent> _events;

        private int _eventIndex;

        private int _textIndex; // UnicodeText 展开中的步进下标(2 × 码元个数);-1 = 不在文本展开中

        public InputCursor(ReadOnlySpan<InputEvent> events)
        {
            _events = events;
            _textIndex = -1;
        }

        public bool Next(out NativeInput input)
        {
            while (_eventIndex < _events.Length)
            {
                switch (_events[_eventIndex])
                {
                    case MouseAbsolute mouse:
                        _eventIndex++;
                        input = Mouse(MouseEventMove | MouseEventAbsolute, ToAbsoluteCoordinate(mouse.Nx), ToAbsoluteCoordinate(mouse.Ny));
                        return true;
                    case MouseButton button:
                        _eventIndex++;
                        var extra = button.Button switch
                        {
                            MouseButton.XButton1 => Xbutton1, // MOUSEEVENTF_XDOWN / XUP 的 mouseData 须是 XBUTTON1(1)/ XBUTTON2(2),
                            MouseButton.XButton2 => Xbutton2, // 不是本事件模型的键码(3 / 4,与 WPF 的 MouseButton 同值)
                            _ => 0u,
                        };
                        input = Mouse(ButtonDownFlag(button.Button, button.Down), data: extra);
                        return true;
                    case Wheel wheel:
                        _eventIndex++;
                        input = Mouse(MouseEventWheel, data: unchecked((uint)wheel.Delta));
                        return true;
                    case KeyScan key:
                        _eventIndex++;
                        input = Keyboard(key.ScanCode, KeyEventScanCode | (key.Up ? KeyEventKeyUp : 0) | (key.Extended ? KeyEventExtendedKey : 0));
                        return true;
                    case UnicodeText text when text.Text.Length > 0:
                        _textIndex = _textIndex < 0 ? 0 : _textIndex;
                        var unit = (ushort)text.Text[_textIndex >> 1];
                        var up = (_textIndex & 1) != 0;
                        _textIndex++;
                        if (_textIndex >= 2 * text.Text.Length)
                        {
                            _textIndex = -1;
                            _eventIndex++;
                        }

                        input = Keyboard(unit, KeyEventUnicode | (up ? KeyEventKeyUp : 0));
                        return true;
                    case UnicodeText: // 空文本:不占位
                        _eventIndex++;
                        continue;
                    default:
                        throw Rejected(_events[_eventIndex]); // null 或未知类型
                }
            }

            input = default;
            return false;
        }

        private static uint ButtonDownFlag(byte button, bool down) => (button, down) switch
        {
            (MouseButton.Left, true) => MouseEventLeftDown,
            (MouseButton.Left, false) => MouseEventLeftUp,
            (MouseButton.Right, true) => MouseEventRightDown,
            (MouseButton.Right, false) => MouseEventRightUp,
            (MouseButton.Middle, true) => MouseEventMiddleDown,
            (MouseButton.Middle, false) => MouseEventMiddleUp,
            (MouseButton.XButton1 or MouseButton.XButton2, true) => MouseEventXDown,
            (MouseButton.XButton1 or MouseButton.XButton2, false) => MouseEventXUp,
            _ => throw new ArgumentOutOfRangeException(nameof(button), button, "鼠标键码须为 0–4。"),
        };
    }
}

/// <summary>原生 <c>SendInput</c> 的缝:生产实现 <see cref="WindowsSendInputApi"/>,单元测试以替身记录调用并脚本化返回值。</summary>
internal interface ISendInputApi
{
    /// <summary>提交一批 INPUT;不得为零个(实测零输入恒被拒)。</summary>
    /// <param name="inputs">待注入的 INPUT 数组。</param>
    /// <param name="sizeInBytes"><c>sizeof(INPUT)</c>,原样作为 <c>cbSize</c> 传入。</param>
    SendInputResult Send(ReadOnlySpan<NativeInput> inputs, int sizeInBytes);
}

/// <summary>一次 <c>SendInput</c> 的结果:成功注入的个数,以及不足时的 Win32 错误码(系统未给出则为 0)。</summary>
internal readonly record struct SendInputResult(uint Injected, int Win32Error);

/// <summary>调用 user32!SendInput 的生产实现。</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsSendInputApi : ISendInputApi
{
    public SendInputResult Send(ReadOnlySpan<NativeInput> inputs, int sizeInBytes)
    {
        if (inputs.IsEmpty)
            throw new ArgumentException("不得以零个 INPUT 调用 SendInput(实测恒返回 0 且 last error = 87)。", nameof(inputs));

        var injected = SendInput((uint)inputs.Length, ref MemoryMarshal.GetReference(inputs), sizeInBytes);
        return new SendInputResult(injected, injected == inputs.Length ? 0 : Marshal.GetLastWin32Error());
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint cInputs, ref NativeInput pInputs, int cbSize);
}

// INPUT / MOUSEINPUT / KEYBDINPUT:字段类型与顺序同 winuser.h 的 tagINPUT / tagMOUSEINPUT / tagKEYBDINPUT(默认对齐)。
// 联合体含 ULONG_PTR,对齐为指针宽:x64 上 INPUT = 40 字节(联合体在偏移 8,其后 4 字节填充),x86 上 28 字节(偏移 4)。
// 布局全部走自然对齐,不手写偏移——由 HelperWorker / InputMapping 的布局测试对 SDK 头文件钉死。

/// <summary>MOUSEINPUT。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeMouseInput
{
    public int Dx;

    public int Dy;

    public uint MouseData;

    public uint Flags;

    public uint Time;

    public nint ExtraInfo;
}

/// <summary>KEYBDINPUT。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeKeyboardInput
{
    public ushort VirtualKey;

    public ushort ScanCode;

    public uint Flags;

    public uint Time;

    public nint ExtraInfo;
}

/// <summary>INPUT 的联合体(鼠标与键盘共用同一段内存)。</summary>
[StructLayout(LayoutKind.Explicit)]
internal struct NativeInputUnion
{
    [FieldOffset(0)]
    public NativeMouseInput Mouse;

    [FieldOffset(0)]
    public NativeKeyboardInput Keyboard;
}

/// <summary>INPUT。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeInput
{
    public uint Type;

    public NativeInputUnion Data;
}
