using System.Text;

namespace Qingniao.Mesh.Tests;

/// <summary>
/// 节点长期身份密钥存储(YggdrasilKeyFile)单元测试。全部离线,不依赖 yggdrasil exe:
/// 用假工厂返回确定性 PEM(48 字节 DER = 16 字节 PKCS#8 Ed25519 模板 + 任意 32 字节 seed)。
/// 实证依据(v0.5.15):-exportkey 输出该形态 PEM;PrivateKeyPath 引用同形文件时 -address 输出稳定。
/// </summary>
public class YggdrasilIdentityTests
{
    /// <summary>PKCS#8 Ed25519 私钥 DER 前缀(48 字节体的前 16 字节,余下为 32 字节 seed)。</summary>
    private static readonly byte[] DerPrefix =
        [0x30, 0x2E, 0x02, 0x01, 0x00, 0x30, 0x05, 0x06, 0x03, 0x2B, 0x65, 0x70, 0x04, 0x22, 0x04, 0x20];

    /// <summary>确定性测试 seed(任意 32 字节皆可,非真实密钥材料)。</summary>
    private static readonly byte[] TestSeed =
        [.. Enumerable.Repeat((byte)0xAB, 32)];

    /// <summary>按 -exportkey 的规范形态构造 PEM 文本(BEGIN 换行 64 位 base64 体换行 END 换行)。</summary>
    private static string MakePem(byte[] der)
    {
        Assert.Equal(48, der.Length);
        return
            "-----BEGIN PRIVATE KEY-----\n" +
            Convert.ToBase64String(der) + "\n" +
            "-----END PRIVATE KEY-----\n";
    }

    private static string MakePem() => MakePem([.. DerPrefix, .. TestSeed]);

    /// <summary>计数假工厂:返回固定 PEM,记录调用次数;可注入延迟(并发测试)或异常。</summary>
    private sealed class CountingFactory
    {
        private int _calls;
        public int Calls => _calls;
        public Func<CancellationToken, Task<string>> Func { get; }

        public CountingFactory(string pem, int delayMs = 0)
        {
            Func = async ct =>
            {
                Interlocked.Increment(ref _calls);
                if (delayMs > 0)
                    await Task.Delay(delayMs, ct);
                return pem;
            };
        }

        public CountingFactory(Exception exception)
        {
            Func = _ => { Interlocked.Increment(ref _calls); throw exception; };
        }
    }

    private static (YggdrasilKeyFile Identity, string Dir, CountingFactory Factory) CreateFixture(
        string? existingContent = null, int factoryDelayMs = 0)
    {
        var dir = Directory.CreateTempSubdirectory("qingniao-id-test-").FullName;
        if (existingContent is not null)
            File.WriteAllText(Path.Combine(dir, "yggdrasil.key"), existingContent);
        var factory = new CountingFactory(MakePem(), factoryDelayMs);
        return (new YggdrasilKeyFile(dir, factory.Func), dir, factory);
    }

