using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;
using Qingniao.ViewerCore.Directory;

namespace Qingniao.ViewerCore;

/// <summary>
/// 一条连接路径的种类(M3A-T9 连接策略引擎):LAN 直连的 IPv4 / IPv6 与 overlay(Yggdrasil mesh)兜底。
/// 顺序约定:LAN(v4 先于 v6)→ overlay——直连优先,mesh 只作兜底;成功即如实报出实际所用的路径。
/// </summary>
public enum ConnectPathKind
{
    /// <summary>被控端 LAN 直连端点(IPv4)。</summary>
    LanV4,

    /// <summary>被控端 LAN 直连端点(IPv6)。</summary>
    LanV6,

    /// <summary>overlay(Yggdrasil)地址的兜底路径。</summary>
    Overlay,
}

/// <summary>一条候选拨号端点:目录给出的地址 + 路径种类(顺序与过滤见 <see cref="ConnectPlanner.PlanCandidates"/>)。</summary>
/// <param name="EndPoint">本候选的 QUIC 端点(地址 + 被控端会话端口)。</param>
/// <param name="Path">该端点所属的连接路径种类。</param>
public sealed record EndpointCandidate(IPEndPoint EndPoint, ConnectPathKind Path);

/// <summary>一次候选拨号的失败记录(<see cref="PlanOutcome.Unreachable"/> 的逐候选结果列表)。</summary>
/// <param name="EndPoint">本候选的端点。</param>
/// <param name="Path">本候选的路径种类。</param>
/// <param name="Error">失败原因原样(超时 / 网络 / 协议 / 预算截断的取消),不吞不换。</param>
/// <param name="Elapsed">本候选从发起到失败的耗时。</param>
public sealed record CandidateAttempt(IPEndPoint EndPoint, ConnectPathKind Path, Exception Error, TimeSpan Elapsed);

/// <summary>
/// 每候选拨号缝(<see cref="ConnectPlanner"/> 的注入点):对单一候选做「时限内有界重试 + 握手确立会话」,
/// 成功交出<b>已连接</b>的查看客户端(R2①:会话随拨号交付,调用方直接复用——禁止试连后丢弃再重拨,
/// 重拨会对端重复审批),失败按原语义抛出(超时 <see cref="TimeoutException"/> / 身份拒 /
/// <see cref="NoiseFingerprintMismatchException"/> / 协议错误 / 调用方取消)。
/// 生产实现见 <see cref="ViewConnection.DialAsync"/>;测试以脚本假件注入。
/// </summary>
/// <param name="candidate">本候选(端点 + 路径种类)。</param>
/// <param name="identity">本机节点身份。</param>
/// <param name="initiator">发起方校验模式(精确钉扎 / 免预置回调,恰给其一;T8)。</param>
/// <param name="attemptBudget">本候选的时限(规划器按候选均分总预算、下限 3s)。</param>
/// <param name="cancellationToken">调用方取消与总预算共用的令牌。</param>
public delegate Task<ViewClient> CandidateDialAsync(
    EndpointCandidate candidate,
    NodeIdentity identity,
    NoiseInitiatorOptions initiator,
    TimeSpan attemptBudget,
    CancellationToken cancellationToken);

/// <summary>
/// 拨号成功的完整结果:实际所用端点与路径(如实报告)、握手实测的对端指纹、总耗时,
/// 以及<b>已确立的会话句柄</b>(R2①)——<see cref="Client"/>,已连接的查看客户端,调用方直接接管
/// (挂事件、送输入、跑接收循环),不再重拨。
/// </summary>
/// <param name="Used">实际连上的候选端点。</param>
/// <param name="Path">实际所用的连接路径种类。</param>
/// <param name="ActualFingerprint">握手实测的对端指纹(16 位小写十六进制;经发起方校验为准入)。</param>
/// <param name="Elapsed">从拨号开始到会话确立的总耗时(全部候选计在内)。</param>
/// <param name="Client">已确立会话的查看客户端(R2①:直接交付调用方复用,规划器不释放它)。</param>
[SupportedOSPlatform("windows")]
public sealed record DialResult(
    IPEndPoint Used,
    ConnectPathKind Path,
    string ActualFingerprint,
    TimeSpan Elapsed,
    ViewClient Client);

