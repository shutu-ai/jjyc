using System.Net;
using System.Net.NetworkInformation;
using Makaretu.Dns;
using Qingniao.LinkManager;

namespace Qingniao.LinkManager.Tests;

/// <summary>MdnsAdvertiser 离线单元测试:服务档案形状、参数校验与生命周期健壮性(不启动网络)。</summary>
public sealed class MdnsAdvertiserTests
{
    /// <summary>含 loopback/链路本地/未指定/ULA 的候选集,用于钉死"档案只带可通告地址"。</summary>
    private static readonly IPAddress[] TestCandidates =
    [
        IPAddress.Parse("127.0.0.1"),
        IPAddress.Parse("169.254.1.1"),
        IPAddress.Parse("fe80::1"),
        IPAddress.Parse("0.0.0.0"),
        IPAddress.Parse("192.168.1.10"),
        IPAddress.Parse("fd00::1"),
    ];

    [Fact]
    public void CreateServiceProfile_InstanceAndFqdn_AreQingniaoUdpLocal()
    {
        var profile = MdnsAdvertiser.CreateServiceProfile("qntest-nodeA", 13371, TestCandidates);

        Assert.Equal("qntest-nodeA", profile.InstanceName.ToString());
        Assert.Equal("qntest-nodeA._qingniao._udp.local", profile.FullyQualifiedName.ToString());
    }

    [Fact]
    public void CreateServiceProfile_SrvRecord_CarriesInstanceNameAndMeshPort()
    {
        var profile = MdnsAdvertiser.CreateServiceProfile("qntest-nodeA", 13371, TestCandidates);

        var srv = Assert.Single(profile.Resources.OfType<SRVRecord>());
        Assert.Equal("qntest-nodeA._qingniao._udp.local", srv.Name.ToString());
        Assert.Equal(13371, (int)srv.Port);
    }

    [Fact]
    public void CreateServiceProfile_TxtRecord_CarriesNodeProperty()
    {
        var profile = MdnsAdvertiser.CreateServiceProfile("qntest-nodeA", 13371, TestCandidates);

        var txt = Assert.Single(profile.Resources.OfType<TXTRecord>());
        Assert.Contains("node=qntest-nodeA", txt.Strings);
    }

    [Fact]
    public void CreateServiceProfile_TxtRecord_CarriesAllPinnedKeysAndNormalizesFingerprint()
    {
        // M3A-T3:TXT 键约定钉死 —— node=<MachineName>、fp=<16hex 小写>、sp=<会话端口>、pv=1;
        // 指纹入通告前归一为小写(大写输入也必须落成小写)。
        var profile = MdnsAdvertiser.CreateServiceProfile(
            "qntest-nodeA", 13371, TestCandidates, "ABCDEF0123456789", 42900);

        var txt = Assert.Single(profile.Resources.OfType<TXTRecord>());
        Assert.Contains("node=qntest-nodeA", txt.Strings);
        Assert.Contains("fp=abcdef0123456789", txt.Strings);
        Assert.Contains("sp=42900", txt.Strings);
        Assert.Contains("pv=1", txt.Strings);
        Assert.DoesNotContain(txt.Strings, s => s.StartsWith("ov=")); // overlay 未就绪 = 省略键
    }

    [Fact]
    public void CreateServiceProfile_TxtRecord_WithoutOptionalKeys_HasOnlyNodeAndPv()
    {
        // 旧形态(不带扩展参数)依旧可用:除 node 外只有协议版本键。
        var profile = MdnsAdvertiser.CreateServiceProfile("qntest-nodeA", 13371, TestCandidates);

        var txt = Assert.Single(profile.Resources.OfType<TXTRecord>());
        Assert.Contains("node=qntest-nodeA", txt.Strings);
        Assert.Contains("pv=1", txt.Strings);
        Assert.DoesNotContain(txt.Strings, s => s.StartsWith("fp="));
        Assert.DoesNotContain(txt.Strings, s => s.StartsWith("sp="));
        Assert.DoesNotContain(txt.Strings, s => s.StartsWith("ov="));
    }

