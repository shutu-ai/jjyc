using System.Net.Sockets;
using Qingniao.Core;
using Qingniao.LinkManager;
using Qingniao.Mesh;

namespace Qingniao.Service;

/// <summary>
/// mesh 子系统的运行状态(M3A-T5)。Starting 为构造后的初值:启动成功转 Active,yggdrasil 起不来转 Degraded,
/// 停止后一律落 Stopped。Degraded 是<b>可用的降级态</b>:LAN 直连、mDNS 发现与会话不受影响,
/// 仅 overlay(mesh)能力缺失,后台按退避重试 yggdrasil。
/// </summary>
public enum MeshState
{
    /// <summary>初始状态:启动尚未完成(成功 → Active;yggdrasil 起不来 → Degraded)。</summary>
    Starting,

    /// <summary>yggdrasil 就绪,overlay 可用(通告携带 ov 键)。</summary>
    Active,

    /// <summary>yggdrasil 起不来:LAN 直连、mDNS 发现与会话照常,后台退避重试中(通告省略 ov 键)。</summary>
    Degraded,

    /// <summary>已停止(幂等收尾完成;终态,不可复活)。</summary>
    Stopped,
}

/// <summary><see cref="MeshRuntime.StateChanged"/> 的事件参数:一次状态跃迁及其前因(与 T7 会话状态跃迁同款)。</summary>
/// <param name="Previous">跃迁前状态。</param>
/// <param name="Current">跃迁后状态(与随后读取的 <see cref="MeshRuntime.State"/> 一致)。</param>
/// <param name="Reason">进入 Degraded 的原因(ygg 错误尾迹,单行);其余跃迁为 null。</param>
public sealed record MeshStateChangedEventArgs(MeshState Previous, MeshState Current, string? Reason);

/// <summary>
/// Phase 1 守护进程组装核心:托管 yggdrasil、mDNS 通告与发现的启停,把两个发现源
/// (mDNS 通告、VPN 网段 TCP 扫描)的候选统一交给 <see cref="ILinkOrchestrator"/> 幂等注入。
/// </summary>
/// <remarks>
/// 依赖均为 R15 接口抽象,测试以假件注入;Program.cs 组装真实实现。
/// mDNS 红线(T12):Advertiser/Discovery 一旦 Stop 再 Start 会静默失效(库清空事件处理器),
/// 因此 <see cref="StartAsync"/> 只允许调用一次(重复调用抛 <see cref="InvalidOperationException"/>)。
/// PeerFound 在 mDNS 接收线程上同步回调,处理器不得阻塞/做网络 I/O —— 内部分发到后台任务处理。
/// M3A-T5:yggdrasil 是<b>可失败子系统</b>——其 StartAsync 失效不上抛,转 Degraded 并由本类的后台
/// 退避重试循环(复用 <see cref="RestartBackoff"/>;稳定 5 分钟归零语义沿 <see cref="YggdrasilHost"/>)
/// 继续拉起;成功即回 Active 并更新通告 ov。
/// 身份两级策略(R8 裁定,勿"修复"此处豁免):应用身份密钥损坏(<see cref="IdentityKeyException"/>)在
/// <b>初始启动</b>时 fail-closed 拒绝启动(无法认证,不可降级);ygg overlay 身份漂移(宿主按其
/// fail-closed 契约抛 <see cref="InvalidOperationException"/>)归入 Degraded——永不携错误身份 Active
/// (每次重试必再失败)、不通告 ov、漂移全文进 Reason/横幅,与宿主看门狗把启动后漂移按横幅+退避重试
/// 处理同口径;重试循环中 <see cref="IdentityKeyException"/> 按瞬态退避重试(服务已在运行,修复后自动恢复)。
/// </remarks>
public sealed class MeshRuntime
{
    /// <summary>稳定运行 ≥ 该时长后,重试退避序列归零(语义沿 YggdrasilHost)。</summary>
    private static readonly TimeSpan StabilityResetAfter = TimeSpan.FromMinutes(5);

    private readonly MeshConfig _config;
    private readonly string _ownNodeName;
    private readonly IYggdrasilHost _host;
    private readonly IMdnsAdvertiser _advertiser;
    private readonly IMdnsDiscovery _discovery;
    private readonly IVpnCidrScanner _scanner;
    private readonly ILinkOrchestrator _orchestrator;
    private readonly TimeProvider _time;
    private readonly RestartBackoff _backoff;

