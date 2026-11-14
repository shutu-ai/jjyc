namespace Qingniao.Core;

/// <summary>Mesh 网络配置(不可变,init-only)。</summary>
public sealed record MeshConfig
{
    public int MeshPort { get; init; } = 13371;

    public int AdminPort { get; init; } = 13372;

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
}
