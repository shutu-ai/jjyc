using System.Net.Quic;
using System.Security.Cryptography;
using Qingniao.Core.Crypto;
using Qingniao.Core.Encode;
using Qingniao.Core.Ipc;
using Qingniao.Core.Logging;
using Qingniao.Core.Transport;
using Qingniao.Service.Ipc;

namespace Qingniao.Service.Session;

/// <summary>会话调度状态(M2-T7):<c>Idle → Authenticating → Active ↔ Idle</c>。</summary>
public enum SessionState
{
    /// <summary>没有会话,接受循环在监听;任何设备都可以发起连接。</summary>
    Idle = 0,

    /// <summary>一台查看端已被认领(单会话闸已占位),信任决策尚未完成——握手中 / 等待本机用户答复信任询问。</summary>
    Authenticating = 1,

    /// <summary>受信会话进行中:助手已拉起,帧与输入经服务中继。</summary>
    Active = 2,
}

/// <summary>状态跃迁事件(M2-T7):前后状态与相关设备的指纹(公开标识)。</summary>
public sealed record SessionStateChangedEventArgs(SessionState Previous, SessionState Current, string? Fingerprint);

/// <summary>一次信任询问(M2-T7,现场 TOFU):哪台设备、批准后记为什么名字、多久无应答视为拒绝。</summary>
public sealed record TrustPromptRequest(string Fingerprint, string ProposedDisplayName, TimeSpan Timeout);

/// <summary>询问委托(M2-T7 的「询问缝」):返回 true = 信任。生产实现为控制台 Y/N(M3 换托盘),测试注入脚本。
/// 令牌在查看端断开或超时时取消——委托可以理会,也可以像真实的控制台读取一样不理会(协调器会自行放弃等待)。</summary>
public delegate Task<bool> TrustPromptDelegate(TrustPromptRequest request, CancellationToken cancellationToken);

/// <summary>会话协调器选项(M2-T7)。</summary>
public sealed record SessionCoordinatorOptions
{
    /// <summary>下发给助手的采集宽度;0 = 桌面原生分辨率(服务在 session 0 不知道分辨率)。</summary>
    public int CaptureWidth { get; init; } = HelperSessionStart.NativeSize;

    /// <summary>下发给助手的采集高度;0 = 桌面原生分辨率。</summary>
    public int CaptureHeight { get; init; } = HelperSessionStart.NativeSize;

    /// <summary>目标帧率(与 EncodeConfig 合法范围一致)。</summary>
    public int Fps { get; init; } = EncodeConfig.DefaultFps;

    /// <summary>目标码率 kbps(与 EncodeConfig 合法范围一致)。</summary>
    public int BitrateKbps { get; init; } = EncodeConfig.DefaultBitrateKbps;

