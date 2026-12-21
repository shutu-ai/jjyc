using System.ComponentModel;
using System.Diagnostics;
using Qingniao.Core;

namespace Qingniao.Mesh;

/// <summary>
/// 子进程退出参数(计划内 Stop 不触发 <see cref="YggdrasilHost.Exited"/> 事件)。
/// <paramref name="StdoutTail"/> 为子进程 stdout 末段的单行摘要(I5,≤2KB,换行折叠为空格),
/// 未能捕获(排空超时/失败)时为 null。
/// </summary>
public sealed record HostExitedEventArgs(int ProcessId, string? StdoutTail = null);

/// <summary>
/// yggdrasil 托管的最小抽象(R15,Task 14):仅暴露 MeshRuntime 组装所需的启停成员与
/// overlay 自省地址(M3A-T3:MeshRuntime 据此更新 mDNS 通告的 ov 键)。
/// 便于测试以假件注入。<see cref="YggdrasilHost"/> 为生产实现。
/// </summary>
public interface IYggdrasilHost
{
    /// <summary>当前子进程的自身 overlay(Yggdrasil)地址(IPv6 字符串);未就绪或进程退出时为 null。</summary>
    string? SelfAddress { get; }

    /// <summary>写配置、拉起子进程并轮询 admin 至就绪。</summary>
    Task StartAsync(CancellationToken ct = default);

    /// <summary>停止托管并杀死子进程树。幂等。</summary>
    Task StopAsync();
}

/// <summary>
/// yggdrasil 子进程托管:写配置、拉起进程、轮询 admin 健康检查,并以指数退避看门狗在进程意外退出后自动重启。
/// 语义约定:<see cref="Exited"/> 仅在进程意外退出时触发(计划内 <see cref="StopAsync"/> 不触发);
/// 重启失败的错误不冒泡——看门狗通过杀掉残留子进程使其退出,借 <see cref="Exited"/> 链路排入下一轮退避。
/// </summary>
public sealed class YggdrasilHost : IYggdrasilHost, IAsyncDisposable
{
    private const string ConfFileName = "qingniao-ygg.conf";

    /// <summary>稳定运行 ≥ 该时长后,看门狗退避序列归零。</summary>
    private static readonly TimeSpan StabilityResetAfter = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly MeshConfig _config;
    private readonly TimeProvider _time;
    private readonly RestartBackoff _backoff;
    private readonly int _startBudgetMs;
    private readonly int _pollIntervalMs;
    private readonly IYggdrasilIdentity? _identity;
    private readonly Func<string, string, CancellationToken, Task<string>> _offlinePublicKeyQuery;

    private Process? _process;
    private Task<string>? _stdoutDrain;
    private ITimer? _restartTimer;
    private ITimer? _stabilityTimer;
    private CancellationTokenSource _lifetimeCts = new();

    /// <summary>_lifetimeCts.Token 的快照:重启周期读它,避免与 Dispose 竞争访问已释放的 CTS。</summary>
    private CancellationToken _lifetimeToken;
    private bool _starting; // 初始 StartAsync 进行中(防并发重复启动)
    private bool _started;  // 初始 StartAsync 已成功,看门狗自此接管
    private bool _stopping;
    private bool _disposed;

    public YggdrasilHost(MeshConfig config, TimeProvider? time = null, IYggdrasilIdentity? identity = null)
        : this(config, time, startBudgetMs: 15_000, pollIntervalMs: 500, identity)
    {
    }

    /// <summary>内部构造:测试可用更短的启动预算/轮询间隔(身份语义同旧构造:null = 不启用持久化身份)。</summary>
    internal YggdrasilHost(MeshConfig config, TimeProvider? time, int startBudgetMs, int pollIntervalMs)
        : this(config, time, startBudgetMs, pollIntervalMs, identity: null)
    {
    }

    /// <summary>
    /// 内部构造(全参):identity 非 null 启用持久化身份(P0-1)——conf 增补 PrivateKeyPath 行,
    /// 启动前经离线 <c>-publickey</c> 锁定期望公钥,getSelf 后交叉校验(fail-closed)。
    /// <paramref name="offlinePublicKeyQuery"/> 供测试注入离线查询假件(单元测试不得依赖 yggdrasil exe);
    /// 默认 = <see cref="YggdrasilKeyFile.QueryPublicKeyHexAsync"/>。
    /// </summary>
    internal YggdrasilHost(
        MeshConfig config,
        TimeProvider? time,
        int startBudgetMs,
        int pollIntervalMs,
        IYggdrasilIdentity? identity,
        Func<string, string, CancellationToken, Task<string>>? offlinePublicKeyQuery = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(startBudgetMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pollIntervalMs);
        _config = config;
        _time = time ?? TimeProvider.System;
        _backoff = new RestartBackoff(_time);
        _startBudgetMs = startBudgetMs;
        _pollIntervalMs = pollIntervalMs;
        _identity = identity;
        _offlinePublicKeyQuery = offlinePublicKeyQuery ?? YggdrasilKeyFile.QueryPublicKeyHexAsync;
        _lifetimeToken = _lifetimeCts.Token;
    }

