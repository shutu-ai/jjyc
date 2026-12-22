using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Runtime.Versioning;

namespace Qingniao.ViewerCore;

/// <summary>
/// 连接失败的诚实分类(M3A-T11):文案区分「不可达 / 超时 / 身份校验失败 / 被拒 / 本端取消 / 本端错误」,
/// 不吞细节、不虚报成功。分类依据是逐候选的原始失败原因——规划器契约里 refused 与超时的区分要靠
/// 解包 <c>TimeoutException(内层 SocketException)</c>(单次尝试超时以 TimeoutException 交出)。
/// </summary>
public enum ConnectFailureKind
{
    /// <summary>设备没有可连的候选路径(会话端口未通告或地址缺失)。</summary>
    NoCandidates,

    /// <summary>网络不可达 / 端口未开放(握手前的连接失败)。</summary>
    Unreachable,

    /// <summary>连接超时(设备无响应,或总预算耗尽)。</summary>
    TimedOut,

    /// <summary>身份校验失败(声称指纹与实测不符,疑似干扰;不给重新信任入口)。</summary>
    VerifyFailed,

    /// <summary>本机身份被对端拒绝(不在其信任列表;含 Denied 退避期)。</summary>
    Rejected,

    /// <summary>用户在确认对话框上拒绝了(中止,未建会话、未改信任)。</summary>
    Aborted,

    /// <summary>known-hosts 信任文件不可用 / 写入失败(fail-closed:不允许当作无已知设备继续)。</summary>
    TrustStoreUnavailable,

    /// <summary>本端内部错误(身份读取失败、参数缺陷等)。</summary>
    InternalError,
}

/// <summary>连接路径与人读文案(T11):会话状态条、列表「末次路径」与连接中提示共用同一套描述。</summary>
[SupportedOSPlatform("windows")]
public static class ConnectPaths
{
    /// <summary>成功路径的如实描述(端点原样展示)。</summary>
    public static string Describe(DialResult dial)
    {
        ArgumentNullException.ThrowIfNull(dial);
        return dial.Path switch
        {
            ConnectPathKind.LanV4 => $"LAN IPv4 直连 {dial.Used}",
            ConnectPathKind.LanV6 => $"LAN IPv6 直连 {Format(dial.Used)}",
            ConnectPathKind.Overlay => $"overlay 中继 {Format(dial.Used)}",
            _ => throw new ArgumentOutOfRangeException(nameof(dial), dial.Path, "未知的连接路径种类"),
        };
    }

    /// <summary>连接中提示:把规划好的候选路径逐条如实列出(哪些会被尝试、按什么顺序),候选为空也如实说。</summary>
    public static string DescribePlan(IReadOnlyList<EndpointCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0)
        {
            return "没有可用的候选路径(设备未通告会话端口或地址)";
        }

        return string.Join(" → ", candidates.Select(candidate => candidate.Path switch
        {
            ConnectPathKind.LanV4 => $"LAN IPv4 {Format(candidate.EndPoint)}",
            ConnectPathKind.LanV6 => $"LAN IPv6 {Format(candidate.EndPoint)}",
            ConnectPathKind.Overlay => $"overlay {Format(candidate.EndPoint)}",
            _ => candidate.EndPoint.ToString() ?? "?",
        }));
    }

    private static string Format(IPEndPoint endpoint) =>
        endpoint.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{endpoint.Address}]:{endpoint.Port}"
            : endpoint.ToString() ?? "?";
}

/// <summary>查看端会话结束的人读文案(T11):审批修订 R16(b)——审批拒绝 / 审批超时按会话域失败如实点名,
/// 其余沿用 M2 的两句话式。</summary>
public static class SessionEndCopy
{
    public static string Describe(string reason, ViewSessionEndOrigin origin)
    {
        if (origin == ViewSessionEndOrigin.Remote)
        {
            // 被控端 SessionEndReasons 的值经控制消息原样透传(denied / timeout,与 Qingniao.Service 同字面量)
            return reason switch
            {
                "denied" => "对方拒绝了本次连接:你的设备尚未获得对方信任。",
                "timeout" => "对方未在时限内批准本次连接,视为拒绝。",
                _ => $"被控端结束会话:{reason}",
            };
        }

        return $"会话结束:{reason}";
    }
}

/// <summary>逐候选失败原因 → 诚实分类(T11):原始异常不吞不换,只做归类。
/// <b>生产形态必须解包</b>:拨号缝(<see cref="ViewConnection"/>)对可重试失败(原始 SocketException /
/// QuicException)持续重试,候选耗尽时把最后一次异常装在 <see cref="TimeoutException"/> 里交出——
/// 故「主动拒绝(端口未开)」在生产里也是 TimeoutException(内层 SocketException(ConnectionRefused)),
/// 只看外层会把最常见的真实失败谎报成「超时」。</summary>
[SupportedOSPlatform("windows")]
public static class ConnectFailure
{
    /// <summary>把 <see cref="PlanOutcome.Unreachable"/> 的逐候选结果归类为人读文案。
    /// 解包后按内层裁决:拒绝 / 网络不可达 / 重置 → 不可达;超时(纯 TimeoutException /
    /// SocketError.TimedOut / QuicError.ConnectionTimeout)/ 预算取消 → 超时。</summary>
    public static (ConnectFailureKind Kind, string Message) DescribeUnreachable(
        string deviceName, IReadOnlyList<CandidateAttempt> attempts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceName);
        ArgumentNullException.ThrowIfNull(attempts);
        if (attempts.Count == 0)
        {
            return (
                ConnectFailureKind.NoCandidates,
                $"未能连接 {deviceName}:没有可用的连接路径(设备未通告会话端口或地址)。");
        }

        var timedOut = attempts.Count(attempt => IsTimeout(attempt.Error));
        var refused = attempts.Count - timedOut;
        var kind = timedOut == 0 ? ConnectFailureKind.Unreachable : ConnectFailureKind.TimedOut;
        var message = timedOut == 0
            ? $"未能连接 {deviceName}:连接被拒绝或网络不可达(对方可能不在线、端口未开放),已尝试 {attempts.Count} 条路径。"
            : refused == 0
                ? $"未能连接 {deviceName}:连接超时,设备无响应(已尝试 {attempts.Count} 条路径)。"
                : $"未能连接 {deviceName}:已尝试 {attempts.Count} 条路径,{timedOut} 条超时、{refused} 条拒绝 / 不可达。";
        return (kind, message);
    }

    /// <summary>单条失败是否超时类:解包 <see cref="TimeoutException"/> 的内层裁决(生产:预算到点包最后一击);
    /// SocketException 看错误码(TimedOut = 超时,ConnectionRefused / 网络不可达 / 重置 = 拒绝 / 不可达);
    /// QuicException 看 QuicError(ConnectionTimeout = 超时);预算取消一律超时类。</summary>
    private static bool IsTimeout(Exception error)
    {
        switch (error)
        {
            case OperationCanceledException:
                return true; // 总预算耗尽:规划器按预算如实收场
            case TimeoutException timeout:
                return timeout.InnerException is null || IsTimeout(timeout.InnerException);
            case SocketException socket:
                return socket.SocketErrorCode == SocketError.TimedOut;
            case QuicException quic:
                return quic.QuicError == QuicError.ConnectionTimeout;
            default:
                return false; // 其余(拒绝 / 网络不可达 / 重置 / 协议失败):不可达类
        }
    }
}
