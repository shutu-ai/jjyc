using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Qingniao.Core.Security;
using Qingniao.ViewerCore;

namespace Qingniao.Tests;

/// <summary>
/// 查看端已知设备钉扎(M3A-T8 Step 1)单元测试。全部离线,真实文件 I/O:
/// <list type="bullet">
/// <item>(e) Store:Record/TryGet 往返(跨实例重载保持),JSON 形状逐字段钉死
/// (<c>{"version":1,"entries":[{"name","fingerprint","firstTrustedAt"}]}</c>),落盘经 T2 AclFile
/// 受限 ACL(文件与其所在目录均断言)。</item>
/// <item>fail-closed:文件损坏 / 结构非法 / 版本不符 / 条目非法(含重名)一律抛
/// <see cref="KnownHostsStoreException"/>——绝不静默当作「无已知设备」继续(那等于把钉扎清零)。</item>
/// <item>(f) 钉扎规则(R3 四出口 + 既有信任直连)纯函数级:规则表驱动,输入 =
/// (known-hosts 查询结果, mDNS TXT 声称指纹或 null, 握手实测指纹) → 出口枚举,不经 GUI。</item>
/// </list>
/// </summary>
public class KnownHostsStoreTests : IDisposable
{
    private const string FingerprintA = "0123456789abcdef";

    private const string FingerprintB = "fedcba9876543210";

    private readonly List<string> _tempDirectories = new();

    /// <summary>ACL 形状测试写入前的时间基准(秒):firstTrustedAt 必落在此之后。</summary>
    private long _unixSecondsBeforeRecord;

    /// <summary>创建临时目录并登记;测试结束时统一删除,不向 %TEMP% 泄漏。</summary>
    private string CreateTempDir()
    {
        var directory = Directory.CreateTempSubdirectory("qingniao-knownhosts-test-").FullName;
        _tempDirectories.Add(directory);
        return directory;
    }