    /// <summary>当前子进程的自身 yggdrasil 地址(IPv6 字符串);进程退出或未就绪时为 null。</summary>
    public string? SelfAddress { get; private set; }

    /// <summary>当前子进程的自身公钥;进程退出或未就绪时为 null。</summary>
    public string? SelfKey { get; private set; }

    /// <summary>当前子进程号;未运行时为 null(供守护进程日志与测试使用)。</summary>
    public int? CurrentProcessId { get; private set; }

    /// <summary>
    /// 最近一次子进程 stdout 排空后的单行尾迹(I5:≤2KB,换行折叠;启动失败与意外退出时把
    /// 子进程自身的错误文本带到操作者面前)。每次排空完成时更新;新一轮子进程排空完成前保留上一轮的尾迹。
    /// </summary>
    public string? LastStdoutTail { get; private set; }

    /// <summary>
    /// 最近一次看门狗重启轮次的失败原因(重启成功或计划内停止时清空)。诊断外送用:
    /// 子进程拉起之前的失败(身份密钥不可用、离线探针失败等)不产生 <see cref="Exited"/> 事件,
    /// 守护进程须经既有日志通道打印本属性,操作者才能看到连续失败的原因。
    /// </summary>
    public string? LastRestartError { get; private set; }

    /// <summary>子进程意外退出时触发(计划内 Stop 不触发)。事件处理器内的异常会被隔离,不影响看门狗。</summary>
    public event EventHandler<HostExitedEventArgs>? Exited;

