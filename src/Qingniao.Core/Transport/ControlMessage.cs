using System.Text.Json;

namespace Qingniao.Core.Transport;

/// <summary>
/// 控制协议信封(M2-T4):控制流上承载的应用消息,序列化为 UTF-8 JSON,一信封一记录。
/// 形如 <c>{"Type":"...","Body":{...}}</c>;Body 的语义由 Type 约定,会话双方按 Type 分派处理。
/// </summary>
public sealed record ControlMessage
{
    /// <summary>消息类型名(非空,如 <c>SessionHello</c>)。</summary>
    public required string Type { get; init; }

    /// <summary>消息体(任意 JSON 值,语义由 Type 约定)。</summary>
    public required JsonElement Body { get; init; }

    /// <summary>序列化为 UTF-8 JSON 字节(作为控制流上的一条记录载荷)。</summary>
    /// <exception cref="FormatException">Body 未初始化。</exception>
    public byte[] ToUtf8()
    {
        if (Body.ValueKind == JsonValueKind.Undefined)
            throw new FormatException("控制信封 Body 未初始化(须为合法 JSON 值)。");
        return JsonSerializer.SerializeToUtf8Bytes(this);
    }

    /// <summary>
    /// 解析 UTF-8 JSON 信封;非 JSON 对象、Type 缺失/为空、Body 缺失或 JSON 非法即抛 <see cref="FormatException"/>
    /// (fail-closed:控制信封形状不完整时绝不产出半成品消息)。
    /// </summary>
    public static ControlMessage Parse(ReadOnlyMemory<byte> utf8Json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8Json);
        }
        catch (JsonException exception)
        {
            throw new FormatException("控制信封不是合法 JSON。", exception);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new FormatException("控制信封须为 JSON 对象。");
            if (!root.TryGetProperty(nameof(Type), out var type)
                || type.ValueKind != JsonValueKind.String
                || type.GetString() is not { Length: > 0 } typeName)
            {
                throw new FormatException("控制信封缺少非空字符串 Type 字段。");
            }
            if (!root.TryGetProperty(nameof(Body), out var body))
                throw new FormatException("控制信封缺少 Body 字段。");

            return new ControlMessage { Type = typeName, Body = body.Clone() }; // Clone:脱离所属文档的生命周期
        }
    }
}

/// <summary>会话级控制协议(M2-T4):协议版本经控制流 SessionHello 协商,不匹配即断开。</summary>
public static class ControlProtocol
{
    /// <summary>当前控制协议版本(MVP = 1)。</summary>
    public const int CurrentVersion = 1;

    /// <summary>协商消息类型名。</summary>
    public const string HelloType = "SessionHello";

    /// <summary>以本端 <see cref="CurrentVersion"/> 构造 SessionHello。</summary>
    public static ControlMessage CreateSessionHello() => new()
    {
        Type = HelloType,
        Body = JsonSerializer.SerializeToElement(new { protocolVersion = CurrentVersion }),
    };

    /// <summary>读取 SessionHello 的 protocolVersion;缺失或非整数抛 <see cref="FormatException"/>。</summary>
    public static int ReadProtocolVersion(ControlMessage hello)
    {
        if (hello.Body.ValueKind != JsonValueKind.Object
            || !hello.Body.TryGetProperty("protocolVersion", out var version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var value))
        {
            throw new FormatException("SessionHello 的 protocolVersion 须为整数。");
        }

        return value;
    }
}