    public void Dispose()
    {
        foreach (var directory in _tempDirectories)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 删除失败不影响测试结论
            }
        }
    }

    private string FilePathIn(string directory) => Path.Combine(directory, "known-hosts.json");

    // ---------------------------------------------------------------- (e) Store:往返与形状

    [Fact]
    public void MissingFile_TryGetFalse_AndFileNotCreatedUntilFirstWrite()
    {
        var path = FilePathIn(CreateTempDir());
        var store = new KnownHostsStore(path);

        Assert.False(store.TryGet("PC-A", out var fingerprint));
        Assert.Equal(string.Empty, fingerprint);
        Assert.False(File.Exists(path)); // 首次写入前不创建文件(与 TrustList 同纪律)

        store.Record("PC-A", FingerprintA);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Record_TryGet_RoundTrip_PersistsAcrossInstances()
    {
        var path = FilePathIn(CreateTempDir());
        var store = new KnownHostsStore(path);
        store.Record("PC-A", FingerprintA);
        store.Record("PC-B", FingerprintB);

        Assert.True(store.TryGet("PC-A", out var a));
        Assert.Equal(FingerprintA, a);
        Assert.True(store.TryGet("PC-B", out var b));
        Assert.Equal(FingerprintB, b);

        var reloaded = new KnownHostsStore(path); // 跨实例重载:落盘真实生效
        Assert.True(reloaded.TryGet("PC-A", out var reloadedA));
        Assert.Equal(FingerprintA, reloadedA);
        Assert.False(reloaded.TryGet("pc-a", out _)); // 设备名按序等值匹配(mDNS 实例名原样存取)
    }

    [Fact]
    [SupportedOSPlatform("windows")] // ACL 状态断言为 Windows 专属 API(项目硬约束:Windows-only)
    public void Record_WritesSpecJsonShape_AndRestrictedAcl()
    {
        var tempDir = CreateTempDir();
        var path = FilePathIn(tempDir);
        var store = new KnownHostsStore(path);
        _unixSecondsBeforeRecord = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        store.Record("PC-A", FingerprintA);

        // JSON 形状(简报钉死):{"version":1,"entries":[{"name","fingerprint","firstTrustedAt"}]}
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.Equal(2, root.EnumerateObject().Count()); // 恰 version 与 entries 两键
        Assert.Equal(1, root.GetProperty("version").GetInt32());

        var entries = root.GetProperty("entries");
        Assert.Equal(JsonValueKind.Array, entries.ValueKind);
        var entry = Assert.Single(entries.EnumerateArray());
        Assert.Equal(3, entry.EnumerateObject().Count()); // 恰 name / fingerprint / firstTrustedAt 三键
        Assert.Equal("PC-A", entry.GetProperty("name").GetString());
        Assert.Equal(FingerprintA, entry.GetProperty("fingerprint").GetString());
        Assert.InRange(
            DateTimeOffset.Parse(entry.GetProperty("firstTrustedAt").GetString()!, CultureInfo.InvariantCulture)
                .ToUnixTimeSeconds(),
            _unixSecondsBeforeRecord - 1,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1); // firstTrustedAt 为刚写入的可解析时刻

        // 受限 ACL 断言(简报 (e)):known-hosts.json 文件与其所在目录均禁继承、三主体 FullControl
        Assert.True(AclFile.HasFullControlAcl(path), "known-hosts.json 文件须为受限 ACL");
        Assert.True(
            AclFile.HasFullControlAcl(new DirectoryInfo(tempDir).GetAccessControl()),
            "known-hosts.json 所在目录须为受限 ACL");
    }

    [Fact]
    public void Record_OverwritesFingerprint_PreservesFirstTrustedAt()
    {
        var path = FilePathIn(CreateTempDir());
        var store = new KnownHostsStore(path);
        store.Record("PC-A", FingerprintA);
        var firstTrustedAt = ReadFirstTrustedAt(path);

        store.Record("PC-A", FingerprintB); // 显式重新信任:覆盖指纹,首次信任时刻不重置

        Assert.True(store.TryGet("PC-A", out var fingerprint));
        Assert.Equal(FingerprintB, fingerprint);
        Assert.Equal(firstTrustedAt, ReadFirstTrustedAt(path));
    }

    [Fact]
    public void Record_InvalidFingerprintOrName_Throws_NothingWritten()
    {
        var path = FilePathIn(CreateTempDir());
        var store = new KnownHostsStore(path);

        Assert.Throws<ArgumentNullException>(() => store.Record(null!, FingerprintA));
        Assert.Throws<ArgumentException>(() => store.Record("   ", FingerprintA));
        Assert.Throws<ArgumentNullException>(() => store.Record("PC-A", null!));
        Assert.Throws<ArgumentNullException>(() => store.TryGet(null!, out _));
        foreach (var malformed in new[] { "", "   ", "0123456789abcde", "0123456789abcdef0", "0123456789abcde@", "不是十六进制指纹" })
            Assert.Throws<ArgumentException>(() => store.Record("PC-A", malformed));

        Assert.False(store.TryGet("PC-A", out _));
        Assert.False(File.Exists(path)); // 校验失败不落任何盘

        store.Record("PC-A", "  ABCDEF0123456789  "); // 指纹容忍首尾空白,归一为小写
        Assert.True(store.TryGet("PC-A", out var normalized));
        Assert.Equal("abcdef0123456789", normalized);
    }

    [Fact]
    public void Rename_MigratesEntry_PreservesFingerprintAndFirstTrustedAt()
    {
        var path = FilePathIn(CreateTempDir());
        var store = new KnownHostsStore(path);
        store.Record("PC-Old", FingerprintA);
        var firstTrustedAt = ReadFirstTrustedAt(path);

        store.Rename("PC-Old", "PC-New"); // ④ 同指纹换名:GUI 确认后迁移,不重复询问被控端

        Assert.False(store.TryGet("PC-Old", out _));
        Assert.True(store.TryGet("PC-New", out var fingerprint));
        Assert.Equal(FingerprintA, fingerprint);
        Assert.Equal(firstTrustedAt, ReadFirstTrustedAt(path));

        var reloaded = new KnownHostsStore(path);
        Assert.False(reloaded.TryGet("PC-Old", out _));
        Assert.True(reloaded.TryGet("PC-New", out _));
    }

    [Fact]
    public void Rename_UnknownOldNameOrExistingNewName_Throws()
    {
        var path = FilePathIn(CreateTempDir());
        var store = new KnownHostsStore(path);
        store.Record("PC-A", FingerprintA);
        store.Record("PC-B", FingerprintB);

        Assert.Throws<ArgumentNullException>(() => store.Rename(null!, "PC-New"));
        Assert.Throws<ArgumentException>(() => store.Rename("   ", "PC-New"));
        Assert.Throws<ArgumentNullException>(() => store.Rename("PC-A", null!));
        Assert.Throws<ArgumentException>(() => store.Rename("PC-A", "   "));
        Assert.Throws<ArgumentException>(() => store.Rename("PC-Missing", "PC-New")); // 旧名不存在
        Assert.Throws<ArgumentException>(() => store.Rename("PC-A", "PC-B")); // 新名已被占用:钉扎语义不得含混

        store.Rename("PC-A", "PC-A"); // 同名迁移:幂等无变化
        Assert.True(store.TryGet("PC-A", out var fingerprint));
        Assert.Equal(FingerprintA, fingerprint);
    }

    // ---------------------------------------------------------------- (e) Store:损坏 fail-closed

    [Theory]
    [InlineData("not-json-at-all")] // 不是合法 JSON
    [InlineData("[]")] // 根节点非对象
    [InlineData("{\"entries\":[]}")] // 缺 version
    [InlineData("{\"version\":\"1\",\"entries\":[]}")] // version 非整数
    [InlineData("{\"version\":2,\"entries\":[]}")] // 版本不符
    [InlineData("{\"version\":1}")] // 缺 entries(信任钉扎文件按严格形状,数组不省略)
    [InlineData("{\"version\":1,\"entries\":{}}")] // entries 非数组
    [InlineData("{\"version\":1,\"entries\":[\"PC-A\"]}")] // 条目非对象
    [InlineData("{\"version\":1,\"entries\":[{\"fingerprint\":\"0123456789abcdef\",\"firstTrustedAt\":\"2026-01-01T00:00:00Z\"}]}")] // 缺 name
    [InlineData("{\"version\":1,\"entries\":[{\"name\":\"\",\"fingerprint\":\"0123456789abcdef\"}]}")] // 空名
    [InlineData("{\"version\":1,\"entries\":[{\"name\":\"PC-A\"}]}")] // 缺 fingerprint
    [InlineData("{\"version\":1,\"entries\":[{\"name\":\"PC-A\",\"fingerprint\":\"nothex\"}]}")] // 指纹非法
    [InlineData("{\"version\":1,\"entries\":[{\"name\":\"PC-A\",\"fingerprint\":\"0123456789abcdef\"},{\"name\":\"PC-A\",\"fingerprint\":\"fedcba9876543210\"}]}")] // 重名:钉扎必须无歧义
    public void CorruptFile_FailsClosed_ThrowsNamingFile(string content)
    {
        var path = FilePathIn(CreateTempDir());
        File.WriteAllText(path, content);

        var failure = Assert.Throws<KnownHostsStoreException>(() => _ = new KnownHostsStore(path));
        Assert.Contains(path, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnreadableFile_FailsClosed_ThrowsNamingFile()
    {
        var path = FilePathIn(CreateTempDir());
        File.WriteAllText(path, "{\"version\":1,\"entries\":[]}");

        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // 文件被独占占用(读不出):fail-closed 抛出并指出文件路径,绝不当作「无已知设备」继续
            var failure = Assert.Throws<KnownHostsStoreException>(() => _ = new KnownHostsStore(path));
            Assert.Contains(path, failure.Message, StringComparison.Ordinal);
        }
    }

    // ---------------------------------------------------------------- 查询结果(纯函数裁决的输入)

    [Fact]
    public void Lookup_BuildsEvaluatorInput_FromCurrentEntries()
    {
        var path = FilePathIn(CreateTempDir());
        var store = new KnownHostsStore(path);
        store.Record("PC-A", FingerprintA);
        store.Record("PC-B", FingerprintB);

        // 名下已钉扎:PinnedFingerprint 即该名指纹;同指纹也在本名下,KnownNameForFingerprint 与名一致(裁决不消费)
        var pinned = store.Lookup("PC-A", FingerprintA);
        Assert.True(pinned.HasNameRecord);
        Assert.Equal(FingerprintA, pinned.PinnedFingerprint);
        Assert.Equal("PC-A", pinned.KnownNameForFingerprint);

        // 换名候选:该名无记录,但实测指纹已在旧名下受信
        var renamed = store.Lookup("PC-New", FingerprintA);
        Assert.False(renamed.HasNameRecord);
        Assert.Null(renamed.PinnedFingerprint);
        Assert.Equal("PC-A", renamed.KnownNameForFingerprint);

        // 全新设备:名与指纹均未见
        var fresh = store.Lookup("PC-New", "ffffffffffffffff");
        Assert.False(fresh.HasNameRecord);
        Assert.Null(fresh.PinnedFingerprint);
        Assert.Null(fresh.KnownNameForFingerprint);

        Assert.Throws<ArgumentNullException>(() => store.Lookup(null!, FingerprintA));
        Assert.Throws<ArgumentException>(() => store.Lookup("PC-A", "nothex"));
    }

    // ---------------------------------------------------------------- (f) 钉扎规则(R3 规则表,纯函数级)

    /// <summary>构造已知主机查询结果的便捷形。</summary>
    private static KnownHostsLookup Lookup(
        bool hasNameRecord = false,
        string? pinnedFingerprint = null,
        string? knownNameForFingerprint = null) =>
        new(hasNameRecord, pinnedFingerprint, knownNameForFingerprint);

    /// <summary>
    /// 规则表全走查:①声称不符 → 拒绝(含优先于②、含声称指纹不可解析的 fail-closed);
    /// ②名下钉扎不同指纹 → 拒绝;③首连 → 必须经 GUI 显式确认(即便 TXT 声称一致——声称不作信任依据);
    /// ④同指纹换名 → GUI 确认后 Rename 迁移;名下钉扎同指纹(声称核对过/无声称)→ 直接连接无需 GUI。
    /// </summary>
    public static TheoryData<KnownHostsLookup, string?, string, KnownHostsPinningOutcome> PinningRuleTable() => new()
    {
        // 名下钉扎同指纹:日常重连,直接连接(出口 0,无 GUI 参与)
        { Lookup(true, FingerprintA, "PC-A"), FingerprintA, FingerprintA, KnownHostsPinningOutcome.Trusted },
        { Lookup(true, FingerprintA, "PC-A"), null, FingerprintA, KnownHostsPinningOutcome.Trusted },

        // ①声称不符:TXT 声称 ≠ 实测(既覆盖未钉扎的伪冒通告,也覆盖已钉扎设备的声称被篡改)
        { Lookup(false, null, null), FingerprintB, FingerprintA, KnownHostsPinningOutcome.RejectClaimMismatch },
        { Lookup(true, FingerprintA, "PC-A"), FingerprintB, FingerprintA, KnownHostsPinningOutcome.RejectClaimMismatch },
        { Lookup(true, FingerprintA, "PC-A"), "not-a-fingerprint", FingerprintA, KnownHostsPinningOutcome.RejectClaimMismatch }, // 声称无法解析即不符,绝不放行

        // ①优先于②:声称不符时按「主动干扰信号」报①,而非「身份变化」
        { Lookup(true, FingerprintB, "PC-A"), FingerprintB, FingerprintA, KnownHostsPinningOutcome.RejectClaimMismatch },

        // ②名下钉扎不同指纹(声称一致或缺声称):设备身份变化,需显式重新信任
        { Lookup(true, FingerprintB, "PC-A"), null, FingerprintA, KnownHostsPinningOutcome.RejectIdentityChanged },
        { Lookup(true, FingerprintB, "PC-A"), FingerprintA, FingerprintA, KnownHostsPinningOutcome.RejectIdentityChanged },

        // ③首连:名与指纹均未见 → 必须经 GUI 显式确认后方可 Record;TXT 声称一致也不自动信任(mDNS 未经认证)
        { Lookup(false, null, null), null, FingerprintA, KnownHostsPinningOutcome.RequireExplicitConfirm },
        { Lookup(false, null, null), FingerprintA, FingerprintA, KnownHostsPinningOutcome.RequireExplicitConfirm },

        // ④同指纹换名:旧名下已有同指纹 → GUI 确认后 Rename 迁移;声称不符仍按①先拒
        { Lookup(false, null, "PC-Old"), null, FingerprintA, KnownHostsPinningOutcome.ConfirmRename },
        { Lookup(false, null, "PC-Old"), FingerprintA, FingerprintA, KnownHostsPinningOutcome.ConfirmRename },
        { Lookup(false, null, "PC-Old"), FingerprintB, FingerprintA, KnownHostsPinningOutcome.RejectClaimMismatch },
    };

    [Theory]
    [MemberData(nameof(PinningRuleTable))]
    public void PinningRule_EvaluatesTableDriven(
        KnownHostsLookup lookup, string? claimedFingerprint, string measuredFingerprint, KnownHostsPinningOutcome expected)
    {
        Assert.Equal(expected, KnownHostsPinning.Evaluate(lookup, claimedFingerprint, measuredFingerprint));
    }

    [Fact]
    public void PinningRule_AcceptedClaimCaseInsensitive_MeasuredMustBeWellFormed()
    {
        // 声称指纹大小写不敏感(格式合法时归一比较):大写声称 + 同值实测 = 声称一致
        Assert.Equal(
            KnownHostsPinningOutcome.Trusted,
            KnownHostsPinning.Evaluate(Lookup(true, "abcdef0123456789", "PC-A"), "ABCDEF0123456789", "abcdef0123456789"));

        // 实测指纹来自本端已验签的握手,格式非法 = 本端实现缺陷,入参即拒绝
        Assert.Throws<ArgumentNullException>(
            () => KnownHostsPinning.Evaluate(Lookup(false, null, null), null, null!));
        Assert.Throws<ArgumentException>(
            () => KnownHostsPinning.Evaluate(Lookup(false, null, null), null, "nothex"));
    }

    private static DateTimeOffset ReadFirstTrustedAt(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return DateTimeOffset.Parse(
            document.RootElement.GetProperty("entries")[0].GetProperty("firstTrustedAt").GetString()!,
            CultureInfo.InvariantCulture);
    }
}