    [Theory]
    [InlineData("short0f")]
    [InlineData("zzzzzzzzzzzzzzzz")]
    [InlineData("abcdef01234567890")]
    [InlineData("")]
    public void CreateServiceProfile_FingerprintNot16Hex_Throws(string fingerprint)
    {
        Assert.Throws<ArgumentException>(() => MdnsAdvertiser.CreateServiceProfile(
            "qntest-nodeA", 13371, TestCandidates, fingerprint, 42900));
    }

    [Fact]
    public void Ctor_SessionPortOutOfRange_ThrowsArgumentOutOfRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new MdnsAdvertiser("qntest-nodeA", 13371, null, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new MdnsAdvertiser("qntest-nodeA", 13371, null, 65536));
    }

    [Fact]
    public async Task SetOverlayAddress_BeforeStart_ProfileTxtCarriesOvAndNullOmitsIt()
    {
        var advertiser = new MdnsAdvertiser("qntest-nodeA", 13371, "0123456789abcdef", 42900);
        try
        {
            advertiser.SetOverlayAddress("200:db8::1");
            var txt = Assert.Single(advertiser.Profile.Resources.OfType<TXTRecord>());
            Assert.Contains("ov=200:db8::1", txt.Strings);

            advertiser.SetOverlayAddress(null); // null = 省略键
            Assert.DoesNotContain(txt.Strings, s => s.StartsWith("ov="));
        }
        finally
        {
            await advertiser.DisposeAsync();
        }
    }

    [Fact]
    public async Task SetOverlayAddress_Replacement_KeepsSingleOvEntry()
    {
        var advertiser = new MdnsAdvertiser("qntest-nodeA", 13371);
        try
        {
            advertiser.SetOverlayAddress("200:db8::1");
            advertiser.SetOverlayAddress("200:db8::2");

            var txt = Assert.Single(advertiser.Profile.Resources.OfType<TXTRecord>());
            Assert.Equal(1, txt.Strings.Count(s => s.StartsWith("ov=")));
            Assert.Contains("ov=200:db8::2", txt.Strings);
            Assert.DoesNotContain(txt.Strings, s => s.StartsWith("ov=200:db8::1"));
        }
        finally
        {
            await advertiser.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("192.168.1.10")]
    [InlineData("not-an-address")]
    public async Task SetOverlayAddress_NotIPv6Address_Throws(string address)
    {
        var advertiser = new MdnsAdvertiser("qntest-nodeA", 13371);
        try
        {
            Assert.ThrowsAny<ArgumentException>(() => advertiser.SetOverlayAddress(address));
        }
        finally
        {
            await advertiser.DisposeAsync();
        }
    }

    [Fact]
    public async Task SetOverlayAddress_AfterDispose_ThrowsObjectDisposed()
    {
        var advertiser = new MdnsAdvertiser("qntest-nodeA", 13371);
        await advertiser.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => advertiser.SetOverlayAddress("200:db8::1"));
    }

    [Fact]
    public void CreateServiceProfile_AddressRecords_ContainOnlyAdvertiseableCandidates()
    {
        var profile = MdnsAdvertiser.CreateServiceProfile("qntest-nodeA", 13371, TestCandidates);

        var addresses = profile.Resources.OfType<AddressRecord>().Select(r => r.Address).ToArray();

        var address = Assert.Single(addresses);
        Assert.Equal(IPAddress.Parse("192.168.1.10"), address);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Ctor_InvalidNodeName_Throws(string? nodeName)
    {
        Assert.ThrowsAny<ArgumentException>(() => _ = new MdnsAdvertiser(nodeName!, 13371));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void Ctor_PortOutOfRange_ThrowsArgumentOutOfRange(int meshPort)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new MdnsAdvertiser("qntest-nodeA", meshPort));
    }

    [Fact]
    public async Task DisposeAsync_BeforeStart_IsSafe()
    {
        var advertiser = new MdnsAdvertiser("qntest-nodeA", 13371);

        await advertiser.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_Twice_IsSafe()
    {
        var advertiser = new MdnsAdvertiser("qntest-nodeA", 13371);

        await advertiser.DisposeAsync();
        await advertiser.DisposeAsync();
    }

    [Fact]
    public async Task StopAsync_BeforeStart_IsSafeAndIdempotent()
    {
        var advertiser = new MdnsAdvertiser("qntest-nodeA", 13371);
        try
        {
            await advertiser.StopAsync();
            await advertiser.StopAsync();
        }
        finally
        {
            await advertiser.DisposeAsync();
        }
    }

    [Fact]
    public async Task StartAsync_AfterDispose_ThrowsObjectDisposed()
    {
        var advertiser = new MdnsAdvertiser("qntest-nodeA", 13371);
        await advertiser.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => advertiser.StartAsync());
    }

    [Fact]
    public void EnsureMulticastAvailable_NoCapableInterface_ThrowsNotSupported()
    {
        var ex = Assert.Throws<NotSupportedException>(
            () => MdnsAdvertiser.EnsureMulticastAvailable(Array.Empty<NetworkInterface>()));

        Assert.Contains("多播", ex.Message);
    }
}

