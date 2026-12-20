using System.Net;
using Qingniao.Core.Identity;
using Qingniao.Core.Logging;
using Qingniao.ViewerCore.Timing;

namespace Qingniao.ViewerCore;

/// <summary>
/// 无窗查看会话的参数(M2-T10):连谁、以什么身份连、期望对端指纹、跑多久、多久发一次输入探测。
/// 由 <see cref="HeadlessViewRunner"/>(Live 端到端测试与 <c>Qingniao.Viewer --headless</c> 复测)使用。
/// </summary>
public sealed record ViewerOptions
{
    /// <summary>默认会话时长(命令行复测的 30 秒)。</summary>
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromSeconds(30);

    /// <summary>默认输入探测间隔:每 250 ms 发一个空批次(助手同样回执),输入响应 RTT 的样本由此而来。</summary>
    public static readonly TimeSpan DefaultInputProbeInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>连接的默认总时限:期间失败的尝试会重试,到期仍连不上即失败。</summary>
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(15);

    /// <summary>被控端会话端点。须是 <see cref="IPEndPoint"/>(System.Net.Quic 不支持 DnsEndPoint;主机名请先经 <see cref="ViewerTarget.ResolveAsync"/> 解析)。</summary>
    public required EndPoint Remote { get; init; }

    /// <summary>查看端的节点身份(握手双方认证用;其指纹须在被控端的信任列表里)。</summary>
    public required NodeIdentity Identity { get; init; }

    /// <summary>期望的被控端指纹(16 个十六进制字符)。</summary>
    public required string ExpectedRemoteFingerprint { get; init; }

    /// <summary>连上之后会话运行的时长(从连接成功起算)。</summary>
    public TimeSpan Duration { get; init; } = DefaultDuration;

    /// <summary>输入探测间隔(空批次,测输入响应 RTT);null = 不探测。</summary>
    public TimeSpan? InputProbeInterval { get; init; } = DefaultInputProbeInterval;

    /// <summary>连接的总时限:期间失败的尝试(网络未就绪、对端未监听、单次尝试超时)会重试,到期仍连不上即失败。</summary>
    public TimeSpan ConnectTimeout { get; init; } = DefaultConnectTimeout;

    /// <summary>日志;null 时用查看端组件日志(控制台)。</summary>
    public ILog? Log { get; init; }

    /// <summary>两次连接尝试之间的间隔(测试取零)。</summary>
    internal TimeSpan ConnectRetryDelay { get; init; } = DefaultConnectRetryDelay;

    /// <summary>两次连接尝试之间的默认间隔。</summary>
    internal static readonly TimeSpan DefaultConnectRetryDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>单次连接尝试的上限(一次握手用不了这么久;到了就算这次没连上)。</summary>
    internal static readonly TimeSpan ConnectAttemptTimeout = TimeSpan.FromSeconds(5);

    /// <summary>校验参数;非法即抛,任何资源都还没创建。</summary>
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Remote);
        ArgumentNullException.ThrowIfNull(Identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(ExpectedRemoteFingerprint);
        if (Remote is not IPEndPoint)
        {
            throw new ArgumentException("远端点须为 IPEndPoint(System.Net.Quic 不支持 DnsEndPoint;主机名请先经 ViewerTarget.ResolveAsync 解析)。", nameof(Remote));
        }

        if (Duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(Duration), Duration, "会话时长必须为正。");
        }

        if (InputProbeInterval is { } probeInterval && probeInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(InputProbeInterval), probeInterval, "输入探测间隔必须为正(null = 不探测)。");
        }

        if (ConnectTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ConnectTimeout), ConnectTimeout, "连接时限必须为正。");
        }

        if (ConnectRetryDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ConnectRetryDelay), ConnectRetryDelay, "连接重试间隔不能为负。");
        }
    }
}

/// <summary>
/// 一次无窗会话的测得结果(M2-T10)。简报的三个成员在前:<see cref="Latency"/>(输入响应 RTT,查看端时钟)、
/// <see cref="FramesPresented"/>(无窗 = 解出并释放的帧数)、<see cref="Duration"/>(连接成功到收场的实际时长);
/// 其后是 M2-L 另外两列的测得值与收场原因。<b>只有测量,没有阈值</b>(M2-G / M2-L)。
/// </summary>
/// <param name="Latency">输入响应 RTT 的 P50 / P95 / P99 与样本数(全部输入批次:探测与真实输入)。</param>
/// <param name="FramesPresented">呈现的帧数。</param>
/// <param name="Duration">实际会话时长。</param>
public readonly record struct HeadlessResult(LatencyStats Latency, int FramesPresented, TimeSpan Duration)
{
    /// <summary>查看端呈现段(开始解码 → 呈现返回;无窗模式 = 解码后释放)的分位数。</summary>
    public LatencyStats PresentSegment { get; init; }

    /// <summary>发送端域帧间隔(相邻两帧 captureTicks 之差)的分位数。</summary>
    public LatencyStats FrameIntervals { get; init; }

    /// <summary>会话结束原因(远端原因原样;本端的见 <see cref="ViewSessionEndReasons"/>)。</summary>
    public string SessionEndReason { get; init; } = string.Empty;

    /// <summary>
    /// 会话跑满了要求的时长、由运行器收场(不是远端结束或故障)。成立的前提:<see cref="HeadlessViewRunner"/> 只在时长用尽后
    /// 才让会话以 <c>cancelled</c> 收场——调用方自己取消(含中途的 Ctrl+C)时运行器不返回结果而抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    public bool CompletedDuration => SessionEndReason == ViewSessionEndReasons.Cancelled;

    /// <summary>呈现帧率 = 帧数 ÷ 实际时长。</summary>
    public double FramesPerSecond => Duration > TimeSpan.Zero ? FramesPresented / Duration.TotalSeconds : 0;
}