    /// <summary>
    /// 写配置文件到 exe 同目录、启动 yggdrasil 子进程,并轮询 admin getSelf 至预算耗尽。
    /// 就绪后设置 <see cref="SelfAddress"/>/<see cref="SelfKey"/>,并武装看门狗。
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_gate)
        {
            if (_starting || _started || _process is not null)
                throw new InvalidOperationException("YggdrasilHost 已启动或正在启动,不可重复 StartAsync");
            if (_lifetimeCts.IsCancellationRequested)
            {
                // StopAsync 后允许再次 Start:取消过的 CTS 无法复用,须换新
                _lifetimeCts.Dispose();
                _lifetimeCts = new CancellationTokenSource();
            }
            _lifetimeToken = _lifetimeCts.Token;
            _starting = true;
            _stopping = false;
        }

        try
        {
            var (pid, address, key) = await StartChildAndAwaitAdminAsync(ct);
            lock (_gate)
            {
                _starting = false;
                if (_stopping)
                    throw new InvalidOperationException("YggdrasilHost 在启动轮询期间被停止");
                if (CurrentProcessId != pid)
                    throw new InvalidOperationException($"yggdrasil 进程(pid={pid})在就绪后立即退出,本次启动失败");
                SelfAddress = address;
                SelfKey = key;
                _started = true;
                ArmStabilityTimerLocked();
            }
        }
        catch
        {
            // 启动失败(含轮询预算耗尽):同步清理登记状态,并杀掉可能仍在运行的子进程,
            // 否则泄漏的存活子进程会让同一实例永远无法再次 StartAsync
            Process? process;
            Task<string>? drain;
            lock (_gate)
            {
                process = _process;
                drain = _stdoutDrain;
                _process = null;
                _stdoutDrain = null;
                CurrentProcessId = null;
                SelfAddress = null;
                SelfKey = null;
                _starting = false;
            }
            if (process is not null)
            {
                await KillProcessAsync(process, timeoutMs: 3000);
                var tail = ToSingleLineTail(await AwaitStdoutTailAsync(drain));
                lock (_gate) { LastStdoutTail = tail; }
                process.Dispose();
            }
            throw;
        }
    }

    /// <summary>向当前 yggdrasil 转发 addPeer(薄封装;未启动时 admin 调用会自然失败)。</summary>
    public async Task<AdminResponse> AddPeerAsync(string uri, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var client = CreateAdminClient();
        return await client.SendAsync(AdminRequest.AddPeer(uri), ct);
    }

    /// <summary>停止托管:取消看门狗、杀死子进程树并清理句柄与定时器。幂等。</summary>
    public async Task StopAsync()
    {
        Process? process;
        Task<string>? drain;
        lock (_gate)
        {
            if (_stopping && _process is null) return; // 已完成停止
            _stopping = true;
            _started = false;
            DisposeTimersLocked();
            process = _process;
            drain = _stdoutDrain;
            _process = null;
            _stdoutDrain = null;
            CurrentProcessId = null;
            SelfAddress = null;
            SelfKey = null;
            LastRestartError = null;
        }

        _lifetimeCts.Cancel(); // 打断可能仍在进行的启动/重启轮询
        _backoff.Reset();
        if (process is not null)
        {
            await KillProcessAsync(process, timeoutMs: 5000);
            var tail = ToSingleLineTail(await AwaitStdoutTailAsync(drain));
            lock (_gate) { LastStdoutTail = tail; }
            process.Dispose();
        }
    }

    /// <summary>等价于 <see cref="StopAsync"/> 后释放全部托管资源。幂等(重复调用安全)。</summary>
    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        lock (_gate) { _disposed = true; }
        _lifetimeCts.Dispose(); // CancellationTokenSource.Dispose 幂等
    }

    // ---------------------------------------------------------- 进程生命周期

    /// <summary>
    /// 启动子进程并轮询 admin 至就绪;预算耗尽抛 <see cref="InvalidOperationException"/>(含最后一次错误)。
    /// identity 非 null 时(P0-1):先确保持久化身份密钥存在(fail-closed)→ conf 引用 PrivateKeyPath →
    /// 启动前离线 <c>-publickey</c> 锁定期望公钥;getSelf 后归一比较,不一致抛
    /// <see cref="InvalidOperationException"/> 且不设置 SelfAddress/SelfKey(由启动方统一杀子进程)。
    /// </summary>
    private async Task<(int Pid, string Address, string Key)> StartChildAndAwaitAdminAsync(CancellationToken ct)
    {
        var exePath = Path.GetFullPath(_config.YggdrasilExePath);
        if (!File.Exists(exePath))
            throw new FileNotFoundException($"未找到 yggdrasil 可执行文件:{exePath}", exePath);

        string? privateKeyPath = null;
        string? expectedKey = null;
        if (_identity is not null)
        {
            privateKeyPath = await _identity.GetOrCreateKeyAsync(ct); // 损坏/不可用在此 fail-closed
        }
        var confPath = WriteConfFile(privateKeyPath);
        if (_identity is not null)
        {
            // 启动前离线锁定期望公钥(-publickey):路径/格式问题在子进程启动前即暴露
            expectedKey = await _offlinePublicKeyQuery(exePath, confPath, ct);
        }

        var pid = StartProcess(exePath, confPath);

        string? lastError = null;
        var deadline = _time.GetTimestamp() + (long)_startBudgetMs * TimeSpan.TicksPerMillisecond;
        while (true)
        {
            lock (_gate)
            {
                if (_stopping) throw new InvalidOperationException("YggdrasilHost 在启动轮询期间被停止");
            }
            ct.ThrowIfCancellationRequested();

            (bool Ready, string Address, string Key, string? Error) poll;
            try
            {
                using var client = CreateAdminClient();
                var response = await client.SendAsync(AdminRequest.GetSelf(), ct);
                var address = response.GetString("address");
                var key = response.GetString("key");
                poll = response.Success && address is not null && key is not null
                    ? (true, address, key, null)
                    : (false, "", "", response.Error ?? "getSelf 响应缺少 address/key");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) // 连接被拒/超时/坏响应:记录并继续轮询
            {
                poll = (false, "", "", exception.Message);
            }

            if (poll.Ready)
            {
                if (expectedKey is not null
                    && YggdrasilKeyFile.NormalizeKeyHex(poll.Key) != expectedKey)
                {
                    // 身份漂移/未按 conf 加载:fail-closed——不在启动方设置自省属性,
                    // 异常经 StartAsync/RestartCycleAsync 的失败路径清理子进程(公钥只出示前 16 位)
                    var actualPrefix = YggdrasilKeyFile.NormalizeKeyHex(poll.Key);
                    var expectedPrefix = expectedKey[..Math.Min(16, expectedKey.Length)];
                    throw new InvalidOperationException(
                        $"yggdrasil getSelf 公钥前缀({actualPrefix[..Math.Min(16, actualPrefix.Length)]}…)" +
                        $"与持久化身份期望公钥前缀({expectedPrefix}…)不一致,拒绝设置节点自省属性(fail-closed)。" +
                        "可能原因:身份密钥文件被替换,或 yggdrasil 未按 conf 加载 PrivateKeyPath;" +
                        "请人工核对(见 README「身份与备份」)");
                }
                return (pid, poll.Address, poll.Key);
            }
            lastError = poll.Error;

            if (_time.GetTimestamp() >= deadline)
                throw new InvalidOperationException(
                    $"yggdrasil admin 在 {_startBudgetMs}ms 内未就绪,最后一次错误:{lastError ?? "timeout"}");
            await Task.Delay(TimeSpan.FromMilliseconds(_pollIntervalMs), _time, ct);
        }
    }

    /// <summary>拉起子进程,登记句柄并武装退出监听;返回进程号。先登记再启用事件,保证 Exited 事件不丢失。</summary>
    private int StartProcess(string exePath, string confPath)
    {
        var info = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            RedirectStandardOutput = true, // 必须持续排空,否则子进程写满管道缓冲后会卡死
            CreateNoWindow = true,
        };
        info.ArgumentList.Add("-useconffile");
        info.ArgumentList.Add(confPath);
        info.ArgumentList.Add("-logto");
        info.ArgumentList.Add("stdout");

        var process = new Process { StartInfo = info };
        process.Exited += OnProcessExited;
        try
        {
            if (!process.Start())
                throw new InvalidOperationException($"yggdrasil 进程启动失败:{exePath}");
        }
        catch
        {
            process.Exited -= OnProcessExited;
            process.Dispose();
            throw;
        }

        var drain = process.StandardOutput.ReadToEndAsync(); // 后台排空日志,防管道背压
        lock (_gate)
        {
            _process = process;
            _stdoutDrain = drain;
            CurrentProcessId = process.Id;
        }
        // 进程若已在此前退出,此处赋值 true 会立刻触发 Exited;此时 _process 已登记,事件不会丢
        process.EnableRaisingEvents = true;
        return process.Id;
    }

    /// <summary>子进程意外退出:清空自省属性,交由后台收尾(取尾迹 → 通知订阅者 → 回收句柄 → 看门狗调度重启)。</summary>
    private void OnProcessExited(object? sender, EventArgs e)
    {
        Process? process;
        Task<string>? drain;
        int pid;
        lock (_gate)
        {
            process = _process;
            if (process is null || _stopping)
                return; // 计划内 Stop 已接管状态,此处无事可做
            _process = null;
            drain = _stdoutDrain;
            _stdoutDrain = null;
            pid = CurrentProcessId ?? process.Id;
            CurrentProcessId = null;
            SelfAddress = null;
            SelfKey = null;
            DisposeTimersLocked(); // 稳定计时器随进程死亡一并作废
        }

        _ = FinalizeUnexpectedExitAsync(process, drain, pid);
    }

    /// <summary>
    /// 意外退出的后台收尾(I5):先等 stdout 排空(≤3s)取单行尾迹,再以携带尾迹的 Exited 通知订阅者
    /// (守护进程日志因此能带上子进程自身的错误文本),随后回收句柄;最后由看门狗按退避调度重启。
    /// </summary>
    private async Task FinalizeUnexpectedExitAsync(Process process, Task<string>? drain, int pid)
    {
        var tail = ToSingleLineTail(await AwaitStdoutTailAsync(drain));
        lock (_gate) { LastStdoutTail = tail; }
        process.Dispose(); // 退出后立即回收句柄,避免依赖终结器

        try
        {
            Exited?.Invoke(this, new HostExitedEventArgs(pid, tail));
        }
        catch
        {
            // 订阅者异常就地隔离:事件契约是单向通知,看门狗必须继续运行(守护进程阶段接入日志后改为记录)
        }

        lock (_gate)
        {
            if (_started && !_stopping)
                ScheduleRestartLocked();
        }
    }

    /// <summary>按当前退避延迟安排一次重启。仅由 <see cref="OnProcessExited"/> 调用,单链不重叠。</summary>
    private void ScheduleRestartLocked()
    {
        DisposeTimersLocked();
        var delay = _backoff.NextDelay();
        _restartTimer = _time.CreateTimer(
            _ => _ = RestartCycleAsync(), null, delay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// 重启一轮:拉起子进程 + 等待 admin 就绪。失败时确保子进程死亡,由其 Exited 事件排入下一轮退避;
    /// 若本轮根本没拉起子进程(失败发生在身份密钥/离线探针/conf 写入阶段)则没有 Exited 可依赖,
    /// 此处自行续链维持退避重试——否则看门狗永久停摆,密钥修复后也无法自动恢复。
    /// </summary>
    private async Task RestartCycleAsync()
    {
        lock (_gate)
        {
            _restartTimer?.Dispose();
            _restartTimer = null;
            if (_stopping || !_started) return;
        }

        try
        {
            var (pid, address, key) = await StartChildAndAwaitAdminAsync(_lifetimeToken);
            lock (_gate)
            {
                if (_stopping || CurrentProcessId != pid) return; // 期间被停止或进程已再死:Exited 链路已接管
                SelfAddress = address;
                SelfKey = key;
                LastRestartError = null; // 本轮成功:清除上一轮失败痕迹
                ArmStabilityTimerLocked();
            }
        }
        catch (Exception exception)
        {
            // 先判定子进程是否已登记(此后 Kill 会触发 Exited 链路自行续链;未登记才需要本处续链)
            bool childWasRegistered;
            lock (_gate)
            {
                LastRestartError = exception.Message; // 外送:守护进程经既有日志通道打印(不引入新事件面)
                childWasRegistered = _process is not null;
            }
            await KillCurrentChildAsync();

            lock (_gate)
            {
                if (!childWasRegistered && _started && !_stopping && !_disposed)
                    ScheduleRestartLocked();
            }
        }
    }

    /// <summary>稳定运行 ≥5 分钟后归零退避;进程在此期间死亡则计时器已作废。</summary>
    private void ArmStabilityTimerLocked() =>
        _stabilityTimer = _time.CreateTimer(
            _ => _backoff.Reset(), null, StabilityResetAfter, Timeout.InfiniteTimeSpan);

    // ------------------------------------------------------------- 资源清理

    private async Task KillCurrentChildAsync()
    {
        Process? process;
        lock (_gate) { process = _process; }
        if (process is not null)
            await KillProcessAsync(process, timeoutMs: 3000);
    }

    private static async Task KillProcessAsync(Process process, int timeoutMs)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true); // yggdrasil 无已知子进程,整树终止以防万一
        }
        catch (InvalidOperationException)
        {
            // 进程恰好已自行退出,无需再杀
        }
        catch (Win32Exception)
        {
            // 访问被拒等系统级拒绝:不冒泡打断 StopAsync/清理路径,等待与 Dispose 兜底
        }

        using var timeoutCts = new CancellationTokenSource(timeoutMs);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) { } // 超时未等到:交由 Dispose 收尾
    }

    /// <summary>等待子进程 stdout 排空(≤3s)并取回全文;排空失败/超时返回 null(管道随进程死亡断开属正常现象,任何排空异常都不得打断退出收尾)。</summary>
    private static async Task<string?> AwaitStdoutTailAsync(Task<string>? drain)
    {
        if (drain is null) return null;
        try
        {
            await drain.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception)
        {
            // 管道断裂(IOException)、句柄释放、等待超时等:拿不到全文就放弃尾迹
        }
        return drain.Status == TaskStatus.RanToCompletion ? drain.Result : null;
    }

    /// <summary>I5:stdout 尾部截取(≤2KB)并单行化(换行折叠为空格);空白归 null。</summary>
    private static string? ToSingleLineTail(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;
        const int MaxTailChars = 2048;
        var tail = output.Length > MaxTailChars ? output[^MaxTailChars..] : output;
        var line = tail.Replace("\r", " ").Replace("\n", " ").Trim();
        return line.Length == 0 ? null : line;
    }

    private void DisposeTimersLocked()
    {
        _restartTimer?.Dispose();
        _restartTimer = null;
        _stabilityTimer?.Dispose();
        _stabilityTimer = null;
    }

    private AdminSocketClient CreateAdminClient() =>
        new(port: _config.AdminPort, timeoutMs: Math.Min(_pollIntervalMs, 2000));

    /// <summary>
    /// 写配置文件到 exe 同目录(P0-1:配置本身不含密钥材料,仅引用 PrivateKeyPath,
    /// 故维持现行位置;身份 PEM 在 identityDir,不随 tools/ 清理消失)。
    /// </summary>
    private string WriteConfFile(string? privateKeyPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(_config.YggdrasilExePath));
        if (string.IsNullOrEmpty(dir))
            throw new InvalidOperationException($"无法确定 yggdrasil 可执行文件目录:{_config.YggdrasilExePath}");
        var confPath = Path.Combine(dir, ConfFileName);
        File.WriteAllText(confPath, YggdrasilConfigWriter.Generate(_config, privateKeyPath));
        return confPath;
    }
}
