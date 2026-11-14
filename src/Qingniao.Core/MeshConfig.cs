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
}
