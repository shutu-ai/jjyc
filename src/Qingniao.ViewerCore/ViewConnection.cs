using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;
using Qingniao.Core.Logging;

namespace Qingniao.ViewerCore;

/// <summary>
/// 查看端的连接(M2-T10):在总时限内对 <see cref="ViewClient.ConnectAsync"/> 做<b>有界重试</b>。
/// <list type="bullet">
/// <item><b>为什么重试</b>:被控端的启动横幅在 yggdrasil admin 就绪时就打印,而 TUN 接口(overlay 地址的路由)可能还在创建;
/// 紧接着连它的 overlay 地址会「网络不可达」。界面与无窗运行共用这一段。</item>
/// <item><b>哪些失败重试</b>:传输层还没连上(<see cref="QuicException"/> / <see cref="SocketException"/> / <see cref="TimeoutException"/>,
/// 以及单次尝试超时)。<b>不重试</b>:身份被拒(<c>IdentityRejectedException</c>)、握手协议错误(<c>NoiseProtocolException</c>)、
/// 参数错误——这些是配置问题,重试无济于事,立即上抛。</item>
/// <item>每次尝试各有上限(ViewerOptions.ConnectAttemptTimeout);总时限到期把最后一次的异常装在 <see cref="TimeoutException"/> 里上抛。</item>
/// </list>
/// 调用方取消(<paramref name="cancellationToken"/>)原样以 <see cref="OperationCanceledException"/> 交出。
/// </summary>
[SupportedOSPlatform("windows")]
public static class ViewConnection
{
    /// <summary>用默认总时限与查看端组件日志连接。</summary>
    public static Task ConnectAsync(
        ViewClient client,
        EndPoint remote,
        NodeIdentity identity,
        string expectedRemoteFingerprint,
        CancellationToken cancellationToken) =>
        ConnectAsync(client, remote, identity, expectedRemoteFingerprint, Log.ForComponent(ViewClient.ComponentName), cancellationToken);

    /// <summary>用默认总时限连接,重试告警记到 <paramref name="log"/>(界面与无窗运行各自带日志)。</summary>
    public static Task ConnectAsync(
        ViewClient client,
        EndPoint remote,
        NodeIdentity identity,
        string expectedRemoteFingerprint,
        ILog log,
        CancellationToken cancellationToken) =>
        ConnectAsync(client, remote, identity, expectedRemoteFingerprint, ViewerOptions.DefaultConnectTimeout, ViewerOptions.DefaultConnectRetryDelay, log, cancellationToken);

    /// <summary>开头这几次失败逐条记日志。</summary>
    private const int RetriesLoggedEveryTime = 3;

    /// <summary>其后的重试每几次记一条。</summary>
    private const int RetryLogInterval = 4;

    internal static Task ConnectAsync(
        ViewClient client,
        EndPoint remote,
        NodeIdentity identity,
        string expectedRemoteFingerprint,
        TimeSpan connectTimeout,
        TimeSpan retryDelay,
        ILog log,
        CancellationToken cancellationToken) =>
        ConnectAsync(client, remote, identity, new NoiseInitiatorOptions(expectedRemoteFingerprint, null), connectTimeout, retryDelay, log, cancellationToken);

