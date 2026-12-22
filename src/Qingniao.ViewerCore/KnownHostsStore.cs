using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Qingniao.Core.Security;
using IoFile = System.IO.File;
using IoPath = System.IO.Path;

namespace Qingniao.ViewerCore;

/// <summary>
/// 已知设备钉扎文件损坏 / 结构非法 / 无法读写(M3A-T8)。语义:fail-closed——known-hosts 是<b>信任钉扎</b>存储,
/// 不可读时绝不允许「当作无已知设备」继续(那等于把钉扎清零,首连提示与换名迁移全部失守);
/// 消息指出文件路径与出问题的条目,GUI 捕获后禁连并呈现错误。
/// </summary>
public sealed class KnownHostsStoreException : Exception
{
    public KnownHostsStoreException(string message)
        : base(message)
    {
    }

    public KnownHostsStoreException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>known-hosts.json 中的一个条目(不可变)。<paramref name="Fingerprint"/> 恒为小写 16 位十六进制节点指纹。</summary>
/// <param name="Name">设备名(mDNS 实例名原样存取,序等值匹配)。</param>
/// <param name="Fingerprint">该设备已被显式信任的节点指纹(SHA-256(Ed25519 公钥) 前 16 位小写十六进制)。</param>
/// <param name="FirstTrustedAt">首次显式信任时刻(重信覆盖指纹时不重置;手改文件可缺省)。</param>
public sealed record KnownHostEntry(string Name, string Fingerprint, DateTimeOffset? FirstTrustedAt);

/// <summary>
/// 查看端「已知设备钉扎」存储(M3A-T8):<c>%LocalAppData%\Qingniao\known-hosts.json</c>,T2
/// <see cref="AclFile"/> 同款纪律(目录受限 ACL + 原子写落位)。查看端以交互用户运行,受限 ACL 的
/// 「当前用户」即该用户,与身份目录同一保护边界。
/// <para><b>信任语义(与 DeviceStore 的缓存降级相反)</b>:known-hosts 记录「该设备名已被本端用户<b>显式</b>
/// 信任的指纹」——TOFU 双锚点中的主控端锚(T11 显式确认后才 <see cref="Record"/>;mDNS TXT 声称仅为核对信息,
/// 绝不据其自动建信)。钉扎裁决(R3 规则表:①声称不符拒绝 ②身份变化拒绝 ③首连显式确认 ④同指纹换名迁移)
/// 见 <see cref="KnownHostsPinning"/>,GUI(T11)消费其出口;本存储只承载「名 → 已信指纹」事实。</para>
/// <para><b>fail-closed</b>:构造即载入;文件存在但损坏 / 结构非法 / 版本不符 / 条目非法(含重名)一律抛
/// <see cref="KnownHostsStoreException"/>(GUI 捕获后禁连 + 呈现),绝不静默当作无已知设备继续。
/// 文件不存在 = 无已知设备(首写前不创建文件)。写路径:内存变更 → 原子落盘 → 成功后才生效(写失败内存不变)。</para>
/// </summary>
public sealed class KnownHostsStore
{
    /// <summary>受支持的文件格式版本。</summary>
    public const int FormatVersion = 1;

    private static readonly JsonSerializerOptions FileOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>默认落盘路径:<c>%LocalAppData%\Qingniao\known-hosts.json</c>(查看端 per 用户)。</summary>
    public static string DefaultFilePath { get; } = IoPath.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Qingniao",
        "known-hosts.json");

    private readonly object _gate = new();
    private readonly Dictionary<string, KnownHostEntry> _entriesByName = new(StringComparer.Ordinal);

