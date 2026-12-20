using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Qingniao.Core.Ipc;

namespace Qingniao.Core.Input;

/// <summary>
/// 输入事件(M2-T8):查看端捕获的一条键鼠事件,经被控端服务原样透传,由会话助手注入受控桌面。
/// 每种事件是一个不可变 record;线上形态分两层:
/// <list type="bullet">
/// <item><b>二进制载荷</b>(<see cref="Pack"/>):<c>类型标签(1 字节)‖ 字段(小端)</c>,自描述、可独立往返
/// (<see cref="Unpack"/>)。布局逐类型钉死,见各类型的文档。</item>
/// <item><b>UTF-8 JSON 信封</b>(<see cref="InputBatchEnvelope"/>):T7 管道协议里 <c>InputBatch</c> 的消息体,
/// 每个事件一项 <c>{"k":"&lt;种类名&gt;","p":"&lt;载荷的 base64&gt;"}</c>。</item>
/// </list>
/// <para><b>fail-closed</b>:载荷为空、截断、带尾随字节、标签未知、字段越界,一律 <see cref="FormatException"/>,
/// 不产出半成品事件;构造函数同样校验(不存在「带非法值的事件对象」)。</para>
/// <para><b>隐私</b>:键鼠事件与屏幕内容同属敏感数据——日志里不得输出事件内容(只在本地内存与端到端加密的会话里流动)。</para>
/// </summary>
public abstract record InputEvent
{
    /// <summary><see cref="MouseAbsolute"/> 的载荷标签。</summary>
    public const byte MouseAbsoluteTag = 0x01;

    /// <summary><see cref="MouseButton"/> 的载荷标签。</summary>
    public const byte MouseButtonTag = 0x02;

    /// <summary><see cref="Wheel"/> 的载荷标签。</summary>
    public const byte WheelTag = 0x03;

    /// <summary><see cref="KeyScan"/> 的载荷标签。</summary>
    public const byte KeyScanTag = 0x04;

    /// <summary><see cref="UnicodeText"/> 的载荷标签。</summary>
    public const byte UnicodeTextTag = 0x05;

    private protected static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>二进制载荷首字节的类型标签。</summary>
    public abstract byte Tag { get; }

    /// <summary>信封 <c>k</c> 字段的种类名(camelCase,与事件类型同名)。</summary>
    public abstract string Kind { get; }

    /// <summary>打包为二进制载荷:<c>Tag ‖ 字段</c>。</summary>
    public byte[] Pack()
    {
        var payload = new byte[1 + PackedLength];
        payload[0] = Tag;
        Write(payload.AsSpan(1));
        return payload;
    }

    /// <summary>解析一条二进制载荷;形状非法抛 <see cref="FormatException"/>(fail-closed)。</summary>
    public static InputEvent Unpack(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
            throw new FormatException("输入事件载荷为空。");

        var fields = payload[1..];
        return payload[0] switch
        {
            MouseAbsoluteTag => MouseAbsolute.UnpackFields(fields),
            MouseButtonTag => MouseButton.UnpackFields(fields),
            WheelTag => Wheel.UnpackFields(fields),
            KeyScanTag => KeyScan.UnpackFields(fields),
            UnicodeTextTag => UnicodeText.UnpackFields(fields),
            var tag => throw new FormatException($"输入事件的类型标签 0x{tag:X2} 未知。"),
        };
    }

    /// <summary>字段部分的字节数(不含标签)。</summary>
    protected abstract int PackedLength { get; }

    /// <summary>把字段写入 <paramref name="destination"/>(长度恰为 <see cref="PackedLength"/>,小端)。</summary>
    protected abstract void Write(Span<byte> destination);

    /// <summary>把构造函数的越界拒绝转成载荷非法:线上的字节不是调用方的参数。</summary>
    private protected static T FromPayload<T>(Func<T> construct, string what)
    {
        try
        {
            return construct();
        }
        catch (ArgumentException exception) when (exception is ArgumentOutOfRangeException or ArgumentNullException)
        {
            throw new FormatException($"输入事件的 {what} 越界或非法。", exception);
        }
    }
}

