// 会话助手的会话词汇(M2-T8):结束方式、运行结果、助手报告的原因标识、上行回执类型,以及 worker 内部的结束信号。
// 与 HelperSessionWorker 分文件:worker 类本身已贴近 800 行上限,而这里都是纯类型,T9 / T10 的接口说明直接引用它们。
namespace Qingniao.SessionHelper;

/// <summary>会话的结束方式(M2-T8)。</summary>
public enum HelperSessionEnd
{
    /// <summary>服务下发了 <c>SessionEnded</c>(查看端断开、服务停止等,原因见 <see cref="HelperSessionResult.PeerReason"/>)。</summary>
    ServiceEnded,

    /// <summary>服务关闭了管道 / 进程退出(助手读到干净 EOF)。</summary>
    PipeClosed,

    /// <summary>管道读写失败(消息中途断开、写入失败):不是干净 EOF,也无处报告。</summary>
    PipeFailed,

    /// <summary>连不上服务建出的管道(超时或被拒)。</summary>
    ConnectFailed,

    /// <summary>桌面分辨率变化(MVP 不中途换挡),已报告 <c>resized</c>。</summary>
    Resized,

    /// <summary>采集启动失败,已报告 <c>captureFailed</c>。</summary>
    CaptureFailed,

    /// <summary>编码器配置失败或编码出错,已报告 <c>encodeFailed</c>。</summary>
    EncodeFailed,

    /// <summary><c>SessionStart</c> 指定的尺寸与桌面不符(M2 不做缩放),已报告 <c>sizeMismatch</c>。</summary>
    SizeMismatch,

    /// <summary>服务发来的字节流不符合管道协议(非法控制行、下行帧、SessionStart 非法),已报告 <c>protocolError</c>。</summary>
    ProtocolError,

    /// <summary>输入批次不是约定的信封,已报告 <c>inputRejected</c>(与 T7 服务侧的 inputRejected 同词)。</summary>
    InputRejected,

    /// <summary>宿主取消了助手(Ctrl+C / 进程停止);会话已开始时报告了 <c>shutdown</c>。</summary>
    Cancelled,

    /// <summary>未预期的失败,已报告 <c>helperFailed</c>。</summary>
    Failed,
}

/// <summary>一次会话的运行结果(<see cref="HelperSessionWorker.RunAsync"/> 的返回值;返回时资源已全部释放)。</summary>
/// <param name="End">结束方式。</param>
/// <param name="PeerReason">服务下发的 SessionEnded 的 reason;不是服务结束的为 null。</param>
/// <param name="ReportedReason">已成功上行给服务的 <c>SessionEnded.reason</c>;没有报告(或未送达)的为 null。</param>
/// <param name="Exception">导致结束的异常(如有);供日志与诊断。</param>
/// <param name="FramesSent">已完整上行给服务的视频帧数。</param>
/// <param name="BytesSent">已完整上行的 H.264 字节数。</param>
public sealed record HelperSessionResult(
    HelperSessionEnd End,
    string? PeerReason,
    string? ReportedReason,
    Exception? Exception,
    long FramesSent,
    long BytesSent)
{
    /// <summary>是否属于故障(进程以非零码退出)。对端结束、分辨率变化与宿主取消都算正常收场。</summary>
    public bool IsFailure => End is HelperSessionEnd.PipeFailed
        or HelperSessionEnd.ConnectFailed
        or HelperSessionEnd.CaptureFailed
        or HelperSessionEnd.EncodeFailed
        or HelperSessionEnd.SizeMismatch
        or HelperSessionEnd.ProtocolError
        or HelperSessionEnd.InputRejected
        or HelperSessionEnd.Failed;
}

/// <summary>
/// 助手向服务报告会话结束时使用的原因标识(M2-T8;经服务的 <c>SessionEnded{reason}</c> 透传机制原样到达查看端)。
/// <c>resized</c> 由 T7 §5 钉死;<c>inputRejected</c> 与 T7 服务侧的同词。
/// </summary>
public static class HelperEndReasons
{
    /// <summary>桌面分辨率变化。</summary>
    public const string Resized = "resized";

    /// <summary>采集启动失败。</summary>
    public const string CaptureFailed = "captureFailed";

    /// <summary>编码器不可用或编码出错。</summary>
    public const string EncodeFailed = "encodeFailed";

    /// <summary>SessionStart 指定的尺寸与桌面不符。</summary>
    public const string SizeMismatch = "sizeMismatch";

    /// <summary>服务发来的字节流不符合管道协议。</summary>
    public const string ProtocolError = "protocolError";

    /// <summary>输入批次不是约定的信封。</summary>
    public const string InputRejected = "inputRejected";

    /// <summary>助手被宿主取消。</summary>
    public const string Shutdown = "shutdown";

    /// <summary>未预期的失败。</summary>
    public const string HelperFailed = "helperFailed";
}

/// <summary>助手上行、由服务原样转给查看端控制流的控制消息类型(管道上的扁平形状,T7 §5)。</summary>
public static class HelperUplinkMessageTypes
{
    /// <summary>输入回执:<c>{"type":"InputAck","seq":…,"tick":…}</c>,原样带回批次的 seq / tick(查看端据此测输入响应 RTT,M2-G)。
    /// 类型名常量落在 Core(M2-T9:与查看端 <c>InputAckMessage</c> 共用同一处),两端的线上形状不会漂移。</summary>
    public const string InputAck = Qingniao.Core.Input.InputAckMessage.MessageType;
}

/// <summary>一次会话结束的完整记录:结束方式、要报告的原因、对端给出的原因、诊断细节与底层异常。</summary>
internal sealed record HelperSessionEndSignal(HelperSessionEnd Kind, string? Reason, string? PeerReason, string Detail, Exception? Exception);

/// <summary>会话结束信号:三条路径(上行循环、下行泵、取消回调)里任何一条发现会话无法继续时置位,先到者胜出。</summary>
internal sealed class HelperEndSignal
{
    private HelperSessionEndSignal? _value;

    public bool IsSet => Volatile.Read(ref _value) is not null;

    public HelperSessionEndSignal Value => Volatile.Read(ref _value)
        ?? throw new InvalidOperationException("会话尚未结束。");

    public bool TrySet(HelperSessionEndSignal signal) => Interlocked.CompareExchange(ref _value, signal, null) is null;
}