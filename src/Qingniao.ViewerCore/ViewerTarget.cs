using System.Net;
using System.Net.Sockets;

namespace Qingniao.ViewerCore;

/// <summary>查看端节点身份的落点:默认 <c>%LocalAppData%\Qingniao\identity</c>(查看端以交互用户运行,与被控端 %ProgramData% 下的身份互不相干)。</summary>
public static class ViewerIdentity
{
    /// <summary>默认身份目录。</summary>
    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Qingniao",
        "identity");

    /// <summary>取或建查看端节点身份(已有身份 fail-closed 校验后复用,损坏即抛、绝不重生成)。</summary>
    /// <param name="directory">身份目录;null = <see cref="DefaultDirectory"/>。</param>
    public static Core.Identity.NodeIdentity Load(string? directory = null) =>
        new Core.Identity.IdentityStore(directory ?? DefaultDirectory).GetOrCreate();
}

/// <summary>
/// 主控端的目标输入(M2-T10):<b>节点名或 overlay 地址</b>。overlay 地址是 IPv6 字面量(yggdrasil 节点地址),
/// 可带端口;也接受 IPv4、可经系统 DNS 解析的主机名(mDNS 名称、hosts 文件里的名字、VPN 内网名均可)。
/// <list type="bullet">
/// <item><c>[200:abcd::1]:13381</c>——方括号 IPv6,可带端口</item>
/// <item><c>200:abcd::1</c>——裸 IPv6(多个冒号,不带端口)</item>
/// <item><c>10.0.0.5</c> / <c>10.0.0.5:13381</c>——IPv4,端口可省</item>
/// <item><c>pc.example</c> / <c>pc.example:13381</c>——节点名,连接前经 <see cref="ResolveAsync"/> 解析</item>
/// </list>
/// 端口省略时取 <paramref name="defaultPort"/>(会话端口)。
/// </summary>
public static class ViewerTarget
{
    /// <summary>解析目标文本:地址字面量直接给出 <see cref="IPEndPoint"/>,节点名给出 <see cref="DnsEndPoint"/>。非法即抛 <see cref="ArgumentException"/>。</summary>
    public static EndPoint Parse(string text, int defaultPort)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(defaultPort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(defaultPort, 65535);
        var value = text.Trim();
        if (value.Length == 0)
        {
            throw new ArgumentException("目标不能为空。", nameof(text));
        }

        if (value.StartsWith('['))
        {
            var close = value.IndexOf(']');
            if (close < 0 || !IPAddress.TryParse(value[1..close], out var bracketed) || bracketed.AddressFamily != AddressFamily.InterNetworkV6)
            {
                throw new ArgumentException($"目标“{value}”不是合法的方括号 IPv6 地址(形如 [200:abcd::1]:端口)。", nameof(text));
            }

            var rest = value[(close + 1)..];
            if (rest.Length > 0 && rest[0] != ':')
            {
                throw new ArgumentException($"目标“{value}”的右方括号后只能是端口。", nameof(text));
            }

            return new IPEndPoint(bracketed, ParsePort(rest.Length > 0 ? rest[1..] : null, defaultPort, value));
        }

        var firstColon = value.IndexOf(':');
        if (firstColon < 0)
        {
            return ParseHost(value, null, defaultPort);
        }

        if (value.IndexOf(':', firstColon + 1) >= 0)
        {
            // 多个冒号:不带端口的裸 IPv6
            if (!IPAddress.TryParse(value, out var bare))
            {
                throw new ArgumentException($"目标“{value}”既不是 IPv6 地址,也不是“主机名:端口”。", nameof(text));
            }

            return new IPEndPoint(bare, defaultPort);
        }

        return ParseHost(value[..firstColon], value[(firstColon + 1)..], defaultPort);
    }

    /// <summary>把目标变成可连接的端点:地址字面量原样返回;节点名经系统 DNS 解析(取第一个地址),解析不出抛 <see cref="SocketException"/>。</summary>
    public static async Task<IPEndPoint> ResolveAsync(EndPoint target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        switch (target)
        {
            case IPEndPoint literal:
                return literal;
            case DnsEndPoint name:
                var addresses = await Dns.GetHostAddressesAsync(name.Host, cancellationToken).ConfigureAwait(false);
                var first = addresses.FirstOrDefault()
                    ?? throw new SocketException((int)SocketError.HostNotFound, $"节点名 {name.Host} 没有解析出地址。");
                return new IPEndPoint(first, name.Port);
            default:
                throw new ArgumentException($"不支持的目标端点种类 {target.GetType().Name}(只认 IPEndPoint 与 DnsEndPoint)。", nameof(target));
        }
    }

    private static EndPoint ParseHost(string host, string? portText, int defaultPort)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException("目标缺少主机名或地址。", "text");
        }

        var port = ParsePort(portText, defaultPort, host);
        return IPAddress.TryParse(host, out var address) ? new IPEndPoint(address, port) : new DnsEndPoint(host, port);
    }

    private static int ParsePort(string? portText, int defaultPort, string target)
    {
        if (string.IsNullOrEmpty(portText))
        {
            return defaultPort;
        }

        if (!int.TryParse(portText, out var port) || port is < 1 or > 65535)
        {
            throw new ArgumentException($"目标“{target}”的端口“{portText}”不是 [1, 65535] 内的整数。", "text");
        }

        return port;
    }
}
