using System.Diagnostics;
using System.Net.Quic;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Qingniao.Core.Input;
using Qingniao.Core.Logging;
using Qingniao.ViewerCore.Timing;

namespace Qingniao.ViewerCore;

/// <summary>
/// 无窗运行一次查看会话(M2-T10):连接被控端 → 接收 / 解码(不呈现:解出的帧计数后即释放)→ 按间隔发输入探测 →
/// 到时长收场,交出测得的结果。供 Live 端到端测试与命令行 <c>Qingniao.Viewer --headless</c> 复测使用;与 WPF 壳共用
/// <see cref="ViewClient"/> / <see cref="ViewConnection"/>,只少了窗口与呈现器。
/// <para><b>会话怎么结束</b>:跑满 <see cref="ViewerOptions.Duration"/> 属正常收场(<see cref="HeadlessResult.CompletedDuration"/>);
/// 被控端提前结束或解码 / 传输故障时立即返回,原因在 <see cref="HeadlessResult.SessionEndReason"/>。
/// 连接失败不在时限内恢复则抛出(<see cref="TimeoutException"/> / 身份被拒)。调用方取消——无论在连接阶段还是会话中途
/// (命令行复测的 Ctrl+C)——一律以 <see cref="OperationCanceledException"/> 交出、不返回结果:半截会话不是一次测量。</para>
/// <para><b>计量</b>(M2-G / M2-L):输入响应 RTT 与呈现段都在查看端时钟上求差,帧间隔只在发送端域内求差;只测得并记录,
/// 不设任何阈值。M2 的控制协议没有 ping / pong,「网络 RTT」一列没有载体。</para>
/// <para>返回前 <see cref="ViewClient"/> 已释放(查看端 <c>DisposeAsync</c> 即被控端察觉断开的时刻)。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public static class HeadlessViewRunner
{
    /// <summary>用生产装配(真实解码器、真实 QUIC 载体)运行一次无窗会话。</summary>
    /// <param name="options">会话参数。</param>
    /// <param name="cancellationToken">调用方取消。</param>
    public static async Task<HeadlessResult> RunAsync(ViewerOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return await RunAsync(options, static () => new ViewClient(), during: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 运行一次无窗会话,并在连上之后并发执行一段脚本(如端到端测试在会话期间注入输入)。
    /// 脚本随会话收场被取消;会话仍在时脚本抛出的异常使本次运行失败(会话先结束时脚本的异常只记日志)。
    /// 脚本提前正常返回不结束会话。
    /// </summary>
    internal static async Task<HeadlessResult> RunAsync(
        ViewerOptions options,
        Func<ViewClient, CancellationToken, Task>? during,
        CancellationToken cancellationToken) =>
        await RunAsync(options, static () => new ViewClient(), during, cancellationToken).ConfigureAwait(false);

    /// <summary>运行一次无窗会话(装配可替换:测试注入假件)。</summary>
    internal static async Task<HeadlessResult> RunAsync(
        ViewerOptions options,
        Func<ViewClient> factory,
        Func<ViewClient, CancellationToken, Task>? during,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(factory);
        options.Validate();
        var log = options.Log ?? Log.ForComponent(ViewClient.ComponentName);
        var client = factory();
        try
        {
            await ViewConnection.ConnectAsync(
                client, options.Remote, options.Identity, options.ExpectedRemoteFingerprint,
                options.ConnectTimeout, options.ConnectRetryDelay, log, cancellationToken).ConfigureAwait(false);
            return await RunSessionAsync(client, options, during, log, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<HeadlessResult> RunSessionAsync(
        ViewClient client,
        ViewerOptions options,
        Func<ViewClient, CancellationToken, Task>? during,
        ILog log,
        CancellationToken cancellationToken)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var connectedAt = Stopwatch.GetTimestamp();
        var run = client.RunAsync(session.Token);
        var duration = Task.Delay(options.Duration, session.Token);
        var script = WatchScriptAsync(during, client, session.Token);
        var probes = RunProbesAsync(client, options.InputProbeInterval, options.Duration, connectedAt, session.Token);

        var finished = await Task.WhenAny(run, duration, script).ConfigureAwait(false);
        session.Cancel(); // 时长已到 / 会话已结束 / 脚本出错 / 调用方取消:其余各路一律收场

        try
        {
            if (finished == script)
            {
                await script; // 会话仍在时脚本抛出的异常:原样上抛(脚本只可能因异常或被取消而先结束)
                throw new InvalidOperationException("输入脚本不应无异常地先行结束。");
            }

            await ObserveQuietlyAsync(script, log, "输入脚本");
            await ObserveQuietlyAsync(probes, log, "输入探测");
            await run.ConfigureAwait(false); // ViewClient 的契约:RunAsync 正常返回,原因经属性交出
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 调用方的取消(命令行复测的 Ctrl+C)经链接令牌先打断了脚本:按调用方的令牌交出,不归成「脚本出错」
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }

        // ViewClient 的 RunAsync 在取消时同样正常返回、原因记 Cancelled,与「时长跑满」分不开:
        // 按调用方的令牌复核——会话中途的取消原样上抛,不被当成一次跑满时长的测量(审查修复波 I-2)
        cancellationToken.ThrowIfCancellationRequested();

        var elapsed = Stopwatch.GetElapsedTime(connectedAt);
        var presented = client.FramesPresented;
        var result = new HeadlessResult(client.Rtt.Snapshot(), (int)Math.Min(presented, int.MaxValue), elapsed)
        {
            PresentSegment = client.PresentSegmentSnapshot(),
            FrameIntervals = client.Jitter.Snapshot(),
            SessionEndReason = client.SessionEndReason ?? ViewSessionEndReasons.ConnectionClosed,
        };

        log.Info(
            $"无窗会话收场({result.SessionEndReason}):{elapsed.TotalSeconds:0.00} s,呈现 {result.FramesPresented} 帧" +
            $"({result.FramesPerSecond:0.0} fps);输入响应 RTT P50 {result.Latency.P50Ms:0.00} / P95 {result.Latency.P95Ms:0.00} ms" +
            $"(样本 {result.Latency.Count});呈现段 P50 {result.PresentSegment.P50Ms:0.00} ms");
        return result;
    }

    /// <summary>
    /// 并发执行输入脚本:脚本抛出的异常使本任务失败;脚本正常返回(提前完成)不算结束条件——会话继续到时长。
    /// 没有脚本时本任务只在收场时被取消。
    /// </summary>
    private static async Task WatchScriptAsync(
        Func<ViewClient, CancellationToken, Task>? during,
        ViewClient client,
        CancellationToken cancellationToken)
    {
        if (during is not null)
        {
            await Task.Run(() => during(client, cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>按间隔发空批次探测(助手同样回执),直到时长用尽;会话收场后发不出去不是探测的失败。</summary>
    private static async Task RunProbesAsync(
        ViewClient client,
        TimeSpan? probeInterval,
        TimeSpan duration,
        long startedAt,
        CancellationToken cancellationToken)
    {
        if (probeInterval is not { } interval)
        {
            return;
        }

        try
        {
            while (Stopwatch.GetElapsedTime(startedAt) < duration)
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                await client.SendInputAsync(ReadOnlySpan<InputEvent>.Empty, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 收场
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or QuicException or IOException or SocketException)
        {
            // 会话已收场:探测无从发出,不是探测自身的失败(结束原因由结果交出)
        }
    }

    private static async Task ObserveQuietlyAsync(Task task, ILog log, string what)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 随会话收场被取消
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            log.Warn($"{what}随会话收场而失败:{exception.GetType().Name}:{exception.Message}");
        }
    }
}
