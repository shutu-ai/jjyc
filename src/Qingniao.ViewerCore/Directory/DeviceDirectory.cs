using System.Net;
using Qingniao.LinkManager;

namespace Qingniao.ViewerCore.Directory;

/// <summary>
/// 设备目录与在线状态机(M3A-T4,查看端发现消费层):消费 <see cref="IMdnsDiscovery.PeerFound"/>,
/// 以<b>被控端服务身份指纹</b>为主键维护设备条目,产出 <see cref="DeviceEntry"/> 快照与
/// <see cref="Changed"/> 事件,并按 1s 节流批量落盘 devices.json(经注入的 <see cref="DeviceStore"/>)。
/// 查看端进程自持一个 mDNS 发现实例,本目录为其唯一去重编排层(发现本身不去重)。
/// </summary>
/// <remarks>
/// <para><b>身份模型(审批修订口径)</b>:条目主键与本机过滤一律用被控端服务身份指纹(per 机);
/// 查看端用户身份(per 用户)不进目录、不参与过滤——过滤只比自身服务指纹。显示名取 mDNS 实例名,
/// 不承担身份语义;同名不同指纹各自成条、互不覆盖(同名换绑不得静默换绑,Review Focus 1),
/// 显示名碰撞时各方加「-&lt;fp 前 4&gt;」后缀消歧。</para>
/// <para><b>地址合并口径(简报留白,取最简一致形)</b>:在线期重复通告按<b>并集</b>累积端点
/// (同一节点多网卡多次通告,旧端点保留到清扫过期);<b>离线后的重通告视作节点回归</b>,端点集
/// 整体重置为本次通告(旧地址已随离线过期),overlay 以本次通告为准(null 即清除);
/// 在线期通告缺 <c>ov</c> 时保留已知值。无指纹/指纹非法的通告(T3 归一为 null)不成条。</para>
/// <para><b>线程模型</b>:<see cref="IMdnsDiscovery.PeerFound"/> 在 mDNS 接收线程上同步回调——
/// 处理器只做内存合并与定时器排程,文件 I/O 一律在定时器回调(线程池)上完成。
/// <see cref="Changed"/> 在目录内部锁内同步触发:处理器必须快速返回、不得阻塞;mDNS 接收线程上
/// 尤其如此。同线程重入目录成员(如 <see cref="Snapshot"/>)安全(Monitor 可重入),跨线程等待
/// 目录锁会死锁——GUI 消费方应转发到自己的调度器。</para>
/// <para><b>生命周期</b>:同一时刻至多一个活动期(未 Stop 时重复 Start 抛
/// <see cref="InvalidOperationException"/>);Stop 后可再次 Start(目录自身无状态残留、可重启,
/// 供 T10 网卡变更后重建发现实例时复用);Stop 退订 + 冲刷排程中的落盘;
/// Dispose = Stop + 置释放标志,幂等。</para>
/// </remarks>
public sealed class DeviceDirectory : IAsyncDisposable
{
    /// <summary>默认离线判定时长:距最近通告 90s 即 Offline(可构造注入)。</summary>
    public static readonly TimeSpan DefaultOfflineAfter = TimeSpan.FromSeconds(90);

    /// <summary>周期清扫步长:30s。</summary>
    internal static readonly TimeSpan SweepStep = TimeSpan.FromSeconds(30);

    /// <summary>落盘节流窗:变更后 1s 批量写一次。</summary>
    internal static readonly TimeSpan PersistDelay = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly IMdnsDiscovery _discovery;
    private readonly TimeProvider _clock;
    private readonly DeviceStore _store;
    private readonly string _ownFingerprint;
    private readonly TimeSpan _offlineAfter;
    private readonly Dictionary<string, Peer> _peers = []; // key: 归一化指纹(小写)
    private ITimer? _sweepTimer;
    private ITimer? _persistTimer;
    private bool _dirty;
    private bool _persistScheduled;
    private bool _started;
    private bool _disposed;

    /// <summary>
    /// 目录内某条目发生变化(新建/合并/离线/显示名消歧变化)时触发,携带该条目变更后的完整快照。
    /// 在目录内部锁内同步触发(线程契约见 remarks);每次状态变化恰好一次,离线清扫批量变化时逐条触发。
    /// </summary>
    public event EventHandler<DeviceEntry>? Changed;

