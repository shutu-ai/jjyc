namespace Qingniao.Core.Crypto;

/// <summary>
/// 发起方握手的对端校验模式(M3A-T8,免预置指纹连接的安全底座):两种模式<b>恰给其一</b>。
/// <list type="bullet">
/// <item><see cref="ExpectedFingerprint"/>(既有路径,精确钉扎):期望的响应方指纹,握手中逐字比对,
/// 不符即 <see cref="IdentityRejectedException"/>。</item>
/// <item><see cref="VerifyFingerprint"/>(免预置指纹):读毕第 2 条握手消息、对端静态密钥身份已验签为真后,
/// 以<b>实测指纹</b>(16 位小写十六进制)同步调用;返回 true 继续握手,返回 false = 握手失败并断链
/// (<see cref="NoiseFingerprintMismatchException"/>)。已知设备钉扎的裁决(R3 规则表)由调用方在回调内完成,
/// 本类型不持有 known-hosts 状态——发起方校验点只保证「被拒即断链、无半成品」。</item>
/// </list>
/// 回调在握手流程内、发出第 3 条消息之前被调用(自身静态密钥与身份不泄露给被拒对端),至多一次,
/// 须轻量;回调抛出的异常原样上抛,传输同样被关闭(无可用连接、无半成品会话,与响应方准入谓词同纪律)。
/// </summary>
/// <remarks>
/// 恰给其一在<b>构造时</b>校验;因 <c>with</c> 表达式逐属性复制、不经构造函数(可造出非法形态),
/// <see cref="NoiseHandshake.InitiatorAsync(System.IO.Stream, Qingniao.Core.Identity.NodeIdentity, NoiseInitiatorOptions, System.Threading.CancellationToken)"/>
/// 入口以 <see cref="ValidateExactlyOne"/> 复查同一规则(任何网络 I/O 之前)。
/// </remarks>
public sealed record NoiseInitiatorOptions
{
    /// <summary>构造发起方校验模式:恰给其一。</summary>
    /// <param name="expectedFingerprint">期望的响应方指纹(精确钉扎);回调模式下为 null。</param>
    /// <param name="verifyFingerprint">实测指纹校验回调(免预置指纹);精确钉扎模式下为 null。</param>
    /// <exception cref="ArgumentException">二者同时给出或都不给。</exception>
    public NoiseInitiatorOptions(string? expectedFingerprint, Func<string, bool>? verifyFingerprint)
    {
        ValidateExactlyOne(expectedFingerprint, verifyFingerprint);
        ExpectedFingerprint = expectedFingerprint;
        VerifyFingerprint = verifyFingerprint;
    }

    /// <summary>期望的响应方指纹(16 个十六进制字符,大小写不敏感);回调模式下为 null。</summary>
    public string? ExpectedFingerprint { get; init; }

    /// <summary>实测指纹校验回调;精确钉扎模式下为 null。</summary>
    public Func<string, bool>? VerifyFingerprint { get; init; }

    /// <summary>恰给其一的单一校验点(构造与握手入口共用)。</summary>
    /// <exception cref="ArgumentException">二者同时给出或都不给。</exception>
    internal static void ValidateExactlyOne(string? expectedFingerprint, Func<string, bool>? verifyFingerprint)
    {
        if ((expectedFingerprint is null) == (verifyFingerprint is null))
        {
            throw new ArgumentException(
                "发起方校验模式恰须给其一:ExpectedFingerprint(精确钉扎)或 VerifyFingerprint(免预置指纹回调),不得同时给出或都不给。");
        }
    }
}
