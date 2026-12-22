using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Qingniao.Core.Security;
using IoFile = System.IO.File;
using IoPath = System.IO.Path;

namespace Qingniao.ViewerCore.Directory;

/// <summary>
/// 设备目录落盘(M3A-T4):<c>%LocalAppData%\Qingniao\devices.json</c>,T2 <see cref="AclFile"/>
/// 同款纪律(目录受限 ACL + 临时文件原子写落位)。查看端以交互用户运行,受限 ACL 的「当前用户」
/// 即该用户,与身份目录同一保护边界。
/// <para><b>缓存语义(与 TrustList 的 fail-closed 不同)</b>:devices.json 是目录缓存、可由 mDNS
/// 发现完整重建——缺文件、损坏、版本不符、条目非法一律按「空/跳过该条」降级,绝不抛出阻断启动。
/// <see cref="Save"/> 接收的条目 <see cref="DeviceEntry.Name"/> 约定为<b>原始实例名</b>(无显示名
/// 碰撞后缀),显示名由目录在载入后按当前碰撞集合重算。</para>
/// </summary>
public class DeviceStore
{
    /// <summary>受支持的文件格式版本(版本不符按空缓存处理,待发现重建)。</summary>
    public const int FormatVersion = 1;

    private static readonly JsonSerializerOptions FileOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>默认落盘路径:<c>%LocalAppData%\Qingniao\devices.json</c>(查看端 per 用户)。</summary>
    public static string DefaultFilePath { get; } = IoPath.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Qingniao",
        "devices.json");

    /// <summary>设备文件路径(绝对路径)。</summary>
    public string FilePath { get; }

    /// <summary>构造存储;<paramref name="filePath"/> 所在目录在写入时按受限 ACL 就绪。</summary>
    /// <exception cref="ArgumentException">路径为空或空白。</exception>
    public DeviceStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        FilePath = IoPath.GetFullPath(filePath);
    }

    /// <summary>
    /// 载入缓存条目。缺文件 = 空;损坏/版本不符 = 空;条目级校验失败(指纹非 16 位十六进制、
    /// 名字为空、LastSeen 缺失或非法、状态非法)跳过该条,端点/overlay 级失败仅丢该字段。
    /// </summary>
    public virtual IReadOnlyList<DeviceEntry> Load()
    {
        if (!IoFile.Exists(FilePath))
        {
            return [];
        }

        string text;
        try
        {
            text = IoFile.ReadAllText(FilePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return []; // 读不出即按空缓存(可由发现重建),不阻断目录启动
        }

        return Parse(text);
    }

    /// <summary>
    /// 全量落盘当前条目(受限 ACL 目录就绪 + 原子替换)。devices.json 是<b>高频覆写</b>的缓存文件,
    /// <c>AclFile.WriteWithAcl</c> 的「create-once、目标已存在静默返回」契约不适用——沿 KnownHostsStore
    /// 同款构件:<see cref="AclFile.WriteTempWithAcl"/>(临时文件建文件即挂受限 ACL、WriteThrough 落盘)
    /// + <c>File.Move(overwrite: true)</c> 原子替换(与 TrustList 落盘同纪律);落位文件的受限 ACL
    /// 来自临时文件本身。失败清临时文件后原样抛出 IO 异常,由调用方决定重试时机(目录按节流批次
    /// 重试,失败批次丢失但下一次变更即整快照重写)。
    /// </summary>
    public virtual void Save(IReadOnlyList<DeviceEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var directory = IoPath.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            AclFile.EnsureDirectoryAcl(directory);
        }

        var file = new DeviceFileDto
        {
            Version = FormatVersion,
            Devices = [.. entries.Select(ToDto)],
        };

        var tempPath = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            AclFile.WriteTempWithAcl(tempPath, JsonSerializer.SerializeToUtf8Bytes(file, FileOptions));
            IoFile.Move(tempPath, FilePath, overwrite: true);
        }
        catch
        {
            TryDeleteQuietly(tempPath);
            throw;
        }
    }

    /// <summary>尽力删除残留临时文件;失败不掩盖「写盘失败」的原始异常。</summary>
    private static void TryDeleteQuietly(string path)
    {
        try
        {
            IoFile.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------- 解析

    private IReadOnlyList<DeviceEntry> Parse(string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return []; // 损坏缓存按空处理(缓存语义,见类注释)
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("version", out var versionElement)
                || versionElement.ValueKind != JsonValueKind.Number
                || !versionElement.TryGetInt32(out var version)
                || version != FormatVersion
                || !root.TryGetProperty("devices", out var devicesElement)
                || devicesElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var entries = new List<DeviceEntry>();
            foreach (var deviceElement in devicesElement.EnumerateArray())
            {
                if (TryParseEntry(deviceElement) is { } entry)
                {
                    entries.Add(entry);
                }
            }

            return entries;
        }
    }

    /// <summary>条目级校验:身份键(指纹)与清扫基准(LastSeen)非法即整条跳过,其余字段降级兜底。</summary>
    private static DeviceEntry? TryParseEntry(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("fingerprint", out var fingerprintElement)
            || fingerprintElement.ValueKind != JsonValueKind.String
            || TryNormalizeFingerprint(fingerprintElement.GetString()) is not { } fingerprint
            || !element.TryGetProperty("name", out var nameElement)
            || nameElement.ValueKind != JsonValueKind.String
            || nameElement.GetString() is not { } name
            || name.Length == 0
            || !element.TryGetProperty("lastSeen", out var lastSeenElement)
            || lastSeenElement.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(
                lastSeenElement.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var lastSeen)
            || !element.TryGetProperty("state", out var stateElement)
            || stateElement.ValueKind != JsonValueKind.String
            || !Enum.TryParse<DevicePresence>(stateElement.GetString(), ignoreCase: true, out var state))
        {
            return null;
        }

        var sessionPort = 0;
        if (element.TryGetProperty("sessionPort", out var portElement)
            && portElement.ValueKind == JsonValueKind.Number
            && portElement.TryGetInt32(out var parsedPort)
            && parsedPort is >= 0 and <= 65535)
        {
            sessionPort = parsedPort; // 非法或缺键兜底 0(未知会话端口,沿 T3 缺键口径)
        }

        var endpoints = new List<IPEndPoint>();
        if (element.TryGetProperty("lanEndpoints", out var endpointsElement)
            && endpointsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var endpointElement in endpointsElement.EnumerateArray())
            {
                if (endpointElement.ValueKind == JsonValueKind.String
                    && endpointElement.GetString() is { } endpointText
                    && IPEndPoint.TryParse(endpointText, out var endpoint))
                {
                    endpoints.Add(endpoint);
                }
            }
        }

        string? overlayAddress = null;
        if (element.TryGetProperty("overlayAddress", out var overlayElement)
            && overlayElement.ValueKind == JsonValueKind.String
            && overlayElement.GetString() is { } overlayText
            && IPAddress.TryParse(overlayText, out var overlay)
            && overlay.AddressFamily == AddressFamily.InterNetworkV6)
        {
            overlayAddress = overlayText; // 非 IPv6 与 T3 读侧同口径:视同缺键(null)
        }

        return new DeviceEntry(fingerprint, name, sessionPort, endpoints, overlayAddress, lastSeen, state);
    }

    private DeviceDto ToDto(DeviceEntry entry) => new()
    {
        Fingerprint = entry.Fingerprint,
        Name = entry.Name,
        SessionPort = entry.SessionPort,
        LanEndpoints = [.. entry.LanEndpoints.Select(endpoint => endpoint.ToString())],
        OverlayAddress = entry.OverlayAddress,
        LastSeen = entry.LastSeen,
        State = entry.State.ToString(),
    };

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

    // 序列化形状与文件格式一一对应(camelCase 由 FileOptions 的命名策略给出;可省略字段为 null 时不写出)

    private sealed record DeviceFileDto
    {
        public int Version { get; init; }

        public List<DeviceDto> Devices { get; init; } = [];
    }

    private sealed record DeviceDto
    {
        public string Fingerprint { get; init; } = string.Empty;

        /// <summary>原始实例名(无显示名碰撞后缀)。</summary>
        public string Name { get; init; } = string.Empty;

        public int SessionPort { get; init; }

        public List<string> LanEndpoints { get; init; } = [];

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? OverlayAddress { get; init; }

        public DateTimeOffset LastSeen { get; init; }

        public string State { get; init; } = nameof(DevicePresence.Online);
    }
}