/// <summary>MdnsDiscovery 离线单元测试:生命周期健壮性(不启动网络)。</summary>
public sealed class MdnsDiscoveryTests
{
    [Fact]
    public void BrowseServiceName_IsBareServiceType_NoLocalSuffix()
    {
        // 回归钉死:QueryServiceInstances 自行追加 ".local",浏览名若带 .local
        // 会发出 "_qingniao._udp.local.local" 的查询而永远无应答(Live 测试曾因此失败)。
        Assert.Equal("_qingniao._udp", MdnsDiscovery.BrowseServiceName.ToString());
        Assert.EndsWith("_udp", MdnsDiscovery.BrowseServiceName.ToString());
    }

    [Fact]
    public void ServiceTypeFqdn_IsServiceTypeWithLocalSuffix()
    {
        Assert.Equal("_qingniao._udp.local", MdnsDiscovery.ServiceTypeFqdn);
    }

    [Fact]
    public async Task DisposeAsync_BeforeStart_IsSafe()
    {
        var discovery = new MdnsDiscovery();

        await discovery.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_Twice_IsSafe()
    {
        var discovery = new MdnsDiscovery();

        await discovery.DisposeAsync();
        await discovery.DisposeAsync();
    }

    [Fact]
    public async Task StopAsync_BeforeStart_IsSafeAndIdempotent()
    {
        var discovery = new MdnsDiscovery();
        try
        {
            await discovery.StopAsync();
            await discovery.StopAsync();
        }
        finally
        {
            await discovery.DisposeAsync();
        }
    }

    [Fact]
    public async Task StartAsync_AfterDispose_ThrowsObjectDisposed()
    {
        var discovery = new MdnsDiscovery();
        await discovery.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => discovery.StartAsync());
    }

    [Fact]
    public void ParseTxt_FullPinnedKeys_ParsesFingerprintSessionPortOverlay()
    {
        var parsed = MdnsDiscovery.ParseTxt(
            ["txtvers=1", "node=qntest-nodeA", "fp=0123456789abcdef", "sp=42900", "ov=200:db8::1"]);

        Assert.Equal("0123456789abcdef", parsed.Fingerprint);
        Assert.Equal(42900, parsed.SessionPort);
        Assert.Equal("200:db8::1", parsed.OverlayAddress);
    }

    [Fact]
    public void ParseTxt_MissingKeys_YieldsNullAndZero()
    {
        // M3A-T3 旧版本对端容错:TXT 只有 node(甚至只有 txtvers)时,扩展字段为 null/0。
        Assert.Equal((null, 0, null), MdnsDiscovery.ParseTxt(["txtvers=1", "node=qntest-nodeA"]));
        Assert.Equal((null, 0, null), MdnsDiscovery.ParseTxt(Array.Empty<string>()));
    }

    [Fact]
    public void ParseTxt_GarbageSessionPort_YieldsZero()
    {
        Assert.Equal(0, MdnsDiscovery.ParseTxt(["sp=not-a-port"]).SessionPort);
    }

