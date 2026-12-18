using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;

namespace Qingniao.Core;

/// <summary>Mesh 网络配置(不可变,init-only)。</summary>
public sealed record MeshConfig
{
    public int MeshPort { get; init; } = 13371;

    public int AdminPort { get; init; } = 13372;

    /// <summary>会话承载(QUIC)监听端口(M2-T4):被控端在该端口接受主控端的加密会话连接。默认 13381。</summary>
    public int SessionPort { get; init; } = 13381;

    public string YggdrasilExePath { get; init; } = "tools/yggdrasil/yggdrasil.exe";

    public IReadOnlyList<string> VpnCidrs { get; init; } = [];

    public IReadOnlyList<string> StunServers { get; init; } =
        ["stun1.l.google.com:19302", "stun.cloudflare.com:3478"];

    public string? BandwidthEndpoint { get; init; }

    /// <summary>
    /// 节点长期身份(Yggdrasil 私钥 PEM)所在目录(P0-1)。默认落 %ProgramData%\Qingniao\identity:
    /// 不随 tools/ 清理与仓库树消失,机器重启/升级后复用同一身份;可按部署改指他处。
    /// </summary>
    public string IdentityDir { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Qingniao",
        "identity");

    /// <summary>
    /// true 时配置追加 <c>IfName: none</c>(headless 路由模式,实证 v0.5.15 免 TUN 免管理员,
    /// admin socket/getSelf 可用)。默认 false = 现行行为(安装 wintun 虚拟网卡,需管理员)。
    /// </summary>
    public bool YggdrasilHeadless { get; init; }

    /// <summary>
    /// 允许与本节点 peering 的对端公钥白名单(T3 安全审计 S1)。空(默认)= 不发射该键,
    /// 走 yggdrasil 默认 = 任何可路由主机均可对等(守护进程启动时 WARN 提示裸网模式);
    /// 非空时写入 <c>AllowedPublicKeys</c>,仅白名单内节点可建立入站 peering。
    /// </summary>
    public IReadOnlyList<string> AllowedPublicKeys { get; init; } = [];

    /// <summary>
    /// 组播发现开关(T3 安全审计 S2)。true(默认)= 不发射该键,走 yggdrasil 默认
    /// (link-local 自动发现,M1 语义);false 时写入 <c>MulticastInterfaces: []</c>
    /// (已实证禁用组播;注意 <c>YggdrasilHeadless</c> 的 IfName:none 不影响组播)。
    /// </summary>
    public bool MulticastEnabled { get; init; } = true;

    /// <summary>本地监听端口合法下界(非特权端口)。</summary>
    private const int MinPort = 1024;

    /// <summary>TCP/UDP 端口合法上界。</summary>
    private const int MaxPort = 65535;

    /// <summary>
    /// 校验配置合法性(M2 T1 / T4 SessionPort),返回错误清单,空清单 = 合法。
    /// 覆盖:MeshPort/AdminPort/SessionPort ∈ [1024, 65535];VpnCidrs 每项须 a.b.c.d/nn 形式
    /// (仅 IPv4——消费方 <c>CidrRange.EnumerateHosts</c> 只支持 IPv4);
    /// StunServers 每项须 host:port 且端口 ∈ [1, 65535];BandwidthEndpoint 为空或合法 http(s) URL。
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        ValidatePort(MeshPort, nameof(MeshPort), errors);
        ValidatePort(AdminPort, nameof(AdminPort), errors);
        ValidatePort(SessionPort, nameof(SessionPort), errors);

        for (var i = 0; i < VpnCidrs.Count; i++)
        {
            if (!IsValidCidr(VpnCidrs[i], out var reason))
            {
                errors.Add($"{nameof(VpnCidrs)}[{i}] \"{VpnCidrs[i]}\" {reason}");
            }
        }

        for (var i = 0; i < StunServers.Count; i++)
        {
            if (!IsValidStunServer(StunServers[i], out var reason))
            {
                errors.Add($"{nameof(StunServers)}[{i}] \"{StunServers[i]}\" {reason}");
            }
        }

        if (!string.IsNullOrEmpty(BandwidthEndpoint)
            && !IsValidHttpUrl(BandwidthEndpoint, out var endpointReason))
        {
            errors.Add($"{nameof(BandwidthEndpoint)} \"{BandwidthEndpoint}\" {endpointReason}");
        }

        return errors;
    }

    private static void ValidatePort(int port, string fieldName, List<string> errors)
    {
        if (port is < MinPort or > MaxPort)
        {
            errors.Add($"{fieldName} {port} 超出范围 [{MinPort}, {MaxPort}]");
        }
    }

    /// <summary>校验 IPv4 CIDR 形式 a.b.c.d/nn(IPAddress.TryParse + int.TryParse 手写解析,不引网络库)。</summary>
    private static bool IsValidCidr(string cidr, [NotNullWhen(false)] out string? reason)
    {
        reason = null;
        var parts = cidr.Split('/');
        if (parts.Length != 2)
        {
            reason = "不是 CIDR 形式(期望 a.b.c.d/nn)";
            return false;
        }

        if (!IsStrictDottedQuad(parts[0]) || !IPAddress.TryParse(parts[0], out var address)
            || address.AddressFamily != AddressFamily.InterNetwork)
        {
            reason = "地址部分不是 a.b.c.d 形式的 IPv4 地址";
            return false;
        }

        if (!int.TryParse(parts[1], out var prefix) || prefix is < 0 or > 32)
        {
            reason = "前缀长度须为 [0, 32] 内整数";
            return false;
        }

        return true;
    }

    /// <summary>严格点分四段校验:恰好 4 段,每段 int.TryParse 后 ∈ [0, 255](IPAddress.TryParse 会放过 "10.1" 等缩写,须先行排除)。</summary>
    private static bool IsStrictDottedQuad(string text)
    {
        var octets = text.Split('.');
        if (octets.Length != 4)
        {
            return false;
        }

        foreach (var octet in octets)
        {
            if (octet.Length is 0 or > 3 || !int.TryParse(octet, out var value) || value is < 0 or > 255)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>校验 host:port 形式:host 非空(最后一个 ':' 切分,兼容 IPv6 字面量加方括号),端口 ∈ [1, 65535]。</summary>
    private static bool IsValidStunServer(string server, [NotNullWhen(false)] out string? reason)
    {
        reason = null;
        var separator = server.LastIndexOf(':');
        if (separator <= 0)
        {
            reason = "不是 host:port 形式(缺 host 或缺 ':')";
            return false;
        }

        if (!int.TryParse(server[(separator + 1)..], out var port) || port is < 1 or > MaxPort)
        {
            reason = $"端口须为 [1, {MaxPort}] 内整数";
            return false;
        }

        return true;
    }

    /// <summary>校验带宽上报端点:须绝对 http(s) URL。</summary>
    private static bool IsValidHttpUrl(string text, [NotNullWhen(false)] out string? reason)
    {
        reason = null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            reason = "不是合法的 http(s) URL";
            return false;
        }

        return true;
    }
}
