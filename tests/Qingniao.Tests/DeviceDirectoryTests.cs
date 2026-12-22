using System.Net;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using Qingniao.Core.Security;
using Qingniao.LinkManager;
using Qingniao.ViewerCore.Directory;

namespace Qingniao.Tests;

/// <summary>
/// 设备目录与在线状态机(M3A-T4 Step 1)单元测试。全部离线,假时钟驱动清扫与节流落盘:
/// <list type="bullet">
/// <item>(a) 首次通告 → Online 条目,字段逐项;</item>
/// <item>(b) 同指纹重复通告合并:地址并集去重、LastSeen/名字更新,不产生重复条目;</item>
/// <item>(c) 同名不同指纹:两条并存不覆盖,显示名碰撞加「-&lt;fp 前 4&gt;」后缀;</item>
/// <item>(d) 假时钟推进 90s(30s 步长清扫)→ Offline;再通告 → Online(离线后重通告按新地址重置端点集);</item>
/// <item>(e) 自身服务指纹过滤:本机通告不进目录;</item>
/// <item>(f) devices.json 落盘往返逐字段相等 + 受限 ACL 断言(AclFile.HasFullControlAcl:文件与其所在
/// 目录均须禁继承三主体 FullControl);目录变更节流 1s 批量写、StopAsync 冲刷;</item>
/// <item>容量与驱逐:超驱逐期限的 Offline 条目清扫移除;容量满先逐最旧 Offline、无 Offline 拒绝新条目;</item>
/// <item>无指纹通告(T3 归一为 null)跳过,不成条。</item>
/// </list>
/// </summary>
public class DeviceDirectoryTests : IDisposable
{
    private const string OwnFingerprint = "ffffffffffffffff";
    private const string FingerprintA = "0123456789abcdef";
    private const string FingerprintB = "fedcba9876543210";
    private const string FingerprintC = "1111111111111111";

    private readonly string _tempDir;
    private readonly FakeTimeProvider _clock = new();
    private readonly FakeDiscovery _discovery = new();
    private readonly CountingStore _store;

