using System.Buffers;
using System.Text.Json;
using Qingniao.Core.Encode;
using Qingniao.Core.Transport;

namespace Qingniao.Core.Ipc;

/// <summary>管道具名消息的类型名(M2-T7;T8 的 HelperChannel 按此消费,协议形状以本命名空间文本为准)。</summary>
public static class HelperMessageTypes
{
    /// <summary>服务→助手:会话开始,携带会话标识与采集 / 编码参数(<see cref="HelperSessionStart"/>)。</summary>
    public const string SessionStart = "SessionStart";

    /// <summary>助手→服务:助手已就绪(空消息体)。</summary>
    public const string HelperReady = "HelperReady";

    /// <summary>双向:会话结束,携带原因(服务→助手 = 服务收尾;助手→服务 = 助手侧原因,如分辨率变化)。</summary>
    public const string SessionEnded = "SessionEnded";

    /// <summary>服务→助手:查看端发来的一个输入批次(查看端输入信封原样透传)。</summary>
    public const string InputBatch = "InputBatch";
}

/// <summary>
/// 服务 ↔ 会话助手管道上的控制消息(M2-T7):一条 UTF-8 JSON 行,
/// 线上形状 <c>{"type":"&lt;类型名&gt;", …其余顶层字段即消息体}</c>(紧凑、无换行,行尾 <c>\n</c> 由编解码器补)。
/// <para>与查看端控制流的 <see cref="Transport.ControlMessage"/>(<c>{Type, Body}</c> 嵌套信封)是两种线上格式,
/// 经 <see cref="ToControlMessage"/> / <see cref="FromControlMessage"/> 互转:助手上行、服务不消费的控制行原样转给查看端,
/// 查看→助手方向反之。</para>
/// <para>fail-closed:非 JSON 对象、缺 type、type 为空或非字符串、JSON 之后有尾随内容,一律 <see cref="FormatException"/>,
/// 不产出半成品消息。</para>
/// </summary>
public sealed record HelperControlMessage
{
    /// <summary>线上 <c>type</c> 属性名。</summary>
    public const string TypePropertyName = "type";

    /// <summary>消息类型名(非空,如 <see cref="HelperMessageTypes.SessionStart"/>)。</summary>
    public required string Type { get; init; }

    /// <summary>消息体(JSON 对象;其顶层字段在线上与 type 平铺)。</summary>
    public required JsonElement Body { get; init; }