    /// <summary>构造并载入已知设备;文件不存在 = 空存储,首次写入前不创建文件。</summary>
    /// <exception cref="ArgumentException">路径为空或空白。</exception>
    /// <exception cref="KnownHostsStoreException">文件存在但损坏或结构非法(fail-closed)。</exception>
    public KnownHostsStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        FilePath = IoPath.GetFullPath(filePath);
        Load();
    }

    /// <summary>已知设备文件路径(绝对路径)。</summary>
    public string FilePath { get; }

    /// <summary>按设备名取已信任指纹(序等值匹配)。未知名返回 false(<paramref name="fingerprint"/> 为空串)。</summary>
    /// <exception cref="ArgumentNullException">设备名为 null。</exception>
    public bool TryGet(string deviceName, out string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(deviceName);
        lock (_gate)
        {
            if (_entriesByName.TryGetValue(deviceName, out var entry))
            {
                fingerprint = entry.Fingerprint;
                return true;
            }
        }

        fingerprint = string.Empty;
        return false;
    }

    /// <summary>
    /// 把设备名钉扎到给定指纹并立即落盘:首信新增(首次信任时刻 = 现在);重信覆盖指纹(显式重新信任,
    /// 首次信任时刻不重置)。写盘失败抛 IO 异常且内存状态不变。
    /// </summary>
    /// <exception cref="ArgumentNullException">设备名或指纹为 null。</exception>
    /// <exception cref="ArgumentException">设备名空白,或指纹不是 16 个十六进制字符。</exception>
    public void Record(string deviceName, string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(deviceName);
        ArgumentNullException.ThrowIfNull(fingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceName);
        var normalized = NormalizeFingerprint(fingerprint);

        lock (_gate)
        {
            _entriesByName.TryGetValue(deviceName, out var entry);
            var updated = new KnownHostEntry(deviceName, normalized, entry?.FirstTrustedAt ?? DateTimeOffset.UtcNow);
            Save(entry is null ? [.. _entriesByName.Values, updated] : Replace(deviceName, updated));
            _entriesByName[deviceName] = updated; // 落盘成功后才更新内存
        }
    }

    /// <summary>
    /// 设备改名迁移(④ 同指纹换名,GUI 确认后调用):旧名下条目迁移为新名,指纹与首次信任时刻原样保留,
    /// 不重复询问被控端。同名迁移为幂等无变化;新名已被其他设备占用则拒绝(钉扎语义不得含混)。
    /// </summary>
    /// <exception cref="ArgumentNullException">任一设备名为 null。</exception>
    /// <exception cref="ArgumentException">设备名空白、旧名不存在,或新名已被其他设备占用。</exception>
    public void Rename(string oldName, string newName)
    {
        ArgumentNullException.ThrowIfNull(oldName);
        ArgumentNullException.ThrowIfNull(newName);
        ArgumentException.ThrowIfNullOrWhiteSpace(oldName);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);

        lock (_gate)
        {
            if (!_entriesByName.TryGetValue(oldName, out var entry))
                throw new ArgumentException($"已知设备中没有该设备名:{oldName}(改名仅适用于已受信设备)。", nameof(oldName));
            if (oldName == newName)
                return; // 幂等:无变化不重写
            if (_entriesByName.ContainsKey(newName))
                throw new ArgumentException($"设备名 {newName} 已被指纹 {_entriesByName[newName].Fingerprint} 占用,拒绝改名迁移。", nameof(newName));

            var updated = entry with { Name = newName };
            Save([.. _entriesByName.Values.Where(candidate => candidate.Name != oldName), updated]);
            _entriesByName.Remove(oldName); // 落盘成功后才更新内存
            _entriesByName[newName] = updated;
        }
    }

    /// <summary>
    /// 一次性取齐钉扎裁决(<see cref="KnownHostsPinning.Evaluate"/>)的查询输入:该名是否已钉扎及其指纹、
    /// 实测指纹当前挂在哪个设备名下(首见名;④ 换名迁移即从该名迁起)。
    /// </summary>
    /// <exception cref="ArgumentNullException">设备名或指纹为 null。</exception>
    /// <exception cref="ArgumentException">指纹不是 16 个十六进制字符(实测指纹来自本端已验签握手,格式非法即缺陷)。</exception>
    public KnownHostsLookup Lookup(string deviceName, string measuredFingerprint)
    {
        ArgumentNullException.ThrowIfNull(deviceName);
        var normalized = NormalizeFingerprint(measuredFingerprint);
        lock (_gate)
        {
            _entriesByName.TryGetValue(deviceName, out var pinnedEntry);
            var knownNameForFingerprint = _entriesByName
                .FirstOrDefault(candidate => candidate.Value.Fingerprint == normalized).Key;
            return new KnownHostsLookup(
                pinnedEntry is not null,
                pinnedEntry?.Fingerprint,
                knownNameForFingerprint);
        }
    }

    /// <summary>钉扎裁决输入的校验形:指纹须为 16 个十六进制字符,归一为小写(与 TrustList/T3 同口径)。</summary>
    /// <exception cref="ArgumentNullException">指纹为 null。</exception>
    /// <exception cref="ArgumentException">指纹不是 16 个十六进制字符。</exception>
    internal static string NormalizeFingerprint(string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        var trimmed = fingerprint.Trim();
        if (trimmed.Length != 16 || !trimmed.All(Uri.IsHexDigit))
            throw new ArgumentException("节点指纹应为 16 个十六进制字符(如 0123456789abcdef)。", nameof(fingerprint));
        return trimmed.ToLowerInvariant();
    }

    // ---------------------------------------------------------------- 载入(fail-closed)

    private void Load()
    {
        if (!IoFile.Exists(FilePath))
            return;

        string text;
        try
        {
            text = IoFile.ReadAllText(FilePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new KnownHostsStoreException($"已知设备文件 {FilePath} 无法读取。", exception);
        }

        lock (_gate)
        {
            foreach (var entry in Parse(text))
                _entriesByName[entry.Name] = entry;
        }
    }

    private List<KnownHostEntry> Parse(string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException exception)
        {
            throw new KnownHostsStoreException($"已知设备文件 {FilePath} 不是合法 JSON。", exception);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new KnownHostsStoreException($"已知设备文件 {FilePath} 的根节点须为 JSON 对象。");

            if (!root.TryGetProperty("version", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var fileVersion))
            {
                throw new KnownHostsStoreException($"已知设备文件 {FilePath} 的 version 须为整数。");
            }

            if (fileVersion != FormatVersion)
            {
                throw new KnownHostsStoreException(
                    $"已知设备文件 {FilePath} 的 version {fileVersion} 与受支持的版本 {FormatVersion} 不符。");
            }

            // 钉扎文件按严格形状:entries 必须为数组(与可重建的 DeviceStore 缓存不同,信任文件缺键即存疑)
            if (!root.TryGetProperty("entries", out var array) || array.ValueKind != JsonValueKind.Array)
                throw new KnownHostsStoreException($"已知设备文件 {FilePath} 的 entries 须为数组。");

            var entries = new List<KnownHostEntry>();
            var index = 0;
            foreach (var element in array.EnumerateArray())
            {
                var entry = ParseEntry(element, index);
                if (entries.Any(candidate => candidate.Name == entry.Name))
                {
                    throw new KnownHostsStoreException(
                        $"已知设备文件 {FilePath} 的 entries[{index}] 与先前条目的设备名重复:{entry.Name}(钉扎必须无歧义)。");
                }

                entries.Add(entry);
                index++;
            }

            return entries;
        }
    }

    private KnownHostEntry ParseEntry(JsonElement element, int index)
    {
        var label = $"entries[{index}]";
        if (element.ValueKind != JsonValueKind.Object)
            throw new KnownHostsStoreException($"已知设备文件 {FilePath} 的 {label} 须为对象。");

        if (!element.TryGetProperty("name", out var nameElement)
            || nameElement.ValueKind != JsonValueKind.String
            || nameElement.GetString() is not { } name
            || name.Length == 0)
        {
            throw new KnownHostsStoreException($"已知设备文件 {FilePath} 的 {label} 缺少非空字符串 name。");
        }

        if (!element.TryGetProperty("fingerprint", out var fingerprintElement)
            || fingerprintElement.ValueKind != JsonValueKind.String
            || fingerprintElement.GetString() is not { } rawFingerprint)
        {
            throw new KnownHostsStoreException($"已知设备文件 {FilePath} 的 {label} 缺少字符串 fingerprint。");
        }

        string fingerprint;
        try
        {
            fingerprint = NormalizeFingerprint(rawFingerprint);
        }
        catch (ArgumentException exception)
        {
            throw new KnownHostsStoreException(
                $"已知设备文件 {FilePath} 的 {label} 的指纹须为 16 个十六进制字符,实际 \"{rawFingerprint}\"。", exception);
        }

        // firstTrustedAt 仅为展示元数据:省略或无法解析按「未记录」处理(不影响钉扎判定)
        DateTimeOffset? firstTrustedAt = null;
        if (element.TryGetProperty("firstTrustedAt", out var timeElement) && timeElement.ValueKind == JsonValueKind.String)
        {
            firstTrustedAt = DateTimeOffset.TryParse(
                timeElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed
                : null;
        }

        return new KnownHostEntry(name, fingerprint, firstTrustedAt);
    }

    // ---------------------------------------------------------------- 保存(原子落盘)

    /// <summary>
    /// 受限 ACL 目录就绪 + T2 AclFile 原子写落位;任何失败清临时文件后原样抛出(调用方内存状态不变)。
    /// known-hosts 是<b>高频覆写</b>的信任文件,<c>AclFile.WriteWithAcl</c> 的「create-once、目标已存在静默返回」
    /// 契约不适用——故用其构件 <see cref="AclFile.WriteTempWithAcl"/>(临时文件建文件即挂受限 ACL、WriteThrough
    /// 落盘)+ <c>File.Move(overwrite: true)</c> 原子替换(与 TrustList 落盘同纪律)。
    /// </summary>
    private void Save(IReadOnlyList<KnownHostEntry> entries)
    {
        var directory = IoPath.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory))
            AclFile.EnsureDirectoryAcl(directory);

        var file = new KnownHostsFileDto
        {
            Version = FormatVersion,
            Entries = [.. entries.Select(entry => new KnownHostEntryDto
            {
                Name = entry.Name,
                Fingerprint = entry.Fingerprint,
                FirstTrustedAt = entry.FirstTrustedAt,
            })],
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

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            IoFile.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 清理残留临时文件失败:不掩盖「写盘失败」的原始异常
        }
    }

    /// <summary>条目整体替换的有序视图(Record 覆盖 / Rename 迁移共用,不原地改字典序)。</summary>
    private List<KnownHostEntry> Replace(string deviceName, KnownHostEntry updated) => [..
        _entriesByName.Values.Select(candidate => candidate.Name == deviceName ? updated : candidate)];

    // 序列化形状与文件格式一一对应(camelCase 由 FileOptions 的命名策略给出)

    private sealed record KnownHostsFileDto
    {
        public int Version { get; init; }

        public List<KnownHostEntryDto> Entries { get; init; } = [];
    }

    private sealed record KnownHostEntryDto
    {
        public string Name { get; init; } = string.Empty;

        public string Fingerprint { get; init; } = string.Empty;

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? FirstTrustedAt { get; init; }
    }
}