/// <summary>
/// 鼠标绝对移动到归一化坐标 <paramref name="Nx"/> / <paramref name="Ny"/>([0,1] × [0,1],相对<b>被采集的那块屏幕</b>;
/// 左上 (0,0),右下 (1,1))。载荷:<c>0x01 ‖ Nx(double)‖ Ny(double)</c>,共 17 字节。
/// </summary>
public sealed record MouseAbsolute : InputEvent
{
    /// <param name="nx">归一化横坐标,[0,1]。</param>
    /// <param name="ny">归一化纵坐标,[0,1]。</param>
    /// <exception cref="ArgumentOutOfRangeException">坐标越界或为 NaN。</exception>
    public MouseAbsolute(double nx, double ny)
    {
        Nx = Validate(nx, nameof(nx));
        Ny = Validate(ny, nameof(ny));
    }

    /// <summary>归一化横坐标([0,1])。</summary>
    public double Nx { get; }

    /// <summary>归一化纵坐标([0,1])。</summary>
    public double Ny { get; }

    public override byte Tag => MouseAbsoluteTag;

    public override string Kind => "mouseAbsolute";

    protected override int PackedLength => 2 * sizeof(double);

    protected override void Write(Span<byte> destination)
    {
        BinaryPrimitives.WriteDoubleLittleEndian(destination, Nx);
        BinaryPrimitives.WriteDoubleLittleEndian(destination[sizeof(double)..], Ny);
    }

    internal static MouseAbsolute UnpackFields(ReadOnlySpan<byte> fields)
    {
        if (fields.Length != 2 * sizeof(double))
            throw new FormatException($"MouseAbsolute 载荷须为 {1 + 2 * sizeof(double)} 字节,实际 {1 + fields.Length} 字节。");

        var nx = BinaryPrimitives.ReadDoubleLittleEndian(fields);
        var ny = BinaryPrimitives.ReadDoubleLittleEndian(fields[sizeof(double)..]);
        return FromPayload(() => new MouseAbsolute(nx, ny), "MouseAbsolute 坐标(须在 [0,1] 内)");
    }

    private static double Validate(double value, string name)
    {
        // NaN 与任何数比较都为假:这个写法把 NaN 一并拒绝
        if (!(value >= 0 && value <= 1))
            throw new ArgumentOutOfRangeException(name, value, "归一化坐标须在 [0,1] 之内。");
        return value;
    }
}

/// <summary>
/// 鼠标按键按下 / 抬起。载荷:<c>0x02 ‖ Button(1 字节)‖ Down(1 字节,0 / 1)</c>,共 3 字节。
/// 键码与 WPF 的 <c>MouseButton</c> 枚举同值(Left=0 … XButton2=4),主控端可直接转换。
/// </summary>
public sealed record MouseButton : InputEvent
{
    /// <summary>左键。</summary>
    public const byte Left = 0;

    /// <summary>右键。</summary>
    public const byte Right = 1;

    /// <summary>中键。</summary>
    public const byte Middle = 2;

    /// <summary>第一个侧键。</summary>
    public const byte XButton1 = 3;

    /// <summary>第二个侧键。</summary>
    public const byte XButton2 = 4;

    /// <param name="button">键码(<see cref="Left"/> … <see cref="XButton2"/>)。</param>
    /// <param name="down">true = 按下,false = 抬起。</param>
    /// <exception cref="ArgumentOutOfRangeException">键码未定义。</exception>
    public MouseButton(byte button, bool down)
    {
        if (button is < Left or > XButton2)
            throw new ArgumentOutOfRangeException(nameof(button), button, "鼠标键码须为 0–4(左 / 右 / 中 / 侧键 1 / 侧键 2)。");
        Button = button;
        Down = down;
    }

    /// <summary>键码。</summary>
    public byte Button { get; }

    /// <summary>是否按下。</summary>
    public bool Down { get; }

    public override byte Tag => MouseButtonTag;