    /// <summary>
    /// 发起方校验模式形(M3A-T8/T9):<paramref name="initiator"/> 恰给其一(精确钉扎的期望指纹 / 免预置的校验回调),
    /// 交给 <see cref="ViewClient.ConnectAsync"/> 的选项重载。其余语义与指纹字符串形完全一致。
    /// </summary>
    internal static async Task ConnectAsync(
        ViewClient client,
        EndPoint remote,
        NodeIdentity identity,
        NoiseInitiatorOptions initiator,
        TimeSpan connectTimeout,
        TimeSpan retryDelay,
        ILog log,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(connectTimeout.Ticks);
        ArgumentOutOfRangeException.ThrowIfLessThan(retryDelay, TimeSpan.Zero);

        var watch = Stopwatch.StartNew();
        var attemptNumber = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            attemptNumber++;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(ViewerOptions.ConnectAttemptTimeout);
            try
            {
                await client.ConnectAsync(remote, identity, initiator, attempt.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (IsRetryable(exception, attempt.IsCancellationRequested, cancellationToken.IsCancellationRequested))
            {
                if (watch.Elapsed + retryDelay >= connectTimeout)
                {
                    throw new TimeoutException(
                        $"连接 {remote} 在 {connectTimeout.TotalSeconds:0.#} 秒内未成功(最后一次:{exception.GetType().Name}:{exception.Message})。",
                        exception);
                }

                // 头几次逐条记,之后每几次记一条:重试期不让日志刷屏,又不至于无声
                if (attemptNumber <= RetriesLoggedEveryTime || attemptNumber % RetryLogInterval == 0)
                {
                    log.Warn(
                        $"连接 {remote} 未成功({exception.GetType().Name}:{exception.Message}),{retryDelay.TotalMilliseconds:0} ms 后重试" +
                        $"(第 {attemptNumber} 次,已用 {watch.Elapsed.TotalSeconds:0.0} 秒 / 上限 {connectTimeout.TotalSeconds:0.#} 秒)");
                }

                await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 候选拨号(M3A-T9,连接策略引擎的每候选拨号缝,见 <see cref="ConnectPlanner"/>):新建查看客户端,
    /// 以 <paramref name="attemptBudget"/> 为时限沿既有有界重试语义连接单一候选端点;成功交出<b>已确立会话</b>的
    /// 客户端(R2①:调用方直接复用,不重拨——重拨会对端重复审批);失败不留半成品(已建的客户端一并释放),
    /// 失败按既有语义原样上抛(超时 <see cref="TimeoutException"/> / 身份被拒 / 校验失败 / 协议错误 / 调用方取消)。
    /// </summary>
    /// <param name="createClient">查看客户端工厂(每候选新建:一个客户端只承载一次会话;GUI/T11 在此挂上呈现器窗口句柄)。</param>
    /// <param name="candidate">本候选(端点 + 路径种类)。</param>
    /// <param name="identity">本机节点身份。</param>
    /// <param name="initiator">发起方校验模式(精确钉扎 / 免预置回调,恰给其一;T8)。</param>
    /// <param name="attemptBudget">本候选的时限(规划器按候选均分总预算、下限 3s)。</param>
    /// <param name="log">日志;null 时用查看端组件日志。</param>
    /// <param name="cancellationToken">取消令牌(调用方取消与规划器总预算共用)。</param>
    public static Task<ViewClient> DialAsync(
        Func<ViewClient> createClient,
        EndpointCandidate candidate,
        NodeIdentity identity,
        NoiseInitiatorOptions initiator,
        TimeSpan attemptBudget,
        ILog? log = null,
        CancellationToken cancellationToken = default) =>
        DialAsync(createClient, candidate, identity, initiator, attemptBudget, ViewerOptions.DefaultConnectRetryDelay, log, cancellationToken);

    /// <summary><see cref="DialAsync(Func{ViewClient}, EndpointCandidate, NodeIdentity, NoiseInitiatorOptions, TimeSpan, ILog?, CancellationToken)"/> 的内部形:重试间隔可替(测试取零,不靠睡眠)。</summary>
    internal static async Task<ViewClient> DialAsync(
        Func<ViewClient> createClient,
        EndpointCandidate candidate,
        NodeIdentity identity,
        NoiseInitiatorOptions initiator,
        TimeSpan attemptBudget,
        TimeSpan retryDelay,
        ILog? log,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(createClient);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(initiator);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(attemptBudget.Ticks);
        ArgumentOutOfRangeException.ThrowIfLessThan(retryDelay, TimeSpan.Zero);

        var client = createClient();
        try
        {
            await ConnectAsync(
                client,
                candidate.EndPoint,
                identity,
                initiator,
                attemptBudget,
                retryDelay,
                log ?? Log.ForComponent(ViewClient.ComponentName),
                cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false); // 失败不留半成品(与 ViewerSession 同纪律)
            throw;
        }
    }

    private static bool IsRetryable(Exception exception, bool attemptTimedOut, bool callerCancelled) =>
        exception switch
        {
            OperationCanceledException => attemptTimedOut && !callerCancelled, // 单次尝试超时;调用方取消不在此处理
            QuicException or SocketException or TimeoutException => true, // 还没连上:也许对端 / 路由尚未就绪
            _ => false, // 身份被拒、握手协议错误、参数错误:配置问题,重试无济于事
        };
}