    [Theory]
    [InlineData("zzzzzzzzzzzzzzzz")]
    [InlineData("abcdef")]
    [InlineData("abcdef01234567890")]
    [InlineData("")]
    public void ParseTxt_MalformedFingerprint_YieldsNull(string fingerprint)
    {
        // M3A-T3 审查修复:TXT 来自不可信局域网,畸形 fp 视同缺键,不得进入设备目录(主键)消费方。
        Assert.Null(MdnsDiscovery.ParseTxt([$"fp={fingerprint}"]).Fingerprint);
    }

    [Fact]
    public void ParseTxt_UppercaseFingerprint_IsNormalizedToLowercase()
    {
        // 读侧契约与写侧同一套:16hex 大小写不限,归一小写。
        Assert.Equal("abcdef0123456789", MdnsDiscovery.ParseTxt(["fp=ABCDEF0123456789"]).Fingerprint);
    }

    [Theory]
    [InlineData("192.168.1.1")]
    [InlineData("garbage")]
    [InlineData("")]
    public void ParseTxt_MalformedOverlay_YieldsNull(string overlay)
    {
        // 畸形 ov 视同缺键,不得进入免指纹连接(目标地址)消费方。
        Assert.Null(MdnsDiscovery.ParseTxt([$"ov={overlay}"]).OverlayAddress);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("99999")]
    public void ParseTxt_SessionPortOutOfRange_YieldsZero(string sessionPort)
    {
        // 越界 sp 视同缺键(0),与写侧 [1, 65535] 契约一致。
        Assert.Equal(0, MdnsDiscovery.ParseTxt([$"sp={sessionPort}"]).SessionPort);
    }

    [Fact]
    public void ParseTxt_EntryWithoutSeparator_IsIgnored()
    {
        Assert.Equal((null, 0, null), MdnsDiscovery.ParseTxt(["garbage", "=novalue"]));
    }
}

/// <summary>MdnsDiscovery 应答处理路径的离线单元测试:手工构造通告报文,钉死 TXT 解析与缺键容错。</summary>
public sealed class MdnsAnswerPathTests
{
    private static readonly DomainName InstanceName = new("qntest-nodea._qingniao._udp.local");
    private static readonly DomainName HostName = new("qntest-nodea.local");

    /// <summary>构造一条 SRV+TXT+A 的通告响应(与 Makaretu Announce 报文同形)。</summary>
    private static Message CreateAnnouncement(string[]? txtStrings, bool response = true)
    {
        var message = new Message { QR = response };
        message.Answers.Add(new SRVRecord { Name = InstanceName, Target = HostName, Port = 13371 });
        if (txtStrings is not null)
        {
            var txt = new TXTRecord { Name = InstanceName };
            txt.Strings.AddRange(txtStrings);
            message.Answers.Add(txt);
        }

        message.Answers.Add(new ARecord { Name = HostName, Address = IPAddress.Parse("192.168.1.20") });
        return message;
    }

    [Fact]
    public async Task HandleAnswer_TxtAnnouncement_FiresPeerDiscoveredWithExtensions()
    {
        var discovery = new MdnsDiscovery();
        var found = new List<PeerDiscovered>();
        discovery.PeerFound += (_, peer) => found.Add(peer);
        try
        {
            discovery.HandleAnswer(CreateAnnouncement(
                ["txtvers=1", "node=qntest-nodea", "fp=0123456789abcdef", "sp=42900", "ov=200:db8::1"]));

            var peer = Assert.Single(found);
            Assert.Equal("qntest-nodea", peer.NodeName);
            Assert.Equal(IPAddress.Parse("192.168.1.20"), peer.Address);
            Assert.Equal(13371, peer.Port);
            Assert.Equal("0123456789abcdef", peer.Fingerprint);
            Assert.Equal(42900, peer.SessionPort);
            Assert.Equal("200:db8::1", peer.OverlayAddress);
        }
        finally
        {
            await discovery.DisposeAsync();
        }
    }