    public override string Kind => "mouseButton";

    protected override int PackedLength => 2;

    protected override void Write(Span<byte> destination)
    {
        destination[0] = Button;
        destination[1] = Down ? (byte)1 : (byte)0;
    }

    internal static MouseButton UnpackFields(ReadOnlySpan<byte> fields)
    {
        if (fields.Length != 2)
            throw new FormatException($"MouseButton 载荷须为 3 字节,实际 {1 + fields.Length} 字节。");

        var button = fields[0];
        var down = fields[1];
        return FromPayload(() => new MouseButton(button, down != 0), "MouseButton 键码(须为 0–4)");
    }
}

/// <summary>纵向滚轮滚动。载荷:<c>0x03 ‖ Delta(int32)</c>,共 5 字节。<paramref name="Delta"/> 为 SendInput 的原始滚轮增量(WHEEL_DELTA = 120 一格,向上为正)。</summary>
public sealed record Wheel : InputEvent
{
    /// <param name="delta">滚轮增量(原始值,向上为正)。</param>
    public Wheel(int delta) => Delta = delta;

    /// <summary>滚轮增量(每格 120,向上为正)。</summary>
    public int Delta { get; }

    public override byte Tag => WheelTag;

    public override string Kind => "wheel";

    protected override int PackedLength => sizeof(int);

    protected override void Write(Span<byte> destination) => BinaryPrimitives.WriteInt32LittleEndian(destination, Delta);

    internal static Wheel UnpackFields(ReadOnlySpan<byte> fields)
    {
        if (fields.Length != sizeof(int))
            throw new FormatException($"Wheel 载荷须为 {1 + sizeof(int)} 字节,实际 {1 + fields.Length} 字节。");

        return new Wheel(BinaryPrimitives.ReadInt32LittleEndian(fields));
    }
}

/// <summary>
/// 键盘扫描码事件(不依赖键盘布局)。载荷:<c>0x04 ‖ ScanCode(uint16)‖ 标志(1 字节:bit0 = 抬起,bit1 = 扩展键)</c>,共 4 字节。
/// 扫描码为 PS/2 set 1(主控端用 <c>MapVirtualKey</c> 等从虚拟键码换算)。
/// </summary>
public sealed record KeyScan : InputEvent
{
    private const byte UpFlag = 0x01;

    private const byte ExtendedFlag = 0x02;

    /// <param name="scanCode">扫描码(set 1)。</param>
    /// <param name="up">true = 抬起,false = 按下。</param>
    /// <param name="extended">是否扩展键(小键盘以外的方向键 / Insert / Delete 等,对应 KEYEVENTF_EXTENDEDKEY)。</param>
    public KeyScan(ushort scanCode, bool up, bool extended = false)
    {
        ScanCode = scanCode;
        Up = up;
        Extended = extended;
    }

    /// <summary>扫描码(set 1)。</summary>
    public ushort ScanCode { get; }

    /// <summary>是否抬起。</summary>
    public bool Up { get; }

    /// <summary>是否扩展键。</summary>
    public bool Extended { get; }

    public override byte Tag => KeyScanTag;

    public override string Kind => "keyScan";

    protected override int PackedLength => sizeof(ushort) + 1;

    protected override void Write(Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(destination, ScanCode);
        destination[sizeof(ushort)] = (byte)((Up ? UpFlag : 0) | (Extended ? ExtendedFlag : 0));
    }

    internal static KeyScan UnpackFields(ReadOnlySpan<byte> fields)
    {
        if (fields.Length != sizeof(ushort) + 1)
            throw new FormatException($"KeyScan 载荷须为 {1 + sizeof(ushort) + 1} 字节,实际 {1 + fields.Length} 字节。");

        var flags = fields[sizeof(ushort)];
        if ((flags & ~(UpFlag | ExtendedFlag)) != 0)
            throw new FormatException("KeyScan 的标志字节含未定义的位。");

        return new KeyScan(BinaryPrimitives.ReadUInt16LittleEndian(fields), (flags & UpFlag) != 0, (flags & ExtendedFlag) != 0);
    }
}