/// <summary>
/// 一次连接规划的结局:成功即 <see cref="PlanOutcome.Reached"/>(携带 <see cref="DialResult"/>),
/// 失败按诚实分类返回——无虚假成功,也不以异常承载预期失败:
/// <list type="bullet">
/// <item><see cref="PlanOutcome.Unreachable"/>:全部候选(或预算内可试的候选)都未连上,携带逐候选结果;</item>
/// <item><see cref="PlanOutcome.VerifyFailed"/>:对端实测指纹未通过本端校验回调(T8)——安全失败,立即中断不漂移;</item>
/// <item><see cref="PlanOutcome.IdentityRejected"/>:本机身份被对端拒绝——安全失败,立即中断不漂移;</item>
/// <item><see cref="PlanOutcome.Cancelled"/>:调用方取消(与失败区分开)。</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public abstract record PlanOutcome
{
    /// <summary>连接确立:会话与路径元数据随 <see cref="Dial"/> 交付调用方(R2①)。</summary>
    /// <param name="Dial">成功结果(端点 / 路径 / 实测指纹 / 耗时 / 已确立的会话句柄)。</param>
    public sealed record Reached(DialResult Dial) : PlanOutcome;

    /// <summary>未能连上:逐候选结果列表(含每候选的失败原因与耗时);候选缺失(无可连端点)时为空列表。</summary>
    /// <param name="Attempts">已试候选的失败记录(按试连顺序)。</param>
    public sealed record Unreachable(IReadOnlyList<CandidateAttempt> Attempts) : PlanOutcome;

    /// <summary>对端实测指纹未通过本端校验回调(T8 免预置模式)。安全失败:不重试、不换候选。</summary>
    /// <param name="Error">握手层抛出的失配异常(携带实测指纹,供 GUI 呈现)。</param>
    public sealed record VerifyFailed(NoiseFingerprintMismatchException Error) : PlanOutcome;

    /// <summary>本机身份被对端拒绝(不在其信任列表)。安全失败:不重试、不换候选。</summary>
    /// <param name="Fingerprint">被拒时对端认出的本机指纹(16 位小写十六进制)。</param>
    public sealed record IdentityRejected(string Fingerprint) : PlanOutcome;

    /// <summary>调用方取消:规划器收手,不留半成品(拨号缝自释放其已建资源)。</summary>
    public sealed record Cancelled : PlanOutcome;
}