    [Fact]
    public async Task HandleAnswer_LegacyAnnouncementWithoutTxt_YieldsNullAndZero()
    {
        // M3A-T3 缺键容错:旧版本对端的通告无 TXT → 扩展字段 null/0;mesh 注入路径字段(NodeName/Address/Port)不受影响。
        var discovery = new MdnsDiscovery();
        var found = new List<PeerDiscovered>();
        discovery.PeerFound += (_, peer) => found.Add(peer);
        try
        {
            discovery.HandleAnswer(CreateAnnouncement(txtStrings: null));

            var peer = Assert.Single(found);
            Assert.Equal("qntest-nodea", peer.NodeName);
            Assert.Equal(IPAddress.Parse("192.168.1.20"), peer.Address);
            Assert.Equal(13371, peer.Port);
            Assert.Null(peer.Fingerprint);
            Assert.Equal(0, peer.SessionPort);
            Assert.Null(peer.OverlayAddress);
        }
        finally
        {
            await discovery.DisposeAsync();
        }
    }

    [Fact]
    public async Task HandleAnswer_QueryMessage_IsIgnored()
    {
        var discovery = new MdnsDiscovery();
        var found = new List<PeerDiscovered>();
        discovery.PeerFound += (_, peer) => found.Add(peer);
        try
        {
            discovery.HandleAnswer(CreateAnnouncement(["fp=0123456789abcdef"], response: false));

            Assert.Empty(found);
        }
        finally
        {
            await discovery.DisposeAsync();
        }
    }
}

