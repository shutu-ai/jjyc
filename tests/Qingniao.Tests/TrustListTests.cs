using System.Text.Json;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

/// <summary>
/// 被控端信任设备列表(TrustList,M2-T7 Step 1)单元测试。全部离线,真实文件 I/O:
/// <list type="bullet">
/// <item>分类:未知 / 受信 / 拒绝三态,指纹大小写不敏感;缺文件 = 全部未知,首次写入前不创建文件。</item>
/// <item>信任与拒绝即时落盘并在重新加载后保持;同一指纹在两表之间迁移而不重复。</item>
/// <item>手改兼容:JSON、缩进、多余字段忽略、数组可省略、显示名与时间戳可缺。</item>
/// <item>fail-closed:文件损坏 / 结构非法 / 版本不符 / 条目非法(含重复与两表冲突)一律抛
/// <see cref="TrustListException"/> 并指出条目位置——绝不静默当作「全部未知」或跳过坏条目;
/// 写盘失败同样抛出且内存状态不变。</item>
/// </list>
/// </summary>
public class TrustListTests : IDisposable
{
    private const string FingerprintA = "0123456789abcdef";

    private const string FingerprintB = "fedcba9876543210";

    private const string FingerprintC = "aaaaaaaaaaaaaaaa";

    private readonly List<string> _tempDirectories = new();

