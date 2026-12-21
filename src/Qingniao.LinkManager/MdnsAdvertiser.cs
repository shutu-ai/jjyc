using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Makaretu.Dns;

namespace Qingniao.LinkManager;

/// <summary>
/// mDNS 通告的最小抽象(R15,Task 14):仅暴露 MeshRuntime 组装所需的启停与 overlay 更新成员。
/// 注意:实现一 Stop 再 Start 会静默失效(库清空处理器),调用方须 Start 一次、Stop 一次。
/// </summary>
public interface IMdnsAdvertiser
{
    /// <summary>开始通告。幂等:已在运行时直接返回。</summary>
    Task StartAsync(CancellationToken ct = default);

    /// <summary>停止通告(尽力发送 goodbye)。幂等。</summary>
    Task StopAsync();

    /// <summary>
    /// 更新通告中的本机 overlay 地址(M3A-T3)并重通告;null/空白 = 省略 <c>ov</c> 键。
    /// 已启动时同步阻塞约 1 秒(库 Announce 固定两次发送间隔),未启动时仅更新档案、由
    /// <see cref="StartAsync"/> 随首次通告携带。非线程安全:由启动序列单线程调用。
    /// </summary>
    void SetOverlayAddress(string? address);
}

/// <summary>
/// 通过 mDNS(DNS-SD)向局域网通告本节点:服务类型 <c>_qingniao._udp.local</c>,
/// 实例名 = 节点名,SRV 端口 = meshPort,TXT 遵循 M3A-T3 键约定:
/// <c>node=&lt;MachineName&gt;</c>、<c>fp=&lt;16hex 小写指纹&gt;</c>、<c>sp=&lt;会话端口&gt;</c>、
/// <c>ov=&lt;overlay IPv6,可选&gt;</c>、<c>pv=1</c>。
/// </summary>
/// <remarks>
/// 实现基于 Makaretu.Dns.Multicast(以 0.27.0 API 为准);本类接口契约不依赖该库的具体形状。
/// 地址通告取 <see cref="PeerAddressFilter"/> 过滤后的本机地址,避免 loopback/链路本地等误报。
/// <para>
/// <see cref="SetOverlayAddress"/> 的重通告语义为 M3A-T3 尖刺实证裁定:库的目录(NameServer.Catalog)
/// 按引用持有 TXT 记录——原地改 TXT 后查询即答新值(单条);而「重建 profile 再 Advertise」会令
/// 新旧两条 TXT 并存、Unadvertise 还会把记录 TTL 永久置 0(目录照样应答旧值)。故实现为
/// 原地改 TXT + <see cref="ServiceDiscovery.Announce"/> 非请求重通告(两遍,间隔 1 秒)。
/// </para>
/// </remarks>
public sealed class MdnsAdvertiser : IMdnsAdvertiser, IAsyncDisposable
{
    /// <summary>服务类型(DNS-SD 的 "_service._udp" 形式);完整服务名为 _qingniao._udp.local。</summary>
    public const string ServiceType = "_qingniao._udp";

    /// <summary>TXT 键:节点名(= 实例名)。</summary>
    internal const string NodeTxtKey = "node";

    /// <summary>TXT 键:节点指纹(NodeFingerprint.Compute,16 个小写 hex 字符)。</summary>
    internal const string FingerprintTxtKey = "fp";

    /// <summary>TXT 键:会话端口(QuicSessionServer 监听端口)。</summary>
    internal const string SessionPortTxtKey = "sp";

    /// <summary>TXT 键:本机 overlay(Yggdrasil)IPv6 地址;可选,未就绪即省略。</summary>
    internal const string OverlayAddressTxtKey = "ov";

    /// <summary>TXT 键:通告协议版本。</summary>
    internal const string ProtocolVersionTxtKey = "pv";

    /// <summary>当前通告协议版本(M3A-T3 首个带扩展键的版本 = 1)。</summary>
    internal const string ProtocolVersionTxtValue = "1";

    private readonly string _nodeName;
    private readonly MulticastService _mdns = new();
    private readonly ServiceDiscovery _discovery;
    private readonly ServiceProfile _profile;
    private bool _started;
    private bool _disposed;

