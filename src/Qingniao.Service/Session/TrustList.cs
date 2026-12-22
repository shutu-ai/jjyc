using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Qingniao.Service.Session;

/// <summary>设备在信任列表中的状态(M2-T7)。</summary>
public enum TrustState
{
    /// <summary>不在信任列表中(既未受信也未被拒):被控端须经询问(现场 TOFU)由人决定是否受信。</summary>
    Unknown = 0,

    /// <summary>已受信:可以直接进入会话。</summary>
    Trusted,

    /// <summary>被明确拒绝(拉黑):一律断开,不询问。</summary>
    Denied,
}

/// <summary>
/// 信任列表文件损坏 / 结构非法 / 无法读写(M2-T7)。语义:fail-closed——信任列表不可信时被控端不得
/// 「当作全部未知」继续运行,更不得静默跳过坏条目;消息指出文件路径与出问题的条目。
/// </summary>
public sealed class TrustListException : Exception
{
    public TrustListException(string message)
        : base(message)
    {
    }

    public TrustListException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>信任列表中的一个条目(不可变)。<paramref name="Fingerprint"/> 恒为小写的 16 位十六进制节点指纹。</summary>
/// <param name="Fingerprint">节点指纹(SHA-256(Ed25519 公钥) 前 16 位小写十六进制,与 NodeIdentity.Fingerprint 同式)。</param>
/// <param name="DisplayName">显示名(拒绝条目可为空字符串)。</param>
/// <param name="RecordedAt">记录时刻(手改文件可省略)。</param>
public sealed record TrustEntry(string Fingerprint, string DisplayName, DateTimeOffset? RecordedAt);

/// <summary>
/// 被控端「信任设备列表」(M2-T7):维护哪些节点指纹受信 / 被拒,供会话协调器在握手后分类
/// (<see cref="Classify"/> → 受信直接进会话 / 未知经询问 / 被拒直接断)。
/// <para><b>文件格式</b>:UTF-8 JSON、缩进、字段 camelCase,便于人工编辑——
/// <c>{"version":1,"trusted":[{"fingerprint":"…","displayName":"…","trustedAt":"…"}],
/// "denied":[{"fingerprint":"…","displayName":"…","deniedAt":"…"}]}</c>。
/// 两个数组与条目的 displayName / 时间戳都可省略;未知字段被忽略;指纹大小写不敏感并容忍首尾空白。</para>
/// <para><b>fail-closed</b>:文件不是合法 JSON、根节点不是对象、version 缺失或不等于 <see cref="FormatVersion"/>、
/// 数组 / 条目结构非法、指纹不是 16 位十六进制、同一表内重复、同一指纹同时出现在两表——加载一律抛
/// <see cref="TrustListException"/>(绝不静默降级为「全部未知」或跳过坏条目),且不改动原文件。</para>
/// <para><b>写入</b>:<see cref="Trust"/> / <see cref="Deny"/> 立即以原子写(临时文件 + 替换)落盘,写盘失败抛
/// <see cref="TrustListException"/> 且内存状态不变(内存绝不领先于磁盘)。同一指纹在两表之间迁移而不重复。
/// 不做热重载:外部手改在重启后生效。</para>
/// <para>线程安全:读写经同一把锁串行化;<see cref="Trusted"/> / <see cref="Denied"/> 返回不可变快照。
/// 文件位置应由调用方放在受保护目录(默认落在身份目录内,仅 SYSTEM / Administrators / 服务账户可写)。</para>
/// </summary>
public sealed class TrustList
{
    /// <summary>受支持的文件格式版本。</summary>
    public const int FormatVersion = 1;

    private const string TempFileSuffix = ".tmp";

    private static readonly JsonSerializerOptions FileOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object _gate = new();
    private IReadOnlyList<TrustEntry> _trusted = [];
    private IReadOnlyList<TrustEntry> _denied = [];

    /// <summary>构造并加载信任列表;文件不存在 = 空列表(全部未知),首次写入前不创建文件。</summary>
    /// <exception cref="TrustListException">文件存在但损坏或结构非法(fail-closed)。</exception>
    public TrustList(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        FilePath = Path.GetFullPath(filePath);
        Load();
    }

    /// <summary>信任列表文件路径(绝对路径)。</summary>
    public string FilePath { get; }

    /// <summary>受信条目快照(按加入顺序)。</summary>
    public IReadOnlyList<TrustEntry> Trusted
    {
        get
        {
            lock (_gate)
            {
                return _trusted;
            }
        }
    }

    /// <summary>被拒条目快照(按加入顺序)。</summary>
    public IReadOnlyList<TrustEntry> Denied
    {
        get
        {
            lock (_gate)
            {
                return _denied;
            }
        }
    }