    /// <summary>创建临时目录并登记;测试结束时统一删除,不向 %TEMP% 泄漏。</summary>
    private string CreateTempDir()
    {
        var directory = Directory.CreateTempSubdirectory("qingniao-trustlist-test-").FullName;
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

    private static string FilePathIn(string directory) => Path.Combine(directory, "trust-list.json");

    // ---------------------------------------------------------------- 缺省与分类

    [Fact]
    public void MissingFile_EverythingUnknown_AndFileNotCreatedUntilFirstWrite()
    {
        var path = FilePathIn(CreateTempDir());
        var list = new TrustList(path);

        Assert.Equal(TrustState.Unknown, list.Classify(FingerprintA));
        Assert.Empty(list.Trusted);
        Assert.Empty(list.Denied);
        Assert.False(File.Exists(path)); // 只读不落盘:文件随首次 Trust/Deny 才出现

        list.Deny(FingerprintA);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Trust_ThenClassify_Trusted_AndSurvivesReload()
    {
        var path = FilePathIn(CreateTempDir());
        var list = new TrustList(path);

        list.Trust(FingerprintA, "办公室台式机");

        Assert.Equal(TrustState.Trusted, list.Classify(FingerprintA));
        Assert.Equal(TrustState.Unknown, list.Classify(FingerprintB));
        var entry = Assert.Single(list.Trusted);
        Assert.Equal(FingerprintA, entry.Fingerprint);
        Assert.Equal("办公室台式机", entry.DisplayName);
        Assert.NotNull(entry.RecordedAt);

        var reloaded = new TrustList(path); // 文件往返
        Assert.Equal(TrustState.Trusted, reloaded.Classify(FingerprintA));
        Assert.Equal(entry, Assert.Single(reloaded.Trusted));
    }

    [Fact]
    public void Deny_ThenClassify_Denied_AndSurvivesReload()
    {
        var path = FilePathIn(CreateTempDir());
        var list = new TrustList(path);

        list.Deny(FingerprintB);

        Assert.Equal(TrustState.Denied, list.Classify(FingerprintB));
        var entry = Assert.Single(list.Denied);
        Assert.Equal(FingerprintB, entry.Fingerprint);
        Assert.NotNull(entry.RecordedAt);

        var reloaded = new TrustList(path);
        Assert.Equal(TrustState.Denied, reloaded.Classify(FingerprintB));
        Assert.Equal(entry, Assert.Single(reloaded.Denied));
    }

    [Fact]
    public void Classify_IsCaseInsensitive_AndToleratesSurroundingWhitespace()
    {
        var path = FilePathIn(CreateTempDir());
        var list = new TrustList(path);
        list.Trust(FingerprintA, "pc");

        Assert.Equal(TrustState.Trusted, list.Classify(FingerprintA.ToUpperInvariant()));
        Assert.Equal(TrustState.Trusted, list.Classify($"  {FingerprintA} "));

        list.Deny(FingerprintB.ToUpperInvariant());
        Assert.Equal(TrustState.Denied, list.Classify(FingerprintB));
        Assert.Equal(FingerprintB, Assert.Single(list.Denied).Fingerprint); // 内部恒为小写
    }

    // ---------------------------------------------------------------- 两表迁移与幂等

    [Fact]
    public void Trust_MovesEntryFromDeniedToTrusted_WithoutDuplication()
    {
        var path = FilePathIn(CreateTempDir());
        var list = new TrustList(path);
        list.Deny(FingerprintA);

        list.Trust(FingerprintA, "后来批准的设备");

        Assert.Equal(TrustState.Trusted, list.Classify(FingerprintA));
        Assert.Empty(list.Denied);
        Assert.Equal(FingerprintA, Assert.Single(list.Trusted).Fingerprint);

        var reloaded = new TrustList(path);
        Assert.Equal(TrustState.Trusted, reloaded.Classify(FingerprintA));
        Assert.Empty(reloaded.Denied);
    }

    [Fact]
    public void Deny_MovesEntryFromTrustedToDenied_WithoutDuplication()
    {
        var path = FilePathIn(CreateTempDir());
        var list = new TrustList(path);
        list.Trust(FingerprintA, "pc");
        list.Trust(FingerprintB, "laptop"); // 另一台不受牵连

        list.Deny(FingerprintA);

        Assert.Equal(TrustState.Denied, list.Classify(FingerprintA));
        Assert.DoesNotContain(list.Trusted, entry => entry.Fingerprint == FingerprintA);
        Assert.Equal(FingerprintB, Assert.Single(list.Trusted).Fingerprint);

        var reloaded = new TrustList(path);
        Assert.Equal(TrustState.Denied, reloaded.Classify(FingerprintA));
        Assert.Equal(TrustState.Trusted, reloaded.Classify(FingerprintB));
    }

    [Fact]
    public void RepeatedTrust_SameName_IsIdempotent_AndDoesNotRewriteFile()
    {
        var path = FilePathIn(CreateTempDir());
        var list = new TrustList(path);
        list.Trust(FingerprintA, "pc");
        var firstWrite = File.ReadAllBytes(path);

        list.Trust(FingerprintA, "pc");

        Assert.Equal(FingerprintA, Assert.Single(list.Trusted).Fingerprint);
        Assert.Equal(firstWrite, File.ReadAllBytes(path)); // 无变化不重写(保留首次的 trustedAt)
    }

    [Fact]
    public void RepeatedTrust_NewName_UpdatesDisplayName()
    {
        var path = FilePathIn(CreateTempDir());
        var list = new TrustList(path);
        list.Trust(FingerprintA, "pc");

        list.Trust(FingerprintA, "办公室-PC");

        Assert.Equal("办公室-PC", Assert.Single(list.Trusted).DisplayName);
        Assert.Equal("办公室-PC", Assert.Single(new TrustList(path).Trusted).DisplayName);
    }

    [Fact]
    public void RepeatedDeny_IsIdempotent()
    {
        var list = new TrustList(FilePathIn(CreateTempDir()));
        list.Deny(FingerprintA);
        list.Deny(FingerprintA);
        Assert.Equal(FingerprintA, Assert.Single(list.Denied).Fingerprint);
    }

    // ---------------------------------------------------------------- 解除拉黑与改名(M3A-T7 命令面的表语义)

    [Fact]
    public void Undeny_RemovesFromDenied_ClassifyUnknown_AndSurvivesReload()
    {
        var path = FilePathIn(CreateTempDir());
        var list = new TrustList(path);
        list.Deny(FingerprintA);
        list.Trust(FingerprintB, "laptop"); // 另一台不受牵连

        list.Undeny(FingerprintA);

        Assert.Equal(TrustState.Unknown, list.Classify(FingerprintA)); // 移出拒绝 → 未知(再连须重新询问)
        Assert.Empty(list.Denied);
        Assert.Equal(TrustState.Trusted, list.Classify(FingerprintB));

        var reloaded = new TrustList(path); // 落盘往返
        Assert.Equal(TrustState.Unknown, reloaded.Classify(FingerprintA));
        Assert.Empty(reloaded.Denied);
        Assert.Equal(TrustState.Trusted, reloaded.Classify(FingerprintB));
    }

    [Fact]
    public void Undeny_FingerprintNotInDenied_ThrowsArgumentException_StateUnchanged()
    {
        var path = FilePathIn(CreateTempDir());
        var list = new TrustList(path);

        Assert.ThrowsAny<ArgumentException>(() => list.Undeny(FingerprintA)); // 从未见过:不适用
        Assert.ThrowsAny<ArgumentException>(() => list.Undeny(FingerprintA)); // 失败可重复,状态不变
        Assert.False(File.Exists(path)); // 只有失败的解除:不落盘

        list.Trust(FingerprintA, "pc");
        Assert.ThrowsAny<ArgumentException>(() => list.Undeny(FingerprintA)); // 只受信、未拉黑:同样不适用

        list.Deny(FingerprintB);
        Assert.ThrowsAny<ArgumentException>(() => list.Undeny(FingerprintA));

        Assert.Equal(TrustState.Trusted, list.Classify(FingerprintA)); // 误解除不牵连受信表
        Assert.Equal(FingerprintB, Assert.Single(list.Denied).Fingerprint);
    }

    [Fact]
    public void Rename_UpdatesTrustedDisplayName_PreservesRecordedAt_AndSurvivesReload()
    {
        var path = FilePathIn(CreateTempDir());
        var list = new TrustList(path);
        list.Trust(FingerprintA, "pc");
        var recordedAt = Assert.Single(list.Trusted).RecordedAt;

        list.Rename(FingerprintA, "办公室-PC");

        var entry = Assert.Single(list.Trusted);
        Assert.Equal("办公室-PC", entry.DisplayName);
        Assert.Equal(recordedAt, entry.RecordedAt); // 改名不是新的信任决定:记录时刻不刷新
        Assert.Equal("办公室-PC", Assert.Single(new TrustList(path).Trusted).DisplayName); // 落盘往返
    }

    [Fact]
    public void Rename_SameName_IsIdempotent_AndDoesNotRewriteFile()
    {
        var path = FilePathIn(CreateTempDir());
        var list = new TrustList(path);
        list.Trust(FingerprintA, "pc");
        var firstWrite = File.ReadAllBytes(path);

        list.Rename(FingerprintA, "pc");

        Assert.Equal("pc", Assert.Single(list.Trusted).DisplayName);
        Assert.Equal(firstWrite, File.ReadAllBytes(path)); // 无变化不重写
    }

    [Fact]
    public void Rename_NotTrusted_ThrowsArgumentException_NoEntryCreated()
    {
        var path = FilePathIn(CreateTempDir());
        var list = new TrustList(path);

        Assert.ThrowsAny<ArgumentException>(() => list.Rename(FingerprintA, "新名字"));
        Assert.Empty(list.Trusted);      // 绝不借改名创建受信
        Assert.False(File.Exists(path)); // 失败不落盘

        list.Deny(FingerprintA);
        Assert.ThrowsAny<ArgumentException>(() => list.Rename(FingerprintA, "新名字")); // 拒绝设备也不适用
        Assert.Equal(string.Empty, Assert.Single(list.Denied).DisplayName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Rename_NullOrBlankDisplayName_ThrowsArgumentException(string? displayName)
    {
        var list = new TrustList(FilePathIn(CreateTempDir()));
        list.Trust(FingerprintA, "pc");

        Assert.ThrowsAny<ArgumentException>(() => list.Rename(FingerprintA, displayName!)); // null → ArgumentNullException,空白 → ArgumentException

        Assert.Equal("pc", Assert.Single(list.Trusted).DisplayName); // 原名不受影响
    }

    [Fact]
    public void Snapshot_ReturnsConsistentPair_MatchingTableProperties()
    {
        var list = new TrustList(FilePathIn(CreateTempDir()));
        list.Trust(FingerprintA, "pc");
        list.Deny(FingerprintB);

        var (trusted, denied) = list.Snapshot();

        Assert.Equal(list.Trusted, trusted);
        Assert.Equal(list.Denied, denied);
        Assert.DoesNotContain( // 两表互斥:任何指纹不得同时出现在受信与拒绝(命令面 trust-list 的视图不变量)
            trusted.Select(entry => entry.Fingerprint),
            fingerprint => denied.Any(entry => entry.Fingerprint == fingerprint));
    }

    [Fact]
    public async Task ConcurrentMutations_SnapshotIsAlwaysDisjoint()
    {
        var list = new TrustList(FilePathIn(CreateTempDir()));
        var fingerprints = Enumerable.Range(0, 8).Select(index => index.ToString("x16")).ToArray();
        var tornSnapshots = 0;

        var mutations = Task.Run(() =>
        {
            for (var round = 0; round < 200; round++)
            {
                foreach (var fingerprint in fingerprints)
                {
                    if (round % 2 == 0)
                        list.Trust(fingerprint, "pc");
                    else
                        list.Deny(fingerprint); // Trust↔Deny 迁移进行中:Snapshot 不得看到「半次迁移」
                }
            }
        });

        while (!mutations.IsCompleted)
        {
            var (trusted, denied) = list.Snapshot();
            if (trusted.Select(entry => entry.Fingerprint).Intersect(denied.Select(entry => entry.Fingerprint)).Any())
                tornSnapshots++;
            await Task.Delay(1); // 让出线程:并发变更得以推进
        }

        await mutations;
        Assert.Equal(0, tornSnapshots);
        Assert.All(fingerprints, fingerprint => Assert.Equal(TrustState.Denied, list.Classify(fingerprint))); // 末轮全 Deny
    }

    // ---------------------------------------------------------------- 手改兼容

    [Fact]
    public void HandEditedFile_Loads_MissingArraysAndExtraPropertiesTolerated()
    {
        var path = FilePathIn(CreateTempDir());
        File.WriteAllText(path, """
            {
              "version": 1,
              "note": "手改备注:未知字段被忽略",
              "trusted": [
                { "fingerprint": "0123456789ABCDEF", "displayName": "办公室台式机" }
              ]
            }
            """);

        var list = new TrustList(path);

        Assert.Equal(TrustState.Trusted, list.Classify(FingerprintA)); // 大写指纹归一化
        var entry = Assert.Single(list.Trusted);
        Assert.Equal("办公室台式机", entry.DisplayName);
        Assert.Null(entry.RecordedAt); // 时间戳可省
        Assert.Empty(list.Denied);      // denied 数组可省
    }

    [Fact]
    public void HandEditedFile_NullDisplayName_LoadsAsEmpty()
    {
        var path = FilePathIn(CreateTempDir());
        File.WriteAllText(path, """{"version":1,"denied":[{"fingerprint":"fedcba9876543210","displayName":null}]}""");

        var list = new TrustList(path);

        Assert.Equal(TrustState.Denied, list.Classify(FingerprintB));
        Assert.Equal(string.Empty, Assert.Single(list.Denied).DisplayName);
    }

    [Fact]
    public void WrittenFile_IsIndentedJson_WithBothArrays_AndNoTempFileLeftBehind()
    {
        var directory = CreateTempDir();
        var path = FilePathIn(directory);
        var list = new TrustList(path);

        list.Trust(FingerprintA, "pc");
        list.Deny(FingerprintB);

        var text = File.ReadAllText(path);
        Assert.Contains("\n  \"version\"", text); // 缩进(两空格),便于人工编辑
        Assert.Contains("\"trusted\"", text);
        Assert.Contains("\"denied\"", text);
        Assert.Contains("\"fingerprint\": \"" + FingerprintA + "\"", text);
        Assert.Equal(["trust-list.json"], Directory.GetFiles(directory).Select(Path.GetFileName)); // 原子写不留 .tmp
    }

    // ---------------------------------------------------------------- fail-closed

    [Theory]
    [MemberData(nameof(MalformedFiles))]
    public void MalformedFile_ThrowsTrustListException_NamingFileAndEntry(string expectedFragment, string content)
    {
        var path = FilePathIn(CreateTempDir());
        File.WriteAllText(path, content);

        var exception = Assert.Throws<TrustListException>(() => new TrustList(path));

        Assert.Contains(path, exception.Message); // 指出是哪个文件
        Assert.Contains(expectedFragment, exception.Message, StringComparison.Ordinal); // 以及坏在哪一项
    }

    public static IEnumerable<object[]> MalformedFiles()
    {
        yield return ["不是合法 JSON", "这不是 JSON"];
        yield return ["须为 JSON 对象", "[]"];
        yield return ["version", "{}"];
        yield return ["version", """{"version":2,"trusted":[],"denied":[]}"""];
        yield return ["version", """{"version":"1"}"""];
        yield return ["trusted 须为数组", """{"version":1,"trusted":{}}"""];
        yield return ["denied 须为数组", """{"version":1,"denied":"none"}"""];
        yield return ["trusted[0] 须为对象", """{"version":1,"trusted":[1]}"""];
        yield return ["trusted[0] 缺少字符串 fingerprint", """{"version":1,"trusted":[{"displayName":"pc"}]}"""];
        yield return ["denied[1] 的指纹", """{"version":1,"denied":[{"fingerprint":"0123456789abcdef"},{"fingerprint":"abc"}]}"""];
        yield return ["trusted[0] 的指纹", """{"version":1,"trusted":[{"fingerprint":"zzzzzzzzzzzzzzzz"}]}"""];
        yield return ["trusted[1] 与 trusted[0] 的指纹重复", """{"version":1,"trusted":[{"fingerprint":"0123456789abcdef"},{"fingerprint":"0123456789ABCDEF"}]}"""];
        yield return ["denied[0] 的指纹同时出现在 trusted", """{"version":1,"trusted":[{"fingerprint":"0123456789abcdef"}],"denied":[{"fingerprint":"0123456789abcdef"}]}"""];
        yield return ["trusted[0] 的 displayName 须为字符串", """{"version":1,"trusted":[{"fingerprint":"0123456789abcdef","displayName":5}]}"""];
        yield return ["trusted[0] 缺少字符串 fingerprint", """{"version":1,"trusted":[{"fingerprint":7}]}"""];
    }

    [Fact]
    public void MalformedFile_IsNeverOverwrittenByLoading()
    {
        var path = FilePathIn(CreateTempDir());
        var original = "{\"version\":9}"u8.ToArray();
        File.WriteAllBytes(path, original);

        Assert.Throws<TrustListException>(() => new TrustList(path));

        Assert.Equal(original, File.ReadAllBytes(path)); // 加载失败不碰原文件(与身份容器同口径)
    }

    [Fact]
    public void FailedPersist_ThrowsTrustListException_AndInMemoryStateUnchanged()
    {
        var missingDirectory = Path.Combine(CreateTempDir(), "does-not-exist");
        var list = new TrustList(Path.Combine(missingDirectory, "trust-list.json"));

        var exception = Assert.Throws<TrustListException>(() => list.Trust(FingerprintA, "pc"));

        Assert.NotNull(exception.InnerException); // 保留底层 I/O 异常供诊断
        Assert.Equal(TrustState.Unknown, list.Classify(FingerprintA)); // 写盘失败不得让内存领先于磁盘
        Assert.Empty(list.Trusted);
    }

    // ---------------------------------------------------------------- 入参校验

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0123456789abcde")] // 15 位
    [InlineData("0123456789abcdef0")] // 17 位
    [InlineData("0123456789abcde*")] // 非十六进制
    public void InvalidFingerprintArgument_ThrowsArgumentException(string? fingerprint)
    {
        var list = new TrustList(FilePathIn(CreateTempDir()));

        Assert.ThrowsAny<ArgumentException>(() => list.Classify(fingerprint!));
        Assert.ThrowsAny<ArgumentException>(() => list.Trust(fingerprint!, "pc"));
        Assert.ThrowsAny<ArgumentException>(() => list.Deny(fingerprint!));
        Assert.ThrowsAny<ArgumentException>(() => list.Undeny(fingerprint!));
        Assert.ThrowsAny<ArgumentException>(() => list.Rename(fingerprint!, "pc"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Trust_NullOrBlankDisplayName_ThrowsArgumentException(string? displayName)
    {
        var list = new TrustList(FilePathIn(CreateTempDir()));

        Assert.ThrowsAny<ArgumentException>(() => list.Trust(FingerprintA, displayName!)); // null → ArgumentNullException,空白 → ArgumentException
        Assert.Equal(TrustState.Unknown, list.Classify(FingerprintA));
    }

    [Fact]
    public void Constructor_NullOrBlankPath_ThrowsArgumentException()
    {
        Assert.ThrowsAny<ArgumentException>(() => new TrustList(null!));
        Assert.ThrowsAny<ArgumentException>(() => new TrustList("  "));
    }

    // ---------------------------------------------------------------- 并发

    [Fact]
    public void ConcurrentTrustAndClassify_ThreadSafe_AllEntriesPersisted()
    {
        var path = FilePathIn(CreateTempDir());
        var list = new TrustList(path);
        var fingerprints = Enumerable.Range(0, 16)
            .Select(index => index.ToString("x16"))
            .ToArray();

        Parallel.For(0, fingerprints.Length, index =>
        {
            list.Trust(fingerprints[index], $"device-{index}");
            _ = list.Classify(fingerprints[(index + 1) % fingerprints.Length]);
        });

        Assert.Equal(fingerprints.Length, new TrustList(path).Trusted.Count);
        Assert.All(fingerprints, fingerprint => Assert.Equal(TrustState.Trusted, list.Classify(fingerprint)));
    }
}