    /// <summary>状态锁:守卫 _state / _stopped / _started / _retryTask / _stabilityTimer 的全部读写。
    /// 事件在锁外发出(见 <see cref="Transition"/>),处理器不得同步调用 StopAsync/StartAsync(见事件契约)。</summary>
    private readonly object _stateGate = new();

    /// <summary>后台重试的生存期令牌:StopAsync 取消,令重试等待与在途 ygg 启动尽快退出。</summary>
    private readonly CancellationTokenSource _lifetimeCts = new();

    private MeshState _state = MeshState.Starting;
    private string? _degradedReason;
    private bool _started;
    private bool _stopped;
    private Task _retryTask = Task.CompletedTask;
    private ITimer? _stabilityTimer;
    private int _retryWaits;

    /// <summary>注入全部协作方;config 提供 VPN 网段与 Mesh 端口;ownNodeName 用于过滤本机自身回流(I1),与通告方一致(= Environment.MachineName)。
    /// time 供退避与稳定计时注入(测试用假时钟);缺省系统时钟。</summary>
    public MeshRuntime(
        MeshConfig config,
        string ownNodeName,
        IYggdrasilHost host,
        IMdnsAdvertiser advertiser,
        IMdnsDiscovery discovery,
        IVpnCidrScanner scanner,
        ILinkOrchestrator orchestrator,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownNodeName);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(advertiser);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(scanner);
        ArgumentNullException.ThrowIfNull(orchestrator);
        _config = config;
        _ownNodeName = ownNodeName;
        _host = host;
        _advertiser = advertiser;
        _discovery = discovery;
        _scanner = scanner;
        _orchestrator = orchestrator;
        _time = time ?? TimeProvider.System;
        _backoff = new RestartBackoff(_time);
    }

    /// <summary>mesh 子系统当前状态(构造后为 <see cref="MeshState.Starting"/>;跃迁经 <see cref="StateChanged"/> 通知)。</summary>
    public MeshState State
    {
        get { lock (_stateGate) return _state; }
    }

    /// <summary>
    /// 进入 <see cref="MeshState.Degraded"/> 的原因(ygg 错误尾迹,单行;与 <see cref="StateChanged"/> 事件携带的
    /// Reason 同源,跃迁发生时存档,M3A-T12 R17 status 命令按此如实上报)。仅 Degraded 态非 null:
    /// 跃入 Degraded 存入,跃出(含停止)清空——降级原因不残留到非降级态。
    /// </summary>
    public string? DegradedReason
    {
        get { lock (_stateGate) return _degradedReason; }
    }

    /// <summary>
    /// 重试循环已登记到注入时钟上的退避等待轮数(每轮退避挂起前自增,一次)。
    /// 供测试建立确定同步点:观察到 N 即第 N 轮退避已排程,推进假时钟必命中其计时器。
    /// </summary>
    internal int RetryWaitsForTesting => Volatile.Read(ref _retryWaits);

    /// <summary>
    /// mesh 状态跃迁事件。处理器契约:不得同步调用 <see cref="StopAsync"/>/<see cref="StartAsync"/>——
    /// Degraded→Active 的跃迁在后台重试任务上发出,处理器里同步停止会让该任务等待自身,造成死锁
    /// (与 PeerFound 的「不得阻塞」契约同款;组合根的处理器只打横幅)。
    /// </summary>
    public event EventHandler<MeshStateChangedEventArgs>? StateChanged;

    /// <summary>
    /// 启动宿主:先订阅 PeerFound(启动期间的发现不丢),再依次起 yggdrasil → mDNS 通告 → mDNS 发现。
    /// yggdrasil 起不来不上抛(T5):转 Degraded(mDNS 照常启动,LAN 直连与发现不受影响)并转入后台退避重试。
    /// 仅初始启动例外仍上抛:身份密钥损坏(P0-1,两级身份策略的 fail-closed 档)与调用方取消;
    /// overlay 身份漂移按两级策略归 Degraded(见 remarks R8 裁定)。只允许调用一次:mDNS 实例不可 Stop 后再 Start(见 remarks)。
    /// </summary>
    public async Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_stopped, this);
        if (_started)
        {
            throw new InvalidOperationException("MeshRuntime 已启动,不可重复 StartAsync(mDNS 实例不可重启)");
        }

        _started = true;
        _discovery.PeerFound += OnPeerFound;

        string? degradedReason = null;
        try
        {
            await _host.StartAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // 调用方取消启动:照旧上抛,不是 ygg 自身失效
        }
        catch (IdentityKeyException)
        {
            // 两级身份策略·初始启动档(类 remarks R8 裁定):应用身份密钥损坏 = fail-closed 拒绝启动
            // (无法认证,不可降级);ygg overlay 身份漂移不在此档——宿主按其 fail-closed 契约抛
            // InvalidOperationException,走下一档归 Degraded
            throw;
        }
        catch (Exception ex)
        {
            // T5:ygg 起不来不再上抛——LAN 直连、mDNS 发现与会话照常。
            // 含 ygg overlay 身份漂移(宿主抛 InvalidOperationException):归入 Degraded(R8 裁定)——
            // 永不携错误身份 Active(每次重试必再失败)、不通告 ov、漂移全文在此入 Reason/横幅
            degradedReason = Flatten(ex);
        }

        if (degradedReason is null && _host.SelfAddress is { } overlayAddress)
        {
            // M3A-T3:overlay 就绪后、通告器启动前推送 ov——初始通告即携带,免去事后重通告。
            _advertiser.SetOverlayAddress(overlayAddress);
        }

        await _advertiser.StartAsync(ct).ConfigureAwait(false);
        await _discovery.StartAsync(ct).ConfigureAwait(false);

        if (degradedReason is null)
        {
            Transition(MeshState.Active, null);
            ArmStabilityTimer();
        }
        else
        {
            Transition(MeshState.Degraded, degradedReason);
            lock (_stateGate)
            {
                if (!_stopped)
                    _retryTask = RetryLoopAsync(); // 后台退避重试(任务引用登记,供 StopAsync 等待)
            }
        }
    }

    /// <summary>
    /// 单轮 VPN 网段扫描:<c>ScanAsync(VpnCidrs, MeshPort)</c>,仅 IsOpen 的主机以 Source="vpn"
    /// 交给编排器注入。仅 Active 期执行(T5):Degraded/未启动时静默跳过——mesh 不可达不改变
    /// LAN 扫描的前提(vpn 网段候选经 ygg 注入,降级期注入无意义)。取消语义遵循扫描器契约(T11):
    /// 取消使流以 OperationCanceledException 终止,此处不吞,向调用方传播。单候选注入失败
    /// (admin 暂不可达等)不中止本轮。
    /// </summary>
    public async Task RunVpnScanCycleAsync(CancellationToken ct)
    {
        if (State != MeshState.Active)
        {
            return;
        }

        await foreach (ProbeResult result in _scanner
            .ScanAsync(_config.VpnCidrs, _config.MeshPort, ct)
            .ConfigureAwait(false))
        {
            if (!result.IsOpen)
            {
                continue;
            }

            try
            {
                await _orchestrator.TryAddPeerAsync(
                    new PeerCandidate("vpn", result.Address, _config.MeshPort), ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw; // T11:取消严格传播,不吞
            }
            catch (Exception ex)
            {
                // 单个候选注入失败(如 admin 短暂不可达)记录后继续本轮剩余候选;
                // 编排器自身的业务性失败(重复候选等)返回 false 不抛,不经过这里。
                Console.Error.WriteLine(
                    $"[qng] vpn 候选注入失败 {result.Address}:{_config.MeshPort}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// 停止宿主:先取消后台重试并等其在途动作结束(重试成功的 ov 更新由此先于通告停止完成,无停止竞态),
    /// 再停发现 → 停通告(发 goodbye)→ 停 yggdrasil。状态一律落 Stopped(从未启动也如实落,只是无子系统可收)。
    /// 幂等:重复调用直接返回。
    /// </summary>
    public async Task StopAsync()
    {
        Task retry;
        bool wasStarted;
        lock (_stateGate)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            wasStarted = _started;
            retry = _retryTask;
            _lifetimeCts.Cancel();
            DisposeStabilityTimerLocked();
        }

        Transition(MeshState.Stopped, null);
        if (!wasStarted)
        {
            return; // 从未启动:无子系统可收(重试任务也必然尚未存在)
        }

        _discovery.PeerFound -= OnPeerFound;
        try
        {
            await retry.ConfigureAwait(false); // 在途重试(含成功路径的 ov 更新)结束后才拆子系统
        }
        catch (Exception ex)
        {
            // 重试任务自身故障不得中断子系统收尾:记录后照常拆(失败细节已在其内部记录)
            Console.Error.WriteLine($"[qng] mesh: 停止等待重试收束异常,继续停止:{Flatten(ex)}");
        }

        await _discovery.StopAsync().ConfigureAwait(false);
        await _advertiser.StopAsync().ConfigureAwait(false);
        await _host.StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// PeerFound 同步回调(mDNS 接收线程):内联只做廉价判定(非 IPv4 丢弃 R17、自身节点丢弃 I1),
    /// 零控制台 I/O、零网络 I/O(T14-1);注入与所有输出都在分发的后台任务里完成。
    /// </summary>
    private void OnPeerFound(object? sender, PeerDiscovered e)
    {
        string? dropReason =
            e.Address.AddressFamily != AddressFamily.InterNetwork ? "非 IPv4" :
            string.Equals(e.NodeName, _ownNodeName, StringComparison.OrdinalIgnoreCase) ? "自身节点" : null;

        if (dropReason is null)
        {
            _ = HandlePeerFoundAsync(e); // 既有 fire-and-forget 注入路径
            return;
        }

        // T14-1:mDNS 接收线程零控制台 I/O——跳过说明也进后台任务
        _ = Task.Run(() =>
            Console.WriteLine($"[qng] 跳过{dropReason} mDNS 候选 {e.NodeName} ({e.Address})"));
    }

    /// <summary>后台处理 mDNS 候选:v4 交编排器注入;单候选失败不中止后续候选。</summary>
    private async Task HandlePeerFoundAsync(PeerDiscovered e)
    {
        try
        {
            await _orchestrator.TryAddPeerAsync(new PeerCandidate("mdns", e.Address, e.Port))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 停止竞态:后台任务随宿主一起结束,静默退出
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[qng] mdns 候选注入失败 {e.NodeName} ({e.Address}): {ex.Message}");
        }
    }

    // ------------------------------------------------------------ M3A-T5:降级与后台重试

    /// <summary>
    /// Degraded 期的 ygg 后台重试循环(单链不重叠,仅由 Degraded 启动路径创建一次):
    /// 按 <see cref="RestartBackoff"/> 退避(1s、2s、4s…封顶 60s)重试宿主启动;成功即回 Active
    /// 并更新通告 ov(T3:通告已启动 → SetOverlayAddress 同步约 1 秒,只发生在本后台线程,
    /// 绝不在 mDNS 接收线程 / 会话接受路径)。停止(令牌取消或已停)即退出,不再重试。
    /// </summary>
    private async Task RetryLoopAsync()
    {
        CancellationToken ct = _lifetimeCts.Token;
        var attempt = 0;
        while (true)
        {
            TimeSpan delay;
            lock (_stateGate)
            {
                if (_stopped || _state != MeshState.Degraded)
                {
                    return;
                }

                delay = _backoff.NextDelay();
            }

            try
            {
                await DelayAsync(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // StopAsync 取消:静默退出
            }

            attempt++;
            try
            {
                await _host.StartAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return; // 停止打断在途启动
            }
            catch (Exception ex)
            {
                // 单次重试失败:状态未变(Degraded),不发新事件;记录后续期,继续退避。
                // 含应用密钥损坏(IdentityKeyException)与 overlay 漂移:两级身份策略下重试期一律按
                // 瞬态退避重试(服务已在运行,修复后自动恢复;漂移每次重试必再失败,日志持续如实可见)
                Console.Error.WriteLine(
                    $"[qng] mesh: yggdrasil 第 {attempt} 次重试失败,继续退避:{Flatten(ex)}");
                continue;
            }

            try
            {
                if (!Transition(MeshState.Active, null))
                {
                    // 停止竞态:State 已落 Stopped(Transition 拒绝),本次成功的宿主交由
                    // StopAsync 的 host.StopAsync 幂等收尾(接口契约幂等,覆盖在途成功)
                    return;
                }

                if (_host.SelfAddress is { } overlay)
                {
                    try
                    {
                        _advertiser.SetOverlayAddress(overlay);
                    }
                    catch (Exception ex)
                    {
                        // 通告更新失败不回退 Active(ygg 确已就绪);ov 缺省即降级信号,读侧如实省略
                        Console.Error.WriteLine($"[qng] mesh: 通告 ov 更新失败(保持 Active):{Flatten(ex)}");
                    }
                }

                ArmStabilityTimer();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 跃迁事件处理器异常不得杀死本任务(StopAsync 还要等它收尾):记录后按 Active 收束退出
                Console.Error.WriteLine($"[qng] mesh: Active 收束异常(保持 Active):{Flatten(ex)}");
            }

            return;
        }
    }

    /// <summary>
    /// 按注入时钟等待:计时器触发唤醒重试链,取消经令牌注册就地置取消态(取消线程同步收尾,
    /// StopAsync 无需额外等待期)。计时器登记完成后、挂起前自增 <see cref="RetryWaitsForTesting"/>——
    /// 观察到计数值即证明下一轮退避必已挂上注入时钟,测试可据此在假时钟推进间建立确定同步点
    /// (续体在续上下文里可能改走线程池,不能靠「推进返回即已排程」的隐含假设)。
    /// </summary>
    private async Task DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        TaskCompletionSource completion = new();
        using ITimer timer = _time.CreateTimer(
            _ => completion.TrySetResult(), null, delay, Timeout.InfiniteTimeSpan);
        using CancellationTokenRegistration registration = ct.Register(
            static (state, _) => ((TaskCompletionSource)state!).TrySetCanceled(), completion);
        Interlocked.Increment(ref _retryWaits);
        try
        {
            await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            await timer.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 状态跃迁:检查+置位同一临界区(禁止 Stopped 复活与同态重复事件),锁外发事件
    /// (处理器慢/异常不拖住状态机;调用方以返回值判断跃迁是否发生)。从未停止的运行态才可跃迁;
    /// 停止流程已启动(<see cref="_stopped"/> 已置)后仅许落 Stopped——停止竞态期不再闪现运行态跃迁与横幅。
    /// </summary>
    private bool Transition(MeshState next, string? reason)
    {
        EventHandler<MeshStateChangedEventArgs>? handlers;
        MeshState previous;
        lock (_stateGate)
        {
            if (_state == next || _state == MeshState.Stopped)
            {
                return false;
            }

            if (_stopped && next != MeshState.Stopped)
            {
                return false; // 停止竞态:重试成功等在途动作不再把状态带回运行态(横幅如实)
            }

            previous = _state;
            _state = next;
            _degradedReason = next == MeshState.Degraded ? reason : null; // 原因只属于 Degraded:跃出即清空
            handlers = StateChanged;
        }

        handlers?.Invoke(this, new MeshStateChangedEventArgs(previous, next, reason));
        return true;
    }

    /// <summary>
    /// Active 后武装稳定计时器:稳定 ≥5 分钟归零退避(语义沿 YggdrasilHost);停止时作废。
    /// 当前无 Active→Degraded 跃迁路径,退避序列在唯一一段 Degraded 期内单调递增,本计时器暂为
    /// 语义对齐预留(无从 Degraded 再起需要更大退避的场景);未来引入该路径时须随跃迁作废并重挂本计时器。
    /// </summary>
    private void ArmStabilityTimer()
    {
        lock (_stateGate)
        {
            if (_stopped)
            {
                return;
            }

            DisposeStabilityTimerLocked();
            _stabilityTimer = _time.CreateTimer(
                _ => _backoff.Reset(), null, StabilityResetAfter, Timeout.InfiniteTimeSpan);
        }
    }

    private void DisposeStabilityTimerLocked()
    {
        _stabilityTimer?.Dispose();
        _stabilityTimer = null;
    }

    /// <summary>异常消息单行化(横幅/日志行内不换行;尾随空白裁去)。</summary>
    private static string Flatten(Exception ex) =>
        ex.Message.Replace('\r', ' ').Replace('\n', ' ').Trim();
}
