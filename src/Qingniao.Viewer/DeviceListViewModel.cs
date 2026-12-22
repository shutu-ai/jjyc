using System.ComponentModel;
using Qingniao.Core.Identity;
using Qingniao.Core.Logging;
using Qingniao.ViewerCore;
using Qingniao.ViewerCore.Directory;

namespace Qingniao.Viewer;

/// <summary>连接命令的状态(M3A-T11):Idle(空闲)→ Connecting(显示候选路径)→ Active(已交会话)/ Failed(分类文案)。</summary>
public enum DeviceListPhase
{
    /// <summary>空闲:可发起连接。</summary>
    Idle,

    /// <summary>连接进行中(钉扎裁决 / 拨号 / 确认对话框)。</summary>
    Connecting,

    /// <summary>会话已确立(会话视图活跃;结束经 <see cref="DeviceListViewModel.NotifySessionEnded"/> 回到 Idle)。</summary>
    Active,

    /// <summary>连接失败(诚实分类文案在 <see cref="DeviceListViewModel.StatusText"/>)。</summary>
    Failed,
}

/// <summary>
/// 设备列表的一行(M3A-T11):目录条目 + 呈现字段(指纹前 8 位、在线、信任徽章、末次路径)。
/// 名称不承担身份语义(T4):撞名时目录已加「-&lt;fp 前 4&gt;」后缀,身份是完整指纹。
/// </summary>
public sealed record DeviceRow(
    string Fingerprint,
    string Name,
    string FingerprintShort,
    bool IsOnline,
    bool Trusted,
    string LastPath,
    DeviceEntry Entry);

/// <summary>
/// 设备列表视图模型(M3A-T11):消费设备目录(快照 + 事件)、known-hosts 信任状态与连接流程编排,驱动列表与连接命令。
/// GUI 无关(线程切换经注入的 marshal 委托;对话框经 <see cref="ConnectFlowDialogs"/> 注入),可无窗测试。
/// <para><b>目录契约(T4)</b>:<c>Changed</c> 在目录内部锁内于 mDNS 接收线程同步触发——这里只把它转发到
/// marshal(不就地消费目录,不阻塞);驱逐 / 容量拒绝<b>不产生事件</b>,列表以 <see cref="Refresh"/> 时的快照为准
/// (界面定时 / 窗口激活时调用);目录实例可被宿主整体重建(网卡变更,R7)——Refresh 时换订阅。</para>
/// <para><b>连接</b>:单飞闸(同一时刻一次);成功即 <see cref="SessionReady"/>(窗口接管会话,状态机落 Active)。</para>
/// </summary>
public sealed class DeviceListViewModel : INotifyPropertyChanged
{
    private readonly Func<DeviceDirectory?> _directoryProvider;

    private readonly KnownHostsStore? _knownHosts;

    private readonly Func<NodeIdentity> _identityProvider;

    private readonly Func<ConnectPlanner> _plannerFactory;

    private readonly ConnectFlowDialogs _dialogs;

    private readonly Action<Action> _marshal;

    private readonly ILog _log;

    private readonly Dictionary<string, string> _lastPathByFingerprint = new(StringComparer.Ordinal);

    private DeviceDirectory? _subscribed;

    private IReadOnlyList<DeviceRow> _rows = [];

    private DeviceListPhase _phase = DeviceListPhase.Idle;

    private string _statusText = "未连接";

    private CancellationTokenSource? _connectCts;

    public DeviceListViewModel(
        Func<DeviceDirectory?> directoryProvider,
        KnownHostsStore? knownHosts,
        Func<NodeIdentity> identityProvider,
        Func<ConnectPlanner> plannerFactory,
        ConnectFlowDialogs dialogs,
        Action<Action> marshal,
        ILog log)
    {
        ArgumentNullException.ThrowIfNull(directoryProvider);
        ArgumentNullException.ThrowIfNull(identityProvider);
        ArgumentNullException.ThrowIfNull(plannerFactory);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(marshal);
        ArgumentNullException.ThrowIfNull(log);
        _directoryProvider = directoryProvider;
        _knownHosts = knownHosts;
        _identityProvider = identityProvider;
        _plannerFactory = plannerFactory;
        _dialogs = dialogs;
        _marshal = marshal;
        _log = log;
    }

    /// <summary>当前列表行(排序:在线在前,名次之,指纹定稳);整体替换并通知。</summary>
    public IReadOnlyList<DeviceRow> Rows => _rows;

    /// <summary>连接命令状态。</summary>
    public DeviceListPhase Phase => _phase;

    /// <summary>状态行文案(连接中候选路径 / 已连接 / 失败分类文案)。</summary>
    public string StatusText => _statusText;

    /// <summary>目录计数行(在线数 / 总数);目录未就绪时提示装配中。</summary>
    public string CountText => _subscribed is null
        ? "设备目录尚未就绪(等待 mDNS 装配)…"
        : $"共 {_rows.Count} 台设备,在线 {_rows.Count(row => row.IsOnline)} 台";

    /// <summary>连接确立:窗口接管 <see cref="DialResult.Client"/>(R2①:复用,不重拨)并切到会话视图。</summary>
    public event Action<DeviceEntry, DialResult>? SessionReady;

    public event PropertyChangedEventHandler? PropertyChanged;

    // ------------------------------------------------------------ 列表刷新(T4 目录契约)

    /// <summary>刷新列表(界面线程):重读目录提供者、必要时换订阅(重建后的新实例),按快照重建行。</summary>
    public void Refresh()
    {
        var directory = _directoryProvider();
        if (!ReferenceEquals(directory, _subscribed))
        {
            if (_subscribed is not null)
            {
                _subscribed.Changed -= OnDirectoryChanged;
            }

            _subscribed = directory;
            if (directory is not null)
            {
                directory.Changed += OnDirectoryChanged;
            }
        }

        _rows = BuildRows(directory?.Snapshot() ?? []);
        RaisePropertyChanged(nameof(Rows));
        RaisePropertyChanged(nameof(CountText));
    }

