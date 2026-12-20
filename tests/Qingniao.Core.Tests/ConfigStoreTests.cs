namespace Qingniao.Core.Tests;

public class ConfigStoreTests
{
    [Fact]
    public void MinimalJson_YieldsDefaults()
    {
        var p = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        File.WriteAllText(p, "{}");
        var c = ConfigStore.Load(p);
        Assert.Equal(13371, c.MeshPort);
        Assert.Equal(13372, c.AdminPort);
        Assert.Equal(13381, c.SessionPort); // M2-T4 加入的会话端口也须能从配置文件读入;缺省回落 13381
        Assert.Equal(2, c.StunServers.Count);
        Assert.Equal("tools/yggdrasil/yggdrasil.exe", c.YggdrasilExePath);
        Assert.Empty(c.VpnCidrs);
        Assert.Contains("stun1.l.google.com:19302", c.StunServers);
        Assert.Contains("stun.cloudflare.com:3478", c.StunServers);
        Assert.Null(c.BandwidthEndpoint);
        Assert.False(c.YggdrasilHeadless); // 默认关:现行行为(装 wintun,需管理员)不变
        // P0-1:身份目录默认落 %ProgramData%\Qingniao\identity(不随 tools/ 清理消失)
        Assert.Equal(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Qingniao", "identity"),
            c.IdentityDir);
        File.Delete(p);
    }

    [Fact]
    public void SaveThenLoad_RoundTripsAllFields()
    {
        var p = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var original = new MeshConfig
        {
            MeshPort = 20000,
            AdminPort = 20001,
            SessionPort = 20002, // M2-T7 接线时发现:Save 会写出 sessionPort 而 Load 读不回(DTO 漏映射)
            YggdrasilExePath = "custom/yggdrasil.exe",
            // T1 起 Load 会过 MeshConfig.Validate:VpnCidrs 须 IPv4 a.b.c.d/nn 形式
            // (消费方 CidrRange.EnumerateHosts 本就仅支持 IPv4,IPv6 值不可用),样本改为全 IPv4。
            VpnCidrs = ["10.66.0.0/24", "172.16.5.0/24"],
            StunServers = ["stun.example.com:3478"],
            BandwidthEndpoint = "https://bw.example.com/report",
            IdentityDir = @"D:\qng-data\identity",
            YggdrasilHeadless = true,
            AllowedPublicKeys = ["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"],
            MulticastEnabled = false,
        };
        ConfigStore.Save(original, p);
        var loaded = ConfigStore.Load(p);
        Assert.Equal(original.MeshPort, loaded.MeshPort);
        Assert.Equal(original.AdminPort, loaded.AdminPort);
        Assert.Equal(original.SessionPort, loaded.SessionPort); // 会话端口须往返保留
        Assert.Equal(original.YggdrasilExePath, loaded.YggdrasilExePath);
        Assert.Equal(original.VpnCidrs, loaded.VpnCidrs);
        Assert.Equal(original.StunServers, loaded.StunServers);
        Assert.Equal(original.BandwidthEndpoint, loaded.BandwidthEndpoint);
        Assert.Equal(original.IdentityDir, loaded.IdentityDir); // P0-1:身份目录须往返保留
        Assert.Equal(original.YggdrasilHeadless, loaded.YggdrasilHeadless); // headless 旋钮须往返保留
        Assert.Equal(original.AllowedPublicKeys, loaded.AllowedPublicKeys); // T3 S1:白名单须往返保留
        Assert.False(loaded.MulticastEnabled); // T3 S2:组播开关须往返保留(false 显式写回)
        File.Delete(p);
    }

    [Fact]
    public void MissingFile_LoadThrowsWithPath_LoadOrDefaultReturnsDefaults()
    {
        var p = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        var ex = Assert.Throws<ConfigException>(() => ConfigStore.Load(p));
        Assert.Contains(p, ex.Message);

        var defaults = ConfigStore.LoadOrDefault(p);
        Assert.Equal(13371, defaults.MeshPort);
        Assert.Equal(13372, defaults.AdminPort);
        Assert.Equal(2, defaults.StunServers.Count);
    }

    [Fact]
    public void InvalidJson_ThrowsConfigException()
    {
        var p = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        File.WriteAllText(p, "{ this is not valid json");
        var ex = Assert.Throws<ConfigException>(() => ConfigStore.Load(p));
        Assert.Contains(p, ex.Message);
        Assert.NotNull(ex.InnerException);
        File.Delete(p);
    }
}
