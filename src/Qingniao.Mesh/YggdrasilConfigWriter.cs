using Qingniao.Core;

namespace Qingniao.Mesh;

/// <summary>
/// 生成确定性最小 yggdrasil 配置(R20):输出是 HJSON(hjson-go 解析,无缩进嵌套),
/// 键名与 v0.5.15 <c>-genconf</c> 参考一致——AdminListen(admin socket,单字符串,设为非 none 即启用)
/// 与 Listen(mesh 入站监听,字符串数组)。仅写我们管理的键,其余键走 yggdrasil 默认值
/// (含 MulticastInterfaces 组播发现)。已用随仓库 yggdrasil.exe(v0.5.15)实证可解析且两端口生效。
/// P0-1:提供 <paramref name="privateKeyPath"/> 时追加 <c>PrivateKeyPath</c> 行(指向持久化身份 PEM,
/// 配置本身不含密钥材料);为 null 时输出与历史两行逐字一致(向后兼容)。
/// </summary>
public static class YggdrasilConfigWriter
{
    public static string Generate(MeshConfig config, string? privateKeyPath = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var generated =
            $"AdminListen: tcp://127.0.0.1:{config.AdminPort}\n" +
            $"Listen: [\n  tcp://0.0.0.0:{config.MeshPort}\n]\n";
        if (config.YggdrasilHeadless)
        {
            // 实证裁定:yggdrasil HJSON 同键后者覆盖,我们的拼串里 IfName 仅此一处,追加语义安全;
            // IfName: none = headless 路由模式(免 TUN 免管理员)
            generated += "IfName: none\n";
        }
        if (config.AllowedPublicKeys is { Count: > 0 })
        {
            // T3 安全审计 S1:白名单 peering(键名/格式经 -normaliseconf 实证,引号内 64-hex 被正确保留)
            foreach (var key in config.AllowedPublicKeys)
                ArgumentException.ThrowIfNullOrWhiteSpace(key, nameof(config.AllowedPublicKeys));
            var keys = string.Join(", ", config.AllowedPublicKeys.Select(k => $"\"{k}\""));
            generated += $"AllowedPublicKeys: [{keys}]\n";
        }
        if (!config.MulticastEnabled)
        {
            // T3 安全审计 S2:禁组播 = MulticastInterfaces 空数组(实证 normalize 保留该值);
            // IfName:none 不禁组播,故两键独立
            generated += "MulticastInterfaces: []\n";
        }
        if (privateKeyPath is null)
            return generated;

        ArgumentException.ThrowIfNullOrWhiteSpace(privateKeyPath); // 提供即校验:空/空白直接拒绝
        return $"PrivateKeyPath: {privateKeyPath}\n" + generated;
    }
}
