using System.Text.Json;
using Qingniao.Core.Transport;

namespace Qingniao.Service.Session;

/// <summary>
/// 服务发给查看端的会话级控制消息(M2-T7;T9/T10 的 ViewClient 按此消费)。消息体经 T4 的
/// <see cref="ControlMessage"/> 信封承载(Type + Body)。
/// <list type="bullet">
/// <item><c>TrustPrompt{displayName, timeoutSeconds}</c>:被控端正在向本机用户询问是否信任本查看端;查看端宜显示
/// 「等待对方批准」并可选倒计时。</item>
/// <item><c>SessionBusy{}</c>:单会话 MVP——已有会话在进行(认证中或活动中),本连接将被关闭。</item>
/// <item><c>SessionEnded{reason}</c>:服务主动结束会话及原因(<see cref="SessionEndReasons"/>),尽力送达后关闭连接;
/// 助手侧报告的 SessionEnded(如 resized)由服务原样透传,reason 即助手给出的原因。</item>
/// </list>
/// </summary>
public static class SessionControlMessages
{
    /// <summary>信任询问消息的类型名。</summary>
    public const string TrustPromptType = "TrustPrompt";

    /// <summary>单会话占用消息的类型名。</summary>
    public const string SessionBusyType = "SessionBusy";

    /// <summary>会话结束消息的类型名(与管道协议同名同形)。</summary>
    public const string SessionEndedType = "SessionEnded";

    /// <summary>信任询问:给出将被记录的显示名与超时秒数。线上形状 <c>{"Type":"TrustPrompt","Body":{"displayName":"…","timeoutSeconds":60}}</c>。</summary>
    public static ControlMessage TrustPrompt(string displayName, TimeSpan timeout) => new()
    {
        Type = TrustPromptType,
        Body = JsonSerializer.SerializeToElement(new { displayName, timeoutSeconds = (int)Math.Ceiling(timeout.TotalSeconds) }),
    };

    /// <summary>单会话占用。线上形状 <c>{"Type":"SessionBusy","Body":{}}</c>。</summary>
    public static ControlMessage SessionBusy() => new()
    {
        Type = SessionBusyType,
        Body = JsonSerializer.SerializeToElement(new { }),
    };

    /// <summary>服务结束会话。线上形状 <c>{"Type":"SessionEnded","Body":{"reason":"…"}}</c>。</summary>
    public static ControlMessage SessionEnded(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new ControlMessage { Type = SessionEndedType, Body = JsonSerializer.SerializeToElement(new { reason }) };
    }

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
}

/// <summary>服务侧结束会话的原因标识(M2-T7;经 <c>SessionEnded{reason}</c> 告知查看端、经管道告知助手、写入日志)。</summary>
public static class SessionEndReasons
{
    /// <summary>本机用户拒绝了未知设备(答 N);也用于 Denied 名单设备被断开。</summary>
    public const string Denied = "denied";

    /// <summary>信任询问超时,默认拒绝。</summary>
    public const string Timeout = "timeout";

    /// <summary>查看端断开连接。</summary>
    public const string ViewerDisconnected = "viewerDisconnected";

    /// <summary>助手关闭了管道 / 进程退出 / 管道协议违例。</summary>
    public const string HelperClosed = "helperClosed";

    /// <summary>助手自行报告会话结束(其 SessionEnded 已原样透传给查看端,如 resized)。</summary>
    public const string HelperReported = "helperReported";

    /// <summary>助手通道建立失败(拉起失败、未按时就绪)。</summary>
    public const string HelperStartFailed = "helperStartFailed";

    /// <summary>查看端输入批次不是约定的 JSON 信封。</summary>
    public const string InputRejected = "inputRejected";

    /// <summary>服务停止。</summary>
    public const string Shutdown = "shutdown";
}