    /// <summary>序列化为紧凑 UTF-8 JSON(type 恒在首位,消息体字段按原顺序平铺)。</summary>
    /// <exception cref="FormatException">Type 为空,或 Body 未初始化 / 不是 JSON 对象。</exception>
    public byte[] ToUtf8()
    {
        if (string.IsNullOrEmpty(Type))
            throw new FormatException("管道控制消息的 type 不能为空。");
        if (Body.ValueKind != JsonValueKind.Object)
            throw new FormatException("管道控制消息的消息体须为 JSON 对象。");

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString(TypePropertyName, Type);
            WriteBody(writer);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>解析一条 JSON 行(容忍行尾 <c>\r\n</c> / <c>\n</c> 与空白);非法形状抛 <see cref="FormatException"/>。</summary>
    public static HelperControlMessage Parse(ReadOnlyMemory<byte> utf8) =>
        ParseCore(TrimLineEnd(utf8), forcedType: null, errorPrefix: "管道控制消息");

    /// <summary>
    /// 把查看端 QUIC 输入流上的一条记录(对服务是不透明的 <c>byte[]</c>,见 <see cref="Transport.AuthenticatedSession.SendInputAsync"/>)
    /// 包装成 <see cref="HelperMessageTypes.InputBatch"/>:记录须为 UTF-8 JSON 对象(查看端的输入信封),
    /// 其自带的 <c>type</c> 无论为何值都被覆盖为 InputBatch(查看端不得借输入流冒充别的管道消息),其余顶层字段逐个原样透传
    /// (seq / tick / events 等,服务不解释)。
    /// </summary>
    /// <exception cref="FormatException">记录不是 JSON 对象。</exception>
    public static HelperControlMessage FromInputEnvelope(ReadOnlyMemory<byte> inputRecord) =>
        ParseCore(TrimLineEnd(inputRecord), forcedType: HelperMessageTypes.InputBatch, errorPrefix: "查看端输入信封");

    /// <summary>转为查看端控制流信封(Type 相同,Body = 消息体)。</summary>
    public ControlMessage ToControlMessage() => new() { Type = Type, Body = Body };

    /// <summary>由查看端控制流信封得到管道控制消息(Type 相同,Body = 消息体)。</summary>
    public static HelperControlMessage FromControlMessage(ControlMessage message) => new() { Type = message.Type, Body = message.Body };

    private static HelperControlMessage ParseCore(ReadOnlyMemory<byte> utf8, string? forcedType, string errorPrefix)
    {
        if (utf8.IsEmpty)
            throw new FormatException($"{errorPrefix}为空。");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8);
        }
        catch (JsonException exception)
        {
            throw new FormatException($"{errorPrefix}不是合法 JSON。", exception);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new FormatException($"{errorPrefix}须为 JSON 对象。");

            string type = string.Empty;
            if (forcedType is null)
            {
                if (!root.TryGetProperty(TypePropertyName, out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
                    throw new FormatException($"{errorPrefix}缺少字符串 type 字段。");
                type = typeElement.GetString()!;
                if (type.Length == 0)
                    throw new FormatException($"{errorPrefix}的 type 不能为空。");
            }

            // 消息体 = 除 type 之外的全部顶层字段(重新落到独立文档上,脱离原文档生命周期)
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var property in root.EnumerateObject())
                {
                    if (property.NameEquals(TypePropertyName))
                        continue; // 输入信封自带的 type 一律丢弃(调用方强制类型)
                    property.WriteTo(writer);
                }

                writer.WriteEndObject();
            }

            var body = JsonDocument.Parse(buffer.WrittenSpan.ToArray()).RootElement.Clone();
            return new HelperControlMessage { Type = forcedType ?? type, Body = body };
        }
    }

    /// <summary>去掉行尾换行与空白(它们不属于 JSON 文本)。</summary>
    private static ReadOnlyMemory<byte> TrimLineEnd(ReadOnlyMemory<byte> utf8)
    {
        var length = utf8.Length;
        while (length > 0 && utf8.Span[length - 1] is (byte)'\n' or (byte)'\r' or (byte)' ' or (byte)'\t')
            length--;
        return utf8[..length];
    }

    private void WriteBody(Utf8JsonWriter writer)
    {
        foreach (var property in Body.EnumerateObject())
        {
            if (property.NameEquals(TypePropertyName))
                continue; // 消息体里不得再出现 type(线上只认首部的那个)
            property.WriteTo(writer);
        }
    }
}

/// <summary>
/// <c>SessionStart</c>(服务→助手,M2-T7):服务告知助手本次会话的标识与采集 / 编码参数。
/// <para><paramref name="Width"/> / <paramref name="Height"/> 为 0(<see cref="NativeSize"/>)表示按桌面原生分辨率采集
/// (服务运行在 session 0,不知道交互桌面的分辨率;M2 不做缩放)。fps ∈ [1, 240]、bitrateKbps ∈ [1000, 20000]
/// 与 <c>EncodeConfig</c> 的合法范围一致。</para>
/// </summary>
/// <param name="SessionId">会话标识(非空;同时是管道名 <c>qingniao-helper-&lt;sessionId&gt;</c> 的后缀)。</param>
/// <param name="Width">采集宽度;0 = 桌面原生。</param>
/// <param name="Height">采集高度;0 = 桌面原生。</param>
/// <param name="Fps">目标帧率。</param>
/// <param name="BitrateKbps">目标码率(kbps)。</param>
public sealed record HelperSessionStart(string SessionId, int Width, int Height, int Fps, int BitrateKbps)
{
    /// <summary>宽 / 高取 0 = 桌面原生分辨率。</summary>
    public const int NativeSize = 0;

