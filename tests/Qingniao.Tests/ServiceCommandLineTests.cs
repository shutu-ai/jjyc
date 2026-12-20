using System.Net;
using Qingniao.Service;

namespace Qingniao.Tests;

/// <summary>
/// 服务进程命令行解析(M2-T7):既有 <c>--config</c> / <c>--scan-interval</c> 语义不变,新增信任列表路径、助手程序路径、
/// 监听地址与预留的 <c>--service</c> 开关;任何参数错误在任何初始化之前以 <see cref="CommandLineException"/> 报出(退出码 2)。
/// </summary>
public class ServiceCommandLineTests
{
    [Fact]
    public void NoArguments_GivesDefaults()
    {
        var options = ServiceCommandLine.Parse([]);

        Assert.Equal("configs/sample.json", options.ConfigPath);
        Assert.Equal(30, options.ScanIntervalSeconds);
        Assert.Null(options.TrustListPath);   // = <IdentityDir>\trust-list.json,由组合根解析
        Assert.Null(options.HelperExePath);   // = 服务 exe 同目录的 Qingniao.SessionHelper.exe
        Assert.Null(options.ListenAddress);   // = [::]
        Assert.False(options.RunAsService);
    }

    [Fact]
    public void AllOptions_AreParsed()
    {
        var options = ServiceCommandLine.Parse(
        [
            "--config", "configs/lab.json",
            "--scan-interval", "5",
            "--trust-list", @"C:\qingniao\trust.json",
            "--helper", @"C:\qingniao\Qingniao.SessionHelper.exe",
            "--listen", "127.0.0.1",
            "--service",
        ]);

        Assert.Equal("configs/lab.json", options.ConfigPath);
        Assert.Equal(5, options.ScanIntervalSeconds);
        Assert.Equal(@"C:\qingniao\trust.json", options.TrustListPath);
        Assert.Equal(@"C:\qingniao\Qingniao.SessionHelper.exe", options.HelperExePath);
        Assert.Equal(IPAddress.Loopback, options.ListenAddress);
        Assert.True(options.RunAsService);
    }

    [Theory]
    [InlineData("--config")]
    [InlineData("--scan-interval")]
    [InlineData("--trust-list")]
    [InlineData("--helper")]
    [InlineData("--listen")]
    public void MissingValue_IsAnError(string option)
    {
        var exception = Assert.Throws<CommandLineException>(() => ServiceCommandLine.Parse(["--config", "x.json", option]));

        Assert.Contains(option, exception.Message, StringComparison.Ordinal);
        Assert.StartsWith("错误:", exception.Message, StringComparison.Ordinal);
        Assert.Equal(CommandLineException.ProcessExitCode, 2);
    }

    [Theory]
    [InlineData("--scan-interval", "0")]
    [InlineData("--scan-interval", "abc")]
    [InlineData("--scan-interval", "-3")]
    [InlineData("--listen", "not-an-ip")]
    [InlineData("--listen", "256.0.0.1")]
    [InlineData("--unknown", "x")]
    [InlineData("--verbose", null)]
    public void InvalidValue_IsAnError(string option, string? value)
    {
        var exception = Assert.Throws<CommandLineException>(() =>
            ServiceCommandLine.Parse(value is null ? [option] : [option, value!]));

        Assert.StartsWith("错误:", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NullArguments_Throw() =>
        Assert.Throws<ArgumentNullException>(() => ServiceCommandLine.Parse(null!));
}
