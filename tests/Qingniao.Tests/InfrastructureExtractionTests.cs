using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;
using Qingniao.Core.Security;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

/// <summary>
/// M3A-T2 共享基础设施提取等价性测试(全部离线,真实文件 I/O 与真实 ACL 状态断言,不依赖环境):
/// 1) 指纹公式归一:<see cref="NodeFingerprint"/>.Compute ≡ NodeIdentity.Fingerprint ≡ TrustList 所存指纹(三来源一个公式);
/// 2) <see cref="AclFile"/> ≡ IdentityStore 旧私有 ACL/原子写路径(文件/目录 ACL 断言沿 IdentityTests 形态);
/// 3) NodeIdentity 密钥 getter 返回副本(改写返回数组不影响实例内部);
/// 4) GetOrCreate 读路径:文件 ACL 被改坏时 Warn 并纠正回受限 ACL(内容不动);
/// 5) 助手日志目录特例 ACL:三主体 FullControl 之外授予 Interactive 组 Modify
///    (WTS 服务形态的助手以交互用户身份自行创建/追加 helper 子目录下 helper-&lt;date&gt;.log 的前提);
///    M3A 终审 F2:放开只到专用 helper 子目录——父级 logs 目录(承载 service.log 审计日志)无交互用户条目。
/// </summary>
[SupportedOSPlatform("windows")] // ACL 状态断言为 Windows 专属 API(项目硬约束:Windows-only)
public class InfrastructureExtractionTests
{
    private static string CreateTempDir() =>
        Directory.CreateTempSubdirectory("qingniao-infra-test-").FullName;

    private static NodeIdentity NewRandomIdentity() => new(
        RandomNumberGenerator.GetBytes(NodeIdentity.Ed25519SeedLength),
        RandomNumberGenerator.GetBytes(NodeIdentity.X25519StaticPrivateLength));

    // -------------------------------------------------------------- 指纹公式归一

    // 1. 三来源一致:Compute ≡ NodeIdentity.Fingerprint ≡ 直接公式;恰 16 个小写 hex 字符。
    [Fact]
    public void NodeFingerprint_Compute_MatchesIdentityFingerprintAndDirectFormula()
    {
        var identity = NewRandomIdentity();
        var direct = Convert.ToHexString(SHA256.HashData(identity.Ed25519PublicKey))[..16].ToLowerInvariant();

        Assert.Equal(direct, identity.Fingerprint);
        var computed = NodeFingerprint.Compute(identity.Ed25519PublicKey);
        Assert.Equal(direct, computed);
        Assert.Matches("^[0-9a-f]{16}$", computed);
    }

    // 2. Compute 只看字节:同一序列整段与切片、重复调用结果一致。
    [Fact]
    public void NodeFingerprint_Compute_IsDeterministicAndSliceIndependent()
    {
        var key = RandomNumberGenerator.GetBytes(NodeIdentity.Ed25519SeedLength);
        byte[] padded = [(byte)0xAA, .. key, (byte)0x55];

        var first = NodeFingerprint.Compute(key);
        Assert.Equal(first, NodeFingerprint.Compute(padded.AsSpan(1, key.Length)));
        Assert.Equal(first, NodeFingerprint.Compute(padded.AsSpan(1, key.Length)));
    }

    // 3. TrustList 所存指纹与同一公式同源:Trust(Compute(pub)) 后,按 identity.Fingerprint 及其大写形态
    //    Classify 均 Trusted(TrustList 归一小写),文件中恰存小写原文。
    [Fact]
    public void TrustList_StoresFingerprintMatchingComputeFormula()
    {
        var identity = NewRandomIdentity();
        var dir = CreateTempDir();
        var path = Path.Combine(dir, "trust-list.json");
        var trustList = new TrustList(path);

        trustList.Trust(NodeFingerprint.Compute(identity.Ed25519PublicKey), "设备A");

        Assert.Equal(TrustState.Trusted, trustList.Classify(identity.Fingerprint));
        Assert.Equal(TrustState.Trusted, trustList.Classify(identity.Fingerprint.ToUpperInvariant()));
        Assert.Contains(identity.Fingerprint, File.ReadAllText(path), StringComparison.Ordinal);
        Directory.Delete(dir, recursive: true);
    }

