using System.Net;

namespace Qingniao.Service;

/// <summary>服务进程的启动参数(M2-T7)。控制台形态(dev / Live)与 M3 的服务形态共用同一套参数。</summary>
public sealed record ServiceLaunchOptions
{
    /// <summary>mesh 配置文件路径。</summary>
    public const string DefaultConfigPath = "configs/sample.json";

    public const int DefaultScanIntervalSeconds = 30;

    public string ConfigPath { get; init; } = DefaultConfigPath;

    /// <summary>VPN 网段扫描间隔(秒)。</summary>
    public int ScanIntervalSeconds { get; init; } = DefaultScanIntervalSeconds;

    /// <summary>信任列表文件路径;null = <c>&lt;IdentityDir&gt;\trust-list.json</c>(落在身份目录的严格 ACL 之内)。</summary>
    public string? TrustListPath { get; init; }

    /// <summary>会话助手程序路径(T8);null = 服务程序同目录下的 <c>Qingniao.SessionHelper.exe</c>。</summary>
    public string? HelperExePath { get; init; }

    /// <summary>会话(QUIC)监听地址;null = <c>[::]</c>(Yggdrasil overlay 地址是 IPv6)。</summary>
    public IPAddress? ListenAddress { get; init; }

    /// <summary>以 Windows 服务形态运行(SCM 入口)。M2 仅预留该开关:传入即明确退出,M3 安装为服务时实现。</summary>
    public bool RunAsService { get; init; }
}

/// <summary>命令行无法解析:消息可直接呈现给操作者,退出码 2(与配置非法同口径)。</summary>
public sealed class CommandLineException(string message) : Exception(message)
{
    /// <summary>与既有参数错误一致的进程退出码。</summary>
    public const int ProcessExitCode = 2;
}

/// <summary>
/// 服务进程命令行解析(M2-T7)。支持 <c>--config &lt;path&gt;</c>、<c>--scan-interval &lt;sec&gt;</c>、
/// <c>--trust-list &lt;path&gt;</c>、<c>--helper &lt;exe&gt;</c>、<c>--listen &lt;ip&gt;</c>、<c>--service</c>。
/// 参数错误在任何初始化之前以 <see cref="CommandLineException"/> 报出。
/// </summary>
public static class ServiceCommandLine
{
    private const string Supported =
        "支持 --config <path>、--scan-interval <sec>、--trust-list <path>、--helper <exe>、--listen <ip> 与 --service";

    public static ServiceLaunchOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? configPath = null;
        int? scanIntervalSeconds = null;
        string? trustListPath = null;
        string? helperExePath = null;
        IPAddress? listenAddress = null;
        var runAsService = false;
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--config":
                    configPath = RequiredValue(args, ref index, "--config", "一个路径");
                    break;
                case "--scan-interval":
                    var secondsText = RequiredValue(args, ref index, "--scan-interval", "一个秒数");
                    if (!int.TryParse(secondsText, out var seconds) || seconds < 1)
                        throw new CommandLineException("错误: --scan-interval 需要 ≥1 的整数(秒)");
                    scanIntervalSeconds = seconds;
                    break;
                case "--trust-list":
                    trustListPath = RequiredValue(args, ref index, "--trust-list", "一个路径");
                    break;
                case "--helper":
                    helperExePath = RequiredValue(args, ref index, "--helper", "一个路径");
                    break;
                case "--listen":
                    var addressText = RequiredValue(args, ref index, "--listen", "一个 IP 地址");
                    if (!IPAddress.TryParse(addressText, out var address))
                        throw new CommandLineException($"错误: --listen 需要合法的 IP 地址,实际 \"{addressText}\"");
                    listenAddress = address;
                    break;
                case "--service":
                    runAsService = true;
                    break;
                default:
                    throw new CommandLineException($"错误: 无法识别的参数 \"{args[index]}\"({Supported})");
            }
        }

        return new ServiceLaunchOptions
        {
            ConfigPath = configPath ?? ServiceLaunchOptions.DefaultConfigPath,
            ScanIntervalSeconds = scanIntervalSeconds ?? ServiceLaunchOptions.DefaultScanIntervalSeconds,
            TrustListPath = trustListPath,
            HelperExePath = helperExePath,
            ListenAddress = listenAddress,
            RunAsService = runAsService,
        };
    }

    private static string RequiredValue(string[] args, ref int index, string option, string expectation)
    {
        if (index + 1 >= args.Length)
            throw new CommandLineException($"错误: {option} 需要{expectation}参数");
        return args[++index];
    }
}
