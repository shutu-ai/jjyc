using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Runtime.Versioning;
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

    internal static async Task ConnectAsync(
        ViewClient client,
        EndPoint remote,
        NodeIdentity identity,
        string expectedRemoteFingerprint,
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
                await client.ConnectAsync(remote, identity, expectedRemoteFingerprint, attempt.Token).ConfigureAwait(false);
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

    private static bool IsRetryable(Exception exception, bool attemptTimedOut, bool callerCancelled) =>
        exception switch
        {
            OperationCanceledException => attemptTimedOut && !callerCancelled, // 单次尝试超时;调用方取消不在此处理
            QuicException or SocketException or TimeoutException => true, // 还没连上:也许对端 / 路由尚未就绪
            _ => false, // 身份被拒、握手协议错误、参数错误:配置问题,重试无济于事
        };
}
