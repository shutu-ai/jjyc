using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Qingniao.Core.Input;
using Qingniao.Core.Ipc;

namespace Qingniao.Tests;

/// <summary>
/// 输入事件与 SendInput 注入(M2-T8)的单元测试。全程<b>不</b>调用真实的 <c>SendInput</c>(真实注入见 <c>InputLiveTests</c>),
/// 原生调用一律经 <c>ISendInputApi</c> 缝(与 T7 的 <c>IHelperProcessApi</c> 同款):
/// <list type="bullet">
/// <item><b>坐标映射</b>:归一化 [0,1] → SendInput 绝对坐标域 0–65535(边界 0 → 0、1 → 65535),越界拒绝。</item>
/// <item><b>二进制打包</b>:每种事件的字节布局(小端、类型标签在首位)逐字节钉死;截断 / 尾随 / 未知标签 / 越界值一律
/// <see cref="FormatException"/>,不产出半成品事件。</item>
/// <item><b>输入信封</b>:UTF-8 JSON <c>{"type":"InputBatch","seq":…,"tick":…,"events":[{"k":…,"p":base64}]}</c>,
/// 与 T7 管道协议的 InputBatch 同形;非法信封 fail-closed。</item>
/// <item><b>SendInput 转换</b>:INPUT 结构体布局对 SDK 头文件(winuser.h,默认对齐)钉死;事件 → INPUT 的字段逐一断言;
/// 注入的返回值 0 / 部分成功 → <see cref="InputInjectionException"/> 带 Win32 错误码。</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public class InputMappingTests
{
    public static IReadOnlyList<InputEvent> AllKinds() =>
    [
        new MouseAbsolute(0, 0),
        new MouseAbsolute(0.25, 1),
        new MouseButton(MouseButton.Left, true),
        new MouseButton(MouseButton.Right, false),
        new MouseButton(MouseButton.Middle, true),
        new MouseButton(MouseButton.XButton1, false),
        new MouseButton(MouseButton.XButton2, true),
        new Wheel(120),
        new Wheel(-120),
        new KeyScan(0x1E, up: false),
        new KeyScan(0x1E, up: true),
        new KeyScan(0x48, up: false, extended: true),
        new KeyScan(0x148, up: true, extended: true),
        new UnicodeText(""),
        new UnicodeText("A"),
        new UnicodeText("你好,世界"),
        new UnicodeText("emoji \U0001F600"),
    ];

    // ---------------------------------------------------------------- 坐标映射边界(简报 Step 1)

    [Fact]
    public void ToAbsoluteCoordinate_AtNormalizedEdges_MapsTo0And65535()
    {
        Assert.Equal((ushort)0, SendInputInjector.ToAbsoluteCoordinate(0));
        Assert.Equal((ushort)65535, SendInputInjector.ToAbsoluteCoordinate(1));
    }

    [Theory]
    [InlineData(0.25, 16383)] // 0.25 × 65535 = 16383.75
    [InlineData(0.5, 32767)]  // 32767.5
    [InlineData(0.75, 49151)] // 49151.25
    public void ToAbsoluteCoordinate_Interior_TruncatesToUShort(double normalized, int expected) =>
        Assert.Equal((ushort)expected, SendInputInjector.ToAbsoluteCoordinate(normalized)); // (ushort)(Nx × 65535):截断,不四舍五入

    [Theory]
    [InlineData(-0.001)]
    [InlineData(1.001)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ToAbsoluteCoordinate_OutsideUnitSquare_Throws(double normalized) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => SendInputInjector.ToAbsoluteCoordinate(normalized));

    [Fact]
    public void MouseAbsolute_AcceptsUnitSquare_RejectsOutside()
    {
        var topLeft = new MouseAbsolute(0, 0);
        var bottomRight = new MouseAbsolute(1, 1);

        Assert.Equal((0.0, 0.0), (topLeft.Nx, topLeft.Ny));
        Assert.Equal((1.0, 1.0), (bottomRight.Nx, bottomRight.Ny));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MouseAbsolute(1.5, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MouseAbsolute(0, -0.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MouseAbsolute(double.NaN, 0.5));
    }

    // ---------------------------------------------------------------- 事件二进制往返(简报 Step 1)

    [Fact]
    public void Pack_ThenUnpack_RoundTripsEveryKind()
    {
        foreach (var original in AllKinds())
        {
            var unpacked = InputEvent.Unpack(original.Pack());

            Assert.Equal(original, unpacked); // 类型与全部字段一致
            Assert.Equal(original.GetType(), unpacked.GetType());
        }
    }

    [Fact]
    public void MouseAbsolute_Pack_IsTagPlusTwoLittleEndianDoubles()
    {
        var bytes = new MouseAbsolute(0.25, 1).Pack();

        Assert.Equal(17, bytes.Length);
        Assert.Equal(InputEvent.MouseAbsoluteTag, bytes[0]);
        Assert.Equal(0.25, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(1)));
        Assert.Equal(1.0, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(9)));
    }

    [Fact]
    public void MouseButton_Pack_IsTagButtonDown()
    {
        Assert.Equal(new byte[] { InputEvent.MouseButtonTag, MouseButton.Right, 1 }, new MouseButton(MouseButton.Right, true).Pack());
        Assert.Equal(new byte[] { InputEvent.MouseButtonTag, MouseButton.Middle, 0 }, new MouseButton(MouseButton.Middle, false).Pack());
    }

    [Fact]
    public void Wheel_Pack_IsTagPlusInt32LittleEndian()
    {
        Assert.Equal(new byte[] { InputEvent.WheelTag, 0x78, 0, 0, 0 }, new Wheel(120).Pack());
        Assert.Equal(new byte[] { InputEvent.WheelTag, 0x88, 0xFF, 0xFF, 0xFF }, new Wheel(-120).Pack());
    }

    [Fact]
    public void KeyScan_Pack_IsTagScanCodeFlags()
    {
        Assert.Equal(new byte[] { InputEvent.KeyScanTag, 0x1E, 0x00, 0x00 }, new KeyScan(0x1E, up: false).Pack());
        Assert.Equal(new byte[] { InputEvent.KeyScanTag, 0x48, 0x01, 0x01 }, new KeyScan(0x148, up: true).Pack()); // bit0 = 抬起
        Assert.Equal(new byte[] { InputEvent.KeyScanTag, 0x48, 0x01, 0x02 }, new KeyScan(0x148, up: false, extended: true).Pack()); // bit1 = 扩展键
        Assert.Equal(new byte[] { InputEvent.KeyScanTag, 0x48, 0x01, 0x03 }, new KeyScan(0x148, up: true, extended: true).Pack());
    }

    [Fact]
    public void UnicodeText_Pack_IsTagLengthUtf8Bytes()
    {
        var text = "你好A";
        var utf8 = Encoding.UTF8.GetBytes(text);
        var bytes = new UnicodeText(text).Pack();

        Assert.Equal(5 + utf8.Length, bytes.Length);
        Assert.Equal(InputEvent.UnicodeTextTag, bytes[0]);
        Assert.Equal(utf8.Length, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(1)));
        Assert.Equal(utf8, bytes.AsSpan(5).ToArray());
        Assert.Equal(new byte[] { InputEvent.UnicodeTextTag, 0, 0, 0, 0 }, new UnicodeText("").Pack());
    }

    [Fact]
    public void Unpack_AnyTruncation_ThrowsFormat()
    {
        foreach (var original in AllKinds())
        {
            var full = original.Pack();
            for (var length = 0; length < full.Length; length++)
            {
                var cut = length;
                Assert.Throws<FormatException>(() => InputEvent.Unpack(full.AsSpan(0, cut)));
            }
        }
    }

    [Fact]
    public void Unpack_TrailingBytes_ThrowsFormat()
    {
        var full = new KeyScan(0x1E, up: false).Pack();

        Assert.Throws<FormatException>(() => InputEvent.Unpack([.. full, 0]));
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x06)]
    [InlineData(0xFF)]
    public void Unpack_UnknownTag_ThrowsFormat(byte tag) =>
        Assert.Throws<FormatException>(() => InputEvent.Unpack([tag, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]));

    [Fact]
    public void Unpack_OutOfRangeValues_ThrowFormat()
    {
        // MouseAbsolute 的 Nx = 2.0(单位方格之外)
        var outside = new byte[17];
        outside[0] = InputEvent.MouseAbsoluteTag;
        BinaryPrimitives.WriteDoubleLittleEndian(outside.AsSpan(1), 2.0);
        BinaryPrimitives.WriteDoubleLittleEndian(outside.AsSpan(9), 0.5);

        // UnicodeText 声明 3 字节、实际只有 1 字节
        var lengthMismatch = new byte[] { InputEvent.UnicodeTextTag, 3, 0, 0, 0, 0x41 };

        Assert.Throws<FormatException>(() => InputEvent.Unpack(outside));
        Assert.Throws<FormatException>(() => InputEvent.Unpack([InputEvent.MouseButtonTag, 9, 1])); // 未定义的鼠标键
        Assert.Throws<FormatException>(() => InputEvent.Unpack(lengthMismatch));
    }

    [Fact]
    public void Constructors_ValidateInput()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MouseButton(9, true));
        Assert.Throws<ArgumentNullException>(() => new UnicodeText(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UnicodeText(new string('a', UnicodeText.MaxUtf8Bytes + 1)));
        new UnicodeText(new string('a', UnicodeText.MaxUtf8Bytes)); // 恰到上限:允许
    }

    // ---------------------------------------------------------------- 输入信封(JSON + base64)

    [Fact]
    public void Encode_IsCompactJson_TypeFirst_SeqTickEvents_KindBase64()
    {
        var utf8 = InputBatchEnvelope.Encode(7, 123, [new MouseAbsolute(0, 1)]);

        // p = base64(01 ‖ 0.0 小端双精度 ‖ 1.0 小端双精度)
        Assert.Equal(
            """{"type":"InputBatch","seq":7,"tick":123,"events":[{"k":"mouseAbsolute","p":"AQAAAAAAAAAAAAAAAAAA8D8="}]}""",
            Encoding.UTF8.GetString(utf8));
    }

    [Fact]
    public void Encode_Parse_RoundTripsEveryKind()
    {
        InputEvent[] events = [.. AllKinds()];

        var batch = InputBatchEnvelope.Parse(InputBatchEnvelope.Encode(65535, long.MaxValue - 1, events));

        Assert.Equal((ushort)65535, batch.Seq);
        Assert.Equal(long.MaxValue - 1, batch.Tick);
        Assert.Equal(events, batch.Events);
    }

    [Fact]
    public void Encode_EmptyBatch_WritesEmptyEventsArray()
    {
        var batch = InputBatchEnvelope.Parse(InputBatchEnvelope.Encode(0, 0, []));

        Assert.Equal("""{"type":"InputBatch","seq":0,"tick":0,"events":[]}""", Encoding.UTF8.GetString(InputBatchEnvelope.Encode(0, 0, [])));
        Assert.Empty(batch.Events);
    }

    [Fact]
    public void Parse_IgnoresEnvelopeTypeValue_AndUnknownTopLevelFields()
    {
        const string json = """{"type":"whatever","extra":{"nested":[1,2]},"tick":-5,"seq":3,"events":[{"k":"wheel","p":"A3gAAAA="}]}""";

        var batch = InputBatchEnvelope.Parse(Encoding.UTF8.GetBytes(json));

        Assert.Equal((ushort)3, batch.Seq);
        Assert.Equal(-5L, batch.Tick);
        Assert.Equal([new Wheel(120)], batch.Events);
    }

    public static TheoryData<string> MalformedEnvelopes => new()
    {
        // 载荷的 base64 均由独立计算得出(标签 ‖ 字段,小端)。
        """{"type":"InputBatch","tick":123,"events":[]}""",                                    // 缺 seq
        """{"type":"InputBatch","seq":7,"events":[]}""",                                       // 缺 tick
        """{"type":"InputBatch","seq":7,"tick":123}""",                                        // 缺 events
        """{"type":"InputBatch","seq":7,"tick":123,"events":{}}""",                            // events 不是数组
        """{"type":"InputBatch","seq":7,"tick":123,"events":[7]}""",                           // 事件不是对象
        """{"type":"InputBatch","seq":7,"tick":123,"events":[{"k":"wheel"}]}""",               // 缺 p
        """{"type":"InputBatch","seq":7,"tick":123,"events":[{"p":"A3gAAAA="}]}""",            // 缺 k
        """{"type":"InputBatch","seq":7,"tick":123,"events":[{"k":7,"p":"A3gAAAA="}]}""",      // k 不是字符串
        """{"type":"InputBatch","seq":7,"tick":123,"events":[{"k":"wheel","p":42}]}""",        // p 不是字符串
        """{"type":"InputBatch","seq":7,"tick":123,"events":[{"k":"mouse","p":"A3gAAAA="}]}""", // 未定义的种类名
        """{"type":"InputBatch","seq":7,"tick":123,"events":[{"k":"wheel","p":"AgAB"}]}""",    // 种类与载荷标签不符(wheel 配 MouseButton 的载荷)
        """{"type":"InputBatch","seq":7,"tick":123,"events":[{"k":"wheel","p":"@@not-base64@@"}]}""", // p 不是 base64
        """{"type":"InputBatch","seq":7,"tick":123,"events":[{"k":"mouseAbsolute","p":"AQAAAAA="}]}""", // p 被截断(载荷不足 17 字节)
        """{"type":"InputBatch","seq":65536,"tick":123,"events":[]}""",                        // seq 超出 ushort
        """{"type":"InputBatch","seq":-1,"tick":123,"events":[]}""",                           // seq 为负
        """{"type":"InputBatch","seq":7.5,"tick":123,"events":[]}""",                          // seq 不是整数
        """{"type":"InputBatch","seq":"7","tick":123,"events":[]}""",                          // seq 不是数字
        """{"type":"InputBatch","seq":7,"tick":"123","events":[]}""",                          // tick 不是数字
        """{"type":"InputBatch","seq":7,"tick":123.25,"events":[]}""",                         // tick 不是整数
        """{"type":"InputBatch","seq":7,"tick":123,"events":[]} trailing""",                   // JSON 之后有尾随内容
    };

    [Theory]
    [MemberData(nameof(MalformedEnvelopes))]
    public void MalformedEnvelope_ThrowsFormat(string json)
    {
        // 助手真实路径:T7 的服务把查看端记录包装成管道控制行,助手在消息体上解码
        Assert.Throws<FormatException>(() => InputBatchEnvelope.Decode(HelperControlMessage.Parse(Encoding.UTF8.GetBytes(json)).Body));

        // 查看端 / 测试侧的直接解析入口同样 fail-closed
        Assert.Throws<FormatException>(() => InputBatchEnvelope.Parse(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void Decode_EnvelopeThatIsNotAnObject_ThrowsFormat()
    {
        Assert.Throws<FormatException>(() => InputBatchEnvelope.Parse("[1,2,3]"u8.ToArray())); // 根不是 JSON 对象
        Assert.Throws<FormatException>(() => InputBatchEnvelope.Parse("""{"events":"not-an-array"}"""u8.ToArray())); // 直接入口也校验 events
    }

    [Fact]
    public void T7ServiceWrap_ThenHelperDecode_CarriesEventsEndToEnd()
    {
        InputEvent[] events = [new MouseAbsolute(0.5, 0.5), new KeyScan(0x1E, up: true), new UnicodeText("A")];

        var record = InputBatchEnvelope.Encode(9, 987654321L, events);      // 查看端 QUIC 输入流上的记录
        var line = HelperControlMessage.FromInputEnvelope(record);          // T7 服务:强制 type=InputBatch,其余字段原样透传
        var batch = InputBatchEnvelope.Decode(HelperControlMessage.Parse(line.ToUtf8()).Body); // 助手:经线上字节解码

        Assert.Equal(HelperMessageTypes.InputBatch, line.Type);
        Assert.Equal((ushort)9, batch.Seq);
        Assert.Equal(987654321L, batch.Tick);
        Assert.Equal(events, batch.Events);
    }

    // ---------------------------------------------------------------- SendInput:INPUT 结构体布局(对 SDK 头文件)

    [Fact]
    public void NativeInput_Layout_MatchesWinuserHeader_DefaultPacking()
    {
        // winuser.h:tagINPUT = DWORD type ‖ union{MOUSEINPUT; KEYBDINPUT; HARDWAREINPUT}(该结构在 pshpack2 区间之外,默认对齐)。
        // 联合体含 ULONG_PTR,对齐 8:x64 上 type 之后有 4 字节填充;本机实测 sizeof(INPUT)=40、偏移 8、32、24。
        var x64 = IntPtr.Size == 8;

        Assert.Equal(x64 ? 40 : 28, Marshal.SizeOf<NativeInput>());
        Assert.Equal(x64 ? 8 : 4, Marshal.OffsetOf<NativeInput>(nameof(NativeInput.Data)).ToInt32());
        Assert.Equal(x64 ? 32 : 24, Marshal.SizeOf<NativeMouseInput>());
        Assert.Equal(x64 ? 24 : 16, Marshal.SizeOf<NativeKeyboardInput>());
        Assert.Equal(0, Marshal.OffsetOf<NativeInputUnion>(nameof(NativeInputUnion.Mouse)).ToInt32());
        Assert.Equal(0, Marshal.OffsetOf<NativeInputUnion>(nameof(NativeInputUnion.Keyboard)).ToInt32()); // 鼠标与键盘共用同一段内存
    }

    // ---------------------------------------------------------------- SendInput:事件 → INPUT 转换

    [Fact]
    public void Translate_MouseAbsolute_IsAbsoluteMoveOnPrimaryMonitor()
    {
        var inputs = SendInputInjector.TranslateAll([new MouseAbsolute(0.25, 1)]);

        var input = Assert.Single(inputs);
        Assert.Equal(0u, input.Type);                 // INPUT_MOUSE
        Assert.Equal(16383, input.Data.Mouse.Dx);     // (ushort)(0.25 × 65535)
        Assert.Equal(65535, input.Data.Mouse.Dy);     // (ushort)(1 × 65535)
        Assert.Equal(0u, input.Data.Mouse.MouseData);
        Assert.Equal(0x8001u, input.Data.Mouse.Flags); // MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE;不带 VIRTUALDESK = 相对主显示器(与采集对象一致)
    }

    [Fact]
    public void Translate_MouseButton_DownUpFlags_AndXButtonData()
    {
        var inputs = SendInputInjector.TranslateAll([
            new MouseButton(MouseButton.Left, true),
            new MouseButton(MouseButton.Left, false),
            new MouseButton(MouseButton.Right, true),
            new MouseButton(MouseButton.Middle, false),
            new MouseButton(MouseButton.XButton1, true),
            new MouseButton(MouseButton.XButton2, false),
        ]);

        Assert.Equal([0x0002u, 0x0004u, 0x0008u, 0x0040u, 0x0080u, 0x0100u], inputs.Select(input => input.Data.Mouse.Flags));
        //        LEFTDOWN LEFTUP   RIGHTDOWN MIDDLEUP XDOWN    XUP
        Assert.Equal([0u, 0u, 0u, 0u, 1u, 2u], inputs.Select(input => input.Data.Mouse.MouseData)); // XBUTTONDOWN / XBUTTONUP 带 XBUTTON1(1)/ XBUTTON2(2)
        Assert.All(inputs, input => Assert.Equal(0u, input.Type));
        Assert.All(inputs, input => Assert.Equal(0, input.Data.Mouse.Dx));
    }

    [Fact]
    public void Translate_Wheel_IsVerticalWheel_WithRawDelta()
    {
        var inputs = SendInputInjector.TranslateAll([new Wheel(120), new Wheel(-120), new Wheel(-240)]);

        Assert.Equal([0x0800u, 0x0800u, 0x0800u], inputs.Select(input => input.Data.Mouse.Flags)); // MOUSEEVENTF_WHEEL(纵向;信封没有横向滚轮事件)
        Assert.Equal([120u, 0xFFFFFF88u, 0xFFFFFF10u], inputs.Select(input => input.Data.Mouse.MouseData)); // 负值的 DWORD 二补数
    }

    [Fact]
    public void Translate_KeyScan_UsesScanCodeKeyboard_NoVirtualKey()
    {
        var inputs = SendInputInjector.TranslateAll([
            new KeyScan(0x1E, up: false),
            new KeyScan(0x1E, up: true),
            new KeyScan(0x48, up: false, extended: true),
            new KeyScan(0x48, up: true, extended: true),
        ]);

        Assert.All(inputs, input => Assert.Equal(1u, input.Type));                              // INPUT_KEYBOARD
        Assert.All(inputs, input => Assert.Equal((ushort)0, input.Data.Keyboard.VirtualKey)); // 扫描码注入:虚拟键码留空
        Assert.Equal([0x0008u, 0x000Au, 0x0009u, 0x000Bu], inputs.Select(input => input.Data.Keyboard.Flags));
        //        SCANCODE  |KEYUP   |EXTENDED |EXTENDED|KEYUP
        Assert.Equal([0x1E, 0x1E, 0x48, 0x48], inputs.Select(input => input.Data.Keyboard.ScanCode));
    }

    [Fact]
    public void Translate_UnicodeText_DownUpPerUtf16CodeUnit_SurrogatePairsSplit()
    {
        var inputs = SendInputInjector.TranslateAll([new UnicodeText("A\U0001F600")]); // U+0041,U+D83D,U+DE00

        Assert.Equal(6, inputs.Length);
        Assert.Equal([0x0041u, 0x0041u, 0xD83Du, 0xD83Du, 0xDE00u, 0xDE00u], inputs.Select(input => (uint)input.Data.Keyboard.ScanCode));
        Assert.Equal([0x0004u, 0x0006u, 0x0004u, 0x0006u, 0x0004u, 0x0006u], inputs.Select(input => input.Data.Keyboard.Flags));
        //        UNICODE  |UNICODE+KEYUP(每个 UTF-16 码元一按一抬;代理对拆成两个码元)
        Assert.All(inputs, input => Assert.Equal(1u, input.Type));
    }

    [Fact]
    public void Translate_EmptyText_ProducesNoInputs_AndMixKeepsEventOrder()
    {
        Assert.Empty(SendInputInjector.TranslateAll([new UnicodeText("")]));

        var inputs = SendInputInjector.TranslateAll([
            new KeyScan(0x1E, up: false),
            new UnicodeText(""),
            new MouseAbsolute(0, 1),
            new UnicodeText("BC"),
            new Wheel(120),
        ]);

        // 键盘(按下)、空文本(不占位)、鼠标、键盘 ×4(B↓ B↑ C↓ C↑)、鼠标
        Assert.Equal([1u, 0u, 1u, 1u, 1u, 1u, 0u], inputs.Select(input => input.Type));
        Assert.Equal([0x1Eu, 0x42u, 0x42u, 0x43u, 0x43u], inputs.Where(input => input.Type == 1u).Select(input => (uint)input.Data.Keyboard.ScanCode));
    }

    // ---------------------------------------------------------------- SendInput:注入(经原生 API 缝)

    [Fact]
    public void Inject_CallsSendInputOnce_WithNativeStructSize()
    {
        var api = new FakeSendInputApi();

        new SendInputInjector(api).Inject([new KeyScan(0x1E, up: false), new KeyScan(0x1E, up: true)]);

        var call = Assert.Single(api.Calls);
        Assert.Equal(2, call.Inputs.Length);
        Assert.Equal(Marshal.SizeOf<NativeInput>(), call.SizeInBytes);
        Assert.Equal([0x1E, 0x1E], call.Inputs.Select(input => input.Data.Keyboard.ScanCode));
        Assert.Equal([0x0008u, 0x000Au], call.Inputs.Select(input => input.Data.Keyboard.Flags));
    }

    [Fact]
    public void Inject_MoreInputsThanOneCallLimit_SplitsIntoCalls_InOrder()
    {
        const int keyCount = SendInputInjector.MaxInputsPerCall * 2 + 3;
        var api = new FakeSendInputApi();
        InputEvent[] events = [.. Enumerable.Range(0, keyCount).Select(index => (InputEvent)new KeyScan((ushort)index, up: false))];

        new SendInputInjector(api).Inject(events);

        Assert.Equal(64, SendInputInjector.MaxInputsPerCall);
        Assert.Equal([64, 64, 3], api.Calls.Select(call => call.Inputs.Length));
        Assert.Equal(                                                                    // 跨调用的次序不断裂
            Enumerable.Range(0, keyCount).Select(index => (ushort)index),
            api.Calls.SelectMany(call => call.Inputs).Select(input => input.Data.Keyboard.ScanCode));
        Assert.All(api.Calls, call => Assert.Equal(Marshal.SizeOf<NativeInput>(), call.SizeInBytes));
    }

    [Fact]
    public void Inject_SendInputReturnsZero_ThrowsWithWin32Error()
    {
        var api = new FakeSendInputApi { ResultFor = (_, _) => new SendInputResult(0, 5) }; // ERROR_ACCESS_DENIED

        var exception = Assert.Throws<InputInjectionException>(
            () => new SendInputInjector(api).Inject([new KeyScan(0x1E, up: false)]));

        Assert.Equal(5, exception.Win32Error);
        Assert.Equal(0, exception.InjectedCount);
        Assert.Equal(1, exception.RequestedCount);
    }

    [Fact]
    public void Inject_SendInputReturnsFewerThanRequested_ThrowsWithCounts()
    {
        var api = new FakeSendInputApi { ResultFor = (_, requested) => new SendInputResult((uint)(requested - 1), 0) };
        InputEvent[] events = [new KeyScan(0x1E, up: false), new KeyScan(0x1E, up: true)];

        var exception = Assert.Throws<InputInjectionException>(() => new SendInputInjector(api).Inject(events));

        Assert.Equal(1, exception.InjectedCount); // 部分成功同样是失败:不让调用方误以为整批已注入
        Assert.Equal(2, exception.RequestedCount);
    }

    [Fact]
    public void Inject_SecondCallFails_ReportsWhatWasInjectedBefore()
    {
        var api = new FakeSendInputApi { ResultFor = (callIndex, _) => callIndex == 0 ? new SendInputResult(64, 0) : new SendInputResult(0, 5) };
        InputEvent[] events = [.. Enumerable.Range(0, 70).Select(index => (InputEvent)new KeyScan((ushort)index, up: false))];

        var exception = Assert.Throws<InputInjectionException>(() => new SendInputInjector(api).Inject(events));

        Assert.Equal(64, exception.InjectedCount);
        Assert.Equal(70, exception.RequestedCount);
        Assert.Equal(5, exception.Win32Error);
    }

    [Fact]
    public void Inject_ThatProducesNoInputs_DoesNotCallSendInput()
    {
        var api = new FakeSendInputApi();
        var injector = new SendInputInjector(api);

        injector.Inject([]);
        injector.Inject([new UnicodeText("")]);

        Assert.Empty(api.Calls); // SendInput(0, …) 恒返回 0 且 last error = 87(本机实测,与 cbSize 无关):零输入不得调用,否则会被误判为失败
    }

    [Fact]
    public void Inject_UnknownEventType_ThrowsBeforeCallingSendInput()
    {
        var api = new FakeSendInputApi();

        Assert.Throws<NotSupportedException>(() => new SendInputInjector(api).Inject([new ForeignEvent()]));

        Assert.Empty(api.Calls);
    }

    /// <summary>本程序集之外将来可能出现的 InputEvent 子类:注入器遇到不认识的事件必须在注入任何输入之前就拒绝。</summary>
    private sealed record ForeignEvent : InputEvent
    {
        public override byte Tag => 0x7F;

        public override string Kind => "foreign";

        protected override int PackedLength => 0;

        protected override void Write(Span<byte> destination)
        {
        }
    }

    /// <summary>原生 SendInput 的替身:记录每次调用的输入数组与 cbSize,返回值可脚本化(按调用序号与请求个数)。</summary>
    private sealed class FakeSendInputApi : ISendInputApi
    {
        public List<(int Requested, int SizeInBytes, NativeInput[] Inputs)> Calls { get; } = [];

        public Func<int, int, SendInputResult>? ResultFor { get; init; }

        public SendInputResult Send(ReadOnlySpan<NativeInput> inputs, int sizeInBytes)
        {
            var callIndex = Calls.Count;
            Calls.Add((inputs.Length, sizeInBytes, inputs.ToArray()));
            return ResultFor?.Invoke(callIndex, inputs.Length) ?? new SendInputResult((uint)inputs.Length, 0);
        }
    }
}