/// <summary>
/// 连接策略引擎(M3A-T9,查看端):按候选顺序(LAN 直连 v4 → v6 → overlay 兜底)逐候选拨号,
/// 总预算默认 15s、按候选均分且单候选下限 3s;每候选内部沿 <see cref="ViewConnection"/> 既有重试语义
/// (拨号缝注入,见 <see cref="CandidateDialAsync"/>)。身份拒 / 校验失败属安全失败:立即中断,绝不漂移到下一候选。
/// 会话交付(R2①):成功结局直接携带拨号确立的会话句柄,调用方复用,不再重拨。
/// 预算与人工确认不互扰(R2②):首连(无信任记录,预期触发对端 T6 审批)时总预算自动抬升到
/// 审批超时 + 裕量(见 <see cref="FirstConnectBudget"/>),等待对端人工审批不被网络预算截断;
/// 审批拒绝在拨号层面表现为身份拒(<see cref="PlanOutcome.IdentityRejected"/>,对端 Denied 后退避期间同样如实报出)。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ConnectPlanner
{
    /// <summary>默认总预算:与既有连接总时限同口径(<see cref="ViewerOptions.DefaultConnectTimeout"/>)。</summary>
    public static readonly TimeSpan DefaultTotalBudget = TimeSpan.FromSeconds(15);

    /// <summary>单候选预算下限:候选再多,每条路也给足一次真握手的时间(总预算由预算令牌硬帽兜底)。</summary>
    internal static readonly TimeSpan MinCandidateBudget = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 首连(R2②)的总预算抬升目标 = 对端审批提示超时(被控端 <c>SessionCoordinator.PromptTimeout</c>,60s)
    /// + 10s 裕量。ViewerCore 不引用 Service(依赖方向:Service → Core),60s 以常量落在这里;
    /// 两边任一改动须同步并记入台账。
    /// </summary>
    internal static readonly TimeSpan FirstConnectBudget = TimeSpan.FromSeconds(70);

    private readonly CandidateDialAsync _dial;

    /// <summary>以给定的每候选拨号缝构造(生产装配见 <see cref="ViewConnection.DialAsync"/>;测试注入假件)。</summary>
    public ConnectPlanner(CandidateDialAsync dial)
    {
        ArgumentNullException.ThrowIfNull(dial);
        _dial = dial;
    }

    /// <summary>
    /// 候选规划:目录 LAN 端点(v4 先于 v6,组内保持目录序)→ overlay 兜底。
    /// 会话端口未知(T4 缺键记 0)整条过滤;LAN 端点端口非正的跳过;overlay 缺键或非合法 IP 地址跳过
    /// (目录数据是外部输入,不可信)。候选可为空——那结局只会是诚实的 <see cref="PlanOutcome.Unreachable"/>(空列表)。
    /// </summary>
    public static IReadOnlyList<EndpointCandidate> PlanCandidates(DeviceEntry device)
    {
        ArgumentNullException.ThrowIfNull(device);
        List<EndpointCandidate> candidates = [];
        if (device.SessionPort > 0)
        {
            AddLan(device.LanEndpoints, AddressFamily.InterNetwork, ConnectPathKind.LanV4, candidates);
            AddLan(device.LanEndpoints, AddressFamily.InterNetworkV6, ConnectPathKind.LanV6, candidates);
            if (device.OverlayAddress is { } overlay && IPAddress.TryParse(overlay, out var address))
            {
                candidates.Add(new EndpointCandidate(new IPEndPoint(address, device.SessionPort), ConnectPathKind.Overlay));
            }
        }

        return candidates;

        static void AddLan(IReadOnlyList<IPEndPoint> endpoints, AddressFamily family, ConnectPathKind path, List<EndpointCandidate> target)
        {
            foreach (var endpoint in endpoints)
            {
                if (endpoint.AddressFamily == family && endpoint.Port > 0)
                {
                    target.Add(new EndpointCandidate(endpoint, path));
                }
            }
        }
    }

    /// <summary>
    /// 按候选顺序拨号,直到确立会话或诚实收场。参数与预算口径:
    /// <list type="bullet">
    /// <item><paramref name="verifyFingerprint"/>:对端实测指纹校验回调(T8 免预置模式,GUI/T11 依钉扎规则构造);
    /// null 时按目录指纹精确钉扎(<c>--headless</c> 命令行路径不走本方法,维持显式指纹不动)。</item>
    /// <item><paramref name="totalBudget"/>:总预算(默认 <see cref="DefaultTotalBudget"/>),按剩余候选均分、单候选下限
    /// <see cref="MinCandidateBudget"/>;预算到期不再发起新候选,结局 <see cref="PlanOutcome.Unreachable"/>,耗时不超过预算 + 单次拨号粒度。</item>
    /// <item><paramref name="firstConnection"/>:R2② 首连口径——无信任记录、预期触发对端审批时给 true,
    /// 总预算自动抬升到 <see cref="FirstConnectBudget"/>(取原值与抬升目标中较大者),人工确认不被网络预算截断。</item>
    /// </list>
    /// </summary>
    /// <param name="device">被控端目录条目(候选来源;指纹即缺省钉扎目标)。</param>
    /// <param name="identity">本机节点身份。</param>
    /// <param name="verifyFingerprint">实测指纹校验回调;null = 按目录指纹精确钉扎。</param>
    /// <param name="totalBudget">总预算。</param>
    /// <param name="cancellationToken">调用方取消令牌。</param>
    /// <param name="firstConnection">首连(预期触发对端 T6 审批)时为 true,总预算自动抬升(R2②)。</param>
    public async Task<PlanOutcome> DialAsync(
        DeviceEntry device,
        NodeIdentity identity,
        Func<string, bool>? verifyFingerprint,
        TimeSpan totalBudget,
        CancellationToken cancellationToken,
        bool firstConnection = false)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(totalBudget.Ticks);

        // R2②:首连抬升(只升不降);预算令牌 = 调用方取消 ∪ 总预算,拨号缝共享同一令牌
        var effectiveBudget = firstConnection && totalBudget < FirstConnectBudget
            ? FirstConnectBudget
            : totalBudget;
        var initiator = verifyFingerprint is null
            ? new NoiseInitiatorOptions(device.Fingerprint, null) // 精确钉扎:目录指纹即期望指纹
            : new NoiseInitiatorOptions(null, verifyFingerprint); // 免预置:裁决权在调用方的回调(T8)

        var attempts = new List<CandidateAttempt>();
        var watch = Stopwatch.StartNew();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(effectiveBudget);

        var candidates = PlanCandidates(device);
        for (var index = 0; index < candidates.Count; index++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new PlanOutcome.Cancelled();
            }

            if (budget.IsCancellationRequested || effectiveBudget - watch.Elapsed <= TimeSpan.Zero)
            {
                break; // 总预算耗尽:不再发起新候选,以已试结果如实收场
            }

            // 均分余量、下限 3s;总预算的硬帽由 budget 令牌兜底(下限可能让单候选超其份额,但不会超总帽)
            var remaining = candidates.Count - index;
            var share = TimeSpan.FromTicks((effectiveBudget - watch.Elapsed).Ticks / remaining);
            var attemptBudget = share < MinCandidateBudget ? MinCandidateBudget : share;
            var candidate = candidates[index];
            var attemptWatch = Stopwatch.StartNew();
            ViewClient client;
            try
            {
                client = await _dial(candidate, identity, initiator, attemptBudget, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new PlanOutcome.Cancelled();
            }
            catch (NoiseFingerprintMismatchException error)
            {
                return new PlanOutcome.VerifyFailed(error); // 安全失败:中断,不漂移到下一候选
            }
            catch (IdentityRejectedException error)
            {
                return new PlanOutcome.IdentityRejected(error.Fingerprint); // 安全失败:中断,不漂移
            }
            catch (Exception error)
            {
                // 网络 / 协议 / 预算截断:逐候选如实记录;预算已死就收场,否则换下一候选
                attempts.Add(new CandidateAttempt(candidate.EndPoint, candidate.Path, error, attemptWatch.Elapsed));
                if (budget.IsCancellationRequested)
                {
                    break;
                }

                continue;
            }

            // R2①:拨号缝交付的必须是已确立会话的客户端;实测指纹直接取自会话(握手为准入事实)。
            // 契约违背(缺指纹 / 未连接;终审 F4)时先安静释放已拨到的客户端再抛,不泄漏已确立的会话资源。
            ArgumentNullException.ThrowIfNull(client);
            if (client.RemoteFingerprint is not { } fingerprint || !client.IsConnected)
            {
                await DisposeClientQuietlyAsync(client).ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"候选 {candidate.EndPoint} 拨号确立但交付的客户端缺少对端指纹或未连接(拨号缝契约违背)。");
            }

            return new PlanOutcome.Reached(new DialResult(candidate.EndPoint, candidate.Path, fingerprint, watch.Elapsed, client));
        }

        return new PlanOutcome.Unreachable(attempts);
    }

    /// <summary>契约违背路径的收尾(终审 F4):安静释放已拨到的客户端,释放失败不掩盖契约违背的原异常。</summary>
    private static async Task DisposeClientQuietlyAsync(ViewClient client)
    {
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 安静收尾:目标状态(客户端已释放)一致即可
        }
    }
}
