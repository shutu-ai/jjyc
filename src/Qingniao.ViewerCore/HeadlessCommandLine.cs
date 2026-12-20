using System.Globalization;
using System.Net;
using Qingniao.Core;
using Qingniao.Core.Identity;

namespace Qingniao.ViewerCore;

/// <summary>无窗命令行无法解析:消息可直接呈现给操作者,退出码 2(与服务 / 助手的参数错误同口径)。</summary>
public sealed class HeadlessCommandLineException(string message) : Exception(message)
{
    /// <summary>参数错误的进程退出码。</summary>
    public const int ProcessExitCode = 2;
}

/// <summary>
/// 无窗复测命令(M2-T10 验收复测入口):<c>Qingniao.Viewer --headless --address &lt;overlay 地址或节点名&gt; --fingerprint &lt;被控端指纹&gt;
/// [--port N] [--seconds N] [--probe-ms N] [--identity-dir &lt;dir&gt;]</c>。
/// <para>简报列出的只有 <c>--address</c> 与 <c>--seconds</c>;<c>--fingerprint</c> 是握手契约的必填项——T4 的发起方是「单一期望指纹」
/// 语义,M2 没有查看端侧的 TOFU,没有它连接无从建立。指纹取自被控端启动横幅的「本机指纹」。</para>
/// </summary>
public sealed record HeadlessCommandLine
{
    /// <summary>目标(地址字面量 = <see cref="IPEndPoint"/>;节点名 = <see cref="DnsEndPoint"/>,连接前解析)。</summary>
    public required EndPoint Remote { get; init; }

    /// <summary>期望的被控端指纹(16 个十六进制字符,大小写均可;握手层归一为小写)。</summary>
    public required string ExpectedRemoteFingerprint { get; init; }

    /// <summary>会话时长(秒)。</summary>
    public int Seconds { get; init; } = HeadlessCommandLineParser.DefaultSeconds;

    /// <summary>查看端身份目录。</summary>
    public string IdentityDirectory { get; init; } = HeadlessCommandLineParser.DefaultIdentityDirectory;

    /// <summary>输入探测间隔(毫秒)。</summary>
    public int ProbeIntervalMilliseconds { get; init; } = HeadlessCommandLineParser.DefaultProbeIntervalMilliseconds;

    /// <summary>会话时长。</summary>
    public TimeSpan Duration => TimeSpan.FromSeconds(Seconds);

    /// <summary>输入探测间隔。</summary>
    public TimeSpan InputProbeInterval => TimeSpan.FromMilliseconds(ProbeIntervalMilliseconds);

    /// <summary>转成无窗运行的参数(身份与已解析的端点由调用方提供)。</summary>
    public ViewerOptions ToOptions(NodeIdentity identity, IPEndPoint remote) => new()
    {
        Remote = remote,
        Identity = identity,
        ExpectedRemoteFingerprint = ExpectedRemoteFingerprint,
        Duration = Duration,
        InputProbeInterval = InputProbeInterval,
    };
}

/// <summary>无窗复测命令的解析(M2-T10)。参数错误在任何初始化之前以 <see cref="HeadlessCommandLineException"/> 报出。</summary>
public static class HeadlessCommandLineParser
{
    /// <summary>无窗复测的开关(须是首个参数)。</summary>
    public const string HeadlessSwitch = "--headless";

    /// <summary>地址未带端口时的会话端口(与 <see cref="MeshConfig"/> 的默认会话端口一致)。</summary>
    public static readonly int DefaultPort = new MeshConfig().SessionPort;

    /// <summary>默认的查看端身份目录。</summary>
    public static readonly string DefaultIdentityDirectory = ViewerIdentity.DefaultDirectory;

    /// <summary>默认会话时长(秒)。</summary>
    public const int DefaultSeconds = 30;

    /// <summary>默认输入探测间隔(毫秒)。</summary>
    public const int DefaultProbeIntervalMilliseconds = 250;

    /// <summary>会话时长上限(秒):一天。</summary>
    public const int MaxSeconds = 86_400;

    /// <summary>输入探测间隔上限(毫秒)。</summary>
    public const int MaxProbeIntervalMilliseconds = 60_000;

    private const int FingerprintHexLength = 16;

    /// <summary>用法说明(随每条参数错误一起给出)。</summary>
    public const string Usage =
        "用法: Qingniao.Viewer --headless --address <overlay 地址或节点名[:端口]> --fingerprint <被控端 16 位十六进制指纹>" +
        " [--port <端口,默认 13381>] [--seconds <秒,默认 30>] [--probe-ms <毫秒,默认 250>] [--identity-dir <目录>]" +
        "   (不带参数 = 启动主控端窗口;指纹见被控端启动横幅的「本机指纹」)";