    /// <summary>创建通告器:构造即生成服务档案(含过滤后的本机地址),网络动作推迟到 <see cref="StartAsync"/>。</summary>
    /// <param name="nodeName">节点名(= 服务实例名),调用方通常传 Environment.MachineName。</param>
    /// <param name="meshPort">Mesh 端口(如 MeshConfig.MeshPort,默认 13371)。</param>
    /// <param name="fingerprint">本机节点指纹(组合根注入 NodeIdentity.Fingerprint);null = 不通告 fp 键。</param>
    /// <param name="sessionPort">会话端口(如 MeshConfig.SessionPort);null = 不通告 sp 键。</param>
    /// <exception cref="ArgumentException"><paramref name="nodeName"/> 为 null、空或空白;或 <paramref name="fingerprint"/> 非 16 个十六进制字符。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="meshPort"/> 或 <paramref name="sessionPort"/> 不在 [1, 65535]。</exception>
    public MdnsAdvertiser(string nodeName, int meshPort, string? fingerprint = null, int? sessionPort = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeName);
        ArgumentOutOfRangeException.ThrowIfLessThan(meshPort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(meshPort, 65535);
        if (sessionPort is { } port && !IsValidServicePort(port))
        {
            throw new ArgumentOutOfRangeException(nameof(sessionPort), port, "会话端口须在 [1, 65535]");
        }

        _nodeName = nodeName;
        _discovery = new ServiceDiscovery(_mdns);
        _profile = CreateServiceProfile(nodeName, meshPort, MulticastService.GetIPAddresses(), fingerprint, sessionPort);
    }

    /// <summary>本机服务档案(测试/诊断检视用);键变更只经 <see cref="SetOverlayAddress"/>,勿直接改动。</summary>
    internal ServiceProfile Profile => _profile;

    /// <summary>开始通告:注册服务档案并启动 mDNS 应答。幂等:已在运行时直接返回。</summary>
    /// <exception cref="ObjectDisposedException">实例已释放。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    /// <exception cref="NotSupportedException">本机没有 Up 状态且支持多播的网络接口(mDNS 不可用),明确抛出而非挂起。</exception>
    /// <exception cref="InvalidOperationException">mDNS 启动失败(如 5353 不可用),含内部异常。</exception>
    public Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        if (_started)
        {
            return Task.CompletedTask;
        }

        EnsureMulticastAvailable(NetworkInterface.GetAllNetworkInterfaces());

