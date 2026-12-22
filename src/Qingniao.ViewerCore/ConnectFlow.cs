using System.Runtime.Versioning;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;
using Qingniao.Core.Logging;
using Qingniao.ViewerCore.Directory;

namespace Qingniao.ViewerCore;

/// <summary>
/// 连接流程对话框出口(M3A-T11):GUI 以异步委托注入三种确认(实现里弹窗,流程内<b>绝不</b>在握手校验回调里阻塞——
/// 校验回调只做纯规则表裁决,确认交互一律发生在握手失败之后)。全部返回 true = 确认,false = 拒绝(中止,不落盘)。
/// </summary>
/// <param name="ConfirmFirstConnectAsync">③ 首连:确认对端身份(设备名 + 完整指纹核对)后方可 <c>Record</c>。指纹恒为握手实测。</param>
/// <param name="ConfirmRenameAsync">④ 同指纹换名:确认后 <c>Rename</c> 自旧名迁起。指纹恒为握手实测。</param>
/// <param name="ConfirmIdentityChangedAsync">② 身份变化:确认这是同一台设备(重装 / 换密钥)后方可 Record 覆盖重信。
/// <paramref name="fingerprint"/> 可能是握手实测(连接已发生,<paramref name="isMeasured"/>=true)或仅为目录声称
/// (拨号前阻断,<paramref name="isMeasured"/>=false)——GUI 须按 <paramref name="isMeasured"/> 如实措辞:
/// 声称指纹未经认证(T8 威胁模型),不得以「实测」之名邀用户放松。</param>
public sealed record ConnectFlowDialogs
{
    public required Func<string, string, Task<bool>> ConfirmFirstConnectAsync { get; init; }

    public required Func<string, string, string, Task<bool>> ConfirmRenameAsync { get; init; }

    public required Func<string, string, string, bool, Task<bool>> ConfirmIdentityChangedAsync { get; init; }
}

/// <summary>连接流程的结局:成功即 <see cref="Reached"/>(携带规划器交付的已确立会话);失败按诚实分类携带人读文案。</summary>
public abstract record ConnectFlowResult
{
    /// <summary>连接确立:<see cref="Dial"/> 须原样上交会话句柄复用(R2①:绝不重拨),<see cref="PathDisplay"/> 供状态条与列表展示。</summary>
    public sealed record Reached(DialResult Dial, string PathDisplay) : ConnectFlowResult;

    /// <summary>连接失败:<see cref="Kind"/> 为诚实分类,<see cref="Message"/> 为可直接呈现的文案。</summary>
    public sealed record Failed(ConnectFailureKind Kind, string Message) : ConnectFlowResult;

    /// <summary>调用方取消。</summary>
    public sealed record Cancelled : ConnectFlowResult;
}