    /// <summary>
    /// 构造目录并载入 devices.json 缓存(缺文件/损坏按空);构造不发任何 <see cref="Changed"/> 事件,
    /// 订阅与清扫从 <see cref="StartAsync"/> 开始。
    /// </summary>
    /// <param name="discovery">查看端进程自持的 mDNS 发现实例。</param>
    /// <param name="clock">时钟:LastSeen、清扫与节流落盘全部取自它(测试注入假时钟)。</param>
    /// <param name="store">devices.json 存储(测试注入临时路径)。</param>
    /// <param name="ownFingerprint">自身服务身份指纹(per 机):命中者不入目录(本机过滤)。</param>
    /// <param name="offlineAfter">离线判定时长;null = <see cref="DefaultOfflineAfter"/>(90s)。</param>
    /// <exception cref="ArgumentNullException">任一必注入依赖为 null。</exception>
    /// <exception cref="ArgumentException">自身指纹不是 16 个十六进制字符。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offlineAfter"/> 非正。</exception>
    public DeviceDirectory(
        IMdnsDiscovery discovery,
        TimeProvider clock,
        DeviceStore store,
        string ownFingerprint,
        TimeSpan? offlineAfter = null)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(store);
        _ownFingerprint = TryNormalizeFingerprint(ownFingerprint)
            ?? throw new ArgumentException("自身指纹应为 16 个十六进制字符。", nameof(ownFingerprint));
        _offlineAfter = offlineAfter ?? DefaultOfflineAfter;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_offlineAfter, TimeSpan.Zero);
        _discovery = discovery;
        _clock = clock;
        _store = store;
        SeedFromStore();
    }

    /// <summary>
    /// 启动目录:订阅 <see cref="IMdnsDiscovery.PeerFound"/>、排程周期清扫。只允许调用一次;
    /// 启动前到达的通告(不会发生——未订阅)不补收。
    /// </summary>
    /// <exception cref="InvalidOperationException">已启动过。</exception>
    /// <exception cref="ObjectDisposedException">已释放。</exception>
    public void StartAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_gate)
        {
            if (_started)
            {
                throw new InvalidOperationException("DeviceDirectory 已启动,不可重复 StartAsync。");
            }

            _started = true;
            _discovery.PeerFound += OnPeerFound; // 先订阅再计时:订阅期间不丢事件
            _sweepTimer = _clock.CreateTimer(OnSweepTick, this, SweepStep, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// 停止目录:退订 PeerFound、停清扫与落盘定时器,<b>并冲刷排程中的变更</b>(graceful 停用不丢
    /// 已发生的状态变化)。幂等;未启动或已释放时直接返回。
    /// </summary>
    public void StopAsync()
    {
        lock (_gate)
        {
            if (!_started || _disposed)
            {
                return;
            }

            _started = false;
            _discovery.PeerFound -= OnPeerFound;
        }

        FlushPendingPersist();
        _sweepTimer?.Dispose();
        _sweepTimer = null;
        _persistTimer?.Dispose();
        _persistTimer = null;
    }

    /// <summary>当前全部条目的不可变快照(按显示名、指纹序稳定排序);每次调用返回独立列表。</summary>
    public IReadOnlyList<DeviceEntry> Snapshot()
    {
        lock (_gate)
        {
            return [.. _peers
                .Select(pair => BuildEntry(pair.Key, pair.Value))
                .OrderBy(entry => entry.Name, StringComparer.Ordinal)
                .ThenBy(entry => entry.Fingerprint, StringComparer.Ordinal)];
        }
    }

    /// <summary>停止并释放目录(冲刷排程中的落盘)。幂等;无异步资源,同步收尾。</summary>
    public ValueTask DisposeAsync()
    {
        StopAsync();
        lock (_gate)
        {
            _disposed = true;
        }

        return ValueTask.CompletedTask;
    }

    // ------------------------------------------------------------ 通告合入

    /// <summary>PeerFound 同步回调(mDNS 接收线程):归一指纹、过滤本机,其余锁内合入并广播。</summary>
    private void OnPeerFound(object? sender, PeerDiscovered e)
    {
        var fingerprint = TryNormalizeFingerprint(e.Fingerprint);
        if (fingerprint is null || fingerprint == _ownFingerprint)
        {
            return; // 无指纹/指纹非法(T3 归一为 null)不成条;自身服务指纹不入目录(审批修订口径)
        }

        lock (_gate)
        {
            if (!_started || _disposed)
            {
                return; // 停止竞态:退订前的最后事件,放弃
            }

            MergePeer(fingerprint, e);
            var changed = CollectChangedEntries();
            if (changed.Count > 0)
            {
                MarkDirty();
                foreach (var entry in changed)
                {
                    Changed?.Invoke(this, entry);
                }
            }
        }
    }

    /// <summary>把一条通告合入目录(锁内):新条/离线回归重置端点集,在线期并集累积(口径见 remarks)。</summary>
    private void MergePeer(string fingerprint, PeerDiscovered announcement)
    {
        var endpoint = new IPEndPoint(announcement.Address, announcement.SessionPort);
        var now = _clock.GetUtcNow();
        if (!_peers.TryGetValue(fingerprint, out var peer))
        {
            _peers[fingerprint] = new Peer
            {
                RawName = announcement.NodeName,
                SessionPort = announcement.SessionPort,
                OverlayAddress = announcement.OverlayAddress,
                LanEndpoints = [endpoint],
                LastSeen = now,
                State = DevicePresence.Online,
            };
            return;
        }

        peer.RawName = announcement.NodeName;
        peer.SessionPort = announcement.SessionPort;
        peer.LastSeen = now;
        if (peer.State == DevicePresence.Offline)
        {
            // 回归:端点集整体重置为本次通告;overlay 以本次为准(null 即清除)
            peer.OverlayAddress = announcement.OverlayAddress;
            peer.LanEndpoints = [endpoint];
            peer.State = DevicePresence.Online;
        }
        else
        {
            // 在线期:并集累积(多网卡多次通告),旧端点保留到清扫过期;通告缺 ov 时保留已知值
            if (announcement.OverlayAddress is not null)
            {
                peer.OverlayAddress = announcement.OverlayAddress;
            }

            if (!peer.LanEndpoints.Contains(endpoint))
            {
                peer.LanEndpoints = [.. peer.LanEndpoints, endpoint];
            }
        }
    }

    /// <summary>
    /// 周期清扫(锁内,30s 单发自续):LastSeen 超过 OfflineAfter 的在线条目标 Offline。
    /// 离线条目仍列出(在线状态可见),名字碰撞随之延续。
    /// </summary>
    private void OnSweepTick(object? state)
    {
        lock (_gate)
        {
            if (!_started || _disposed)
            {
                return; // 停止竞态:不再续期
            }

            var now = _clock.GetUtcNow();
            foreach (var (fingerprint, peer) in _peers)
            {
                if (peer.State == DevicePresence.Online && now - peer.LastSeen >= _offlineAfter)
                {
                    peer.State = DevicePresence.Offline;
                }
            }

            var changed = CollectChangedEntries();
            if (changed.Count > 0)
            {
                MarkDirty();
                foreach (var entry in changed)
                {
                    Changed?.Invoke(this, entry);
                }
            }

            _sweepTimer!.Change(SweepStep, Timeout.InfiniteTimeSpan); // 单发自续
        }
    }

    /// <summary>与上次发布态比较,收集发生变化的条目并更新发布态(锁内;新条目必发)。</summary>
    private List<DeviceEntry> CollectChangedEntries()
    {
        var changed = new List<DeviceEntry>();
        foreach (var (fingerprint, peer) in _peers)
        {
            var entry = BuildEntry(fingerprint, peer);
            if (!Equals(peer.Published, entry))
            {
                peer.Published = entry;
                changed.Add(entry);
            }
        }

        return changed;
    }

    // ------------------------------------------------------------ 落盘节流

    /// <summary>变更发生(锁内):置脏并按 1s 节流排程批量写(窗口内多次变更合并为一次写)。</summary>
    private void MarkDirty()
    {
        _dirty = true;
        if (_persistScheduled)
        {
            return;
        }

        _persistScheduled = true;
        _persistTimer ??= _clock.CreateTimer(OnPersistTick, this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _persistTimer.Change(PersistDelay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>落盘定时器回调(线程池):锁内取整快照,锁外写文件(持锁不做 I/O)。</summary>
    private void OnPersistTick(object? state)
    {
        IReadOnlyList<DeviceEntry> entries;
        lock (_gate)
        {
            _persistScheduled = false;
            if (!_dirty || _disposed)
            {
                return;
            }

            _dirty = false;
            entries = BuildPersistSnapshot();
        }

        TrySave(entries, "落盘失败(下次变更将重试)");
    }

    /// <summary>冲刷排程中的变更(StopAsync 调用):有脏数据即同步写一次,不再等 1s 窗口。</summary>
    private void FlushPendingPersist()
    {
        IReadOnlyList<DeviceEntry>? entries;
        lock (_gate)
        {
            if (!_dirty)
            {
                return;
            }

            _dirty = false;
            _persistScheduled = false;
            entries = BuildPersistSnapshot();
        }

        TrySave(entries, "停用冲刷失败(下次变更将重试)");
    }

    /// <summary>全量落盘快照(锁内):原始实例名形态,显示名/指纹序稳定排序。</summary>
    private List<DeviceEntry> BuildPersistSnapshot() => [.. _peers
        .Select(pair => BuildPersistEntry(pair.Key, pair.Value))
        .OrderBy(entry => entry.Name, StringComparer.Ordinal)
        .ThenBy(entry => entry.Fingerprint, StringComparer.Ordinal)];

    /// <summary>尽力落盘:缓存 I/O 失败不阻断目录(本次批次丢弃,下一次变更即整快照重写,发现可完整重建)。</summary>
    private void TrySave(IReadOnlyList<DeviceEntry> entries, string failureLabel)
    {
        try
        {
            _store.Save(entries);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[qng] devices.json {failureLabel}:{exception.Message}");
        }
    }

    // ------------------------------------------------------------ 条目构建

    /// <summary>构建对外条目:显示名按当前碰撞集合重算(锁内)。端点数组与发布态共享实例(值相等语义)。</summary>
    private DeviceEntry BuildEntry(string fingerprint, Peer peer) =>
        new(
            fingerprint,
            DisplayNameOf(fingerprint, peer),
            peer.SessionPort,
            peer.LanEndpoints,
            peer.OverlayAddress,
            peer.LastSeen,
            peer.State);

    /// <summary>构建落盘条目:Name 用原始实例名(无显示名后缀),载入后由目录重算碰撞。</summary>
    private DeviceEntry BuildPersistEntry(string fingerprint, Peer peer) =>
        new(
            fingerprint,
            peer.RawName,
            peer.SessionPort,
            peer.LanEndpoints,
            peer.OverlayAddress,
            peer.LastSeen,
            peer.State);

    /// <summary>显示名:原始实例名;同一原始名被 ≥2 个指纹占用时,各方加「-&lt;fp 前 4&gt;」后缀消歧
    /// (顺序无关——后缀的存在与否只取决于碰撞是否成立,不取决于到达先后)。</summary>
    private string DisplayNameOf(string fingerprint, Peer peer)
    {
        var collisions = 0;
        foreach (var other in _peers.Values)
        {
            if (other.RawName == peer.RawName && ++collisions >= 2)
            {
                return $"{peer.RawName}-{fingerprint[..4]}";
            }
        }

        return peer.RawName;
    }

    // ------------------------------------------------------------ 载入缓存

    /// <summary>载入 devices.json 缓存(构造时):缺文件/损坏按空;缓存中的本机指纹条目同样过滤;
    /// 上次会话留下的「在线」条目若 LastSeen 已超 OfflineAfter,载入即离线(不得虚显在线)。</summary>
    private void SeedFromStore()
    {
        var now = _clock.GetUtcNow();
        foreach (var entry in _store.Load())
        {
            var fingerprint = TryNormalizeFingerprint(entry.Fingerprint);
            if (fingerprint is null || fingerprint == _ownFingerprint)
            {
                continue;
            }

            var state = entry.State == DevicePresence.Online && now - entry.LastSeen >= _offlineAfter
                ? DevicePresence.Offline
                : entry.State;
            _peers[fingerprint] = new Peer
            {
                RawName = entry.Name,
                SessionPort = entry.SessionPort,
                OverlayAddress = entry.OverlayAddress,
                LanEndpoints = [.. entry.LanEndpoints],
                LastSeen = entry.LastSeen,
                State = state,
            };
        }
    }

    /// <summary>指纹契约:16 个十六进制字符,归一为小写(与 TrustList/T3 同口径);非法返回 null。</summary>
    private static string? TryNormalizeFingerprint(string? fingerprint)
    {
        if (fingerprint is null)
        {
            return null;
        }

        var trimmed = fingerprint.Trim();
        return trimmed.Length == 16 && trimmed.All(Uri.IsHexDigit) ? trimmed.ToLowerInvariant() : null;
    }

    /// <summary>目录内部条目状态(可变);对外只以不可变 <see cref="DeviceEntry"/> 快照出镜。</summary>
    private sealed class Peer
    {
        /// <summary>原始实例名(无显示名碰撞后缀)。</summary>
        public required string RawName { get; set; }

        public required int SessionPort { get; set; }

        public required string? OverlayAddress { get; set; }

        /// <summary>LAN 端点数组(合并时整体替换,不原地改——已发布的条目快照保持值稳定)。</summary>
        public required IPEndPoint[] LanEndpoints { get; set; }

        public required DateTimeOffset LastSeen { get; set; }

        public required DevicePresence State { get; set; }

        /// <summary>最近一次经 <see cref="Changed"/> 发布的快照(变更检测基准)。</summary>
        public DeviceEntry? Published { get; set; }
    }
}