    /// <summary>是否为求助(<c>--help</c> / <c>-h</c> / <c>/?</c>)。</summary>
    public static bool IsHelpRequest(string[] args) => args is ["--help"] or ["-h"] or ["/?"];

    /// <summary>解析无窗复测命令。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="args"/> 为 null。</exception>
    /// <exception cref="HeadlessCommandLineException">参数缺失、重复或非法。</exception>
    public static HeadlessCommandLine Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0 || args[0] != HeadlessSwitch)
        {
            throw new HeadlessCommandLineException($"错误: 无窗复测须以 {HeadlessSwitch} 开头。{Usage}");
        }

        string? addressText = null;
        string? fingerprint = null;
        int? port = null;
        int? seconds = null;
        int? probeMilliseconds = null;
        string? identityDirectory = null;
        for (var index = 1; index < args.Length; index++)
        {
            switch (args[index])
            {
                case HeadlessSwitch:
                    throw new HeadlessCommandLineException($"错误: {HeadlessSwitch} 只能给出一次。{Usage}");
                case "--address":
                    addressText = RequiredValue(args, ref index, "--address", "一个 overlay 地址或节点名");
                    break;
                case "--fingerprint":
                    fingerprint = RequiredValue(args, ref index, "--fingerprint", "被控端的 16 位十六进制指纹");
                    break;
                case "--port":
                    port = ParseNumber(args, ref index, "--port", 1, 65535);
                    break;
                case "--seconds":
                    seconds = ParseNumber(args, ref index, "--seconds", 1, MaxSeconds);
                    break;
                case "--probe-ms":
                    probeMilliseconds = ParseNumber(args, ref index, "--probe-ms", 1, MaxProbeIntervalMilliseconds);
                    break;
                case "--identity-dir":
                    identityDirectory = RequiredValue(args, ref index, "--identity-dir", "一个目录路径");
                    break;
                default:
                    throw new HeadlessCommandLineException($"错误: 无法识别的参数 \"{args[index]}\"。{Usage}");
            }
        }

        if (addressText is null)
        {
            throw new HeadlessCommandLineException($"错误: 缺少 --address <overlay 地址或节点名>。{Usage}");
        }

        if (fingerprint is null)
        {
            throw new HeadlessCommandLineException(
                $"错误: 缺少 --fingerprint <被控端指纹>(握手须核对对端身份;见被控端启动横幅的「本机指纹」)。{Usage}");
        }

        if (fingerprint.Length != FingerprintHexLength || !fingerprint.All(Uri.IsHexDigit))
        {
            throw new HeadlessCommandLineException($"错误: --fingerprint 需要 {FingerprintHexLength} 个十六进制字符,实际 \"{fingerprint}\"。{Usage}");
        }

        EndPoint remote;
        try
        {
            remote = ViewerTarget.Parse(addressText, port ?? DefaultPort);
        }
        catch (ArgumentException exception)
        {
            throw new HeadlessCommandLineException($"错误: --address {exception.Message}{Usage}");
        }

        return new HeadlessCommandLine
        {
            Remote = remote,
            ExpectedRemoteFingerprint = fingerprint,
            Seconds = seconds ?? DefaultSeconds,
            IdentityDirectory = identityDirectory ?? ViewerIdentity.DefaultDirectory,
            ProbeIntervalMilliseconds = probeMilliseconds ?? DefaultProbeIntervalMilliseconds,
        };
    }

    private static string RequiredValue(string[] args, ref int index, string option, string expectation)
    {
        if (index + 1 >= args.Length)
        {
            throw new HeadlessCommandLineException($"错误: {option} 需要{expectation}。{Usage}");
        }

        var value = args[++index];
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new HeadlessCommandLineException($"错误: {option} 需要{expectation},不能为空。{Usage}");
        }

        return value;
    }

    private static int ParseNumber(string[] args, ref int index, string option, int minimum, int maximum)
    {
        var text = RequiredValue(args, ref index, option, $"一个 [{minimum}, {maximum}] 内的整数");
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value is < 0 || value < minimum || value > maximum)
        {
            throw new HeadlessCommandLineException($"错误: {option} 需要 [{minimum}, {maximum}] 内的整数,实际 \"{text}\"。{Usage}");
        }

        return value;
    }
}
