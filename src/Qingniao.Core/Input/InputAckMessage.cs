using System.Text.Json;

namespace Qingniao.Core.Input;

/// <summary>
/// 输入回执(M2-T7 §5 钉死线上形状;T8 的助手发出、T7 原样转给查看端控制流、T9 的查看端消费):
/// <list type="bullet">
/// <item>管道上(助手 → 服务):<c>{"type":"InputAck","seq":7,"tick":123}</c>;</item>
/// <item>查看端控制流上(服务 → 查看端,T4 信封):<c>{"Type":"InputAck","Body":{"seq":7,"tick":123}}</c>。</item>
/// </list>
/// <c>seq</c> / <c>tick</c> 原样带回输入批次信封(<see cref="InputBatchEnvelope"/>)里的同名字段:注入成功才回执,查看端据此
/// 按序号配对、在<b>查看端本机时钟</b>上求输入响应 RTT(M2-G);<c>tick</c> 只是回显,查看端不拿它做跨机求差。
/// 类型名常量落在 Core(两端共用一处,不会漂移);本类只管类型名、字段名与读取,助手侧仍用 T8 的 <c>HelperControlMessage</c> 构造。
/// </summary>
public static class InputAckMessage
{
    /// <summary>回执的类型名。</summary>
    public const string MessageType = "InputAck";

    /// <summary>回显的批次序号字段名(与 <see cref="InputBatchEnvelope"/> 的 seq 同名)。</summary>
    public const string SeqProperty = "seq";

    /// <summary>回显的查看端单调 tick 字段名(与 <see cref="InputBatchEnvelope"/> 的 tick 同名)。</summary>
    public const string TickProperty = "tick";

    /// <summary>
    /// 从回执的消息体读取 seq / tick;体不是对象、缺字段、不是整数或 seq 超出 ushort 即抛 <see cref="FormatException"/>
    /// (fail-closed:形状不完整的回执不产出半成品)。
    /// </summary>
    public static (ushort Sequence, long Tick) Read(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("输入回执的消息体须为 JSON 对象。");
        }

        var sequence = ReadInteger(body, SeqProperty);
        if (sequence < ushort.MinValue || sequence > ushort.MaxValue)
        {
            throw new FormatException($"输入回执的 {SeqProperty}={sequence} 超出 ushort 范围。");
        }

        return ((ushort)sequence, ReadInteger(body, TickProperty));
    }

    private static long ReadInteger(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
        {
            throw new FormatException($"输入回执的 {name} 须为整数。");
        }

        return number;
    }
}