        try
        {
            _discovery.Advertise(_profile);
            _mdns.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"mDNS 通告启动失败(node={_nodeName}):{ex.Message}", ex);
        }

        _started = true;
        return Task.CompletedTask;
    }

    /// <summary>停止通告:发送 goodbye(Unadvertise)并停止 mDNS。幂等:未启动或已停止时直接返回。</summary>
    public Task StopAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_started)
        {
            return Task.CompletedTask;
        }

        _started = false;
        TryUnadvertise();
        _mdns.Stop();
        return Task.CompletedTask;
    }

    /// <summary>停止通告并释放底层资源;未启动过也安全,可重复调用。</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false); // 先停止再置标志:StopAsync 在未释放状态下属正常路径
        _disposed = true;
        _discovery.Dispose();
        _mdns.Dispose();
    }

    /// <inheritdoc />
    /// <remarks>
    /// 实现即 M3A-T3 尖刺裁定(见类型 remarks):原地改 TXT(移除旧 <c>ov</c> 后按需补写)——
    /// 库目录按引用持有该 TXT,查询应答随之更新;已启动再以 <see cref="ServiceDiscovery.Announce"/>
    /// 重通告两遍(共约 1 秒阻塞),未启动只改档案、留给 <see cref="StartAsync"/> 首通告。
    /// 刻意不 Unadvertise:那会把档案记录 TTL 永久置 0,且旧记录仍会被目录应答(尖刺实测)。
    /// </remarks>
    public void SetOverlayAddress(string? address)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(address))
        {
            address = null; // 空白与 null 同义:省略 ov 键
        }
        else if (!IsOverlayAddress(address))
        {
            throw new ArgumentException($"overlay 地址须为 IPv6 地址,实际: \"{address}\"", nameof(address));
        }

        TXTRecord txt = _profile.Resources.OfType<TXTRecord>().Single();
        txt.Strings.RemoveAll(s => s.StartsWith(OverlayAddressTxtKey + "=", StringComparison.Ordinal));
        if (address is not null)
        {
            _profile.AddProperty(OverlayAddressTxtKey, address);
        }

        if (_started)
        {
            _discovery.Announce(_profile); // 同步约 1 秒:库内固定两遍发送、间隔 1 秒
        }
    }

    /// <summary>指纹契约:16 个十六进制字符(大小写不限),归一为小写。读侧不合法视同缺键,写侧抛错——两侧共用本判定防漂移。</summary>
    internal static bool TryNormalizeFingerprint(string fingerprint, out string normalized)
    {
        string candidate = fingerprint.ToLowerInvariant();
        if (candidate.Length == 16 && candidate.All(IsHexDigit))
        {
            normalized = candidate;
            return true;
        }

        normalized = string.Empty;
        return false;
    }

    /// <summary>overlay 地址契约:可解析的 IPv6(Yggdrasil 地址恒为 IPv6)。读侧不合法视同缺键,写侧抛错——两侧共用本判定防漂移。</summary>
    internal static bool IsOverlayAddress(string address) =>
        IPAddress.TryParse(address, out IPAddress? parsed)
        && parsed.AddressFamily == AddressFamily.InterNetworkV6;

    /// <summary>会话端口契约:[1, 65535]。读侧越界视同缺键,写侧抛错——两侧共用本判定防漂移。</summary>
    internal static bool IsValidServicePort(int port) => port is >= 1 and <= 65535;

    /// <summary>
    /// 构造服务档案:实例名=节点名、服务名 _qingniao._udp、SRV 端口=meshPort、地址经
    /// <see cref="PeerAddressFilter"/> 过滤;TXT 走 <c>ServiceProfile.AddProperty</c>:
    /// node=<paramref name="nodeName"/>、pv=1 恒有,fp/sp 随参数可选(归一小写),ov 只经
    /// <see cref="SetOverlayAddress"/> 后置写入。
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="fingerprint"/> 非 16 个十六进制字符。</exception>
    internal static ServiceProfile CreateServiceProfile(
        string nodeName,
        int meshPort,
        IEnumerable<IPAddress> addresses,
        string? fingerprint = null,
        int? sessionPort = null)
    {
        var profile = new ServiceProfile(
            new DomainName(nodeName),
            new DomainName(ServiceType),
            (ushort)meshPort,
            PeerAddressFilter.SelectAdvertisement(addresses));
        profile.AddProperty(NodeTxtKey, nodeName);
        profile.AddProperty(ProtocolVersionTxtKey, ProtocolVersionTxtValue);
        if (fingerprint is not null)
        {
            if (!TryNormalizeFingerprint(fingerprint, out string normalized))
            {
                throw new ArgumentException(
                    $"指纹须为 16 个十六进制字符,实际: \"{fingerprint}\"", nameof(fingerprint));
            }

            profile.AddProperty(FingerprintTxtKey, normalized);
        }

        if (sessionPort is not null)
        {
            profile.AddProperty(SessionPortTxtKey, sessionPort.Value.ToString(CultureInfo.InvariantCulture));
        }

        return profile;
    }

    private static bool IsHexDigit(char c) =>
        c is >= '0' and <= '9' or >= 'a' and <= 'f';

    /// <summary>确认本机至少有一个 Up 状态且支持多播的网络接口;否则 mDNS 无法工作,抛出明确异常(而非挂起)。</summary>
    /// <exception cref="NotSupportedException">没有可用多播接口。</exception>
    internal static void EnsureMulticastAvailable(IEnumerable<NetworkInterface> interfaces)
    {
        bool hasMulticast = interfaces.Any(static n =>
            n.OperationalStatus == OperationalStatus.Up && n.SupportsMulticast);
        if (!hasMulticast)
        {
            throw new NotSupportedException("本机没有处于 Up 状态且支持多播(组播)的网络接口,mDNS 通告/发现不可用");
        }
    }

    /// <summary>尽力发送 goodbye(下线广播);网络已不可用时的失败不影响本地停止,刻意吞掉(见 remarks)。</summary>
    private void TryUnadvertise()
    {
        try
        {
            _discovery.Unadvertise(_profile);
        }
        catch (Exception)
        {
            // goodbye 是尽力而为:停止时网络/套接字可能已失效,此时静默放弃广播即可,本地停止不受影响。
        }
    }
}
