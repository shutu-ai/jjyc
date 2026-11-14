using Qingniao.Core;

namespace Qingniao.Mesh.Tests;

/// <summary>
/// yggdrasil 配置 golden(R20):输出必须是 HJSON(hjson-go 解析,无缩进嵌套),键名与
/// v0.5.15 <c>-genconf</c> 参考一致——AdminListen(admin socket,单字符串)与 Listen(mesh 监听,
/// 字符串数组)。仅含我们管理的键,其余键走 yggdrasil 默认值。
/// 已用随仓库的 yggdrasil.exe(v0.5.15)实证:该配置可解析,admin 与 mesh 端口均生效。
/// </summary>
public class YggdrasilConfigWriterTests
{
    [Fact]
    public void Generate_ProducesMinimalDeterministicHjson()
    {
        var hjson = YggdrasilConfigWriter.Generate(new MeshConfig());
        Assert.Equal(
            "AdminListen: tcp://127.0.0.1:13372\n" +
            "Listen: [\n  tcp://0.0.0.0:13371\n]\n", hjson);
    }

    [Fact]
    public void Generate_NonDefaultPorts_AppearInConfig()
    {
        // 台账 T3-1:非默认端口必须原样落进配置
        var hjson = YggdrasilConfigWriter.Generate(
            new MeshConfig { MeshPort = 23371, AdminPort = 23372 });
        Assert.Contains("AdminListen: tcp://127.0.0.1:23372", hjson);
        Assert.Contains("tcp://0.0.0.0:23371", hjson);
        Assert.DoesNotContain("13371", hjson);
        Assert.DoesNotContain("13372", hjson);
    }

    // P0-1:提供 privateKeyPath 时三键齐发,PrivateKeyPath 行置于 AdminListen 之前
    [Fact]
    public void Generate_WithPrivateKeyPath_ContainsThreeKeys_PathBeforeAdminListen()
    {
        const string keyPath = @"C:\ProgramData\Qingniao\identity\yggdrasil.key";

        var hjson = YggdrasilConfigWriter.Generate(new MeshConfig(), keyPath);

        Assert.Contains($"PrivateKeyPath: {keyPath}", hjson);
        Assert.Contains("AdminListen: tcp://127.0.0.1:13372", hjson);
        Assert.Contains("Listen: [\n  tcp://0.0.0.0:13371\n]\n", hjson);
        Assert.True(
            hjson.IndexOf("PrivateKeyPath", StringComparison.Ordinal)
            < hjson.IndexOf("AdminListen", StringComparison.Ordinal),
            $"PrivateKeyPath 必须在 AdminListen 之前:{hjson}");
    }

    // P0-1:显式传 null 与不传(旧行为)输出逐字一致(向后兼容)
    [Fact]
    public void Generate_NullPrivateKeyPath_MatchesLegacyTwoKeyOutput()
    {
        var config = new MeshConfig { MeshPort = 23371, AdminPort = 23372 };
        Assert.Equal(YggdrasilConfigWriter.Generate(config), YggdrasilConfigWriter.Generate(config, null));
    }

    // P0-1:提供即校验——空串/空白路径必须 ArgumentException,不得静默产出坏配置
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Generate_InvalidPrivateKeyPath_ThrowsArgumentException(string privateKeyPath)
    {
        Assert.Throws<ArgumentException>(
            () => YggdrasilConfigWriter.Generate(new MeshConfig(), privateKeyPath));
    }

    // 实证裁定:headless 旋钮 → 末尾追加 IfName: none 一行(拼串内无重复键,后者覆盖语义安全)
    [Fact]
    public void Generate_Headless_AppendsIfNameNoneLine()
    {
        var hjson = YggdrasilConfigWriter.Generate(new MeshConfig { YggdrasilHeadless = true });
        Assert.EndsWith("IfName: none\n", hjson);
        Assert.Contains("AdminListen: tcp://127.0.0.1:13372", hjson);
        Assert.Contains("tcp://0.0.0.0:13371", hjson);
    }

    // headless + PrivateKeyPath 组合:四键齐发,IfName 仍在末尾
    [Fact]
    public void Generate_HeadlessWithPrivateKeyPath_CombinesAllKeys()
    {
        var hjson = YggdrasilConfigWriter.Generate(
            new MeshConfig { YggdrasilHeadless = true },
            @"C:\ProgramData\Qingniao\identity\yggdrasil.key");
        Assert.StartsWith("PrivateKeyPath: C:\\ProgramData\\Qingniao\\identity\\yggdrasil.key\n", hjson);
        Assert.EndsWith("IfName: none\n", hjson);
    }
}