    /// <summary>分类一个节点指纹:受信 / 被拒 / 未知(指纹大小写不敏感,容忍首尾空白)。</summary>
    /// <exception cref="ArgumentException">指纹不是 16 个十六进制字符。</exception>
    public TrustState Classify(string fingerprint)
    {
        var normalized = NormalizeFingerprint(fingerprint, nameof(fingerprint));
        lock (_gate)
        {
            if (_trusted.Any(entry => entry.Fingerprint == normalized))
                return TrustState.Trusted;
            if (_denied.Any(entry => entry.Fingerprint == normalized))
                return TrustState.Denied;
            return TrustState.Unknown;
        }
    }

    /// <summary>
    /// 把设备加入受信表并立即落盘;若它此前在拒绝表中,随即迁出(明确的信任覆盖旧的拒绝)。
    /// 已受信且显示名未变时不重写文件(保留首次的 trustedAt)。
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="displayName"/> 为 null。</exception>
    /// <exception cref="ArgumentException">指纹格式非法,或显示名为空白。</exception>
    /// <exception cref="TrustListException">写盘失败(内存状态不变)。</exception>
    public void Trust(string fingerprint, string displayName)
    {
        var normalized = NormalizeFingerprint(fingerprint, nameof(fingerprint));
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        lock (_gate)
        {
            var existing = _trusted.FirstOrDefault(entry => entry.Fingerprint == normalized);
            if (existing is not null && existing.DisplayName == displayName)
                return;

            var updated = new TrustEntry(normalized, displayName, DateTimeOffset.UtcNow);
            TrustEntry[] nextTrusted = existing is null
                ? [.. _trusted, updated]
                : [.. _trusted.Select(entry => entry.Fingerprint == normalized ? updated : entry)];
            TrustEntry[] nextDenied = [.. _denied.Where(entry => entry.Fingerprint != normalized)];
            Save(nextTrusted, nextDenied);
            (_trusted, _denied) = (nextTrusted, nextDenied); // 落盘成功后才更新内存
        }
    }

    /// <summary>把设备加入拒绝表并立即落盘;若它此前在受信表中,随即迁出。已在拒绝表中则不重写文件。</summary>
    /// <exception cref="ArgumentException">指纹格式非法。</exception>
    /// <exception cref="TrustListException">写盘失败(内存状态不变)。</exception>
    public void Deny(string fingerprint)
    {
        var normalized = NormalizeFingerprint(fingerprint, nameof(fingerprint));
        lock (_gate)
        {
            if (_denied.Any(entry => entry.Fingerprint == normalized))
                return;

            TrustEntry[] nextTrusted = [.. _trusted.Where(entry => entry.Fingerprint != normalized)];
            TrustEntry[] nextDenied = [.. _denied, new TrustEntry(normalized, string.Empty, DateTimeOffset.UtcNow)];
            Save(nextTrusted, nextDenied);
            (_trusted, _denied) = (nextTrusted, nextDenied); // 落盘成功后才更新内存
        }
    }

    /// <summary>
    /// 把设备移出拒绝表(回未知)并立即落盘(M3A-T7 <c>undeny</c> 命令的表语义):拒绝表中无该指纹时抛
    /// <see cref="ArgumentException"/>(与 Trust / Deny 的入参口径一致),不做任何变更、不落盘;受信表不受牵连。
    /// </summary>
    /// <exception cref="ArgumentNullException">指纹为 null。</exception>
    /// <exception cref="ArgumentException">指纹格式非法,或拒绝表中没有该指纹。</exception>
    /// <exception cref="TrustListException">写盘失败(内存状态不变)。</exception>
    public void Undeny(string fingerprint)
    {
        var normalized = NormalizeFingerprint(fingerprint, nameof(fingerprint));
        lock (_gate)
        {
            if (_denied.All(entry => entry.Fingerprint != normalized))
                throw new ArgumentException($"拒绝表中没有该指纹:{normalized}(无需解除拉黑)。", nameof(fingerprint));

            TrustEntry[] nextDenied = [.. _denied.Where(entry => entry.Fingerprint != normalized)];
            Save(_trusted, nextDenied);
            _denied = nextDenied; // 落盘成功后才更新内存
        }
    }

