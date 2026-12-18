using Qingniao.Core;

namespace Qingniao.Tests;

/// <summary>
/// MeshConfig.Validate 校验规则(T1 Step 1):端口 ∈ [1024, 65535]、
/// VpnCidrs 须 a.b.c.d/nn 形式、StunServers 项须 host:port、
/// BandwidthEndpoint 为空或合法 http(s) URL;合法配置返回空清单。
/// </summary>
public class MeshConfigValidationTests
{
    [Fact]
    public void DefaultConfig_IsValid_ReturnsEmptyErrorList()
    {
        Assert.Empty(new MeshConfig().Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(80)]
    [InlineData(1023)]
    [InlineData(65536)]
    [InlineData(70000)]
    public void MeshPortOutsideRange_IsReported(int port)
    {
        var error = Assert.Single(new MeshConfig { MeshPort = port }.Validate());
        Assert.Contains("MeshPort", error);
        Assert.Contains(port.ToString(), error);
    }

    [Theory]
    [InlineData(1023)]
    [InlineData(65536)]
    public void AdminPortOutsideRange_IsReported(int port)
    {
        var error = Assert.Single(new MeshConfig { AdminPort = port }.Validate());
        Assert.Contains("AdminPort", error);
        Assert.Contains(port.ToString(), error);
    }

    [Fact]
    public void Default_SessionPort_Is_13381()
    {
        Assert.Equal(13381, new MeshConfig().SessionPort);
        Assert.Empty(new MeshConfig().Validate());
    }

    [Theory]
    [InlineData(1023)]
    [InlineData(65536)]
    public void SessionPortOutsideRange_IsReported(int port)
    {
        var error = Assert.Single(new MeshConfig { SessionPort = port }.Validate());
        Assert.Contains("SessionPort", error);
        Assert.Contains(port.ToString(), error);
    }

    [Fact]
    public void PortBoundaries_AreValid()
    {
        Assert.Empty(new MeshConfig { MeshPort = 1024, AdminPort = 65535, SessionPort = 13381 }.Validate());
    }

    [Theory]
    [InlineData("abc")] // 无 "/" 无地址
    [InlineData("10.0.0.0")] // 缺前缀
    [InlineData("10.0.0.0/33")] // 前缀越界
    [InlineData("10.0.0.0/-1")] // 前缀为负
    [InlineData("10.0.0.0/abc")] // 前缀非整数
    [InlineData("300.1.2.3/24")] // 八位组越界
    [InlineData("fd00::/64")] // 非 a.b.c.d/nn 形式(仅支持 IPv4)
    public void MalformedVpnCidr_IsReported(string cidr)
    {
        var error = Assert.Single(new MeshConfig { VpnCidrs = [cidr] }.Validate());
        Assert.Contains("VpnCidrs", error);
        Assert.Contains(cidr, error);
    }

    [Fact]
    public void ValidVpnCidrs_Accepted()
    {
        var config = new MeshConfig
        {
            VpnCidrs = ["10.66.0.0/24", "0.0.0.0/0", "255.255.255.255/32", "172.16.5.1/32"],
        };
        Assert.Empty(config.Validate());
    }

    [Theory]
    [InlineData("stun.example.com")] // 缺 ":port"
    [InlineData(":19302")] // 缺 host
    [InlineData("host:abc")] // 端口非整数
    [InlineData("host:0")] // 端口越界(下)
    [InlineData("host:70000")] // 端口越界(上)
    public void MalformedStunServer_IsReported(string server)
    {
        var error = Assert.Single(new MeshConfig { StunServers = [server] }.Validate());
        Assert.Contains("StunServers", error);
        Assert.Contains(server, error);
    }

    [Fact]
    public void ValidStunServer_Accepted()
    {
        var config = new MeshConfig { StunServers = ["stun1.l.google.com:19302"] };
        Assert.Empty(config.Validate());
    }

    [Theory]
    [InlineData("notaurl")]
    [InlineData("bw.example.com/report")] // 缺协议
    [InlineData("ftp://bw.example.com")] // 非 http(s)
    public void InvalidBandwidthEndpoint_IsReported(string endpoint)
    {
        var error = Assert.Single(new MeshConfig { BandwidthEndpoint = endpoint }.Validate());
        Assert.Contains("BandwidthEndpoint", error);
        Assert.Contains(endpoint, error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://bw.example.com/report")]
    [InlineData("http://10.0.0.9:9000/put")]
    public void BandwidthEndpointNullOrHttpUrl_IsAccepted(string? endpoint)
    {
        var config = new MeshConfig { BandwidthEndpoint = endpoint };
        Assert.Empty(config.Validate());
    }

    [Fact]
    public void PopulatedValidConfig_ReturnsEmptyErrorList()
    {
        var config = new MeshConfig
        {
            MeshPort = 13371,
            AdminPort = 13372,
            VpnCidrs = ["10.66.0.0/24"],
            StunServers = ["stun1.l.google.com:19302", "stun.cloudflare.com:3478"],
            BandwidthEndpoint = "https://bw.example.com/report",
        };
        Assert.Empty(config.Validate());
    }

    [Fact]
    public void ConfigStore_Load_InvalidConfig_ThrowsInvalidConfigException_ListingAllErrorLines()
    {
        var path = NewTempConfigPath();
        File.WriteAllText(
            path,
            """
            {
              "meshPort": 80,
              "stunServers": ["stun.example.com"]
            }
            """);
        try
        {
            var ex = Assert.Throws<InvalidConfigException>(() => ConfigStore.Load(path));
            // 消息须含全部错误行:端口错误与 STUN 错误都出现
            Assert.Contains("MeshPort", ex.Message);
            Assert.Contains("80", ex.Message);
            Assert.Contains("StunServers", ex.Message);
            Assert.Contains("stun.example.com", ex.Message);
            Assert.Contains(path, ex.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ConfigStore_LoadOrDefault_InvalidConfig_ThrowsInvalidConfigException()
    {
        var path = NewTempConfigPath();
        File.WriteAllText(path, """{ "meshPort": 70000 }""");
        try
        {
            var ex = Assert.Throws<InvalidConfigException>(() => ConfigStore.LoadOrDefault(path));
            Assert.Contains("MeshPort", ex.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string NewTempConfigPath() => Path.Combine(
        Path.GetTempPath(),
        "qng-config-tests-" + Path.GetRandomFileName());
}