/// <summary>
/// Unicode 文本注入(KEYEVENTF_UNICODE):每个 UTF-16 码元一按一抬(代理对拆成两个码元,应用侧照常拼回)。
/// 载荷:<c>0x05 ‖ UTF-8 字节长度(int32)‖ UTF-8 字节</c>,至少 5 字节,文本至多 <see cref="MaxUtf8Bytes"/> 字节。
/// <para><see cref="ToString"/> 刻意不输出文本内容:record 的默认实现会把它带进任何日志。</para>
/// </summary>
public sealed record UnicodeText : InputEvent
{
    /// <summary>单个文本事件的 UTF-8 字节上限(约 1300 个汉字):输入批次整体另受管道控制行上限约束。</summary>
    public const int MaxUtf8Bytes = 4096;

    /// <param name="text">待注入的文本(可为空串;不为 null)。</param>
    /// <exception cref="ArgumentNullException">text 为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException">UTF-8 编码超过 <see cref="MaxUtf8Bytes"/> 字节。</exception>
    public UnicodeText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Encoding.UTF8.GetByteCount(text) > MaxUtf8Bytes)
            throw new ArgumentOutOfRangeException(nameof(text), $"文本的 UTF-8 编码不得超过 {MaxUtf8Bytes} 字节。");
        Text = text;
    }

    /// <summary>待注入的文本。</summary>
    public string Text { get; }

    public override byte Tag => UnicodeTextTag;

    public override string Kind => "unicodeText";

    protected override int PackedLength => sizeof(int) + Encoding.UTF8.GetByteCount(Text);

    protected override void Write(Span<byte> destination)
    {
        var written = Encoding.UTF8.GetBytes(Text, destination[sizeof(int)..]);
        BinaryPrimitives.WriteInt32LittleEndian(destination, written);
    }

    internal static UnicodeText UnpackFields(ReadOnlySpan<byte> fields)
    {
        if (fields.Length < sizeof(int))
            throw new FormatException($"UnicodeText 载荷至少 {1 + sizeof(int)} 字节,实际 {1 + fields.Length} 字节。");

        var length = BinaryPrimitives.ReadInt32LittleEndian(fields);
        if (length != fields.Length - sizeof(int))
            throw new FormatException($"UnicodeText 声明 {length} 个 UTF-8 字节,载荷里实际有 {fields.Length - sizeof(int)} 个。");

        string text;
        try
        {
            text = StrictUtf8.GetString(fields[sizeof(int)..]); // 非法 UTF-8 序列拒绝,不悄悄替换成 U+FFFD
        }
        catch (DecoderFallbackException exception)
        {
            throw new FormatException("UnicodeText 的载荷不是合法的 UTF-8。", exception);
        }

        return FromPayload(() => new UnicodeText(text), "UnicodeText 文本(过长)");
    }

    /// <summary>不含文本内容的描述(防止 record 默认的 ToString 把按键内容带进日志)。</summary>
    public override string ToString() => $"UnicodeText {{ Text = <{Text.Length} 个 UTF-16 码元,已隐去> }}";
}

/// <summary>一个输入批次:查看端的批次序号、查看端单调 tick 与按序排列的事件。seq / tick 的含义归查看端(用于输入响应 RTT 计量,M2-G),助手只原样回执。</summary>
public sealed record InputBatch(ushort Seq, long Tick, IReadOnlyList<InputEvent> Events);