    /// <summary>转为管道控制消息。线上形状:<c>{"type":"SessionStart","sessionId":"…","width":0,"height":0,"fps":30,"bitrateKbps":8000}</c>。</summary>
    public HelperControlMessage ToMessage() => new()
    {
        Type = HelperMessageTypes.SessionStart,
        Body = JsonSerializer.SerializeToElement(new { sessionId = SessionId, width = Width, height = Height, fps = Fps, bitrateKbps = BitrateKbps }),
    };

    /// <summary>从 SessionStart 消息读取;类型不符、缺字段或取值越界抛 <see cref="FormatException"/>。</summary>
    public static HelperSessionStart FromMessage(HelperControlMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Type != HelperMessageTypes.SessionStart)
            throw new FormatException($"消息类型应为 {HelperMessageTypes.SessionStart},实际 {message.Type}。");

        var sessionId = ReadString(message.Body, "sessionId");
        if (sessionId.Length == 0)
            throw new FormatException("SessionStart 的 sessionId 不能为空。");

        return new HelperSessionStart(
            sessionId,
            ReadNonNegative(message.Body, "width"),
            ReadNonNegative(message.Body, "height"),
            ReadInt32InRange(message.Body, "fps", EncodeConfig.MinFps, EncodeConfig.MaxFps),
            ReadInt32InRange(message.Body, "bitrateKbps", EncodeConfig.MinBitrateKbps, EncodeConfig.MaxBitrateKbps));
    }

    private static string ReadString(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            throw new FormatException($"SessionStart 的 {name} 须为字符串。");
        return value.GetString()!;
    }

    private static int ReadNonNegative(JsonElement body, string name) => ReadInt32InRange(body, name, NativeSize, int.MaxValue);

    private static int ReadInt32InRange(JsonElement body, string name, int minimum, int maximum)
    {
        if (!body.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
            throw new FormatException($"SessionStart 的 {name} 须为整数。");
        if (number < minimum || number > maximum)
            throw new FormatException($"SessionStart 的 {name}={number} 超出合法范围 [{minimum}, {maximum}]。");
        return number;
    }
}

/// <summary><c>SessionEnded</c>(双向,M2-T7):会话结束及原因(如 <c>viewerDisconnected</c>、<c>resized</c>)。</summary>
/// <param name="Reason">原因标识(非空)。</param>
public sealed record HelperSessionEnded(string Reason)
{
    /// <summary>转为管道控制消息。线上形状:<c>{"type":"SessionEnded","reason":"…"}</c>。</summary>
    public HelperControlMessage ToMessage() => new()
    {
        Type = HelperMessageTypes.SessionEnded,
        Body = JsonSerializer.SerializeToElement(new { reason = Reason }),
    };

    /// <summary>从 SessionEnded 消息读取;类型不符或 reason 缺失 / 为空抛 <see cref="FormatException"/>。</summary>
    public static HelperSessionEnded FromMessage(HelperControlMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Type != HelperMessageTypes.SessionEnded)
            throw new FormatException($"消息类型应为 {HelperMessageTypes.SessionEnded},实际 {message.Type}。");
        if (!message.Body.TryGetProperty("reason", out var reason) || reason.ValueKind != JsonValueKind.String
            || reason.GetString() is not { Length: > 0 } text)
        {
            throw new FormatException("SessionEnded 的 reason 须为非空字符串。");
        }

        return new HelperSessionEnded(text);
    }
}

/// <summary><c>HelperReady</c>(助手→服务,M2-T7):助手已连上管道并可接收 SessionStart。线上形状:<c>{"type":"HelperReady"}</c>。</summary>
public static class HelperReadyMessage
{
    /// <summary>构造 HelperReady 消息(空消息体)。</summary>
    public static HelperControlMessage ToMessage() => new()
    {
        Type = HelperMessageTypes.HelperReady,
        Body = JsonSerializer.SerializeToElement(new { }),
    };

    /// <summary>该消息是否为 HelperReady。</summary>
    public static bool Is(HelperControlMessage message) => message.Type == HelperMessageTypes.HelperReady;
}