    // 3b. Noise 路径指纹归一(2026-12 审查修复钉住):握手验签后对对端公钥算出的指纹,与
    //     NodeFingerprint.Compute(同一公钥输入)逐字一致——曾是同式拷贝 NoiseFingerprint.Of,
    //     已删除改走 NodeFingerprint,此钉住使等价性永不静默漂移。
    [Fact]
    public async Task NoiseHandshake_PeerFingerprint_MatchesNodeFingerprintCompute()
    {
        var (initiatorTransport, responderTransport) = NoiseTestSupport.CreatePipePair();
        var initiatorIdentity = NoiseTestSupport.NewIdentity();
        var responderIdentity = NoiseTestSupport.NewIdentity();
        try
        {
            var initiatorTask = NoiseHandshake.InitiatorAsync(
                initiatorTransport, initiatorIdentity, responderIdentity.Fingerprint, CancellationToken.None);
            var responderTask = NoiseHandshake.ResponderAsync(
                responderTransport, responderIdentity, [NoiseTestSupport.NewIdentity().Fingerprint], CancellationToken.None);

            // 响应方拒绝未受信发起方:被拒指纹取自握手验签后的公钥派生路径(真实调用点)
            var rejected = await NoiseTestSupport.Within(
                Assert.ThrowsAsync<IdentityRejectedException>(() => responderTask));

            Assert.Equal(
                NodeFingerprint.Compute(initiatorIdentity.Ed25519PublicKey),
                rejected.Fingerprint);

            var initiatorSession = await NoiseTestSupport.Within(initiatorTask);
            await initiatorSession.DisposeAsync();
        }
        finally
        {
            initiatorTransport.Dispose();
            responderTransport.Dispose();
        }
    }

    // -------------------------------------------------------------- getter 副本