/// <summary>
/// 输入批次的 UTF-8 JSON 信封(M2-T8)——查看端 QUIC 输入流上的记录,经 T7 服务强制 <c>type=InputBatch</c> 后即管道上的
/// <c>InputBatch</c> 控制行。查看端(<see cref="Encode"/>)与助手(<see cref="Decode"/>)共用这一份实现,两端线上形状不会漂移:
/// <c>{"type":"InputBatch","seq":7,"tick":123,"events":[{"k":"mouseAbsolute","p":"&lt;base64&gt;"},…]}</c>(紧凑,无空白)。
/// <para><b>fail-closed</b>:根不是对象、缺 seq / tick / events、events 不是数组、项不是对象、缺 k / p、k 与载荷标签不符、
/// p 不是 base64 或载荷非法、seq 超出 ushort、数值不是整数——一律 <see cref="FormatException"/>,不产出半成品批次。
/// 未知的顶层字段忽略(向前兼容);信封自带的 <c>type</c> 无论为何值都不看(T7 的服务会覆盖它)。</para>
/// </summary>
public static class InputBatchEnvelope
{
    private const string SeqProperty = "seq";

    private const string TickProperty = "tick";

    private const string EventsProperty = "events";

    private const string KindProperty = "k";

    private const string PayloadProperty = "p";

    /// <summary>编码一个批次为紧凑的 UTF-8 JSON 记录(type 在首位)。</summary>
    public static byte[] Encode(ushort seq, long tick, ReadOnlySpan<InputEvent> events)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString(HelperControlMessage.TypePropertyName, HelperMessageTypes.InputBatch);
            writer.WriteNumber(SeqProperty, seq);
            writer.WriteNumber(TickProperty, tick);
            writer.WriteStartArray(EventsProperty);
            foreach (var inputEvent in events)
            {
                ArgumentNullException.ThrowIfNull(inputEvent);
                writer.WriteStartObject();
                writer.WriteString(KindProperty, inputEvent.Kind);
                writer.WriteString(PayloadProperty, Convert.ToBase64String(inputEvent.Pack()));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>从整条记录解析(可带可不带 <c>type</c>);非法抛 <see cref="FormatException"/>,非法 JSON 同样转成 <see cref="FormatException"/>。</summary>
    public static InputBatch Parse(ReadOnlyMemory<byte> utf8Record)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8Record);
        }
        catch (JsonException exception)
        {
            throw new FormatException("输入批次信封不是合法 JSON。", exception);
        }

        using (document)
        {
            return Decode(document.RootElement.Clone());
        }
    }

    /// <summary>从已解出的消息体解析(T7 的 <see cref="HelperControlMessage"/> 已把 type 剥离);非法抛 <see cref="FormatException"/>。</summary>
    public static InputBatch Decode(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new FormatException("输入批次信封须为 JSON 对象。");

        var seq = ReadInteger(body, SeqProperty, ushort.MinValue, ushort.MaxValue);
        var tick = ReadInteger(body, TickProperty, long.MinValue, long.MaxValue);
        if (!body.TryGetProperty(EventsProperty, out var events) || events.ValueKind != JsonValueKind.Array)
            throw new FormatException("输入批次信封缺少 events 数组。");

        var decoded = new List<InputEvent>(events.GetArrayLength());
        foreach (var element in events.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new FormatException("输入批次里的事件项须为 JSON 对象。");

            var kind = ReadString(element, KindProperty);
            var payload = ReadString(element, PayloadProperty);
            InputEvent inputEvent;
            try
            {
                inputEvent = InputEvent.Unpack(Convert.FromBase64String(payload));
            }
            catch (FormatException exception)
            {
                throw new FormatException($"输入批次里种类为「{kind}」的事件载荷非法。", exception);
            }

            if (inputEvent.Kind != kind)
                throw new FormatException($"输入批次里事件的种类「{kind}」与载荷标签不符(载荷是「{inputEvent.Kind}」)。");

            decoded.Add(inputEvent);
        }

        return new InputBatch((ushort)seq, tick, decoded);
    }

    private static long ReadInteger(JsonElement body, string name, long minimum, long maximum)
    {
        if (!body.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
            throw new FormatException($"输入批次信封的 {name} 须为整数。");
        if (number < minimum || number > maximum)
            throw new FormatException($"输入批次信封的 {name}={number} 超出合法范围 [{minimum}, {maximum}]。");
        return number;
    }

    private static string ReadString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            throw new FormatException($"输入批次里的事件缺少字符串字段 {name}。");
        return value.GetString()!;
    }
}