    // 1. 首启创建:文件落盘为规范 PEM,GetOrCreateKeyAsync 返回路径,factory 恰一次
    [Fact]
    public async Task FirstStart_CreatesCanonicalKeyFile_ReturnsPath_FactoryCalledOnce()
    {
        var (identity, dir, factory) = CreateFixture();
        var keyPath = Path.Combine(dir, "yggdrasil.key");

        var result = await identity.GetOrCreateKeyAsync(CancellationToken.None);

        Assert.Equal(keyPath, result);
        Assert.Equal(1, factory.Calls);
        Assert.True(File.Exists(keyPath));
        Assert.Equal(MakePem(), File.ReadAllText(keyPath)); // 规范形态,与 -exportkey 逐格式一致
        var bytes = File.ReadAllBytes(keyPath);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "不得写 BOM");
        Directory.Delete(dir, recursive: true);
    }

    // 2. 二次复用:同结果,factory 不再调用,内容不变
    [Fact]
    public async Task SecondStart_ReusesKey_FactoryNotCalledAgain()
    {
        var (identity, dir, factory) = CreateFixture();
        var first = await identity.GetOrCreateKeyAsync(CancellationToken.None);
        var contentAfterFirst = File.ReadAllBytes(first);

        var second = await identity.GetOrCreateKeyAsync(CancellationToken.None);

        Assert.Equal(first, second);
        Assert.Equal(1, factory.Calls);
        Assert.Equal(contentAfterFirst, File.ReadAllBytes(first));
        Directory.Delete(dir, recursive: true);
    }

    // 3. 损坏 fail-closed:截断 PEM / 非法 base64 / 非 PEM 文本 / 长度不对的 DER / 模板不匹配
    //    → IdentityKeyException,factory 0 次,原文件字节不变,绝不重生成
    [Theory]
    [InlineData("truncated-pem")]
    [InlineData("invalid-base64")]
    [InlineData("non-pem-text")]
    [InlineData("wrong-der-length")]
    [InlineData("wrong-der-template")]
    public async Task CorruptedKeyFile_FailsClosed_NeverRegenerates(string corruption)
    {
        var corrupt = corruption switch
        {
            "truncated-pem" => "-----BEGIN PRIVATE KEY-----\n" + Convert.ToBase64String([.. DerPrefix, .. TestSeed]),
            "invalid-base64" => "-----BEGIN PRIVATE KEY-----\nnot@@base64!!\n-----END PRIVATE KEY-----\n",
            "non-pem-text" => "hello, not a pem\n",
            "wrong-der-length" => "-----BEGIN PRIVATE KEY-----\n"
                + Convert.ToBase64String([.. DerPrefix, .. TestSeed[..16]])
                + "\n-----END PRIVATE KEY-----\n", // 32 字节而非 48(绕开 MakePem 的长度断言)
            "wrong-der-template" => MakePem([0x31, .. DerPrefix[1..], .. TestSeed]), // 首字节不匹配
            _ => throw new ArgumentOutOfRangeException(nameof(corruption)),
        };
        var (identity, dir, factory) = CreateFixture(existingContent: corrupt);
        var keyPath = Path.Combine(dir, "yggdrasil.key");
        var bytesBefore = File.ReadAllBytes(keyPath);

        var exception = await Assert.ThrowsAsync<IdentityKeyException>(
            () => identity.GetOrCreateKeyAsync(CancellationToken.None));

        Assert.Contains(keyPath, exception.Message);
        Assert.Contains("README", exception.Message); // 恢复指引
        Assert.Equal(0, factory.Calls); // 绝不自动重生成
        Assert.Equal(bytesBefore, File.ReadAllBytes(keyPath)); // 原文件字节不变
        Directory.Delete(dir, recursive: true);
    }

    // 3b. BOM 前缀(内容"恰为"规范的例外)同样 fail-closed:非 PEM 起始字节
    [Fact]
    public async Task BomPrefixedKeyFile_FailsClosed()
    {
        var (identity, dir, factory) = CreateFixture(existingContent: MakePem());
        var keyPath = Path.Combine(dir, "yggdrasil.key");
        File.WriteAllBytes(keyPath, [0xEF, 0xBB, 0xBF, .. File.ReadAllBytes(keyPath)]);
        var bytesBefore = File.ReadAllBytes(keyPath);

        await Assert.ThrowsAsync<IdentityKeyException>(() => identity.GetOrCreateKeyAsync(CancellationToken.None));

        Assert.Equal(0, factory.Calls);
        Assert.Equal(bytesBefore, File.ReadAllBytes(keyPath));
        Directory.Delete(dir, recursive: true);
    }

    // 3c. 宽容读取:合法 PEM 允许行尾空白/多余换行(读取端 trim,写端才要求规范)
    [Fact]
    public async Task KeyFile_WithTrailingWhitespace_IsAcceptedAndReused()
    {
        var (identity, dir, factory) = CreateFixture(existingContent: MakePem() + "\r\n");
        var result = await identity.GetOrCreateKeyAsync(CancellationToken.None);
        Assert.Equal(0, factory.Calls); // 已有合法身份 → 不生成
        Assert.Equal(Path.Combine(dir, "yggdrasil.key"), result);
        Directory.Delete(dir, recursive: true);
    }

    // 4. 目标路径被同名目录占用 → 清晰异常,不吞
    [Fact]
    public async Task KeyPathOccupiedByDirectory_ThrowsClearException()
    {
        var (identity, dir, factory) = CreateFixture();
        Directory.CreateDirectory(Path.Combine(dir, "yggdrasil.key"));

        await Assert.ThrowsAsync<IdentityKeyException>(
            () => identity.GetOrCreateKeyAsync(CancellationToken.None));

        Directory.Delete(dir, recursive: true);
    }

    // 5. 并发首启:两路并发(慢工厂)→ 相同结果、文件合法、无半截文件/临时残留
    [Fact]
    public async Task ConcurrentFirstStart_BothReturnSameKey_SingleValidFile()
    {
        var (identity, dir, factory) = CreateFixture(factoryDelayMs: 150);
        var keyPath = Path.Combine(dir, "yggdrasil.key");

        var results = await Task.WhenAll(
            identity.GetOrCreateKeyAsync(CancellationToken.None),
            identity.GetOrCreateKeyAsync(CancellationToken.None));

        Assert.Equal(results[0], results[1]);
        Assert.Equal(MakePem(), File.ReadAllText(keyPath)); // 文件合法且完整
        Assert.Empty(Directory.GetFiles(dir, "*.tmp")); // 无半截/临时残留
        Assert.Equal(2, factory.Calls); // 两路各生成一次,胜者落盘,败者改走读路径
        Directory.Delete(dir, recursive: true);
    }

    // 6a. factory 前取消:OperationCanceledException 且无目标文件
    [Fact]
    public async Task CancelledBeforeFactory_NoTargetFile()
    {
        var (identity, dir, factory) = CreateFixture();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => identity.GetOrCreateKeyAsync(new CancellationToken(canceled: true)));

        Assert.Equal(0, factory.Calls);
        Assert.False(File.Exists(Path.Combine(dir, "yggdrasil.key")));
        Directory.Delete(dir, recursive: true);
    }

    // 6b. move 前取消(工厂运行期间外部取消):无目标文件、无临时残留(原子性)
    [Fact]
    public async Task CancelledAfterFactoryBeforeMove_NoTargetFile_NoTempLitter()
    {
        var dir = Directory.CreateTempSubdirectory("qingniao-id-test-").FullName;
        using var cts = new CancellationTokenSource();
        var counting = new CountingFactory(MakePem());
        var identity = new YggdrasilKeyFile(dir, (Func<CancellationToken, Task<string>>)(ct =>
        {
            var call = counting.Func(ct);
            cts.Cancel(); // 在工厂完成后、写盘/Move 前使外部令牌取消
            return call;
        }));

        await Assert.ThrowsAsync<OperationCanceledException>(() => identity.GetOrCreateKeyAsync(cts.Token));

        Assert.False(File.Exists(Path.Combine(dir, "yggdrasil.key"))); // 目标不存在
        Assert.Empty(Directory.GetFiles(dir, "*.tmp")); // 无临时残留
        Directory.Delete(dir, recursive: true);
    }

    // 7. 私钥内容损坏在写盘前拦截:工厂返回非 PEM → IdentityKeyException,不落盘(fail-closed)
    [Fact]
    public async Task FactoryReturnsGarbage_RejectedBeforePersisting()
    {
        var dir = Directory.CreateTempSubdirectory("qingniao-id-test-").FullName;
        var factory = new CountingFactory("definitely not a pem");
        var identity = new YggdrasilKeyFile(dir, factory.Func);

        await Assert.ThrowsAsync<IdentityKeyException>(() => identity.GetOrCreateKeyAsync(CancellationToken.None));

        Assert.Equal(1, factory.Calls);
        Assert.False(File.Exists(Path.Combine(dir, "yggdrasil.key")));
        Assert.Empty(Directory.GetFiles(dir)); // 临时文件也已清理
        Directory.Delete(dir, recursive: true);
    }

    // 7b. 工厂自身失败(如 yggdrasil 不可执行)原样传播,不落盘
    [Fact]
    public async Task FactoryThrows_Propagates_NoFilesLeft()
    {
        var dir = Directory.CreateTempSubdirectory("qingniao-id-test-").FullName;
        var factory = new CountingFactory(new InvalidOperationException("genconf 探针失败"));
        var identity = new YggdrasilKeyFile(dir, factory.Func);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => identity.GetOrCreateKeyAsync(CancellationToken.None));

        Assert.Equal("genconf 探针失败", exception.Message);
        Assert.False(File.Exists(Path.Combine(dir, "yggdrasil.key")));
        Directory.Delete(dir, recursive: true);
    }

    // 审查 Minor-5:目录已存在(默认继承 ACL 的既有目录)→ 幂等重挂不得阻拦,密钥照常落盘
    [Fact]
    public async Task ExistingDirectory_KeyStillPersists()
    {
        var dir = Directory.CreateTempSubdirectory("qingniao-id-test-").FullName; // 既有目录,未做任何 ACL 定制
        var factory = new CountingFactory(MakePem());
        var identity = new YggdrasilKeyFile(dir, factory.Func);

        var result = await identity.GetOrCreateKeyAsync(CancellationToken.None);

        Assert.Equal(Path.Combine(dir, "yggdrasil.key"), result);
        Assert.Equal(1, factory.Calls);
        Assert.Equal(MakePem(), File.ReadAllText(result));
        Directory.Delete(dir, recursive: true);
    }
}
