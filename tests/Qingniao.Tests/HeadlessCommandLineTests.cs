// 无窗命令行(Qingniao.Viewer --headless …,M2-T10 验收复测入口)的解析测试:简报给出的 --address / --seconds 之外,
// --fingerprint 是握手契约的必填项(T4 的发起方是「单一期望指纹」语义,M2 没有查看端侧 TOFU)。
using System.Net;
using Qingniao.ViewerCore;

namespace Qingniao.Tests;

public class HeadlessCommandLineTests
{
    [Fact]
    public void Headless_WithAddressAndFingerprint_GivesDefaults()
    {
        var command = HeadlessCommandLineParser.Parse(["--headless", "--address", "200:1234:abcd::1", "--fingerprint", "0123456789abcdef"]);

        Assert.Equal(new IPEndPoint(IPAddress.Parse("200:1234:abcd::1"), HeadlessCommandLineParser.DefaultPort), command.Remote);
        Assert.Equal("0123456789abcdef", command.ExpectedRemoteFingerprint);
        Assert.Equal(30, command.Seconds);
        Assert.Equal(TimeSpan.FromSeconds(30), command.Duration);
        Assert.Equal(HeadlessCommandLineParser.DefaultIdentityDirectory, command.IdentityDirectory);
        Assert.Equal(250, command.ProbeIntervalMilliseconds);
        Assert.Equal(TimeSpan.FromMilliseconds(250), command.InputProbeInterval);
    }

    [Fact]
    public void Headless_AllOptions_AreParsed()
    {
        var command = HeadlessCommandLineParser.Parse(
        [
            "--headless",
            "--address", "[200:1234:abcd::1]:14000",
            "--fingerprint", "ABCDEF0123456789",
            "--port", "15000",
            "--seconds", "12",
            "--probe-ms", "500",
            "--identity-dir", @"C:\qingniao\viewer-identity",
        ]);

        Assert.Equal(new IPEndPoint(IPAddress.Parse("200:1234:abcd::1"), 14000), command.Remote);
        Assert.Equal("ABCDEF0123456789", command.ExpectedRemoteFingerprint); // 原样交给握手层归一
        Assert.Equal(12, command.Seconds);
        Assert.Equal(500, command.ProbeIntervalMilliseconds);
        Assert.Equal(@"C:\qingniao\viewer-identity", command.IdentityDirectory);
    }

    [Fact]
    public void Headless_PortAppliesToAddressesWithoutAnExplicitPort()
    {
        var named = HeadlessCommandLineParser.Parse(["--headless", "--address", "pc.example", "--fingerprint", "0123456789abcdef", "--port", "15000"]);

        Assert.Equal(new DnsEndPoint("pc.example", 15000), named.Remote); // 节点名:连接前再解析
        Assert.Equal(
            new IPEndPoint(IPAddress.Parse("10.1.2.3"), 15000),
            HeadlessCommandLineParser.Parse(["--headless", "--address", "10.1.2.3", "--fingerprint", "0123456789abcdef", "--port", "15000"]).Remote);
    }

    [Fact]
    public void HelpRequest_IsNotAHeadlessCommand()
    {
        Assert.True(HeadlessCommandLineParser.IsHelpRequest(["--help"]));
        Assert.True(HeadlessCommandLineParser.IsHelpRequest(["-h"]));
        Assert.False(HeadlessCommandLineParser.IsHelpRequest(["--headless"]));
        Assert.False(HeadlessCommandLineParser.IsHelpRequest([]));
    }

    [Theory]
    [InlineData("--headless")]
    [InlineData("--headless --address 200::1")]
    [InlineData("--headless --fingerprint 0123456789abcdef")]
    [InlineData("--headless --address 200::1 --fingerprint 0123456789abcdef --port")]
    [InlineData("--headless --address 200::1 --fingerprint 0123456789abcdef --seconds")]
    [InlineData("--headless --address 200::1 --fingerprint 0123456789abcdef --probe-ms")]
    [InlineData("--headless --address 200::1 --fingerprint 0123456789abcdef --identity-dir")]
    public void MissingRequiredValue_IsAnError(string joinedArguments)
    {
        var exception = Assert.Throws<HeadlessCommandLineException>(() => HeadlessCommandLineParser.Parse(Split(joinedArguments)));

        Assert.StartsWith("错误:", exception.Message, StringComparison.Ordinal);
        Assert.Equal(HeadlessCommandLineException.ProcessExitCode, 2);
    }

