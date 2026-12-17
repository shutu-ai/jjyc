// qbridge — M1.5 打洞桥 PoC(S3 最小工具,不做完整 ICE)
// 职责:独占公网 UDP socket → 在其上 STUN 取"活映射"(探针 socket 的映射会随探针死亡,
// 已实证)→ 与对端桥互发打洞包维持 NAT 状态 → 在 公网socket ↔ 本机yggdrasil回环 之间按流转发。
// 两个方向:
//   -LocalListen ip:port  本机监听(DIALER 侧):本机 yggdrasil 拨 quic://该地址,桥转发到对端公网映射
//   -YggTarget  ip:port   本机目标(LISTENER 侧):来自对端的流转发给本机 yggdrasil 的回环监听
// 对端映射经 -PeerFile 提供(文件内容一行 ip:port;可先启动后补文件,桥每秒轮询)。
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

string? peerFile = null;
string? yggTargetStr = null;
string? localListenStr = null;
int publicPort = 0;
for (int i = 0; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "-PeerFile": peerFile = args[i + 1]; break;
        case "-YggTarget": yggTargetStr = args[i + 1]; break;
        case "-LocalListen": localListenStr = args[i + 1]; break;
        case "-PublicPort": publicPort = int.Parse(args[i + 1]); break;
    }
}
if (localListenStr is null && yggTargetStr is null)
{
    Console.WriteLine("用法: qbridge -YggTarget 127.0.0.1:14001 | -LocalListen 127.0.0.1:14103 [-PeerFile peer.txt] [-PublicPort 0]");
    Environment.Exit(2);
}
var yggTarget = yggTargetStr is null ? (IPEndPoint?)null : ParseEp(yggTargetStr);

// 公网 socket(独占)——绑定到"出网源 IP"而非 0.0.0.0:0.0.0.0 会打印成不可发送的目标(实测踩坑);
// UDP Connect 只选路由不发包,用它探测默认出网源地址
IPEndPoint bindEp;
using (var routeProbe = new UdpClient())
{
    routeProbe.Connect("8.8.8.8", 53);
    bindEp = new IPEndPoint(((IPEndPoint)routeProbe.Client.LocalEndPoint!).Address, publicPort);
}
Console.WriteLine($"BIND:   {bindEp}");
using var publicSocket = new UdpClient(bindEp);
var sendLock = new object();
var mapping = StunQuery(publicSocket, "stun1.l.google.com:19302") ?? StunQuery(publicSocket, "stun.cloudflare.com:3478");
if (mapping is null)
{
    Console.WriteLine("!! STUN 失败(公网 UDP 出站被阻?)——桥不可用");
    Environment.Exit(1);
}
Console.WriteLine($"MAPPING: {mapping}");           // 操作者/架构位 grep 此行取对端映射
// LOCAL 必须是可发送的真实源 IP——Any 绑定的 0.0.0.0 当目标发送会炸(实测踩坑);
// STUN 的 SendTo 已让系统选定源地址,此处读到的即是可用端点
Console.WriteLine($"LOCAL:  {publicSocket.Client.LocalEndPoint}");

IPEndPoint? peer = peerFile is not null && File.Exists(peerFile) ? TryReadPeer(peerFile) : null;
if (peer is not null) Console.WriteLine($"PEER(启动时): {peer}");

// 打洞包:对端已知后每 500ms 发一次(开/保 NAT 过滤状态;对端桥会识别并丢弃)
var punch = "QNGPUNCH"u8.ToArray();
var punchThread = new Thread(() =>
{
    while (true)
    {
        var p = Volatile.Read(ref peer);
        if (p is not null)
        {
            lock (sendLock) { try { publicSocket.Send(punch, punch.Length, p); } catch { /* 单发失败无所谓 */ } }
        }
        Thread.Sleep(500);
    }
});
punchThread.IsBackground = true;
punchThread.Start();

