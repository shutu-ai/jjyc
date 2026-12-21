using System.Net;

namespace Qingniao.ViewerCore.Directory;

/// <summary>设备在线状态(M3A-T4):由 mDNS 通告的新鲜度推导(近 <c>OfflineAfter</c> 内有通告即在线)。</summary>
public enum DevicePresence
{
    /// <summary>目录内 <see cref="DeviceEntry.LastSeen"/> 尚未超过 OfflineAfter(默认 90s)。</summary>
    Online,

    /// <summary>周期清扫(30s 步长)判定通告已过期,或载入 devices.json 缓存时即已过期。</summary>
    Offline,
}

/// <summary>
/// 设备目录条目(M3A-T4,查看端):以<b>被控端服务身份指纹</b>为主键的不可变快照。
/// 目录状态变化产生新实例、不原地改写共享实例(消费方持有安全);查看端用户身份(per 用户)
/// 不进目录、不参与本机过滤——身份语义只在指纹,名字可撞。
/// </summary>
/// <param name="Fingerprint">主键:被控端服务身份指纹(16 个十六进制字符,小写归一)。</param>
/// <param name="Name">显示名:mDNS 实例名,不承担身份语义;与其他指纹撞名时加「-&lt;fp 前 4&gt;」后缀消歧。</param>
/// <param name="SessionPort">被控端会话(QUIC)监听端口(通告 TXT <c>sp</c>);缺键时为 0(未知,连接规划器须过滤)。</param>
/// <param name="LanEndpoints">LAN 直连端点(地址 + <paramref name="SessionPort"/> 端口);多网卡多地址并存。</param>
/// <param name="OverlayAddress">overlay(Yggdrasil)地址(通告 TXT <c>ov</c>);缺键/未就绪时为 null。</param>
/// <param name="LastSeen">最近一次该指纹的 mDNS 通告时刻(时钟注入)。</param>
/// <param name="State">在线状态(由 <see cref="DeviceEntry.LastSeen"/> 的新鲜度清扫推导)。</param>
public sealed record DeviceEntry(
    string Fingerprint,
    string Name,
    int SessionPort,
    IReadOnlyList<IPEndPoint> LanEndpoints,
    string? OverlayAddress,
    DateTimeOffset LastSeen,
    DevicePresence State);