    [Theory]
    [InlineData("--headless --address 200::1 --fingerprint 0123456789abcde")] // 15 位
    [InlineData("--headless --address 200::1 --fingerprint 0123456789abcdeg")] // 非十六进制
    [InlineData("--headless --address [200::1 --fingerprint 0123456789abcdef")] // 方括号未闭合
    [InlineData("--headless --address [::1]:0 --fingerprint 0123456789abcdef")]
    [InlineData("--headless --address [::1]:70000 --fingerprint 0123456789abcdef")]
    [InlineData("--headless --address pc.example:abc --fingerprint 0123456789abcdef")]
    [InlineData("--headless --address 200::1 --fingerprint 0123456789abcdef --port 0")]
    [InlineData("--headless --address 200::1 --fingerprint 0123456789abcdef --port abc")]
    [InlineData("--headless --address 200::1 --fingerprint 0123456789abcdef --seconds 0")]
    [InlineData("--headless --address 200::1 --fingerprint 0123456789abcdef --seconds -5")]
    [InlineData("--headless --address 200::1 --fingerprint 0123456789abcdef --seconds 86401")]
    [InlineData("--headless --address 200::1 --fingerprint 0123456789abcdef --probe-ms 0")]
    [InlineData("--headless --address 200::1 --fingerprint 0123456789abcdef --unknown x")]
    [InlineData("--headless --headless")]
    public void InvalidValue_IsAnError(string joinedArguments)
    {
        var exception = Assert.Throws<HeadlessCommandLineException>(() => HeadlessCommandLineParser.Parse(Split(joinedArguments)));

        Assert.StartsWith("错误:", exception.Message, StringComparison.Ordinal);
        Assert.Contains("用法", exception.Message, StringComparison.Ordinal); // 错误消息带用法
        Assert.Equal(HeadlessCommandLineException.ProcessExitCode, 2);
    }

    [Fact]
    public void BlankValues_AreErrors()
    {
        string[][] cases =
        [
            ["--headless", "--address", " ", "--fingerprint", "0123456789abcdef"],
            ["--headless", "--address", "200::1", "--fingerprint", ""],
            ["--headless", "--address", "200::1", "--fingerprint", "0123456789abcdef", "--identity-dir", " "],
        ];

        Assert.All(cases, arguments => Assert.Throws<HeadlessCommandLineException>(() => HeadlessCommandLineParser.Parse(arguments)));
    }

    [Theory]
    [InlineData("--address 200::1 --fingerprint 0123456789abcdef")] // 缺 --headless
    [InlineData("gui")]
    public void MissingHeadlessSwitch_IsAnError(string joinedArguments)
    {
        Assert.Throws<HeadlessCommandLineException>(() => HeadlessCommandLineParser.Parse(Split(joinedArguments)));
    }

    [Fact]
    public void NullArguments_Throw() =>
        Assert.Throws<ArgumentNullException>(() => HeadlessCommandLineParser.Parse(null!));

    [Fact]
    public void BoundaryValues_AreAccepted()
    {
        var command = HeadlessCommandLineParser.Parse(
        [
            "--headless", "--address", "[::1]:65535", "--fingerprint", "0000000000000000",
            "--port", "1", "--seconds", "86400", "--probe-ms", "60000",
        ]);

        Assert.Equal(65535, ((IPEndPoint)command.Remote).Port);
        Assert.Equal(86400, command.Seconds);
        Assert.Equal(60000, command.ProbeIntervalMilliseconds);
    }

    private static string[] Split(string joinedArguments) => joinedArguments.Split(' ');
}
