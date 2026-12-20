using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Qingniao.Core.Identity;

namespace Qingniao.Tests;

/// <summary>
/// 节点身份存储(IdentityStore / NodeIdentity)单元测试(M2-T2 Step 1)。全部离线,真实文件 I/O:
/// 容器格式(T2 审查裁定):恰好 105 字节 = [ASCII "QNGIDENT1" 魔数 9B][32B Ed25519 seed][32B X25519 静态私钥][32B SHA-256 完整性标签];
/// fail-closed(损坏绝不重生成);ACL 与 T1 yggdrasil 密钥一致(禁继承,SYSTEM/Administrators/当前用户 FullControl)。
/// </summary>
public class IdentityTests
{
    private const string MagicText = "QNGIDENT1"; // 简报原文逐字(9 个 ASCII 字符)
    private const int MagicLength = 9;
    private const int ContainerLength = MagicLength + 32 + 32 + 32; // 魔数 + seed + X25519 私钥 + SHA-256 完整性标签

    private static string CreateTempDir() =>
        Directory.CreateTempSubdirectory("qingniao-nodeid-test-").FullName;

    private static string KeyPathOf(string dir) => Path.Combine(dir, "app-identity.keys");

    // 1. 首启创建:容器文件按裁定格式落盘(魔数 + 恰好 105 字节,末尾含 32B SHA-256 完整性标签);字段长度 32/32/32;
    //    指纹 = SHA-256(Ed25519PublicKey) 前 16 个 hex 字符(小写)。
    [Fact]
    public void FirstStart_CreatesContainerFile_WithBriefFormatAndFingerprintFormula()
    {
        var dir = CreateTempDir();
        var identity = new IdentityStore(dir).GetOrCreate();

        Assert.True(File.Exists(KeyPathOf(dir)));
        var bytes = File.ReadAllBytes(KeyPathOf(dir));
        Assert.Equal(ContainerLength, bytes.Length); // 9 魔数 + 32 seed + 32 X25519 私钥 + 32 SHA-256 标签
        Assert.Equal(MagicText, Encoding.ASCII.GetString(bytes, 0, MagicLength));
        // 完整性标签(T2 审查裁定):tag = SHA-256(魔数 ‖ seed ‖ X25519 私钥)
        var expectedTag = System.Security.Cryptography.SHA256.HashData(
            [.. Encoding.ASCII.GetBytes(MagicText), .. identity.Ed25519Seed, .. identity.X25519StaticPrivate]);
        Assert.Equal(expectedTag, bytes[(MagicLength + 64)..]);

        Assert.Equal(32, identity.Ed25519PublicKey.Length);
        Assert.Equal(32, identity.Ed25519Seed.Length);
        Assert.Equal(32, identity.X25519StaticPrivate.Length);
        Assert.Matches("^[0-9a-f]{16}$", identity.Fingerprint); // 16 个小写 hex 字符
        var expectedFingerprint = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(identity.Ed25519PublicKey))[..16]
            .ToLowerInvariant();
        Assert.Equal(expectedFingerprint, identity.Fingerprint);
        Directory.Delete(dir, recursive: true);
    }

    // 2. 同目录两次 GetOrCreate(独立 store 实例,模拟重启):同指纹、同密钥材料,文件字节不变,无临时残留。
    [Fact]
    public void SameDirectory_SecondGetOrCreate_SameFingerprint_BytesUnchanged()
    {
        var dir = CreateTempDir();
        var first = new IdentityStore(dir).GetOrCreate();
        var bytesAfterFirst = File.ReadAllBytes(KeyPathOf(dir));

        var second = new IdentityStore(dir).GetOrCreate();

        Assert.Equal(first.Fingerprint, second.Fingerprint);
        Assert.Equal(first.Ed25519Seed, second.Ed25519Seed);
        Assert.Equal(first.X25519StaticPrivate, second.X25519StaticPrivate);
        Assert.Equal(bytesAfterFirst, File.ReadAllBytes(KeyPathOf(dir)));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        Directory.Delete(dir, recursive: true);
    }

    // 3. 不同目录 → 不同身份(随机生成,指纹与密钥材料均不同)。
    [Fact]
    public void DifferentDirectories_DifferentFingerprints()
    {
        var dirA = CreateTempDir();
        var dirB = CreateTempDir();
        var identityA = new IdentityStore(dirA).GetOrCreate();
        var identityB = new IdentityStore(dirB).GetOrCreate();

        Assert.NotEqual(identityA.Fingerprint, identityB.Fingerprint);
        Assert.NotEqual(identityA.Ed25519Seed, identityB.Ed25519Seed);
        Assert.NotEqual(identityA.X25519StaticPrivate, identityB.X25519StaticPrivate);
        Directory.Delete(dirA, recursive: true);
        Directory.Delete(dirB, recursive: true);
    }

    // 4. 文件不含明文可读指纹:容器字节里十六进制文本搜索不到指纹(大小写均不含)。
    [Fact]
    public void KeyFile_DoesNotContainPlaintextFingerprintHex()
    {
        var dir = CreateTempDir();
        var identity = new IdentityStore(dir).GetOrCreate();

        var text = Encoding.ASCII.GetString(File.ReadAllBytes(KeyPathOf(dir)));

        Assert.DoesNotContain(identity.Fingerprint, text, StringComparison.Ordinal);
        Assert.DoesNotContain(identity.Fingerprint.ToUpperInvariant(), text, StringComparison.Ordinal);
        Directory.Delete(dir, recursive: true);
    }

    // 5. 损坏 fail-closed:截断 / 改一字节(魔数区) / 魔数整体不符 / seed 区改一字节 /
    //    X25519 区改一字节 / 标签区改一字节 → IdentityCorruptException,
    //    原文件字节保持原样、目录无任何新增文件(绝不重生成)。
    //    完整性标签(T2 审查裁定):容器追加 SHA-256 标签,密钥区任意字节翻转均可检出,
    //    落实 P0 硬规则「私钥损坏必须 FAIL-CLOSED、禁止静默重置/换身份」。
    [Theory]
    [InlineData("truncated")]
    [InlineData("one-byte-flipped")]
    [InlineData("magic-replaced")]
    [InlineData("seed-byte-flipped")]
    [InlineData("x25519-byte-flipped")]
    [InlineData("tag-byte-flipped")]
    public void CorruptedFile_ThrowsIdentityCorruptException_NeverRegenerates(string corruption)
    {
        var dir = CreateTempDir();
        new IdentityStore(dir).GetOrCreate(); // 先建立合法身份
        var keyPath = KeyPathOf(dir);
        var before = File.ReadAllBytes(keyPath);
        var corrupted = corruption switch
        {
            "truncated" => before[..60], // 截断(长度不符)
            "one-byte-flipped" => FlipByte(before, index: 7), // 魔数区单字节翻转
            "magic-replaced" =>
                [.. Encoding.ASCII.GetBytes("XXXXXXXXX"), .. before[MagicLength..]], // 9 字符整替 9 字节魔数(长度不变,走到魔数分支)
            "seed-byte-flipped" => FlipByte(before, index: MagicLength), // seed 区首字节
            "x25519-byte-flipped" => FlipByte(before, index: MagicLength + 32), // X25519 区首字节
            "tag-byte-flipped" => FlipByte(before, index: MagicLength + 64), // 标签区首字节
            _ => throw new ArgumentOutOfRangeException(nameof(corruption)),
        };
        File.WriteAllBytes(keyPath, corrupted);

        var exception = Assert.Throws<IdentityCorruptException>(
            () => new IdentityStore(dir).GetOrCreate());

        Assert.Contains(keyPath, exception.Message); // 消息含路径(不含密钥材料)
        Assert.Equal(corrupted, File.ReadAllBytes(keyPath)); // 原文件字节保持原样
        Assert.Single(Directory.GetFiles(dir)); // 绝不重生成:无新文件、无临时残留
        Directory.Delete(dir, recursive: true);
    }

    // 6. ACL(以 ACL API 断言,不依赖环境):目录与文件均禁用继承,
    //    访问规则恰为 SYSTEM / Administrators / 当前用户三主体,FullControl Allow。
    [Fact]
    public void CreatedFile_DirectoryAndFileAcl_RestrictedToSystemAdminsCurrentUser()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("节点身份 ACL 仅支持 Windows(项目硬约束:Windows-only)。");
        var dir = CreateTempDir();
        var keyPath = KeyPathOf(dir);
        new IdentityStore(dir).GetOrCreate();

        var directorySecurity = new DirectoryInfo(dir).GetAccessControl();
        Assert.True(directorySecurity.AreAccessRulesProtected); // 目录禁继承
        AssertFullControlForSystemAdminsCurrentUser(directorySecurity);

        var fileSecurity = new FileInfo(keyPath).GetAccessControl();
        Assert.True(fileSecurity.AreAccessRulesProtected); // 文件禁继承
        AssertFullControlForSystemAdminsCurrentUser(fileSecurity);

        Directory.Delete(dir, recursive: true);
    }

    /// <summary>返回指定下标单字节翻转(^0x01)后的新字节数组(不修改原数组)。</summary>
    private static byte[] FlipByte(byte[] bytes, int index) =>
        [.. bytes[..index], (byte)(bytes[index] ^ 0x01), .. bytes[(index + 1)..]];

    /// <summary>断言访问规则的身份集合恰为 {SYSTEM, Administrators, 当前用户} 且均为 FullControl Allow。</summary>
    private static void AssertFullControlForSystemAdminsCurrentUser(FileSystemSecurity security)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("节点身份 ACL 仅支持 Windows(项目硬约束:Windows-only)。");
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, domainSid: null).Value,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, domainSid: null).Value,
            WindowsIdentity.GetCurrent().User!.Value,
        };
        var actual = new HashSet<string>(StringComparer.Ordinal);
        foreach (FileSystemAccessRule rule in security.GetAccessRules(
            includeExplicit: true, includeInherited: false, targetType: typeof(SecurityIdentifier)))
        {
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
            Assert.False(rule.IsInherited);
            actual.Add(rule.IdentityReference.Value);
        }
        Assert.Empty(expected.Except(actual)); // 三主体齐备,无缺失
        Assert.Empty(actual.Except(expected)); // 无其他任何主体(含继承而来的 Everyone/Users 等)
    }

    // 7. 并发首启:两路同时 GetOrCreate → 同指纹、目录恰一个文件、无临时残留(原子写)。
    [Fact]
    public async Task ConcurrentFirstGetOrCreate_SameFingerprint_SingleFileNoResidue()
    {
        var dir = CreateTempDir();

        var results = await Task.WhenAll(
            Task.Run(() => new IdentityStore(dir).GetOrCreate()),
            Task.Run(() => new IdentityStore(dir).GetOrCreate()));

        Assert.Equal(results[0].Fingerprint, results[1].Fingerprint);
        Assert.Single(Directory.GetFiles(dir)); // 唯一容器文件,无半截/临时残留
        Directory.Delete(dir, recursive: true);
    }
}