// 对端映射文件轮询:文件内容变化即更新(只判 null 会被陈旧文件内容永久卡死——实测踩坑)
var peerWatchThread = new Thread(() =>
{
    var lastSeen = string.Empty;
    while (true)
    {
        if (peerFile is not null && File.Exists(peerFile))
        {
            try
            {
                var text = File.ReadAllText(peerFile).Trim();
                if (text.Length > 0 && text != lastSeen)
                {
                    var parsed = ParseEp(text);
                    lastSeen = text;
                    Volatile.Write(ref peer, parsed);
                    Console.WriteLine($"PEER SET: {parsed}");
                }
            }
            catch { /* 文件半写状态,下轮再试 */ }
        }
        Thread.Sleep(1000);
    }
});
peerWatchThread.IsBackground = true;
peerWatchThread.Start();

// ---- 角色 1:LISTENER 侧桥(-YggTarget):公网入流 → 本机 ygg 监听;回包 → 对端 ----
if (yggTarget is not null)
{
    // 每个对端映射一个回环代答 socket(尖刺:单对端),其本地端口即"流标识"
    // (不用 using var:块结束即 Dispose 会杀掉后台循环,同 localSocket 的坑)
    var replySocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var replyEp = (IPEndPoint)replySocket.Client.LocalEndPoint!;
    Console.WriteLine($"YGG-TARGET: {yggTarget} (代答口 {replyEp})");

    // 公网接收循环:对端业务包 → 写入本机 ygg 监听(源=代答口)
    var publicRecv = new Thread(() =>
    {
        while (true)
        {
            try
            {
                var remote = new IPEndPoint(IPAddress.Any, 0);
                var data = publicSocket.Receive(ref remote);
                if (data.AsSpan().SequenceEqual(punch))
                {
                    Console.WriteLine($"[punch-in] 收到打洞包 来源 {remote}"); // 入站可见性(此前静默丢弃导致无法判别丢在哪层)
                    continue;
                }
                var p = Volatile.Read(ref peer);
                if (p is not null && !remote.Equals(p)) continue; // 尖刺:仅认登记的对端
                lock (sendLock) { replySocket.Send(data, data.Length, yggTarget); }
                Console.WriteLine($"[flow] 公网({remote}) → ygg {data.Length}B");
            }
            catch (SocketException) { /* 超时类,继续 */ }
            catch (ObjectDisposedException) { return; }
        }
    });
    publicRecv.IsBackground = true;
    publicRecv.Start();

    // 代答口接收循环:ygg 回包 → 发往对端公网映射
    var replyRecv = new Thread(() =>
    {
        while (true)
        {
            var remote = new IPEndPoint(IPAddress.Any, 0);
            var data = replySocket.Receive(ref remote);
            var p = Volatile.Read(ref peer);
            if (p is null) continue; // 对端未登记,回包无处可去
            lock (sendLock) { publicSocket.Send(data, data.Length, p); }
            Console.WriteLine($"[flow] ygg回包 {data.Length}B → 对端 {p}");
        }
    });
    replyRecv.IsBackground = true;
    replyRecv.Start();
}