    /// <summary>
    /// 改受信设备的显示名并立即落盘(M3A-T7 <c>rename</c> 命令的表语义):受信表中无该指纹时抛
    /// <see cref="ArgumentException"/>——<b>改名绝不创建受信</b>(与 <see cref="Trust"/> 的「覆盖即信任」区分开),
    /// 拒绝设备不适用;信任记录时刻(<see cref="TrustEntry.RecordedAt"/>)保持不变(改名不是新的信任决定)。
    /// 显示名相同则不重写文件。
    /// </summary>
    /// <exception cref="ArgumentNullException">指纹或显示名为 null。</exception>
    /// <exception cref="ArgumentException">指纹格式非法、显示名为空白,或受信表中没有该指纹。</exception>
    /// <exception cref="TrustListException">写盘失败(内存状态不变)。</exception>
    public void Rename(string fingerprint, string displayName)
    {
        var normalized = NormalizeFingerprint(fingerprint, nameof(fingerprint));
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        lock (_gate)
        {
            var index = _trusted.ToList().FindIndex(entry => entry.Fingerprint == normalized);
            if (index < 0)
                throw new ArgumentException($"受信表中没有该指纹:{normalized}(改名仅适用于受信设备)。", nameof(fingerprint));

            if (_trusted[index].DisplayName == displayName)
                return; // 幂等:无变化不重写

            var updated = new TrustEntry(normalized, displayName, _trusted[index].RecordedAt);
            TrustEntry[] nextTrusted = [.. _trusted.Select((entry, position) => position == index ? updated : entry)];
            Save(nextTrusted, _denied);
            _trusted = nextTrusted; // 落盘成功后才更新内存
        }
    }

    /// <summary>
    /// 受信表与拒绝表的一致性快照(M3A-T7 命令面 <c>trust-list</c> 的视图):同一把锁下取两表——Trust↔Deny 迁移
    /// 并发进行时也绝不出现「半次迁移」的撕裂视图。返回的集合不可变,可安全在锁外遍历。
    /// </summary>
    public (IReadOnlyList<TrustEntry> Trusted, IReadOnlyList<TrustEntry> Denied) Snapshot()
    {
        lock (_gate)
            return (_trusted, _denied);
    }

    /// <summary>校验并归一化节点指纹:去首尾空白,须为 16 个十六进制字符,返回小写。</summary>
    internal static string NormalizeFingerprint(string fingerprint, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(fingerprint, parameterName);
        var trimmed = fingerprint.Trim();
        if (trimmed.Length != 16 || !trimmed.All(Uri.IsHexDigit))
            throw new ArgumentException("节点指纹应为 16 个十六进制字符(如 0123456789abcdef)。", parameterName);
        return trimmed.ToLowerInvariant();
    }

    // ---------------------------------------------------------------- 加载

    private void Load()
    {
        if (!File.Exists(FilePath))
            return;

        string text;
        try
        {
            text = File.ReadAllText(FilePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new TrustListException($"信任列表文件 {FilePath} 无法读取。", exception);
        }

        lock (_gate)
        {
            (_trusted, _denied) = Parse(text);
        }
    }

    private (IReadOnlyList<TrustEntry> Trusted, IReadOnlyList<TrustEntry> Denied) Parse(string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException exception)
        {
            throw new TrustListException($"信任列表文件 {FilePath} 不是合法 JSON。", exception);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new TrustListException($"信任列表文件 {FilePath} 的根节点须为 JSON 对象。");

            if (!root.TryGetProperty("version", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var fileVersion))
            {
                throw new TrustListException($"信任列表文件 {FilePath} 的 version 须为整数。");
            }

            if (fileVersion != FormatVersion)
            {
                throw new TrustListException(
                    $"信任列表文件 {FilePath} 的 version {fileVersion} 与受支持的版本 {FormatVersion} 不符。");
            }

            var trusted = ParseEntries(root, listName: "trusted", timestampName: "trustedAt");
            var denied = ParseEntries(root, listName: "denied", timestampName: "deniedAt");
            var trustedFingerprints = new HashSet<string>(trusted.Select(entry => entry.Fingerprint), StringComparer.Ordinal);
            for (var index = 0; index < denied.Count; index++)
            {
                if (trustedFingerprints.Contains(denied[index].Fingerprint))
                {
                    throw new TrustListException(
                        $"信任列表文件 {FilePath} 的 denied[{index}] 的指纹同时出现在 trusted 中。");
                }
            }

            return (trusted, denied);
        }
    }