    public DeviceDirectoryTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("jjyc-devdir-test-").FullName;
        _store = new CountingStore(Path.Combine(_tempDir, "devices.json"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ------------------------------------------------------- (a) 首次通告

    [Fact]
    public async Task FirstAnnouncement_CreatesOnlineEntry_WithAllFields()
    {
        await using var directory = NewDirectory();
        var changed = new List<DeviceEntry>();
        directory.Changed += (_, entry) => changed.Add(entry);
        directory.StartAsync();

        var announcedAt = _clock.GetUtcNow();
        _discovery.Fire(new PeerDiscovered(
            "DESKTOP-ABC", IPAddress.Parse("192.168.1.10"), Port: 13380,
            Fingerprint: FingerprintA, SessionPort: 13381, OverlayAddress: "200:abcd::1"));

        var snapshot = directory.Snapshot();
        var entry = Assert.Single(snapshot);
        Assert.Equal(FingerprintA, entry.Fingerprint);
        Assert.Equal("DESKTOP-ABC", entry.Name);
        Assert.Equal(13381, entry.SessionPort);
        var endpoint = Assert.Single(entry.LanEndpoints);
        Assert.Equal(IPAddress.Parse("192.168.1.10"), endpoint.Address);
        Assert.Equal(13381, endpoint.Port); // LAN 端点端口 = 会话端口(查看端连接目标)
        Assert.Equal("200:abcd::1", entry.OverlayAddress);
        Assert.Equal(announcedAt, entry.LastSeen);
        Assert.Equal(DevicePresence.Online, entry.State);
        var changedEntry = Assert.Single(changed);
        Assert.Equal(entry, changedEntry); // 端点数组共享实例(值相等语义),事件与快照一致
    }

    // ------------------------------------------------- (b) 同指纹重复通告

    [Fact]
    public async Task SameFingerprintRepeatedAnnouncements_MergeIntoOneEntry()
    {
        await using var directory = NewDirectory();
        directory.StartAsync();

        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.10"));
        _clock.Advance(TimeSpan.FromSeconds(5));
        var secondAt = _clock.GetUtcNow();
        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.20"));
        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.10")); // 重复地址不再并入

        var snapshot = directory.Snapshot();
        var entry = Assert.Single(snapshot);
        Assert.Equal(2, entry.LanEndpoints.Count); // 并集去重,旧端点不丢
        Assert.Equal("192.168.1.10", entry.LanEndpoints[0].Address.ToString());
        Assert.Equal("192.168.1.20", entry.LanEndpoints[1].Address.ToString());
        Assert.Equal(secondAt, entry.LastSeen); // LastSeen 随最新通告推进
        Assert.Equal(DevicePresence.Online, entry.State);
    }

    [Fact]
    public async Task SameFingerprintReannouncement_UpdatesDisplayName()
    {
        await using var directory = NewDirectory();
        directory.StartAsync();

        _discovery.Fire(Peer(FingerprintA, "旧名", "192.168.1.10"));
        _discovery.Fire(Peer(FingerprintA, "新名", "192.168.1.10"));

        var entry = Assert.Single(directory.Snapshot());
        Assert.Equal("新名", entry.Name);
    }

    [Fact]
    public async Task OfflineEntry_ReAnnounced_EndpointSetReplacedWithFreshAnnouncement()
    {
        // 地址合并口径(简报留白,取最简一致形):在线期并集累积;离线后的重通告视为节点回归,
        // 端点集整体重置为本次通告(旧地址已随离线过期,不再保留)。
        await using var directory = NewDirectory();
        directory.StartAsync();
        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.10"));

        AdvanceOneSweep(_clock, 3); // 30s 步长 × 3 = 90s → Offline
        Assert.Equal(DevicePresence.Offline, Assert.Single(directory.Snapshot()).State);

        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.99"));

        var entry = Assert.Single(directory.Snapshot());
        Assert.Equal(DevicePresence.Online, entry.State);
        var endpoint = Assert.Single(entry.LanEndpoints);
        Assert.Equal("192.168.1.99", endpoint.Address.ToString());
    }

    // --------------------------------------------- (c) 同名不同指纹并存

    [Fact]
    public async Task SameNameDifferentFingerprints_CoexistWithoutOverwrite()
    {
        await using var directory = NewDirectory();
        directory.StartAsync();

        _discovery.Fire(Peer(FingerprintA, "PC", "192.168.1.10"));
        _discovery.Fire(Peer(FingerprintB, "PC", "192.168.1.20"));

        var snapshot = directory.Snapshot();
        Assert.Equal(2, snapshot.Count);
        var entryA = Assert.Single(snapshot, e => e.Fingerprint == FingerprintA);
        var entryB = Assert.Single(snapshot, e => e.Fingerprint == FingerprintB);
        // 显示名碰撞:各自加「-<fp 前 4>」后缀,互不覆盖、无身份语义
        Assert.Equal("PC-0123", entryA.Name);
        Assert.Equal("PC-fedc", entryB.Name);
        Assert.Equal("192.168.1.10", entryA.LanEndpoints.Single().Address.ToString());
        Assert.Equal("192.168.1.20", entryB.LanEndpoints.Single().Address.ToString());
    }

    [Fact]
    public async Task Collision_BothPeersOffline_EntriesStillListedWithSuffixes()
    {
        // 离线条目仍列出(在线状态可见),名字碰撞随之延续:后缀保留,不因离线而改变显示
        await using var directory = NewDirectory();
        directory.StartAsync();
        _discovery.Fire(Peer(FingerprintA, "PC", "192.168.1.10"));
        _discovery.Fire(Peer(FingerprintB, "PC", "192.168.1.20"));
        Assert.Equal(2, directory.Snapshot().Count);

        AdvanceOneSweep(_clock, 3); // 90s 清扫
        Assert.All(directory.Snapshot(), entry => Assert.Equal(DevicePresence.Offline, entry.State));
        Assert.Equal("PC-0123", directory.Snapshot()[0].Name);
        Assert.Equal("PC-fedc", directory.Snapshot()[1].Name);
    }

    // ------------------------------------- (d) 假时钟 Offline 清扫与回归

    [Fact]
    public async Task OfflineAfterElapsed_EntryMarkedOffline_ReannounceMarksOnline()
    {
        await using var directory = NewDirectory();
        var changed = new List<DeviceEntry>();
        directory.Changed += (_, entry) => changed.Add(entry);
        directory.StartAsync();
        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.10"));

        AdvanceOneSweep(_clock, 2); // 60s:未超 90s,仍在线
        Assert.Equal(DevicePresence.Online, Assert.Single(directory.Snapshot()).State);

        AdvanceOneSweep(_clock, 1); // 90s:恰达 OfflineAfter → Offline
        var entry = Assert.Single(directory.Snapshot());
        Assert.Equal(DevicePresence.Offline, entry.State);
        Assert.Equal(DevicePresence.Offline, Assert.Single(changed, e => e.State == DevicePresence.Offline).State);

        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.10"));
        Assert.Equal(DevicePresence.Online, Assert.Single(directory.Snapshot()).State);
    }

    [Fact]
    public async Task OfflineSweep_KeepsFreshEntriesOnline()
    {
        await using var directory = NewDirectory();
        directory.StartAsync();
        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.10"));

        AdvanceOneSweep(_clock, 2); // 60s
        _clock.Advance(TimeSpan.FromSeconds(35)); // 期间有新通告刷新 LastSeen
        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.10"));
        AdvanceOneSweep(_clock, 2); // 距最后通告仅 ~65s,不得误判离线

        Assert.Equal(DevicePresence.Online, Assert.Single(directory.Snapshot()).State);
    }

    // ------------------------------------------------- (e) 自身指纹过滤

    [Fact]
    public async Task OwnFingerprint_IsFilteredOutOfDirectory()
    {
        await using var directory = NewDirectory();
        var changed = new List<DeviceEntry>();
        directory.Changed += (_, entry) => changed.Add(entry);
        directory.StartAsync();

        // 本机服务指纹的通告(大小写差异亦须命中过滤)不得进目录
        _discovery.Fire(Peer(OwnFingerprint.ToUpperInvariant(), Environment.MachineName, "192.168.1.1"));
        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.10"));

        var entry = Assert.Single(directory.Snapshot());
        Assert.Equal(FingerprintA, entry.Fingerprint);
        Assert.DoesNotContain(changed, e => e.Fingerprint.Equals(OwnFingerprint, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AnnouncementWithoutFingerprint_IsSkipped()
    {
        // T3 读侧契约:TXT 缺 fp/畸形 fp 归一为 null(旧版本对端)——目录无法立键,跳过不成条
        await using var directory = NewDirectory();
        directory.StartAsync();

        _discovery.Fire(new PeerDiscovered("legacy-peer", IPAddress.Parse("192.168.1.50"), 13380));

        Assert.Empty(directory.Snapshot());
    }

    // ------------------------------------------------- (f) 落盘与节流

    [Fact]
    public void DeviceStore_RoundTrip_PreservesAllFields()
    {
        var store = new DeviceStore(Path.Combine(_tempDir, "roundtrip.json"));
        var entries = new[]
        {
            new DeviceEntry(
                FingerprintA, "PC-A", 13381,
                new IPEndPoint[] { new(IPAddress.Parse("192.168.1.10"), 13381), new(IPAddress.Parse("fe80::1"), 13381) },
                "200:abcd::1", new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero), DevicePresence.Online),
            new DeviceEntry(
                FingerprintB, "PC-B", 0,
                new IPEndPoint[] { new(IPAddress.Parse("10.0.0.5"), 0) },
                null, new DateTimeOffset(2026, 1, 1, 7, 30, 0, TimeSpan.Zero), DevicePresence.Offline),
        };

        store.Save(entries);
        var loaded = store.Load();

        Assert.Equal(2, loaded.Count);
        for (var i = 0; i < entries.Length; i++)
        {
            var expected = entries[i];
            var actual = loaded[i];
            Assert.Equal(expected.Fingerprint, actual.Fingerprint);
            Assert.Equal(expected.Name, actual.Name);
            Assert.Equal(expected.SessionPort, actual.SessionPort);
            Assert.Equal(expected.LanEndpoints.Count, actual.LanEndpoints.Count);
            for (var j = 0; j < expected.LanEndpoints.Count; j++)
            {
                Assert.Equal(expected.LanEndpoints[j], actual.LanEndpoints[j]);
            }

            Assert.Equal(expected.OverlayAddress, actual.OverlayAddress);
            Assert.Equal(expected.LastSeen, actual.LastSeen);
            Assert.Equal(expected.State, actual.State);
        }
    }

    [Fact]
    public void DeviceStore_Load_MissingOrCorruptFile_YieldsEmpty()
    {
        var store = new DeviceStore(Path.Combine(_tempDir, "absent.json"));
        Assert.Empty(store.Load()); // 缺文件 = 空目录(缓存语义)

        var corruptPath = Path.Combine(_tempDir, "corrupt.json");
        File.WriteAllText(corruptPath, "{ not json ");
        Assert.Empty(new DeviceStore(corruptPath).Load()); // 损坏缓存 = 空,不抛(可由发现重建)
    }

    [Fact]
    [SupportedOSPlatform("windows")] // ACL 状态断言为 Windows 专属 API(项目硬约束:Windows-only)
    public void DeviceStore_SaveTwice_SecondSaveOverwritesFirst()
    {
        // R15 回归钉:AclFile.WriteWithAcl 是 create-once 契约(目标已存在即静默让位),
        // 高频覆写的 devices.json 须走 WriteTempWithAcl + Move(overwrite:true) 原子替换——
        // 第二次保存必须真实覆盖首存内容,而非静默 no-op。
        var filePath = Path.Combine(_tempDir, "overwrite.json");
        var store = new DeviceStore(filePath);
        store.Save(
        [
            new DeviceEntry(
                FingerprintA, "PC-A", 13381,
                new IPEndPoint[] { new(IPAddress.Parse("192.168.1.10"), 13381) },
                null, new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero), DevicePresence.Online),
        ]);

        store.Save(
        [
            new DeviceEntry(
                FingerprintA, "PC-A-改名", 13390,
                new IPEndPoint[] { new(IPAddress.Parse("192.168.1.99"), 13390) },
                "200:abcd::1", new DateTimeOffset(2026, 1, 1, 9, 30, 0, TimeSpan.Zero), DevicePresence.Offline),
        ]);

        var entry = Assert.Single(store.Load()); // 重新从磁盘载入:得到的是 v2 而非 v1
        Assert.Equal(FingerprintA, entry.Fingerprint);
        Assert.Equal("PC-A-改名", entry.Name);
        Assert.Equal(13390, entry.SessionPort);
        var endpoint = Assert.Single(entry.LanEndpoints);
        Assert.Equal(IPAddress.Parse("192.168.1.99"), endpoint.Address);
        Assert.Equal(13390, endpoint.Port);
        Assert.Equal("200:abcd::1", entry.OverlayAddress);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 9, 30, 0, TimeSpan.Zero), entry.LastSeen);
        Assert.Equal(DevicePresence.Offline, entry.State);

        Assert.True(AclFile.HasFullControlAcl(filePath), "覆写落位后的 devices.json 须仍为受限 ACL");
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp")); // 临时文件不残留
    }

    [Fact]
    public async Task Directory_Persist_ThrottledToOneWritePerSecond_Batched()
    {
        await using var directory = NewDirectory();
        directory.StartAsync();

        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.10"));
        _clock.Advance(TimeSpan.FromMilliseconds(300));
        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.20"));
        _clock.Advance(TimeSpan.FromMilliseconds(300));
        _discovery.Fire(Peer(FingerprintB, "PC-B", "192.168.1.30"));
        Assert.Equal(0, _store.SaveCount); // 1s 窗口内不落盘

        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, _store.SaveCount); // 批量:三次变更一次写
        Assert.Equal(2, _store.LastSaved!.Count);

        _discovery.Fire(Peer(FingerprintB, "PC-B", "192.168.1.31"));
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, _store.SaveCount); // 下一窗口再写
    }

    [Fact]
    public async Task Directory_StopAsync_FlushesPendingChanges()
    {
        await using var directory = NewDirectory();
        directory.StartAsync();
        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.10"));
        Assert.Equal(0, _store.SaveCount);

        directory.StopAsync();

        Assert.Equal(1, _store.SaveCount); // 停止即冲刷,已排程变更不丢
    }

    [Fact]
    [SupportedOSPlatform("windows")] // ACL 状态断言为 Windows 专属 API(项目硬约束:Windows-only)
    public async Task Directory_WritesDevicesJson_ThroughInjectedStore()
    {
        var filePath = Path.Combine(_tempDir, "wired.json");
        var store = new DeviceStore(filePath);
        await using var directory = new DeviceDirectory(_discovery, _clock, store, OwnFingerprint);
        directory.StartAsync();
        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.10"));

        _clock.Advance(TimeSpan.FromSeconds(1));

        Assert.True(File.Exists(filePath));
        // 受限 ACL 断言(简报 (f)):devices.json 文件与其所在目录均须禁继承、三主体 FullControl
        Assert.True(AclFile.HasFullControlAcl(filePath), "devices.json 文件须为受限 ACL");
        Assert.True(
            AclFile.HasFullControlAcl(new DirectoryInfo(_tempDir).GetAccessControl()),
            "devices.json 所在目录须为受限 ACL");
        var loaded = store.Load();
        var entry = Assert.Single(loaded);
        Assert.Equal(FingerprintA, entry.Fingerprint);
        Assert.Equal("PC-A", entry.Name); // 无碰撞:存取皆为原始实例名
    }

    // ------------------------------------------------- 载入目录缓存

    [Fact]
    public async Task Directory_SeedsFromStore_StaleEntriesLoadOffline()
    {
        var lastSeen = _clock.GetUtcNow() - TimeSpan.FromHours(2);
        _store.Save(
        [
            new DeviceEntry(
                FingerprintA, "PC-A", 13381,
                new IPEndPoint[] { new(IPAddress.Parse("192.168.1.10"), 13381) },
                null, lastSeen, DevicePresence.Online), // 上次会话留下「在线」缓存
        ]);

        await using var directory = NewDirectory();

        var entry = Assert.Single(directory.Snapshot());
        Assert.Equal(DevicePresence.Offline, entry.State); // LastSeen 已超 OfflineAfter → 载入即离线
        Assert.Equal(lastSeen, entry.LastSeen);
    }

    [Fact]
    public async Task Directory_SeededFromStore_MergesSubsequentAnnouncements()
    {
        // 缓存 LastSeen 距今 60s(< 90s OfflineAfter)→ 载入为在线;在线期通告按并集合并,缺 ov 保留已知值
        _store.Save(
        [
            new DeviceEntry(
                FingerprintA, "PC-A", 13381,
                new IPEndPoint[] { new(IPAddress.Parse("192.168.1.10"), 13381) },
                "200:abcd::1", _clock.GetUtcNow() - TimeSpan.FromSeconds(60), DevicePresence.Online),
        ]);
        await using var directory = NewDirectory();
        Assert.Equal(DevicePresence.Online, Assert.Single(directory.Snapshot()).State);
        directory.StartAsync();

        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.20"));

        var entry = Assert.Single(directory.Snapshot());
        Assert.Equal(2, entry.LanEndpoints.Count);
        Assert.Equal("200:abcd::1", entry.OverlayAddress);
    }

    [Fact]
    public async Task Snapshot_ReturnsFreshCopy_OrderedStably()
    {
        await using var directory = NewDirectory();
        directory.StartAsync();
        _discovery.Fire(Peer(FingerprintB, "Z-PC", "192.168.1.20"));
        _discovery.Fire(Peer(FingerprintA, "A-PC", "192.168.1.10"));

        var first = directory.Snapshot();
        Assert.Equal("A-PC", first[0].Name); // 显示名序,指纹次序定稳
        Assert.Equal("Z-PC", first[1].Name);

        _discovery.Fire(Peer(FingerprintB, "Z-PC", "192.168.1.21")); // 目录状态继续推进
        Assert.Equal(2, first.Count); // 既有快照不受后续变更影响(独立副本)
        Assert.Equal(2, directory.Snapshot().Count); // 追加通告只是并地址,不增条目
    }

    [Fact]
    public async Task StartAsync_Twice_Throws()
    {
        await using var directory = NewDirectory();
        directory.StartAsync();
        Assert.Throws<InvalidOperationException>(directory.StartAsync);
    }

    [Fact]
    public async Task StartAsync_AfterStopAsync_ResubscribesSameDiscovery_InstanceLevelMechanicsOnly()
    {
        // 仅钉实例级 Start/Stop 机械行为(退订后能再订阅同一 discovery 实例,重复启动护栏生效)。
        // 注意:这不是 T10 的生产重建形态——discovery 注入后不可换,若其已 Stop 则再 Start 会静默
        // 失效(mDNS 库限制)。T10 的正确形态 = Dispose 本目录 + 以新发现实例构造新目录
        // (构造自动从 devices.json 重播种),见 DeviceDirectory 类注释「生命周期」。
        await using var directory = NewDirectory();
        directory.StartAsync();
        _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.10"));
        Assert.Single(directory.Snapshot());
        directory.StopAsync();
        directory.StartAsync();

        _discovery.Fire(Peer(FingerprintB, "PC-B", "192.168.1.20"));

        Assert.Equal(2, directory.Snapshot().Count); // 退订/再订阅均生效
    }

    [Fact]
    public async Task EvictionAfter_DropsStaleOfflineEntries()
    {
        var directory = new DeviceDirectory(
            _discovery, _clock, _store, OwnFingerprint,
            offlineAfter: TimeSpan.FromSeconds(30),
            evictionAfter: TimeSpan.FromSeconds(45));
        await using (directory)
        {
            var changed = new List<DeviceEntry>();
            directory.Changed += (_, entry) => changed.Add(entry);
            directory.StartAsync();
            _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.10"));

            AdvanceOneSweep(_clock, 1); // t30:超 offlineAfter → Offline,仍在驱逐期限内 → 列出
            var entry = Assert.Single(directory.Snapshot());
            Assert.Equal(DevicePresence.Offline, entry.State);

            AdvanceOneSweep(_clock, 1); // t60:LastSeen 距今 60s ≥ 45s → 整体移除
            Assert.Empty(directory.Snapshot());
            // 移除不经 Changed 通知:事件里只有 t30 的 Offline 转变
            Assert.Equal(DevicePresence.Offline,
                Assert.Single(changed, e => e.Fingerprint == FingerprintA && e.State == DevicePresence.Offline).State);
        }
    }

    [Fact]
    public async Task CapacityCap_EvictsOldestOfflineFirst_RefusesNewWhenNoOffline()
    {
        var directory = new DeviceDirectory(
            _discovery, _clock, _store, OwnFingerprint,
            offlineAfter: TimeSpan.FromSeconds(30),
            capacity: 2);
        await using (directory)
        {
            var changed = new List<DeviceEntry>();
            directory.Changed += (_, entry) => changed.Add(entry);
            directory.StartAsync();
            _discovery.Fire(Peer(FingerprintA, "PC-A", "192.168.1.10"));
            _discovery.Fire(Peer(FingerprintB, "PC-B", "192.168.1.20"));
            Assert.Equal(2, directory.Snapshot().Count);

            _discovery.Fire(Peer(FingerprintC, "PC-C", "192.168.1.30")); // 容量满且全在线 → 拒绝新条目
            Assert.Equal(2, directory.Snapshot().Count);
            Assert.DoesNotContain(changed, e => e.Fingerprint == FingerprintC);
            Assert.DoesNotContain(directory.Snapshot(), e => e.Fingerprint == FingerprintC);

            AdvanceOneSweep(_clock, 1); // t30:A、B 转 Offline(真变化,先广播)
            Assert.All(directory.Snapshot(), e => Assert.Equal(DevicePresence.Offline, e.State));

            _discovery.Fire(Peer(FingerprintC, "PC-C", "192.168.1.30")); // 有 Offline 可逐:逐最旧(A、B 同刻,按指纹序逐 A)
            var snapshot = directory.Snapshot();
            Assert.Equal(2, snapshot.Count);
            Assert.DoesNotContain(snapshot, e => e.Fingerprint == FingerprintA); // 最旧 Offline 被逐
            Assert.Single(snapshot, e => e.Fingerprint == FingerprintB);
            Assert.Single(snapshot, e => e.Fingerprint == FingerprintC && e.State == DevicePresence.Online);
        }
    }

    // ------------------------------------------------------- 助手与假件

    private DeviceDirectory NewDirectory() =>
        new(_discovery, _clock, _store, OwnFingerprint);

    /// <summary>构造一条指向指定 IPv4 地址的通告(会话端口固定 13381)。</summary>
    private static PeerDiscovered Peer(string fingerprint, string nodeName, string ipv4) =>
        new(nodeName, IPAddress.Parse(ipv4), Port: 13380,
            Fingerprint: fingerprint, SessionPort: 13381, OverlayAddress: null);

    /// <summary>按 30s 步长推进假时钟,触发周期清扫(目录清扫定时器为单发自续型)。</summary>
    private static void AdvanceOneSweep(FakeTimeProvider clock, int sweeps)
    {
        for (var i = 0; i < sweeps; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
        }
    }

    /// <summary>假发现器:Fire 在调用线程上同步触发 PeerFound,与真库语义一致。</summary>
    private sealed class FakeDiscovery : IMdnsDiscovery
    {
        public event EventHandler<PeerDiscovered>? PeerFound;

        public void Fire(PeerDiscovered discovered) => PeerFound?.Invoke(this, discovered);

        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;
    }

    /// <summary>计数假存储:记录 Save 次数与最近内容,本体落盘到临时目录。</summary>
    private sealed class CountingStore : DeviceStore
    {
        public int SaveCount { get; private set; }

        public IReadOnlyList<DeviceEntry>? LastSaved { get; private set; }

        public CountingStore(string filePath)
            : base(filePath)
        {
        }

        public override void Save(IReadOnlyList<DeviceEntry> entries)
        {
            SaveCount++;
            LastSaved = entries;
            base.Save(entries);
        }
    }
}

