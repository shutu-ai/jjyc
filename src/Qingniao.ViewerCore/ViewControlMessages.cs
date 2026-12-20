using System.Text.Json;
using Qingniao.Core.Transport;

namespace Qingniao.ViewerCore;

/// <summary>查看端会话结束的原因标识(M2-T9;本端产生的令牌。远端 / 助手给出的原因——如 <c>resized</c>、<c>denied</c>——原样透传,不在此列)。</summary>
public static class ViewSessionEndReasons
{
    /// <summary>调用方取消了 <c>RunAsync</c>(或释放了 ViewClient):正常收场,不是故障。</summary>
    public const string Cancelled = "cancelled";

    /// <summary>连接结束:对端关闭、传输故障、帧或控制通道异常关闭。</summary>
    public const string ConnectionClosed = "connectionClosed";

    /// <summary>解码器报错(DecoderException 或未预期的异常),会话无法继续出帧。</summary>
    public const string DecodeFailed = "decodeFailed";

    /// <summary>呈现器报错(如交换链 / 设备失效),会话无法继续呈现。</summary>
    public const string PresentFailed = "presentFailed";

    /// <summary>服务告知已有会话在进行(T7 的 <c>SessionBusy</c>,同词)。</summary>
    public const string SessionBusy = "sessionBusy";

    /// <summary>服务发来的控制消息形状不合法(如缺 reason 的 SessionEnded)。</summary>
    public const string InvalidControlMessage = "invalidControlMessage";
}

/// <summary>会话结束原因的来源。</summary>
public enum ViewSessionEndOrigin
{
    /// <summary>远端给出的原因:服务 / 助手经 <c>SessionEnded{reason}</c> 告知,或服务回 <c>SessionBusy</c>。</summary>
    Remote,

    /// <summary>本端判定的原因:取消、连接故障、解码 / 呈现失败。</summary>
    Local,
}

/// <summary>
/// 服务发给查看端的会话级控制消息(M2-T7 §5 钉死形状;T9 的 ViewClient 按此消费)。消息体经 T4 的 <see cref="ControlMessage"/> 信封承载。
/// 输入回执的类型名与字段读取用 Core 的 <c>InputAckMessage</c>(与助手共用)。
/// </summary>
internal static class ViewControlMessages
{
    /// <summary>会话结束消息的类型名(与管道协议同名同形)。</summary>
    public const string SessionEndedType = "SessionEnded";

    /// <summary>单会话占用消息的类型名。</summary>
    public const string SessionBusyType = "SessionBusy";

    /// <summary>信任询问消息的类型名。</summary>
    public const string TrustPromptType = "TrustPrompt";

    /// <summary>读取 SessionEnded 的 reason;类型不符或缺 reason 抛 <see cref="FormatException"/>。</summary>
    public static string ReadEndReason(ControlMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Type != SessionEndedType
            || !message.Body.TryGetProperty("reason", out var reason)
            || reason.ValueKind != JsonValueKind.String
            || reason.GetString() is not { Length: > 0 } text)
        {
            throw new FormatException($"消息应为 {SessionEndedType} 且带非空字符串 reason,实际类型 {message.Type}。");
        }

        return text;
    }

    /// <summary>
    /// 读取 TrustPrompt 的 displayName / timeoutSeconds。线上形状 <c>{"Type":"TrustPrompt","Body":{"displayName":"…","timeoutSeconds":60}}</c>;
    /// 类型不符或字段形状不对抛 <see cref="FormatException"/>。
    /// </summary>
    public static (string DisplayName, TimeSpan Timeout) ReadTrustPrompt(ControlMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Type != TrustPromptType
            || !message.Body.TryGetProperty("displayName", out var displayName)
            || displayName.ValueKind != JsonValueKind.String
            || !message.Body.TryGetProperty("timeoutSeconds", out var seconds)
            || seconds.ValueKind != JsonValueKind.Number
            || !seconds.TryGetInt32(out var timeoutSeconds))
        {
            throw new FormatException($"消息应为 {TrustPromptType} 且带字符串 displayName 与整数 timeoutSeconds,实际类型 {message.Type}。");
        }

        var name = displayName.GetString() ?? string.Empty;
        return (name, TimeSpan.FromSeconds(Math.Max(0, timeoutSeconds)));
    }
}