    // 4. 密钥 getter 返回防御性副本:改写三个返回数组均不影响实例内部(再取值不变、指纹不变,
    //    同一密钥材料再构造的实例密钥与指纹逐字节一致)。
    [Fact]
    public void NodeIdentity_KeyGetters_ReturnDefensiveCopies()
    {
        var identity = NewRandomIdentity();
        var publicKey = identity.Ed25519PublicKey.ToArray();
        var seed = identity.Ed25519Seed.ToArray();
        var x25519 = identity.X25519StaticPrivate.ToArray();

        identity.Ed25519PublicKey.AsSpan().Fill(0xFF);
        identity.Ed25519Seed.AsSpan().Fill(0xFF);
        identity.X25519StaticPrivate.AsSpan().Fill(0xFF);

        Assert.Equal(publicKey, identity.Ed25519PublicKey);
        Assert.Equal(seed, identity.Ed25519Seed);
        Assert.Equal(x25519, identity.X25519StaticPrivate);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(publicKey))[..16].ToLowerInvariant(), identity.Fingerprint);

        var rebuilt = new NodeIdentity(seed, x25519);
        Assert.Equal(publicKey, rebuilt.Ed25519PublicKey);
        Assert.Equal(identity.Fingerprint, rebuilt.Fingerprint);
    }

    // -------------------------------------------------------------- AclFile 等价

    // 5. WriteWithAcl ≡ 旧私有写路径:内容逐字节一致,文件禁继承且恰 SYSTEM/Administrators/当前用户
    //    FullControl,无临时残留。
    [Fact]
    public void AclFile_WriteWithAcl_ContentIntact_RestrictedAcl_NoResidue()
    {
        var dir = CreateTempDir();
        var path = Path.Combine(dir, "probe.bin");
        byte[] bytes = [0x01, 0x02, 0x03, 0xFF, 0x00, 0x7F];

        AclFile.WriteWithAcl(path, bytes);

        Assert.Equal(bytes, File.ReadAllBytes(path));
        var fileSecurity = new FileInfo(path).GetAccessControl();
        Assert.True(fileSecurity.AreAccessRulesProtected);
        AssertFullControlForSystemAdminsCurrentUser(fileSecurity);
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        Directory.Delete(dir, recursive: true);
    }

    // 6. 并发竞争让位:落位时目标已存在 → 不抛、目标字节与 ACL 保持原样、无临时残留。
    [Fact]
    public void AclFile_WriteWithAcl_TargetAlreadyExists_YieldsSilently()
    {
        var dir = CreateTempDir();
        var path = Path.Combine(dir, "probe.bin");
        byte[] first = [0x11];
        byte[] second = [0x22, 0x22];
        AclFile.WriteWithAcl(path, first);

        AclFile.WriteWithAcl(path, second);

        Assert.Equal(first, File.ReadAllBytes(path));
        var fileSecurity = new FileInfo(path).GetAccessControl();
        Assert.True(fileSecurity.AreAccessRulesProtected);
        AssertFullControlForSystemAdminsCurrentUser(fileSecurity);
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        Directory.Delete(dir, recursive: true);
    }

    // 7. 写失败(父目录缺失)原样抛 IO 异常(措辞归调用方,不包领域异常),且不留半截文件。
    [Fact]
    public void AclFile_WriteWithAcl_WriteFailure_ThrowsRawIoException()
    {
        var path = Path.Combine(CreateTempDir(), "no-such-dir", "probe.bin");

        Assert.ThrowsAny<IOException>(() => AclFile.WriteWithAcl(path, [0x01]));
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }

    // 8. EnsureDirectoryAcl:缺失即按受限 ACL 创建;已存在(含以默认继承 ACL 预建者)幂等重挂。
    [Fact]
    public void AclFile_EnsureDirectoryAcl_CreatesOrReapplies_RestrictedAcl()
    {
        var created = Path.Combine(CreateTempDir(), "created");
        AclFile.EnsureDirectoryAcl(created);
        Assert.True(Directory.Exists(created));
        var createdSecurity = new DirectoryInfo(created).GetAccessControl();
        Assert.True(createdSecurity.AreAccessRulesProtected);
        AssertFullControlForSystemAdminsCurrentUser(createdSecurity);

        var existing = CreateTempDir(); // 默认继承 ACL 的既有目录
        AclFile.EnsureDirectoryAcl(existing);
        var existingSecurity = new DirectoryInfo(existing).GetAccessControl();
        Assert.True(existingSecurity.AreAccessRulesProtected);
        AssertFullControlForSystemAdminsCurrentUser(existingSecurity);
        Directory.Delete(created, recursive: true);
        Directory.Delete(existing, recursive: true);
    }

    // 9. IdentityStore 改走 AclFile 后端到端等价:身份文件/目录 ACL 仍是禁继承 +
    //    SYSTEM/Administrators/当前用户 FullControl(与 IdentityTests 同形态断言)。
    [Fact]
    public void IdentityStore_ThroughAclFile_KeepsRestrictedAclOnDirectoryAndFile()
    {
        var dir = CreateTempDir();
        var store = new IdentityStore(dir);
        store.GetOrCreate();

        var directorySecurity = new DirectoryInfo(dir).GetAccessControl();
        Assert.True(directorySecurity.AreAccessRulesProtected);
        AssertFullControlForSystemAdminsCurrentUser(directorySecurity);

        var fileSecurity = new FileInfo(store.FilePath).GetAccessControl();
        Assert.True(fileSecurity.AreAccessRulesProtected);
        AssertFullControlForSystemAdminsCurrentUser(fileSecurity);
        Directory.Delete(dir, recursive: true);
    }

    // -------------------------------------------------------------- 读路径 ACL 校验

    // 10. 文件 ACL 被改坏(主体换 Everyone / 恢复继承)→ GetOrCreate 仍成功(内容完好),
    //     记 Warn 且文件 ACL 被纠正回受限 ACL,身份字节原样。
    [Theory]
    [InlineData("world-full-control")]
    [InlineData("inheritance-restored")]
    public void IdentityStore_ReadPath_WarnsAndCorrectsTamperedFileAcl(string tampering)
    {
        var dir = CreateTempDir();
        var store = new IdentityStore(dir);
        store.GetOrCreate();
        var keyPath = store.FilePath;
        var bytesBefore = File.ReadAllBytes(keyPath);
        TamperFileAcl(keyPath, tampering);

        var log = new RecordingLog();
        var reread = new IdentityStore(dir, log).GetOrCreate();

        Assert.NotNull(reread);
        Assert.NotEmpty(log.Warnings);
        Assert.Contains(keyPath, log.Warnings[0], StringComparison.Ordinal);
        Assert.Equal(bytesBefore, File.ReadAllBytes(keyPath));
        var corrected = new FileInfo(keyPath).GetAccessControl();
        Assert.True(corrected.AreAccessRulesProtected);
        AssertFullControlForSystemAdminsCurrentUser(corrected);
        Directory.Delete(dir, recursive: true);
    }

    // 11. ACL 本已合规:读路径安静复用,不发 Warn。
    [Fact]
    public void IdentityStore_ReadPath_CorrectAcl_ProducesNoWarning()
    {
        var dir = CreateTempDir();
        new IdentityStore(dir).GetOrCreate();

        var log = new RecordingLog();
        _ = new IdentityStore(dir, log).GetOrCreate();

        Assert.Empty(log.Warnings);
        Directory.Delete(dir, recursive: true);
    }

    /// <summary>把文件 ACL 改坏到「与受限 ACL 不符」的两种形态(纠正测试用)。</summary>
    private static void TamperFileAcl(string path, string tampering)
    {
        var security = new FileSecurity();
        switch (tampering)
        {
            case "world-full-control":
                security.SetAccessRuleProtection(true, false);
                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.WorldSid, domainSid: null),
                    FileSystemRights.FullControl, AccessControlType.Allow));
                break;
            case "inheritance-restored":
                security.SetAccessRuleProtection(false, true); // 恢复继承(防早期版本形态)
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(tampering));
        }
        new FileInfo(path).SetAccessControl(security);
    }

    // -------------------------------------------------------------- 助手日志目录特例

    // 12. EnsureHelperLogsDirectory:缺失即建、已存在幂等重挂;ACL 禁继承,三主体 FullControl 之外
    //     恰一条 Interactive Modify(随继承覆盖其下文件);其下新建文件继承到这四条规则。
    //     M3A 终审 F2:调用方传专用 helper 子目录(logs\helper\)——父级 logs 目录(service.log 审计日志
    //     所在)不得被授予任何交互用户条目,特例只到子目录为止。
    [Fact]
    public void AclFile_EnsureHelperLogsDirectory_GrantsInteractiveModify_AndFilesInherit()
    {
        var logsDirectory = Path.Combine(CreateTempDir(), "logs");
        var dir = Path.Combine(logsDirectory, "helper"); // F2:专用的 helper 子目录

        AclFile.EnsureHelperLogsDirectory(dir);
        AclFile.EnsureHelperLogsDirectory(dir); // 幂等重挂

        var interactive = new SecurityIdentifier(WellKnownSidType.InteractiveSid, domainSid: null).Value;
        var directorySecurity = new DirectoryInfo(dir).GetAccessControl();
        Assert.True(directorySecurity.AreAccessRulesProtected);
        var directoryRules = ExplicitRules(directorySecurity);
        Assert.Equal(4, directoryRules.Length); // 三主体 FullControl + 一条 Interactive Modify,无其他
        AssertFullControlIdentities(directoryRules.Where(rule => rule.FileSystemRights == FileSystemRights.FullControl));
        // 实测:Modify ACE 的掩码(0x1301BF)含 Synchronize 位,读回为「Modify, Synchronize」组合,
        // 与 FullControl(掩码恰为单一枚举值)不同——断言按组合比对。
        var modify = directoryRules.Single(rule => rule.FileSystemRights == (FileSystemRights.Modify | FileSystemRights.Synchronize));
        Assert.Equal(AccessControlType.Allow, modify.AccessControlType);
        Assert.Equal(interactive, modify.IdentityReference.Value);
        Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, modify.InheritanceFlags);

        // F2:父级 logs 目录 = 纯受限 ACL(禁继承,恰三主体 FullControl)——交互用户无任何条目;
        // 叶子创建不外溢安全描述符到父级,且已存在父级的旧版 Interactive 条目被幂等重挂清除
        var logsSecurity = new DirectoryInfo(logsDirectory).GetAccessControl();
        Assert.True(logsSecurity.AreAccessRulesProtected);
        var logsRules = ExplicitRules(logsSecurity);
        Assert.DoesNotContain(
            logsRules,
            rule => rule.IdentityReference.Value == interactive);
        AssertFullControlIdentities(logsRules); // 三主体齐备且全为 FullControl(= 无其他任何主体/权限)

        var logFilePath = Path.Combine(dir, "helper-2026-12-21.log");
        File.WriteAllText(logFilePath, "line\n");
        var fileRules = AllRules(new FileInfo(logFilePath).GetAccessControl());
        Assert.Equal(4, fileRules.Length);
        AssertFullControlIdentities(fileRules.Where(rule => rule.FileSystemRights == FileSystemRights.FullControl));
        var inheritedModify = fileRules.Single(rule =>
            rule.FileSystemRights == (FileSystemRights.Modify | FileSystemRights.Synchronize));
        Assert.True(inheritedModify.IsInherited); // 文件自目录继承而来(交互用户可追加的前提)
        Assert.Equal(interactive, inheritedModify.IdentityReference.Value);
        Directory.Delete(logsDirectory, recursive: true);
    }

    // -------------------------------------------------------------- 断言助手(沿 IdentityTests 形态)

    /// <summary>显式(非继承)访问规则集合。</summary>
    private static FileSystemAccessRule[] ExplicitRules(FileSystemSecurity security) =>
        Rules(security, includeInherited: false);

    /// <summary>显式 + 继承访问规则集合。</summary>
    private static FileSystemAccessRule[] AllRules(FileSystemSecurity security) =>
        Rules(security, includeInherited: true);

    private static FileSystemAccessRule[] Rules(FileSystemSecurity security, bool includeInherited)
    {
        var rules = new List<FileSystemAccessRule>();
        foreach (FileSystemAccessRule rule in security.GetAccessRules(
            includeExplicit: true, includeInherited, targetType: typeof(SecurityIdentifier)))
            rules.Add(rule);
        return [.. rules];
    }

    /// <summary>断言这些访问规则的身份集合恰为 {SYSTEM, Administrators, 当前用户} 且均为 FullControl Allow。</summary>
    private static void AssertFullControlIdentities(IEnumerable<FileSystemAccessRule> rules)
    {
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, domainSid: null).Value,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, domainSid: null).Value,
            WindowsIdentity.GetCurrent().User!.Value,
        };
        var actual = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
            actual.Add(rule.IdentityReference.Value);
        }
        Assert.Empty(expected.Except(actual)); // 三主体齐备,无缺失
        Assert.Empty(actual.Except(expected)); // 无其他任何主体
    }

    /// <summary>受限 ACL 完整断言:禁继承,且显式规则恰为三主体 FullControl Allow。</summary>
    private static void AssertFullControlForSystemAdminsCurrentUser(FileSystemSecurity security)
    {
        Assert.True(security.AreAccessRulesProtected);
        AssertFullControlIdentities(ExplicitRules(security));
    }
}