/// <summary>
/// 测试用虚拟时钟:手动推进时间并同步触发到期定时器,使清扫/节流落盘可确定性测试。
/// 自实现箱内形态(沿 Qingniao.SelfCheck.Tests 先例,本任务不新增 NuGet 包);本目录只发单发
/// 定时器(到点后由回调自行续期),故 Advance 只需按注册顺序触发到期定时器一次。
/// </summary>
internal sealed class FakeTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _utcNow;

    public FakeTimeProvider()
        : this(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
    {
    }

    public FakeTimeProvider(DateTimeOffset start) => _utcNow = start;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    /// <summary>推进虚拟时间,并按注册顺序同步触发所有到期定时器(单发:触发即移除)。</summary>
    public void Advance(TimeSpan delta)
    {
        FakeTimer[] due;
        lock (_gate)
        {
            _utcNow += delta;
            due = _timers.Where(t => t.DueTime <= _utcNow).ToArray();
            foreach (var timer in due)
            {
                _timers.Remove(timer);
            }
        }

        foreach (var timer in due)
        {
            timer.Fire(_utcNow);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback? callback, object? state) : ITimer
    {
        private readonly object _gate = new();
        private DateTimeOffset _dueTime;
        private bool _disposed;

        public DateTimeOffset DueTime
        {
            get { lock (_gate) { return _dueTime; } }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    owner._timers.Remove(this);
                    return true;
                }

                _dueTime = owner.GetUtcNow() + dueTime;
                owner._timers.Add(this);
                return true;
            }
        }

        internal void Fire(DateTimeOffset now)
        {
            lock (_gate)
            {
                if (_disposed || now < _dueTime)
                {
                    return;
                }
            }

            callback?.Invoke(state);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