    /// <summary>信任询问超时:超时默认拒绝。</summary>
    public TimeSpan PromptTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>发出拒绝 / 占用类控制消息后,给查看端把消息读走的时间,随后才释放会话。</summary>
    public TimeSpan RefusalGracePeriod { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Denied 重连退避(M3A-T1):本机用户明确拒绝(<c>denied</c>)一台设备后,同指纹在该时长内立即重连将被<b>静默丢弃</b>——
    /// 不发 TrustPrompt、不认领会话、不回任何控制消息;期外恢复既有流程。0 = 关闭退避。询问超时(timeout)不触发退避:
    /// 那是「人不在」,重连再次询问是期望行为。
    /// </summary>
    public TimeSpan DeniedReconnectBackoff { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>批准信任时记录的显示名(M2 中查看端主机名不可得,默认取指纹前 8 位)。</summary>
    public Func<string, string> DisplayNameForFingerprint { get; init; } = DefaultDisplayName;

    /// <summary>默认显示名:<c>设备-&lt;指纹前 8 位&gt;</c>。</summary>
    public static string DefaultDisplayName(string fingerprint) => $"设备-{fingerprint[..8]}";

    internal void Validate()
    {
        if (CaptureWidth < 0 || CaptureHeight < 0)
            throw new ArgumentException("采集宽 / 高不能为负(0 = 桌面原生分辨率)。");
        if (Fps is < EncodeConfig.MinFps or > EncodeConfig.MaxFps)
            throw new ArgumentException($"帧率须在 {EncodeConfig.MinFps}–{EncodeConfig.MaxFps} 之间。");
        if (BitrateKbps is < EncodeConfig.MinBitrateKbps or > EncodeConfig.MaxBitrateKbps)
            throw new ArgumentException($"码率须在 {EncodeConfig.MinBitrateKbps}–{EncodeConfig.MaxBitrateKbps} kbps 之间。");
        if (PromptTimeout <= TimeSpan.Zero)
            throw new ArgumentException("询问超时必须为正。");
        if (RefusalGracePeriod < TimeSpan.Zero)
            throw new ArgumentException("拒绝宽限期不能为负。");
        if (DeniedReconnectBackoff < TimeSpan.Zero)
            throw new ArgumentException("Denied 重连退避不能为负(0 = 关闭退避)。");
        ArgumentNullException.ThrowIfNull(DisplayNameForFingerprint);
    }
}

/// <summary>
/// 会话协调器(M2-T7):被控端的心脏——接受查看端连接、做信任决策、拉起助手并在两者之间中继。
/// <para><b>状态机</b>:<c>Idle →(接受到连接并认领)→ Authenticating →(受信 / 批准)→ Active →(会话结束)→ Idle</c>。
/// Authenticating 期间因拒绝 / 超时 / 查看端断开同样回 Idle。状态跃迁本身就是单会话闸:从 Idle 的比较交换只有一个连接能成功,
/// 之后的并发连接一律收到 <c>SessionBusy</c> 后关闭,不影响进行中的会话。</para>
/// <para><b>信任决策</b>(裁定 Option A 的后半段,握手层的准入谓词只放行「非拒绝名单」的指纹):
/// <list type="bullet">
/// <item>受信 → 直接进 Active。</item>
/// <item>未知 → 经控制流发 <c>TrustPrompt</c>,调用询问委托;人在决定之前会话<b>休眠</b>——不拉起助手、不转发输入、
/// 不处理查看端的任何控制消息。批准 → 先把信任落盘再进 Active;拒绝或超时 → <c>SessionEnded{denied|timeout}</c> 后断开,
/// 不落盘(拒绝 ≠ 显式拉黑)。等待期间查看端断开 → 回 Idle,事后来迟的批准不被采纳。</item>
/// <item>拒绝名单 → 不询问,<c>SessionEnded{denied}</c> 后断开(握手层已先行拦截,此处是纵深防御)。</item>
/// </list></para>
/// <para><b>Active</b>(方向规范 M2-B):拉起助手(管道先于进程)、下发 SessionStart,随后中继到会话结束——
/// 助手上行帧 → 查看端;查看端输入 → 管道 InputBatch;助手上行控制行 → 查看端控制流。</para>
/// <para><b>关停次序</b>:先助手(写 SessionEnded → 等它关端 → 回收进程树),再查看端泵,最后释放查看端会话;回到 Idle 后可再连。</para>
/// <para><b>接受循环</b>:握手失败与握手期身份拒绝只记录不致命;监听失败使 <see cref="RunAsync"/> 故障(调用方须退出,
/// fail-closed);取消令牌触发时活动会话以 <c>shutdown</c> 收尾后 <see cref="RunAsync"/> 正常返回。</para>
/// <para>隐私:日志只含指纹、原因与进程 Id 这类公开标识,不含屏幕内容与密钥材料。</para>
/// </summary>
public sealed class SessionCoordinator : IAsyncDisposable
{
    private const int HandshakeFailureBackoffThreshold = 5;

    private static readonly TimeSpan HandshakeFailureBackoff = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(15);

    private readonly SessionCoordinatorOptions _options;
    private readonly ISessionAcceptor _acceptor;
    private readonly TrustList _trustList;
    private readonly TrustPromptDelegate _prompt;
    private readonly IHelperEndpointFactory _helpers;
    private readonly ILog _log;

    /// <summary>协调器生命周期令牌:释放时让活动会话以 shutdown 收尾(只 Cancel 不 Dispose,在途任务可能仍持有)。</summary>
    private readonly CancellationTokenSource _lifetime = new();

    private readonly object _handlersGate = new();
    private readonly List<Task> _handlers = [];
    private readonly object _deniedBackoffGate = new();
    private readonly Dictionary<string, DateTimeOffset> _deniedBackoffUntil = new(StringComparer.Ordinal);
    /// <summary>活动会话的查看端连接(<see cref="DisconnectFingerprintAsync"/> 按指纹终止会话用,R4):占用单会话闸期间非 null。</summary>
    private readonly object _activeGate = new();
    private ISessionConnection? _activeViewer;
    private int _state = (int)SessionState.Idle;
    private string? _occupant;
    private int _runStarted;
    private int _disposed;

    public SessionCoordinator(
        SessionCoordinatorOptions options,
        ISessionAcceptor acceptor,
        TrustList trustList,
        TrustPromptDelegate prompt,
        IHelperEndpointFactory helperFactory,
        ILog log)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(acceptor);
        ArgumentNullException.ThrowIfNull(trustList);
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(helperFactory);
        ArgumentNullException.ThrowIfNull(log);
        options.Validate();
        _options = options;
        _acceptor = acceptor;
        _trustList = trustList;
        _prompt = prompt;
        _helpers = helperFactory;
        _log = log;
    }

    /// <summary>状态跃迁事件;处理器抛出的异常被记录,不影响协调器。</summary>
    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    /// <summary>当前状态。</summary>
    public SessionState State => (SessionState)Volatile.Read(ref _state);

    /// <summary>当前占用单会话闸的设备指纹(Idle 时为 null)。</summary>
    public string? OccupantFingerprint => _occupant;

    /// <summary>
    /// 运行接受循环直到取消。握手失败 / 握手期身份拒绝只记录;监听失败等致命故障以异常结束本任务。
    /// 取消时活动会话以 shutdown 收尾,随后本任务正常返回。只允许调用一次。
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _runStarted, 1) != 0)
            throw new InvalidOperationException("SessionCoordinator.RunAsync 只能调用一次。");
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var handshakeFailures = 0;
        try
        {
            await _acceptor.WaitForListenAsync(cancellationToken); // 监听失败:故障上抛,调用方 fail-closed 退出
            _log.Info("[session] 会话调度已就绪,等待查看端连接。");
            while (!cancellationToken.IsCancellationRequested)
            {
                ISessionConnection session;
                try
                {
                    session = await _acceptor.AcceptAsync(cancellationToken);
                    handshakeFailures = 0;
                }
                catch (IdentityRejectedException exception)
                {
                    _log.Warn($"[session] 回绝拒绝名单中的设备:指纹 {exception.Fingerprint}");
                    continue;
                }
                catch (Exception exception) when (exception is NoiseProtocolException or QuicException)
                {
                    handshakeFailures++;
                    _log.Warn($"[session] 握手失败,连接已丢弃({exception.GetType().Name}):{exception.Message}");
                    if (handshakeFailures >= HandshakeFailureBackoffThreshold)
                        await Task.Delay(HandshakeFailureBackoff, cancellationToken); // 连续失败:退避,免被端口扫描者刷屏 / 空转
                    continue;
                }

                Track(HandleConnectionAsync(session, cancellationToken)); // 与接受循环并发:单会话闸在内部
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 正常停止
        }
        finally
        {
            await WaitForHandlersAsync(); // 在途会话收尾(活动会话随令牌取消以 shutdown 结束)
        }
    }

    /// <summary>释放:结束活动会话并等待在途会话收尾。幂等。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _lifetime.Cancel();
        await WaitForHandlersAsync();
    }

    /// <summary>
    /// 按指纹断开其会话(M3A-T7 审批修订 R4:撤销信任的「会话终止」半):该指纹当前占用单会话闸
    /// (<c>Authenticating</c> 或 <c>Active</c>)时,释放其查看端连接——泵把连接失败转成「查看端断开」的结束信号,
    /// 会话沿<b>既有关停次序</b>收尾(助手收 <c>SessionEnded{{viewerDisconnected}}</c> 后被回收、状态回 Idle),
    /// 不引入新的终止路径。没有该指纹的活动会话,或终止发起失败(<see cref="ISessionConnection.DisposeAsync"/> 抛出,
    /// R14),原样返回 false——审计「撤销+会话终止」只按 true 记「是」。
    /// </summary>
    /// <returns>是否确有该指纹的会话被终止(供审计「撤销+会话终止」;R14:失败与无会话同样 false)。</returns>
    /// <exception cref="ArgumentException">指纹格式非法。</exception>
    public async Task<bool> DisconnectFingerprintAsync(string fingerprint)
    {
        var normalized = TrustList.NormalizeFingerprint(fingerprint, nameof(fingerprint));
        ISessionConnection? viewer;
        lock (_activeGate)
        {
            if (_occupant != normalized || _activeViewer is null)
                return false;
            viewer = _activeViewer;
        }

        try
        {
            await viewer.DisposeAsync(); // 不持 _activeGate 等待:释放竞态下会话自会收尾,双重释放幂等
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // R14:终止未完成必须如实返回 false——撤销审计不得声称「会话终止=是」。会话仍由其自身路径收尾
            // (泵失败 / 服务停止),撤销已落盘的事实不受影响,失败原因在此留痕。
            _log.Error($"[session] 按指纹断开会话的终止发起失败(指纹 {normalized}),按未终止处置,会话将由既有路径收尾。", exception);
            return false;
        }

        return true;
    }

    /// <summary>
    /// 清除该指纹的 Denied 重连退避窗(M3A-T7 审批裁定 R12:撤销语义的镜像——<c>undeny</c> = 移出拒绝表 <b>且</b>
    /// 清除静默丢弃窗;否则窗内「解除拉黑后的立即重连」仍被静默丢弃,验收 M4「解除拉黑后可再连」不成立)。
    /// 返回是否确有在途退避窗被清除(审计用)。
    /// </summary>
    /// <exception cref="ArgumentException">指纹格式非法。</exception>
    public bool ClearDeniedBackoff(string fingerprint)
    {
        var normalized = TrustList.NormalizeFingerprint(fingerprint, nameof(fingerprint));
        lock (_deniedBackoffGate)
        {
            return _deniedBackoffUntil.Remove(normalized);
        }
    }

    // ---------------------------------------------------------------- 单条连接

    private async Task HandleConnectionAsync(ISessionConnection session, CancellationToken cancellationToken)
    {
        var fingerprint = session.RemoteFingerprint;
        try
        {
            if (IsDeniedBackoffActive(fingerprint))
            {
                _log.Warn($"[session] Denied 退避期内重连,静默丢弃:指纹 {fingerprint}。");
                return; // 不询问、不认领、不回任何消息:调用方 finally 释放连接
            }

            if (!TryOccupy(fingerprint))
            {
                _log.Warn($"[session] 已有会话进行中,回绝并发连接:指纹 {fingerprint}");
                await RefuseUnclaimedAsync(session, SessionControlMessages.SessionBusy(), cancellationToken);
                return;
            }

            lock (_activeGate)
            {
                _activeViewer = session; // 撤销信任的会话终止半(R4)据 _occupant + 本字段定位要终止的连接
            }

            try
            {
                await RunSessionAsync(session, fingerprint, cancellationToken);
            }
            finally
            {
                lock (_activeGate)
                {
                    if (ReferenceEquals(_activeViewer, session))
                        _activeViewer = null;
                }

                Release(fingerprint);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _lifetime.IsCancellationRequested)
        {
            _log.Info($"[session] 服务停止,会话结束:指纹 {fingerprint}");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Error($"[session] 会话处理异常(指纹 {fingerprint})。", exception); // 单条会话的异常不拖垮接受循环
        }
        finally
        {
            try
            {
                await session.DisposeAsync();
            }
            catch (Exception exception) when (
                exception is IOException or ObjectDisposedException or InvalidOperationException or QuicException)
            {
                // 会话已不可关:目标状态一致
            }
        }
    }

    private async Task RunSessionAsync(ISessionConnection session, string fingerprint, CancellationToken cancellationToken)
    {
        using var sessionLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = sessionLifetime.Token;
        var end = new SessionEndSignal();
        var relay = new SessionRelay(session, end, _log);
        using var pumps = ViewerPumps.Start(relay, token); // 自此查看端两条入站流由泵独占

        // ---- 信任闸门:会话此刻休眠(不拉起助手、不转发输入、不处理查看端控制消息)
        switch (_trustList.Classify(fingerprint))
        {
            case TrustState.Denied:
                _log.Warn($"[session] 拒绝名单中的设备,直接断开:指纹 {fingerprint}");
                ArmDeniedBackoff(fingerprint); // 先起窗再回绝:拒绝决定落定的同一时刻退避即生效
                await RefuseAsync(relay, pumps, SessionControlMessages.SessionEnded(SessionEndReasons.Denied), token);
                return;
            case TrustState.Unknown:
                if (!await AskForTrustAsync(relay, pumps, end, fingerprint, token))
                    return;

                _trustList.Trust(fingerprint, _options.DisplayNameForFingerprint(fingerprint)); // 先落盘、后进会话
                break;
        }

        // ---- Active:建立助手通道(管道先于进程)并中继,直到会话结束
        IHelperEndpoint helper;
        try
        {
            helper = await _helpers.StartAsync(
                new HelperSessionStart(NewSessionId(), _options.CaptureWidth, _options.CaptureHeight, _options.Fps, _options.BitrateKbps),
                token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Error($"[session] 助手通道建立失败,会话结束:指纹 {fingerprint},原因 {SessionEndReasons.HelperStartFailed}。", exception);
            await RefuseAsync(relay, pumps, SessionControlMessages.SessionEnded(SessionEndReasons.HelperStartFailed), token);
            return;
        }

        SetState(SessionState.Active, fingerprint); // 助手已就绪:自此才算活动会话
        relay.AttachHelper(helper);
        // 上行泵有自己的停止令牌:关停时先停泵(EndAsync 要接管管道读取),与查看端泵的停止互不牵连
        using var uplinkLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var uplink = relay.RunHelperUplinkAsync(helper, uplinkLifetime.Token);
        _ = uplink.ContinueWith(
            task => ObserveUplinkExit(task, end),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default); // 看门狗:上行泵一旦退出而结束信号未置位(乃至把异常带出),会话不得悬在 Active
        var ended = await WaitForEndAsync(end, token);
        if (ended.Exception is null)
            _log.Info($"[session] 会话结束:指纹 {fingerprint},原因 {ended.Reason}({ended.Detail})。");
        else
            _log.Warn($"[session] 会话结束:指纹 {fingerprint},原因 {ended.Reason}({ended.Detail})。");

        // 关停次序:先助手(停上行泵 → 写 SessionEnded → 等它关端 → 回收进程树),再查看端泵,最后由调用方释放会话。
        // 途中抛出任何异常也要把助手通道收干净(finally,幂等):不泄漏管道与进程(审查修复波 I-1)。
        try
        {
            uplinkLifetime.Cancel();
            await uplink;
            await helper.EndAsync(ended.Reason);
        }
        finally
        {
            await helper.DisposeAsync();
        }

        if (ended.Reason is SessionEndReasons.HelperClosed or SessionEndReasons.HelperReported)
        {
            // 助手侧原因结束:尽力告知查看端(它可能还连着),并给它读走消息的时间
            if (await relay.TrySendViewerControlAsync(SessionControlMessages.SessionEnded(ended.Reason), token))
                await pumps.WaitForViewerToCloseAsync(_options.RefusalGracePeriod, token);
        }

        await pumps.StopAsync();
    }

    // ---------------------------------------------------------------- 信任询问

    /// <summary>询问本机用户是否信任未知设备;返回 true 表示已批准(调用方随后落盘并进入 Active)。</summary>
    private async Task<bool> AskForTrustAsync(
        SessionRelay relay, ViewerPumps pumps, SessionEndSignal end, string fingerprint, CancellationToken token)
    {
        var displayName = _options.DisplayNameForFingerprint(fingerprint);
        if (!await relay.TrySendViewerControlAsync(
                SessionControlMessages.TrustPrompt(displayName, _options.PromptTimeout), token))
        {
            return false; // 查看端已断开,无从询问
        }

        _log.Warn(
            $"[session] 未知设备请求连接:指纹 {fingerprint},等待本机用户决定({_options.PromptTimeout.TotalSeconds:0} 秒内无应答视为拒绝)。");
        using var promptLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var promptTask = _prompt(new TrustPromptRequest(fingerprint, displayName, _options.PromptTimeout), promptLifetime.Token);
        _ = promptTask.ContinueWith(
            task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default); // 被放弃的询问:其异常不外溢为「未观察」

        var answer = await ResolvePromptAnswerAsync(promptTask, end, promptLifetime);
        promptLifetime.Cancel(); // 超时 / 查看端已断开:询问方不必再等(委托可理会也可不理会)

        if (end.Task.IsCompleted)
        {
            _log.Warn($"[session] 等待批准期间查看端已断开,不采纳其后的答复:指纹 {fingerprint}。");
            return false; // 迟来的批准不落盘
        }

        switch (answer)
        {
            case true:
                _log.Info($"[session] 本机用户批准信任:指纹 {fingerprint},记为「{displayName}」。");
                return true;
            case false:
                _log.Warn($"[session] 本机用户拒绝未知设备:指纹 {fingerprint}。");
                ArmDeniedBackoff(fingerprint); // 先起窗再回绝:拒绝决定落定的同一时刻退避即生效
                await RefuseAsync(relay, pumps, SessionControlMessages.SessionEnded(SessionEndReasons.Denied), token);
                return false;
            default:
                _log.Warn($"[session] 信任询问超时,按拒绝处理:指纹 {fingerprint}。");
                await RefuseAsync(relay, pumps, SessionControlMessages.SessionEnded(SessionEndReasons.Timeout), token);
                return false;
        }
    }

    /// <summary>等询问的结局:true / false = 用户答复;null = 超时或询问委托失败(都按拒绝处理)。先于一切以「查看端是否已断开」复核。</summary>
    private async Task<bool?> ResolvePromptAnswerAsync(
        Task<bool> promptTask, SessionEndSignal end, CancellationTokenSource promptLifetime)
    {
        var finished = await Task.WhenAny(promptTask, end.Task, Task.Delay(_options.PromptTimeout, promptLifetime.Token));
        if (finished != promptTask)
            return null;

        if (promptTask.Status == TaskStatus.RanToCompletion)
            return promptTask.Result;

        _log.Error("[session] 信任询问委托异常,按拒绝处理。", promptTask.Exception);
        return null;
    }

    // ---------------------------------------------------------------- 回绝

    /// <summary>向已被认领会话的查看端发一条结束类消息,等它读走(或宽限到期)后再由调用方释放会话。</summary>
    private async Task RefuseAsync(SessionRelay relay, ViewerPumps pumps, ControlMessage message, CancellationToken token)
    {
        if (await relay.TrySendViewerControlAsync(message, token))
            await pumps.WaitForViewerToCloseAsync(_options.RefusalGracePeriod, token);
    }

    /// <summary>不认领会话的回绝(单会话闸已被占用):只起控制泵以感知查看端关闭,发完 SessionBusy 等它读走再关。</summary>
    private async Task RefuseUnclaimedAsync(ISessionConnection session, ControlMessage message, CancellationToken cancellationToken)
    {
        var relay = new SessionRelay(session, new SessionEndSignal(), _log);
        using var pumps = ViewerPumps.StartControlOnly(relay, cancellationToken);
        if (await relay.TrySendViewerControlAsync(message, cancellationToken))
            await pumps.WaitForViewerToCloseAsync(_options.RefusalGracePeriod, cancellationToken);
        await pumps.StopAsync();
    }

    // ---------------------------------------------------------------- Denied 退避(M3A-T1)

    /// <summary>拒绝决定落定时起窗:同指纹在 <see cref="SessionCoordinatorOptions.DeniedReconnectBackoff"/> 内重连被静默丢弃。顺手回收过期项。</summary>
    private void ArmDeniedBackoff(string fingerprint)
    {
        if (_options.DeniedReconnectBackoff <= TimeSpan.Zero)
            return; // 0 = 关闭退避

        lock (_deniedBackoffGate)
        {
            var now = DateTimeOffset.UtcNow;
            if (_deniedBackoffUntil.Count > 0)
            {
                var expired = _deniedBackoffUntil.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray();
                foreach (var key in expired)
                    _deniedBackoffUntil.Remove(key);
            }

            _deniedBackoffUntil[fingerprint] = now + _options.DeniedReconnectBackoff;
        }
    }

    /// <summary>该指纹是否处于退避期内;过期的窗口就地回收。</summary>
    private bool IsDeniedBackoffActive(string fingerprint)
    {
        lock (_deniedBackoffGate)
        {
            if (!_deniedBackoffUntil.TryGetValue(fingerprint, out var until))
                return false;
            if (until > DateTimeOffset.UtcNow)
                return true;
            _deniedBackoffUntil.Remove(fingerprint);
            return false;
        }
    }

    // ---------------------------------------------------------------- 状态机

    /// <summary>从 Idle 认领会话(单会话闸):比较交换成功者唯一。</summary>
    private bool TryOccupy(string fingerprint)
    {
        if (Interlocked.CompareExchange(ref _state, (int)SessionState.Authenticating, (int)SessionState.Idle) != (int)SessionState.Idle)
            return false;
        _occupant = fingerprint;
        Raise(SessionState.Idle, SessionState.Authenticating, fingerprint);
        return true;
    }

    private void SetState(SessionState next, string fingerprint)
    {
        var previous = (SessionState)Interlocked.Exchange(ref _state, (int)next);
        Raise(previous, next, fingerprint);
    }

    private void Release(string fingerprint)
    {
        var previous = (SessionState)Interlocked.Exchange(ref _state, (int)SessionState.Idle);
        _occupant = null;
        Raise(previous, SessionState.Idle, fingerprint);
    }

    private void Raise(SessionState previous, SessionState next, string fingerprint)
    {
        var handler = StateChanged;
        if (handler is null)
            return;
        try
        {
            handler(this, new SessionStateChangedEventArgs(previous, next, fingerprint));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Error("[session] StateChanged 处理器抛出异常。", exception);
        }
    }

    // ---------------------------------------------------------------- 生命周期

    private async Task<SessionEnd> WaitForEndAsync(SessionEndSignal end, CancellationToken token)
    {
        try
        {
            return await end.Task.WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new SessionEnd(SessionEndReasons.Shutdown, "服务停止", null);
        }
    }

    /// <summary>
    /// 上行泵退出的看门狗:正常关停时结束信号已先置位,这里的 TrySet 是空操作;若泵未经信号就退出,
    /// 或(违背泵契约)把异常带了出来,则补置「助手侧异常」结束信号并记录——协调器等的是结束信号,不是泵的任务。
    /// </summary>
    private void ObserveUplinkExit(Task uplink, SessionEndSignal end)
    {
        if (uplink.IsFaulted)
            _log.Error("[session] 助手上行泵异常退出(泵不应抛异常,按助手侧异常结束会话)。", uplink.Exception);
        end.TrySet(SessionEndReasons.HelperClosed, "助手上行泵已退出");
    }

    private void Track(Task handler)
    {
        lock (_handlersGate)
        {
            _handlers.RemoveAll(task => task.IsCompleted);
            _handlers.Add(handler);
        }
    }

    private async Task WaitForHandlersAsync()
    {
        Task[] pending;
        lock (_handlersGate)
        {
            pending = [.. _handlers];
        }

        if (pending.Length == 0)
            return;
        try
        {
            await Task.WhenAll(pending).WaitAsync(ShutdownTimeout);
        }
        catch (TimeoutException)
        {
            _log.Error("[session] 停止时有会话未在时限内收尾。");
        }
    }

    /// <summary>新会话标识:8 字节密码学随机数的十六进制(16 位),同时是管道名的不可预测后缀。</summary>
    private static string NewSessionId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
}
