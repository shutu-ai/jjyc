// 主控端目标输入(节点名或 overlay 地址)的解析与解析成端点(M2-T10):字面量(方括号 IPv6 / 裸 IPv6 / IPv4,可带端口)
// 不碰网络;主机名交给系统 DNS(以 localhost 为例——hosts 文件即可解析,不依赖外网)。
using System.Net;
using Qingniao.ViewerCore;

namespace Qingniao.Tests;

public class ViewerTargetTests
{
    private const int DefaultPort = 13381;

    [Theory]
    [InlineData("[200:1234:abcd::1]:14000", "200:1234:abcd::1", 14000)]
    [InlineData("[200:1234:abcd::1]", "200:1234:abcd::1", DefaultPort)]
    [InlineData("200:1234:abcd::1", "200:1234:abcd::1", DefaultPort)] // 裸 IPv6:多个冒号,不带端口
    [InlineData("::1", "::1", DefaultPort)]
    [InlineData("10.1.2.3:14000", "10.1.2.3", 14000)]
    [InlineData("10.1.2.3", "10.1.2.3", DefaultPort)]
    [InlineData("  [::1]:14000  ", "::1", 14000)] // 首尾空白
    public void Parse_LiteralAddresses_BecomeIpEndPoints(string text, string address, int port)
    {
        var target = ViewerTarget.Parse(text, DefaultPort);

        Assert.Equal(new IPEndPoint(IPAddress.Parse(address), port), target);
    }

    [Theory]
    [InlineData("pc.example:14000", "pc.example", 14000)]
    [InlineData("pc.example", "pc.example", DefaultPort)]
    [InlineData("pc", "pc", DefaultPort)]
    public void Parse_HostNames_BecomeDnsEndPoints_ResolvedLater(string text, string host, int port)
    {
        var target = ViewerTarget.Parse(text, DefaultPort);

        Assert.Equal(new DnsEndPoint(host, port), target);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[200:1234:abcd::1")] // 方括号未闭合
    [InlineData("[200:1234:abcd::1]x")] // 右括号后只能是端口
    [InlineData("[10.0.0.1]:14000")] // 方括号只用于 IPv6
    [InlineData("200:1234:zzzz::1")] // 既不是 IPv6,也不是「主机名:端口」
    [InlineData(":14000")] // 缺主机
    [InlineData("[::1]:0")]
    [InlineData("[::1]:65536")]
    [InlineData("[::1]:abc")]
    [InlineData("10.0.0.1:0")]
    [InlineData("10.0.0.1:abc")]
    public void Parse_RejectsMalformedTargets(string text)
    {
        Assert.Throws<ArgumentException>(() => ViewerTarget.Parse(text, DefaultPort));
    }

    [Fact]
    public void Parse_RejectsNullAndABadDefaultPort()
    {
        Assert.Throws<ArgumentNullException>(() => ViewerTarget.Parse(null!, DefaultPort));
        Assert.Throws<ArgumentOutOfRangeException>(() => ViewerTarget.Parse("10.0.0.1", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ViewerTarget.Parse("10.0.0.1", 65536));
    }

    [Fact]
    public async Task ResolveAsync_ReturnsIpEndPointsUnchanged()
    {
        var literal = new IPEndPoint(IPAddress.Parse("200:1234:abcd::1"), 14000);

        Assert.Equal(literal, await ViewerTarget.ResolveAsync(literal, CancellationToken.None));
    }

    [Fact]
    public async Task ResolveAsync_ResolvesAHostNameThroughSystemDns()
    {
        var resolved = await ViewerTarget.ResolveAsync(new DnsEndPoint("localhost", 14000), CancellationToken.None);

        Assert.Equal(14000, resolved.Port); // localhost 由 hosts 文件解析(免网络):必是回环地址
        Assert.True(
            IPAddress.IsLoopback(resolved.Address),
            $"localhost 应解析到回环地址,实际 {resolved.Address}");
    }

    [Fact]
    public async Task ResolveAsync_RejectsEndPointKindsTheViewerCannotUse()
    {
        EndPoint other = new FileTransferEndPoint();

        await Assert.ThrowsAsync<ArgumentException>(() => ViewerTarget.ResolveAsync(other, CancellationToken.None));
    }

    /// <summary>一个既不是 IPEndPoint 也不是 DnsEndPoint 的端点种类。</summary>
    private sealed class FileTransferEndPoint : EndPoint;
}