    private List<TrustEntry> ParseEntries(JsonElement root, string listName, string timestampName)
    {
        if (!root.TryGetProperty(listName, out var array))
            return []; // 数组可省略

        if (array.ValueKind != JsonValueKind.Array)
            throw new TrustListException($"信任列表文件 {FilePath} 的 {listName} 须为数组。");

        var entries = new List<TrustEntry>();
        var firstIndexByFingerprint = new Dictionary<string, int>(StringComparer.Ordinal);
        var index = 0;
        foreach (var element in array.EnumerateArray())
        {
            var label = $"{listName}[{index}]";
            var fingerprint = ParseFingerprint(element, label);
            if (firstIndexByFingerprint.TryGetValue(fingerprint, out var firstIndex))
            {
                throw new TrustListException(
                    $"信任列表文件 {FilePath} 的 {label} 与 {listName}[{firstIndex}] 的指纹重复。");
            }

            var recordedAt = ParseRecordedAt(element, timestampName);
            entries.Add(new TrustEntry(fingerprint, ParseDisplayName(element, label), recordedAt));
            firstIndexByFingerprint.Add(fingerprint, index);
            index++;
        }

        return entries;
    }

    private string ParseFingerprint(JsonElement element, string label)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new TrustListException($"信任列表文件 {FilePath} 的 {label} 须为对象。");

        if (!element.TryGetProperty("fingerprint", out var fingerprintElement)
            || fingerprintElement.ValueKind != JsonValueKind.String
            || fingerprintElement.GetString() is not { } raw)
        {
            throw new TrustListException($"信任列表文件 {FilePath} 的 {label} 缺少字符串 fingerprint。");
        }

        try
        {
            return NormalizeFingerprint(raw, "fingerprint");
        }
        catch (ArgumentException exception)
        {
            throw new TrustListException(
                $"信任列表文件 {FilePath} 的 {label} 的指纹须为 16 个十六进制字符,实际 \"{raw}\"。", exception);
        }
    }

    private string ParseDisplayName(JsonElement element, string label)
    {
        if (!element.TryGetProperty("displayName", out var nameElement) || nameElement.ValueKind == JsonValueKind.Null)
            return string.Empty; // 显示名可省略

        if (nameElement.ValueKind != JsonValueKind.String)
            throw new TrustListException($"信任列表文件 {FilePath} 的 {label} 的 displayName 须为字符串。");

        return nameElement.GetString() ?? string.Empty;
    }

    private static DateTimeOffset? ParseRecordedAt(JsonElement element, string timestampName)
    {
        // 时间戳仅为展示元数据:省略或无法解析都按「未记录」处理(不影响信任判定)
        if (!element.TryGetProperty(timestampName, out var timeElement) || timeElement.ValueKind != JsonValueKind.String)
            return null;

        return DateTimeOffset.TryParse(
            timeElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
    }

    // ---------------------------------------------------------------- 保存

    /// <summary>先写新状态到临时文件再原子替换;调用方在成功后才更新内存。任何失败抛 <see cref="TrustListException"/>。</summary>
    private void Save(IReadOnlyList<TrustEntry> trusted, IReadOnlyList<TrustEntry> denied)
    {
        var file = new TrustFileDto
        {
            Version = FormatVersion,
            Trusted = [.. trusted.Select(entry => new TrustedEntryDto
            {
                Fingerprint = entry.Fingerprint,
                DisplayName = entry.DisplayName,
                TrustedAt = entry.RecordedAt,
            })],
            Denied = [.. denied.Select(entry => new DeniedEntryDto
            {
                Fingerprint = entry.Fingerprint,
                DisplayName = entry.DisplayName,
                DeniedAt = entry.RecordedAt,
            })],
        };

        byte[] bytes;
        try
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(file, FileOptions);
        }
        catch (JsonException exception)
        {
            throw new TrustListException($"信任列表文件 {FilePath} 序列化失败。", exception);
        }

        var temporaryPath = FilePath + TempFileSuffix;
        try
        {
            File.WriteAllBytes(temporaryPath, bytes);
            File.Move(temporaryPath, FilePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDeleteQuietly(temporaryPath);
            throw new TrustListException($"信任列表文件 {FilePath} 写入失败。", exception);
        }
    }

    private void TryDeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 清理残留临时文件失败:不影响「写盘失败」的原始结论
        }
    }

    // 序列化形状与文件格式一一对应(camelCase 由 FileOptions 的命名策略给出;可省略字段为 null 时不写出)

    private sealed record TrustFileDto
    {
        public int Version { get; init; }

        public List<TrustedEntryDto> Trusted { get; init; } = [];

        public List<DeniedEntryDto> Denied { get; init; } = [];
    }

    private sealed record TrustedEntryDto
    {
        public string Fingerprint { get; init; } = string.Empty;

        public string DisplayName { get; init; } = string.Empty;

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? TrustedAt { get; init; }
    }

    private sealed record DeniedEntryDto
    {
        public string Fingerprint { get; init; } = string.Empty;

        public string DisplayName { get; init; } = string.Empty;

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? DeniedAt { get; init; }
    }
}