    /// <summary>目录变更(mDNS 接收线程,目录锁内):只转发到 marshal,不就地消费目录。</summary>
    private void OnDirectoryChanged(object? sender, DeviceEntry entry) => _marshal(Refresh);

    private IReadOnlyList<DeviceRow> BuildRows(IReadOnlyList<DeviceEntry> entries) =>
    [
        .. entries
            .Select(ToRow)
            .OrderByDescending(row => row.IsOnline) // 在线在前
            .ThenBy(row => row.Name, StringComparer.Ordinal) // 名次之
            .ThenBy(row => row.Fingerprint, StringComparer.Ordinal), // 指纹定稳(名字可撞)
    ];

    private DeviceRow ToRow(DeviceEntry entry) => new(
        entry.Fingerprint,
        entry.Name,
        entry.Fingerprint[..8],
        entry.State == DevicePresence.Online,
        IsTrusted(entry),
        _lastPathByFingerprint.TryGetValue(entry.Fingerprint, out var path) ? path : string.Empty,
        entry);

    /// <summary>信任徽章:名下钉扎且指纹一致(known-hosts 不可用 = 全部未信任,连接另被 fail-closed 禁止)。</summary>
    private bool IsTrusted(DeviceEntry entry) =>
        _knownHosts is not null
        && _knownHosts.TryGet(entry.Name, out var pinned)
        && string.Equals(pinned, entry.Fingerprint, StringComparison.Ordinal);

    // ------------------------------------------------------------ 连接命令

    /// <summary>
    /// 发起一次连接:目录条目 → 钉扎校验(T8)→ 规划器拨号 → 确认对话框(首连 / 换名 / 重信)→ 交会话。
    /// 同一时刻只允许一次(单飞闸);结束(Active / Failed / Cancelled)后可再次发起。本方法不抛(错误都在状态里)。
    /// </summary>
    public Task ConnectAsync(DeviceRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (_phase is DeviceListPhase.Connecting or DeviceListPhase.Active)
        {
            _log.Warn($"忽略连接请求(当前状态 {_phase}):同一时刻只允许一次连接。");
            return Task.CompletedTask;
        }

        var cts = _connectCts = new CancellationTokenSource();
        SetPhase(DeviceListPhase.Connecting);
        return ConnectCoreAsync(row, cts);
    }

    private async Task ConnectCoreAsync(DeviceRow row, CancellationTokenSource cts)
    {
        try
        {
            NodeIdentity identity;
            try
            {
                identity = _identityProvider();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // 查看端身份 fail-closed(M2 口径):不自动重生成,如实报错
                _log.Error("读取查看端身份失败(fail-closed:不自动重生成)。", exception);
                FinishFailed($"连接失败:读取查看端身份失败(fail-closed:不自动重生成):{exception.Message}");
                return;
            }

            var flow = new ConnectFlow(_plannerFactory(), _knownHosts, _dialogs, _log);
            flow.Progress += message => SetStatus(message);
            var entry = row.Entry;
            var result = await flow.ConnectAsync(entry, identity, cts.Token).ConfigureAwait(true);
            switch (result)
            {
                case ConnectFlowResult.Reached reached:
                    _lastPathByFingerprint[entry.Fingerprint] = reached.PathDisplay;
                    SetPhase(DeviceListPhase.Active);
                    SetStatus($"已连接 {entry.Name} · {reached.PathDisplay}(耗时 {reached.Dial.Elapsed.TotalSeconds:0.#} s)");
                    Refresh();
                    SessionReady?.Invoke(entry, reached.Dial);
                    break;
                case ConnectFlowResult.Failed failed:
                    FinishFailed(failed.Message);
                    break;
                case ConnectFlowResult.Cancelled:
                    SetPhase(DeviceListPhase.Idle);
                    SetStatus("已取消连接。");
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(result), result, "未知的连接流程结局");
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            SetPhase(DeviceListPhase.Idle);
            SetStatus("已取消连接。");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Error("连接流程出现未预期异常。", exception);
            FinishFailed($"连接失败:{row.Name}(本端错误:{exception.Message})");
        }
        finally
        {
            if (ReferenceEquals(_connectCts, cts))
            {
                _connectCts = null;
            }

            cts.Dispose();
        }
    }

    /// <summary>取消进行中的连接(窗口关闭等);无连接进行时为空操作。</summary>
    public void CancelConnect()
    {
        if (_phase == DeviceListPhase.Connecting)
        {
            _connectCts?.Cancel();
        }
    }

    /// <summary>会话已结束(断开 / 远端结束):状态机回到 Idle,可再次发起连接。</summary>
    public void NotifySessionEnded()
    {
        if (_phase == DeviceListPhase.Active)
        {
            SetPhase(DeviceListPhase.Idle);
            SetStatus("未连接");
        }
    }

    // ------------------------------------------------------------ 状态与通知

    private void FinishFailed(string message)
    {
        SetPhase(DeviceListPhase.Failed);
        SetStatus(message);
        Refresh(); // 失败也可能带着目录变化(如设备下线):一并刷新
    }

    private void SetPhase(DeviceListPhase phase)
    {
        _phase = phase;
        RaisePropertyChanged(nameof(Phase));
    }

    private void SetStatus(string status)
    {
        _statusText = status;
        RaisePropertyChanged(nameof(StatusText));
    }

    private void RaisePropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
