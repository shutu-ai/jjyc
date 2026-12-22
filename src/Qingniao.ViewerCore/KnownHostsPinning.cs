namespace Qingniao.ViewerCore;

/// <summary>
/// 已知设备钉扎裁决出口(M3A-T8,审批修订 R3 规则表):GUI(T11)按出口决定动作——
/// <list type="bullet">
/// <item><see cref="Trusted"/>:名下已钉扎同指纹(声称核对通过或无声称)→ 直接连接,无 GUI 参与。</item>
/// <item><see cref="RejectClaimMismatch"/>:①握手实测指纹 ≠ mDNS TXT 声称指纹(声称存在时)→ 拒绝。
/// 声称指纹是未经认证的明文通告,与实测不符即主动干扰信号(连错设备 / 中间人),一律拒绝。</item>
/// <item><see cref="RejectIdentityChanged"/>:②该设备名已钉扎但指纹不同 → 拒绝;GUI 呈现
/// 「设备身份变化,需显式重新信任」(重新信任 = 用户显式确认后 <see cref="KnownHostsStore.Record"/> 覆盖)。</item>
/// <item><see cref="RequireExplicitConfirm"/>:③首连(名下无记录、指纹也未见)→ GUI <b>必须</b>显式确认
/// 对端身份(设备名 + 指纹核对)后方可 <see cref="KnownHostsStore.Record"/>;TXT 声称一致也不得自动信任
/// (TOFU 双锚点:被控端人工审批 T6 + 主控端显式确认 T11,mDNS 未经认证,仅作候选与核对信息)。</item>
/// <item><see cref="ConfirmRename"/>:④同指纹换名(设备改名)→ GUI 确认后
/// <see cref="KnownHostsStore.Rename"/> 自旧名迁起,不重复询问被控端。</item>
/// </list>
/// </summary>
public enum KnownHostsPinningOutcome
{
    /// <summary>名下已钉扎同指纹:直接连接(出口 0,日常重连路径,无 GUI 参与)。</summary>
    Trusted = 0,

    /// <summary>①声称指纹与实测不符:拒绝(存在声称时优先裁决,含声称无法解析的 fail-closed 形)。</summary>
    RejectClaimMismatch,

    /// <summary>②设备名已钉扎但指纹不同:拒绝,需显式重新信任。</summary>
    RejectIdentityChanged,

    /// <summary>③首连:必须经 GUI 显式确认身份后才能 Record(声称不作信任依据)。</summary>
    RequireExplicitConfirm,

    /// <summary>④同指纹换名:GUI 确认后 Rename 迁移。</summary>
    ConfirmRename,
}

/// <summary>
/// 钉扎裁决的 known-hosts 查询输入(<see cref="KnownHostsStore.Lookup"/> 产出):名下钉扎事实与
/// 实测指纹的既有挂名,纯数据、无锁无 I/O,规则表可不经 GUI 与文件直接测试。
/// </summary>
/// <param name="HasNameRecord">该设备名下是否已有钉扎记录。</param>
/// <param name="PinnedFingerprint">名下已钉扎的指纹(无记录为 null)。</param>
/// <param name="KnownNameForFingerprint">实测指纹当前挂着的设备名(首见名;无则 null。仅
/// <see cref="HasNameRecord"/> 为 false 时被裁决消费——此时它必然 ≠ 当前设备名,即 ④ 的迁出旧名)。</param>
public readonly record struct KnownHostsLookup(
    bool HasNameRecord,
    string? PinnedFingerprint,
    string? KnownNameForFingerprint);

/// <summary>
/// 钉扎规则表(M3A-T8,审批修订 R3):<b>纯函数</b>——输入 = (known-hosts 查询结果, mDNS TXT 声称指纹或 null,
/// 握手实测指纹) → <see cref="KnownHostsPinningOutcome"/>,表驱动、不经 GUI 与文件即可测试。
/// <para>裁决次序即安全优先级:①声称不符最先(声称被篡改是主动干扰信号,压过一切既有信任形态);
/// 其后②名下钉扎不同指纹(身份变化);名下钉扎同指纹即 <see cref="KnownHostsPinningOutcome.Trusted"/>;
/// 名下无记录再看指纹——已挂在别的名下是 ④(换名迁移),否则 ③(首连显式确认)。
/// 声称指纹来自未经认证的 mDNS TXT:格式无法解析视同与实测不符(①,fail-closed);格式合法时按十六进制
/// 大小写不敏感归一比较。</para>
/// </summary>
public static class KnownHostsPinning
{
    /// <summary>按规则表裁决本次连接的钉扎出口。</summary>
    /// <param name="lookup">known-hosts 查询结果(名下钉扎事实 + 实测指纹既有挂名)。</param>
    /// <param name="claimedFingerprint">mDNS TXT 声称的指纹;无声称键为 null(①跳过)。</param>
    /// <param name="measuredFingerprint">握手实测指纹(已验签为真;16 个十六进制字符)。</param>
    /// <exception cref="ArgumentException">实测指纹格式非法(来自本端已验签握手,非法即本端缺陷,入参即拒)。</exception>
    public static KnownHostsPinningOutcome Evaluate(
        KnownHostsLookup lookup,
        string? claimedFingerprint,
        string measuredFingerprint)
    {
        var measured = KnownHostsStore.NormalizeFingerprint(measuredFingerprint);

        // ①声称不符(声称存在时):TXT 声称未经认证,与实测不符(含声称本身无法解析)即主动干扰信号
        if (claimedFingerprint is { } claimed && !ClaimMatches(claimed, measured))
            return KnownHostsPinningOutcome.RejectClaimMismatch;

        // ②名下钉扎不同指纹 / 名下钉扎同指纹(直连)
        if (lookup.HasNameRecord)
        {
            return lookup.PinnedFingerprint == measured
                ? KnownHostsPinningOutcome.Trusted
                : KnownHostsPinningOutcome.RejectIdentityChanged;
        }

        // 名下无记录:同指纹已挂在别的名下 → ④换名迁移;否则 ③首连显式确认(声称一致也不自动信任)
        return lookup.KnownNameForFingerprint is not null
            ? KnownHostsPinningOutcome.ConfirmRename
            : KnownHostsPinningOutcome.RequireExplicitConfirm;
    }

    /// <summary>声称指纹与实测一致与否:格式合法按十六进制大小写不敏感(归一小写)比较;无法解析即不符。</summary>
    private static bool ClaimMatches(string claimed, string measured)
    {
        var trimmed = claimed.Trim();
        return trimmed.Length == 16
            && trimmed.All(Uri.IsHexDigit)
            && string.Equals(trimmed, measured, StringComparison.OrdinalIgnoreCase);
    }
}