// ---- 角色 2:DIALER 侧桥(-LocalListen):本机 ygg 拨号包 → 对端;对端回包 → 原路写回 ----
if (localListenStr is not null)
{
    var localEp = ParseEp(localListenStr);
    // 注意:不能用 using var——块结束即 Dispose,后台接收循环会立刻炸(实测踩坑);
    // 尖刺进程生命周期 = socket 生命周期,不做显式释放
    var localSocket = new UdpClient(localEp);
    IPEndPoint? lastLocal = null; // 尖刺:单拨号流,记最近的本地源
    var lastLocalLock = new object();

    var localRecv = new Thread(() =>
    {
        while (true)
        {
            try
            {
                var remote = new IPEndPoint(IPAddress.Any, 0);
                var data = localSocket.Receive(ref remote);
                lock (lastLocalLock) { lastLocal = remote; }
                var p = Volatile.Read(ref peer);
                if (p is null) continue;
                lock (sendLock) { publicSocket.Send(data, data.Length, p); }
                Console.WriteLine($"[flow] 本机ygg({remote}) {data.Length}B → 对端 {p}");
            }
            catch (Exception) { /* 兜底:单包失败不断桥 */ }
        }
    });
    localRecv.IsBackground = true;
    localRecv.Start();

    var publicRecv = new Thread(() =>
    {
        while (true)
        {
            try
            {
                var remote = new IPEndPoint(IPAddress.Any, 0);
                var data = publicSocket.Receive(ref remote);
                if (data.AsSpan().SequenceEqual(punch))
                {
                    Console.WriteLine($"[punch-in] 收到打洞包 来源 {remote}"); // 入站可见性
                    continue;
                }
                IPEndPoint? target;
                lock (lastLocalLock) { target = lastLocal; }
                if (target is null) continue;
                localSocket.Send(data, data.Length, target); // 源=本机监听口,ygg 才认
            }
            catch (ObjectDisposedException) { return; }
            catch (Exception) { /* 兜底 */ }
        }
    });
    publicRecv.IsBackground = true;
    publicRecv.Start();
}

Thread.Sleep(Timeout.Infinite);
static IPEndPoint ParseEp(string s)
{
    var parts = s.Split(':');
    if (parts.Length != 2) throw new FormatException($"端点格式应为 ip:port:{s}");
    return new IPEndPoint(IPAddress.Parse(parts[0]), int.Parse(parts[1]));
}

static IPEndPoint? TryReadPeer(string file)
{
    var text = File.ReadAllText(file).Trim();
    return text.Length == 0 ? null : ParseEp(text);
}

// STUN 绑定请求(RFC 5389),在指定 socket 上发收,返回 XOR-MAPPED-ADDRESS。
// 必须用显式 SendTo/ReceiveFrom——UdpClient.Connect 会把 socket 连到 STUN 服务器,
// 之后 Receive 只收来自该远端的包,业务流量全被过滤(实测踩坑)。
static IPEndPoint? StunQuery(UdpClient socket, string server)
{
    try
    {
        var parts = server.Split(':');
        var addr = Dns.GetHostAddresses(parts[0]).First(a => a.AddressFamily == AddressFamily.InterNetwork);
        var stunEp = new IPEndPoint(addr, int.Parse(parts[1]));
        var req = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(0, 2), 0x0001);
        BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(4, 4), 0x2112A442);
        Random.Shared.NextBytes(req.AsSpan(8, 12));
        EndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);
        var buf = new byte[2048];
        int n;
        lock (socket)
        {
            socket.Client.SendTo(req, stunEp);
            socket.Client.ReceiveTimeout = 4000;
            n = socket.Client.ReceiveFrom(buf, ref remoteEp);
        }
        return remoteEp.Equals(stunEp) ? ParseXorMapped(buf[..n]) : null;
    }
    catch { return null; }
}

static IPEndPoint? ParseXorMapped(byte[] rsp)
{
    if (rsp.Length < 20 || ((rsp[0] << 8) | rsp[1]) != 0x0101) return null;
    int i = 20;
    while (i + 4 <= rsp.Length)
    {
        int attrType = (rsp[i] << 8) | rsp[i + 1];
        int attrLen = (rsp[i + 2] << 8) | rsp[i + 3];
        if (attrType == 0x0020 && attrLen >= 8)
        {
            byte[] magic = { 0x21, 0x12, 0xA4, 0x42 };
            int port = (((rsp[i + 4] << 8) | rsp[i + 5]) ^ 0x2112) & 0xFFFF;
            var ip = new byte[4];
            for (int k = 0; k < 4; k++) ip[k] = (byte)(rsp[i + 8 + k] ^ magic[k]);
            return new IPEndPoint(new IPAddress(ip), port);
        }
        i += 4 + ((attrLen + 3) & ~3);
    }
    return null;
}