/// <summary>mDNS 同机集成测试(Live):需要本机 UDP 5353 可用;环境受限时按 LIVE_DEFERRED 处理。</summary>
public sealed class MdnsLiveTests
{
    [Fact]
    [Trait("Category", "Live")]
    public async Task AdvertiserAndDiscovery_SameMachine_PeerFoundWithinFiveSeconds()
    {
        var localAddresses = GetLocalAddresses();
        var advertiser = new MdnsAdvertiser("qntest-nodeA", 13371);
        var discovery = new MdnsDiscovery();
        try
        {
            var found = new TaskCompletionSource<PeerDiscovered>(TaskCreationOptions.RunContinuationsAsynchronously);
            discovery.PeerFound += (_, peer) => found.TrySetResult(peer);

            await advertiser.StartAsync();
            await discovery.StartAsync();

            var winner = await Task.WhenAny(found.Task, Task.Delay(TimeSpan.FromSeconds(5)));

            Assert.True(winner == found.Task, "5 秒内未收到 PeerFound(检查本机 UDP 5353 是否被防火墙/网络拦截)");
            var peer = await found.Task;

            Assert.Equal("qntest-nodeA", peer.NodeName);
            Assert.Equal(13371, peer.Port);
            Assert.Contains(peer.Address, localAddresses); // 地址属于本机地址集,而非硬编码 127.0.0.1
            Assert.False(IPAddress.IsLoopback(peer.Address));
        }
        finally
        {
            await discovery.DisposeAsync();
            await advertiser.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Live")]
    public async Task AdvertiserWithTxtExtension_DiscoveryParsesFingerprintSessionPortOverlay()
    {
        // M3A-T3(b):真实组播回路上,扩展 TXT(fp/sp/ov)自通告至发现端到端可见。
        var advertiser = new MdnsAdvertiser("qntest-nodeT", 13371, "0123456789abcdef", 42900);
        advertiser.SetOverlayAddress("200:db8::1");
        var discovery = new MdnsDiscovery();
        try
        {
            var found = new TaskCompletionSource<PeerDiscovered>(TaskCreationOptions.RunContinuationsAsynchronously);
            discovery.PeerFound += (_, peer) =>
            {
                if (peer.NodeName == "qntest-nodeT")
                {
                    found.TrySetResult(peer);
                }
            };

            await advertiser.StartAsync();
            await discovery.StartAsync();

            var winner = await Task.WhenAny(found.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.True(winner == found.Task, "5 秒内未收到带扩展字段的 PeerFound(检查本机 UDP 5353 是否可用)");

            var peer = await found.Task;
            Assert.Equal("0123456789abcdef", peer.Fingerprint);
            Assert.Equal(42900, peer.SessionPort);
            Assert.Equal("200:db8::1", peer.OverlayAddress);
            Assert.Equal(13371, peer.Port);
        }
        finally
        {
            await discovery.DisposeAsync();
            await advertiser.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Live")]
    public async Task AdvertiserWithoutExtensions_DiscoveryYieldsNullAndZero()
    {
        // M3A-T3(c):真实组播回路上,不带扩展键的通告(旧版本对端形态)→ 扩展字段 null/0。
        var advertiser = new MdnsAdvertiser("qntest-nodeL", 13371);
        var discovery = new MdnsDiscovery();
        try
        {
            var found = new TaskCompletionSource<PeerDiscovered>(TaskCreationOptions.RunContinuationsAsynchronously);
            discovery.PeerFound += (_, peer) =>
            {
                if (peer.NodeName == "qntest-nodeL")
                {
                    found.TrySetResult(peer);
                }
            };

            await advertiser.StartAsync();
            await discovery.StartAsync();

            var winner = await Task.WhenAny(found.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.True(winner == found.Task, "5 秒内未收到 PeerFound(检查本机 UDP 5353 是否可用)");

            var peer = await found.Task;
            Assert.Null(peer.Fingerprint);
            Assert.Equal(0, peer.SessionPort);
            Assert.Null(peer.OverlayAddress);
            Assert.Equal(13371, peer.Port);
        }
        finally
        {
            await discovery.DisposeAsync();
            await advertiser.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Live")]
    public async Task SetOverlayAddress_AfterStart_ReAnnouncesWithNewOverlay()
    {
        // M3A-T3(d):StartAsync 后 SetOverlayAddress → 无请求重通告,发现端观察到携带 ov 的新通告。
        var advertiser = new MdnsAdvertiser("qntest-nodeR", 13371);
        var discovery = new MdnsDiscovery();
        try
        {
            var peers = new List<PeerDiscovered>();
            var gate = new object();
            discovery.PeerFound += (_, peer) =>
            {
                lock (gate)
                {
                    peers.Add(peer);
                }
            };

            await advertiser.StartAsync();
            await discovery.StartAsync();

            var first = WaitFor(peers, gate, p => p.NodeName == "qntest-nodeR", TimeSpan.FromSeconds(5));
            Assert.True(first is not null, "5 秒内未收到首次 PeerFound(检查本机 UDP 5353 是否可用)");
            Assert.Null(first!.OverlayAddress); // 首次通告发生在 SetOverlayAddress 之前,无 ov

            advertiser.SetOverlayAddress("200:db8::9"); // 库 Announce 含 1 秒发送间隔
            var updated = WaitFor(
                peers, gate,
                p => p.NodeName == "qntest-nodeR" && p.OverlayAddress == "200:db8::9",
                TimeSpan.FromSeconds(8));
            Assert.True(updated is not null, "8 秒内未观察到重通告携带 ov 的新 PeerFound");
        }
        finally
        {
            await discovery.DisposeAsync();
            await advertiser.DisposeAsync();
        }
    }

    /// <summary>轮询等事件列表出现满足条件的通告;超时返回 null(事件在 mDNS 接收线程上入列,轮询在测试线程)。</summary>
    private static PeerDiscovered? WaitFor(
        List<PeerDiscovered> peers, object gate, Func<PeerDiscovered, bool> predicate, TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            lock (gate)
            {
                if (peers.FirstOrDefault(predicate) is { } match)
                {
                    return match;
                }
            }

            Thread.Sleep(100);
        }

        return null;
    }

    /// <summary>收集本机全部地址(网卡单播地址 + 主机名解析),用于断言通告地址属于本机。</summary>
    private static HashSet<IPAddress> GetLocalAddresses()
    {
        var addresses = new HashSet<IPAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                addresses.Add(unicast.Address);
            }
        }

        foreach (var address in Dns.GetHostAddresses(Dns.GetHostName()))
        {
            addresses.Add(address);
        }

        return addresses;
    }
}