/// <summary>
/// 一键连接的流程编排(M3A-T11):目录条目 → 钉扎校验(T8 规则表,四 GUI 出口)→ <see cref="ConnectPlanner.DialAsync"/>
/// → 首连 / 换名 / 重信确认(确认后 <see cref="KnownHostsStore.Record"/>/<see cref="KnownHostsStore.Rename"/> 再重连)
/// → 交付已确立会话。失败按 <see cref="PlanOutcome"/> 诚实分类。GUI 无关(对话框经委托注入),可无窗测试。
/// <para><b>校验回调纪律</b>:交给握手的回调只做纯规则表裁决(T8),任何用户交互都不得发生在回调里——
/// 回调返回 false 即握手中断,流程随后以 <see cref="PlanOutcome.VerifyFailed"/>(携带实测指纹)驱动确认对话框。</para>
/// <para><b>钉扎校验的两个时点</b>:拨号前以目录声称指纹(权威即 mDNS TXT,未经认证)预裁决——
/// ② 身份变化在拨号之前即阻断(测试 (d) 的显式重新信任入口);③ 首连与 ④ 换名需要握手实测指纹,
/// 以校验回调模式拨号、在 VerifyFailed 处确认。①声称与实测不符在两处都表现为硬失败,不给重信入口。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ConnectFlow
{
    /// <summary>确认-重连轮次上限:每次确认后的重连都应放行,达上限说明状态在流程期间被外部反复改写,如实收场。</summary>
    private const int MaxConfirmRounds = 4;

    private readonly ConnectPlanner _planner;

    private readonly KnownHostsStore? _knownHosts;

    private readonly ConnectFlowDialogs _dialogs;

    private readonly ILog _log;

    private readonly TimeSpan _totalBudget;

    /// <summary>连接过程的进展提示(Connecting 文案:候选路径、确认后的重连);在流程的执行线程上引发。</summary>
    public event Action<string>? Progress;

    public ConnectFlow(
        ConnectPlanner planner,
        KnownHostsStore? knownHosts,
        ConnectFlowDialogs dialogs,
        ILog? log = null,
        TimeSpan? totalBudget = null)
    {
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(dialogs);
        _planner = planner;
        _knownHosts = knownHosts;
        _dialogs = dialogs;
        _log = log ?? Log.ForComponent("viewer.connect-flow");
        _totalBudget = totalBudget ?? ViewerOptions.DefaultConnectTimeout;
    }

    /// <summary>
    /// 按目录条目发起一次连接。known-hosts 不可用时 fail-closed(一次拨号都不发生);成功交付
    /// <see cref="ConnectFlowResult.Reached"/>(调用方接管 <see cref="DialResult.Client"/>,不重拨)。
    /// </summary>
    public async Task<ConnectFlowResult> ConnectAsync(
        DeviceEntry device,
        NodeIdentity identity,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(identity);
        try
        {
            if (_knownHosts is null)
            {
                return Failed(
                    ConnectFailureKind.TrustStoreUnavailable,
                    $"未能连接 {device.Name}:已知设备文件不可用,已按 fail-closed 禁连(请修复 known-hosts.json 后重试)。");
            }

            // 拨号前预裁决:目录声称指纹即 TXT 声称(目录条目以它为主键,T3/T4 保证存在)
            var claimed = device.Fingerprint;
            return KnownHostsPinning.Evaluate(_knownHosts.Lookup(device.Name, claimed), claimed, claimed) switch
            {
                // 日常重连(名下钉扎同指纹):精确钉扎直连,无 GUI 参与
                KnownHostsPinningOutcome.Trusted =>
                    await DialAsync(device, identity, verifyFingerprint: null, firstConnection: false, cancellationToken).ConfigureAwait(false),

                // ② 身份变化:拨号之前即阻断 + 显式重新信任入口(纯目录事实即可裁决,无需握手)
                KnownHostsPinningOutcome.RejectIdentityChanged =>
                    await RetrustAsync(device, identity, claimed, cancellationToken).ConfigureAwait(false),

                // ① 声称与实测不符:预裁决以声称指纹对自身裁决,恒不触发;若触发即本端状态异常,显式硬失败不拨号
                KnownHostsPinningOutcome.RejectClaimMismatch => Failed(
                    ConnectFailureKind.VerifyFailed,
                    $"未能连接 {device.Name}:目录声称指纹与钉扎裁决不一致,已拒绝连接(请勿信任,谨防冒充)。"),

                // ③ 首连 / ④ 换名:需要握手实测指纹才能定夺,校验回调模式拨号,VerifyFailed 处确认
                _ =>
                    await DialAsync(device, identity, VerifierCallback(device), firstConnection: true, cancellationToken).ConfigureAwait(false),
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Error($"连接 {device.Name} 出现本端错误。", exception);
            return Failed(ConnectFailureKind.InternalError, $"连接失败:{device.Name}(本端错误:{exception.Message})");
        }
    }

    // ------------------------------------------------------------ 拨号与结局分类

    private async Task<ConnectFlowResult> DialAsync(
        DeviceEntry device,
        NodeIdentity identity,
        Func<string, bool>? verifyFingerprint,
        bool firstConnection,
        CancellationToken cancellationToken)
    {
        var candidates = ConnectPlanner.PlanCandidates(device);
        Progress?.Invoke($"正在连接 {device.Name}:{ConnectPaths.DescribePlan(candidates)}");

        var outcome = await _planner
            .DialAsync(device, identity, verifyFingerprint, _totalBudget, cancellationToken, firstConnection)
            .ConfigureAwait(false);
        return outcome switch
        {
            PlanOutcome.Reached reached => new ConnectFlowResult.Reached(reached.Dial, ConnectPaths.Describe(reached.Dial)),
            PlanOutcome.VerifyFailed verifyFailed => await ResolveVerifyFailedAsync(device, identity, verifyFailed.Error, cancellationToken).ConfigureAwait(false),
            PlanOutcome.IdentityRejected rejected => Failed(
                ConnectFailureKind.Rejected,
                $"连接被拒:{device.Name} 未信任本机(对方可能已拒绝或撤销信任;本机指纹 {rejected.Fingerprint})。"),
            PlanOutcome.Unreachable unreachable => Failed(ConnectFailure.DescribeUnreachable(device.Name, unreachable.Attempts)),
            PlanOutcome.Cancelled => new ConnectFlowResult.Cancelled(),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "未知的连接规划结局"),
        };
    }

    /// <summary>
    /// 握手实测指纹未过校验回调:按 T8 规则表以<b>实测指纹</b>重新裁决,驱动对应的确认出口。
    /// 确认后落盘(Record / Rename)并以校验回调模式重连;拒绝则中止且不落盘。声称与实测不符是硬失败。
    /// </summary>
    private async Task<ConnectFlowResult> ResolveVerifyFailedAsync(
        DeviceEntry device,
        NodeIdentity identity,
        NoiseFingerprintMismatchException error,
        CancellationToken cancellationToken)
    {
        var measured = error.Fingerprint;
        for (var round = 0; round < MaxConfirmRounds; round++)
        {
            var lookup = _knownHosts!.Lookup(device.Name, measured);
            switch (KnownHostsPinning.Evaluate(lookup, device.Fingerprint, measured))
            {
                case KnownHostsPinningOutcome.RequireExplicitConfirm:
                    if (!await _dialogs.ConfirmFirstConnectAsync(device.Name, measured).ConfigureAwait(false))
                    {
                        return Aborted("已取消:未建立连接,未保存任何信任记录。");
                    }

                    if (!TryRecord(device.Name, measured, out var recordFailure))
                    {
                        return recordFailure;
                    }

                    break;

                case KnownHostsPinningOutcome.ConfirmRename:
                    var oldName = lookup.KnownNameForFingerprint
                        ?? throw new InvalidOperationException("规则表裁决 ConfirmRename 却缺少既有挂名(规则表契约违背)。");
                    if (!await _dialogs.ConfirmRenameAsync(oldName, device.Name, measured).ConfigureAwait(false))
                    {
                        return Aborted("已取消:未建立连接,信任记录未更改。");
                    }

                    if (!TryRename(oldName, device.Name, out var renameFailure))
                    {
                        return renameFailure;
                    }

                    break;

                case KnownHostsPinningOutcome.RejectIdentityChanged:
                    // 实测 ≠ 名下钉扎:对话框期间外部改写了钉扎,或预裁决后被并发变更——同样给显式重信出口
                    if (!await _dialogs.ConfirmIdentityChangedAsync(device.Name, lookup.PinnedFingerprint!, measured, true).ConfigureAwait(false))
                    {
                        return Aborted("已取消:未建立连接,原信任记录保持不变。");
                    }

                    if (!TryRecord(device.Name, measured, out var retrustFailure))
                    {
                        return retrustFailure;
                    }

                    break;

                case KnownHostsPinningOutcome.Trusted:
                    // 校验已放行(确认期间钉扎被外部写入等):按钉扎精确重连
                    return await DialAsync(device, identity, verifyFingerprint: null, firstConnection: false, cancellationToken).ConfigureAwait(false);

                default: // ① 声称与实测不符(含声称无法解析):主动干扰信号,不给确认 / 重信入口
                    return Failed(
                        ConnectFailureKind.VerifyFailed,
                        $"身份校验失败:{device.Name} 通告的指纹与握手实测指纹不一致(通告 {device.Fingerprint} / 实测 {measured}),已中止连接。请勿信任,谨防冒充。");
            }

            Progress?.Invoke($"已信任 {device.Name}(指纹 {measured}),正在重连…");
            var reconnected = await DialAsync(device, identity, VerifierCallback(device), firstConnection: false, cancellationToken).ConfigureAwait(false);
            if (reconnected is not ConnectFlowResult.Failed { Kind: ConnectFailureKind.VerifyFailed })
            {
                return reconnected; // 重连成功 / 其它失败:照实交出
            }

            // 重连仍在同一处失败:回到循环顶再裁决(状态可能又被改写);达上限如实收场
        }

        return Failed(
            ConnectFailureKind.InternalError,
            $"连接中止:{device.Name} 的身份确认后仍未能确立(重试 {MaxConfirmRounds} 轮),已停止。");
    }

    /// <summary>② 显式重新信任(拨号前阻断路径):确认后 Record 覆盖钉扎,再以精确钉扎直连。
    /// 此时尚无握手,第二枚指纹是<b>目录声称</b>(未经认证)——对话框按 isMeasured=false 如实措辞,
    /// 连接时拨号缝的精确钉扎会再对实测指纹逐字核验(不一致即硬失败)。</summary>
    private async Task<ConnectFlowResult> RetrustAsync(
        DeviceEntry device,
        NodeIdentity identity,
        string claimedFingerprint,
        CancellationToken cancellationToken)
    {
        var pinned = _knownHosts!.Lookup(device.Name, claimedFingerprint).PinnedFingerprint
            ?? throw new InvalidOperationException("规则表裁决 RejectIdentityChanged 却缺少名下钉扎(规则表契约违背)。");
        if (!await _dialogs.ConfirmIdentityChangedAsync(device.Name, pinned, claimedFingerprint, false).ConfigureAwait(false))
        {
            return Aborted($"已取消:未连接 {device.Name},原信任记录保持不变。");
        }

        if (!TryRecord(device.Name, claimedFingerprint, out var failure))
        {
            return failure;
        }

        Progress?.Invoke($"已重新信任 {device.Name}(新指纹 {claimedFingerprint}),正在连接…");
        return await DialAsync(device, identity, verifyFingerprint: null, firstConnection: false, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------ 落盘(fail-closed:写失败不得继续连接)

    private bool TryRecord(string deviceName, string fingerprint, out ConnectFlowResult failure)
    {
        try
        {
            _knownHosts!.Record(deviceName, fingerprint);
            failure = null!;
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Error($"保存信任记录失败:{deviceName} → {fingerprint}(fail-closed,中止连接)。", exception);
            failure = Failed(
                ConnectFailureKind.TrustStoreUnavailable,
                $"未能连接 {deviceName}:保存信任记录失败,已中止连接(fail-closed):{exception.Message}");
            return false;
        }
    }

    private bool TryRename(string oldName, string newName, out ConnectFlowResult failure)
    {
        try
        {
            _knownHosts!.Rename(oldName, newName);
            failure = null!;
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Error($"信任改名迁移失败:{oldName} → {newName}(fail-closed,中止连接)。", exception);
            failure = Failed(
                ConnectFailureKind.TrustStoreUnavailable,
                $"未能连接 {newName}:信任记录改名迁移失败,已中止连接(fail-closed):{exception.Message}");
            return false;
        }
    }

    /// <summary>交给握手的校验回调:纯规则表裁决(T8),不阻塞、不交互。</summary>
    private Func<string, bool> VerifierCallback(DeviceEntry device) => measured =>
        KnownHostsPinning.Evaluate(_knownHosts!.Lookup(device.Name, measured), device.Fingerprint, measured)
        == KnownHostsPinningOutcome.Trusted;

    private static ConnectFlowResult.Failed Failed(ConnectFailureKind kind, string message) => new(kind, message);

    private static ConnectFlowResult.Failed Failed((ConnectFailureKind Kind, string Message) classified) => new(classified.Kind, classified.Message);

    private static ConnectFlowResult.Failed Aborted(string message) => new(ConnectFailureKind.Aborted, message);
}
