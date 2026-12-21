using System.Security.Cryptography;
using System.Text;
using Qingniao.Core.Logging;
using Qingniao.Core.Security;
using IoDirectory = System.IO.Directory;
using IoFile = System.IO.File;

namespace Qingniao.Core.Identity;

/// <summary>节点身份文件损坏(长度/魔数不符等)时抛出。语义:fail-closed,绝不静默重生成已有身份。</summary>
public sealed class IdentityCorruptException : Exception
{
    public IdentityCorruptException(string message)
        : base(message)
    {
    }

    public IdentityCorruptException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>节点身份持久化失败(目录创建/落盘/落位被拒等,非损坏)时抛出。</summary>
public sealed class IdentityStoreException : Exception
{
    public IdentityStoreException(string message)
        : base(message)
    {
    }

    public IdentityStoreException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// 基于文件的节点身份存储(M2-T2):<see cref="GetOrCreate"/> 确保身份文件存在且合法,返回节点身份。
/// 容器格式(简报原文逐字 + T2 审查裁定扩展):ASCII <c>QNGIDENT1</c> 魔数 + 32B Ed25519 seed +
/// 32B X25519 静态私钥 + 32B SHA-256 完整性标签,共 105 字节;标签 = SHA-256(魔数 ‖ seed ‖ X25519 私钥)。
/// 注一:简报「[8字节ASCII "QNGIDENT1"]」中字符串实为 9 个 ASCII 字符,与「8字节」计数矛盾;
/// 按字符串逐字采纳(9 字节魔数),偏差已记入任务报告。
/// 注二(完整性标签为 T2 审查 Round 1 裁定,格式扩展):简报原 73B 容器无校验和,密钥区任意字节翻转
/// 会被静默当作另一合法身份接受(无异常、无日志的信任断裂),违反 P0 硬规则「私钥损坏必须 FAIL-CLOSED、
/// 禁止静默重置/换身份」;设计文档为约束权威,T3 尚未消费该格式,零迁移成本,故裁定立即采纳。
/// 文件为 <c>&lt;directory&gt;\app-identity.keys</c>;ACL 与 T1 yggdrasil 密钥一致:目录与文件禁用继承,
/// SYSTEM / Administrators / 当前用户 FullControl(不加 DPAPI)。fail-closed:已有文件长度/魔数/标签不符
/// 即抛 <see cref="IdentityCorruptException"/>,绝不静默重生成(防止信任断裂);写入原子(temp + File.Move),
/// 并发首启安全(竞争失败方改走读路径)。目录与文件的受限 ACL 经共享助手
/// <c>Qingniao.Core.Security.AclFile</c> 落地(M3A-T2 提取,行为与旧私有实现逐字一致);读路径校验文件 ACL,
/// 与预期不符时 Warn 并纠正(内容不动,纠正失败降级继续——完整性由 SHA-256 标签 fail-closed 保护)。
/// </summary>
public sealed class IdentityStore
{
    /// <summary>容器魔数(简报原文逐字,9 字节 ASCII)。</summary>
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("QNGIDENT1");

    /// <summary>SHA-256 完整性标签长度(字节)。</summary>
    private const int TagLength = 32;

    /// <summary>标签覆盖区长度:魔数 + seed + X25519 私钥(字节)。</summary>
    private static int ContentLength =>
        Magic.Length + NodeIdentity.Ed25519SeedLength + NodeIdentity.X25519StaticPrivateLength;

    /// <summary>容器总长:内容 + 完整性标签(字节)。</summary>
    private static int ContainerLength => ContentLength + TagLength;

    private const string KeyFileName = "app-identity.keys";

    private readonly string _directory;
    private readonly ILog? _log;

    /// <param name="directory">身份目录(缺失时按受限 ACL 创建;已存在时幂等重挂同一受限 ACL)。</param>
    /// <param name="log">日志(读路径 ACL 校验/纠正的 Warn 落点;null = 静默)。</param>
    public IdentityStore(string directory, ILog? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _log = log;
    }

    /// <summary>身份目录(绝对路径)。</summary>
    public string Directory => _directory;

    /// <summary>身份文件绝对路径(app-identity.keys)。</summary>
    public string FilePath => Path.Combine(_directory, KeyFileName);

    /// <summary>
    /// 获取或创建节点身份:已有合法容器文件则 fail-closed 校验后复用(损坏即抛
    /// <see cref="IdentityCorruptException"/>,绝不重生成);缺失则生成并按受限 ACL 原子落盘
    /// (temp + File.Move,ACL 先于内容;并发首启安全),落位后写后复核。
    /// </summary>
    public NodeIdentity GetOrCreate()
    {
        EnsureDirectory();
        SweepStaleTempFiles();

        if (IoFile.Exists(FilePath))
        {
            EnsureFileAclOnRead(); // 读路径:文件 ACL 与预期不符时 Warn 并纠正(T2 提取任务新增,内容不动)
            return ReadValidated(); // 已有身份:fail-closed 校验(损坏即抛),绝不重生成
        }

        WriteAtomicallyWithAcl(ToContainer(CreateNew()));
        return ReadValidated(); // 写后复核(读端 fail-closed 校验兜底)
    }

    // -------------------------------------------------------------- 生成与容器

    /// <summary>
    /// 生成全新身份:密钥材料经 in-box 随机源(<see cref="RandomNumberGenerator"/>)生成,
    /// <see cref="NodeIdentity"/> 构造即完成 NSec 导入校验与公钥/指纹派生(损坏内容绝不落盘)。
    /// </summary>
    private static NodeIdentity CreateNew() => new(
        RandomNumberGenerator.GetBytes(NodeIdentity.Ed25519SeedLength),
        RandomNumberGenerator.GetBytes(NodeIdentity.X25519StaticPrivateLength));

    /// <summary>身份序列化为容器字节:魔数 + Ed25519 seed + X25519 静态私钥 + SHA-256 完整性标签。</summary>
    private static byte[] ToContainer(NodeIdentity identity)
    {
        var content = new byte[ContentLength];
        Magic.CopyTo(content, 0);
        identity.Ed25519Seed.CopyTo(content, Magic.Length);
        identity.X25519StaticPrivate.CopyTo(content, Magic.Length + NodeIdentity.Ed25519SeedLength);
        return [.. content, .. SHA256.HashData(content)]; // tag = SHA-256(魔数 ‖ seed ‖ X25519 私钥)
    }

    // -------------------------------------------------------------- 读与校验

    /// <summary>读取并 fail-closed 校验身份文件(长度/魔数/完整性标签,材料再经 <see cref="NodeIdentity"/> 导入校验)。</summary>
    private NodeIdentity ReadValidated()
    {
        byte[] bytes;
        try
        {
            bytes = IoFile.ReadAllBytes(FilePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new IdentityStoreException(
                $"节点身份文件读取失败:{FilePath}({exception.Message})。" +
                "拒绝继续启动;检查权限/占用后重试。", exception);
        }

        void Fail(string reason) => throw new IdentityCorruptException(
            $"节点身份文件损坏,拒绝自动重生成(fail-closed):{FilePath}(原因:{reason})。" +
            "绝不自动删除或重生成已有身份;如确认可废弃该身份,请人工备份后删除文件并重启。");

        if (bytes.Length != ContainerLength)
            Fail($"长度 {bytes.Length} 字节,应为 {ContainerLength}" +
                $"(魔数 {Magic.Length}B + seed {NodeIdentity.Ed25519SeedLength}B + X25519 私钥 {NodeIdentity.X25519StaticPrivateLength}B + 完整性标签 {TagLength}B)");
        if (!bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            Fail("魔数不匹配(不是 QNGIDENT1 容器)");
        if (!SHA256.HashData(bytes.AsSpan(0, ContentLength)).AsSpan().SequenceEqual(bytes.AsSpan(ContentLength)))
            Fail("完整性标签不匹配(密钥区已损坏或被篡改)");

        try
        {
            return new NodeIdentity(
                bytes[Magic.Length..(Magic.Length + NodeIdentity.Ed25519SeedLength)],
                bytes[(Magic.Length + NodeIdentity.Ed25519SeedLength)..ContentLength]);
        }
        catch (Exception exception)
        {
            throw new IdentityCorruptException(
                $"节点身份文件内容无法解析为有效密钥材料,拒绝自动重生成(fail-closed):{FilePath}({exception.Message})。",
                exception);
        }
    }

    // -------------------------------------------------------------- 写与 ACL

    /// <summary>
    /// 确保身份目录存在;缺失则按受限 ACL 创建(SYSTEM/Administrators/当前用户,禁用继承);
    /// 已存在时幂等重挂同一受限 ACL(防早期版本以继承 ACL 建目录);重挂失败降级为忽略并继续——
    /// 密钥文件自身的 ACL 已保护内容,不得因目录 ACL 失败 fail-closed 拒启(T1 同款取舍)。
    /// </summary>
    private void EnsureDirectory()
    {
        try
        {
            AclFile.EnsureDirectoryAcl(_directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 目录创建失败(AclFile 已处理幂等重挂降级与并发抢先):包领域异常,措辞与旧实现逐字一致
            throw new IdentityStoreException(
                $"节点身份目录创建失败:{_directory}({exception.Message})。" +
                "检查权限后人工创建该目录再重启。", exception);
        }
    }

    /// <summary>
    /// 清扫超龄(≥1 小时)遗留的身份临时文件(崩溃残留)。只动明显遗留,不碰并发在写的临时文件;
    /// 尽力而为:枚举/删除失败不影响主路径(T1 同款)。
    /// </summary>
    private void SweepStaleTempFiles()
    {
        string[] paths;
        try
        {
            paths = IoDirectory.GetFiles(_directory, $"{KeyFileName}.*.tmp");
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.IO.DirectoryNotFoundException)
        {
            return; // 目录此刻不可枚举:无清扫也无害
        }

        foreach (var path in paths)
        {
            try
            {
                if (IoFile.GetLastWriteTimeUtc(path) < DateTime.UtcNow - TimeSpan.FromHours(1))
                    TryDeleteFile(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 单个文件清扫失败不影响主路径
            }
        }
    }

    /// <summary>
    /// 读路径的文件 ACL 校验(M3A-T2):与预期受限 ACL 不符(如旧版本以继承 ACL 建文件、运维误改、
    /// 服务账户更换)时 Warn 并重挂受限 ACL;校验/纠正失败(占用、拒绝等)再 Warn 一条后降级继续——
    /// 身份内容完整性由 SHA-256 标签 fail-closed 保护,ACL 失败只是加固回退,不得阻启。
    /// </summary>
    private void EnsureFileAclOnRead()
    {
        try
        {
            if (AclFile.HasFullControlAcl(FilePath))
                return;
            _log?.Warn(
                "节点身份文件 ACL 与预期不符(应为 SYSTEM/Administrators/当前用户 FullControl、禁继承)," +
                $"重挂受限 ACL:{FilePath}");
            AclFile.ApplyFileAcl(FilePath);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _log?.Warn(
                "节点身份文件 ACL 校验/纠正失败,继续运行(内容完整性由 SHA-256 标签保护):" +
                $"{FilePath}({exception.Message})。");
        }
    }

    /// <summary>
    /// 把容器字节原子落盘到 <see cref="FilePath"/>:先写 ACL 受限临时文件(CreateNew + 安全描述符,
    /// ACL 先于内容,WriteThrough 落盘),再 File.Move 落位;并发首启竞争失败(目标已被抢先落盘)
    /// 时删除临时文件并静默返回,由调用方走读路径读取既有身份。写入/落位失败清临时文件并抛
    /// <see cref="IdentityStoreException"/>(清晰报错不吞)。
    /// </summary>
    private void WriteAtomicallyWithAcl(byte[] container)
    {
        var tempPath = Path.Combine(_directory, $"{KeyFileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            AclFile.WriteTempWithAcl(tempPath, container);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDeleteFile(tempPath);
            throw new IdentityStoreException(
                $"节点身份文件写入失败:{tempPath}({exception.Message})。" +
                "检查权限/只读属性/防病毒锁定后重试。", exception);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }

        try
        {
            // 落位(并发首启竞争失败 = 目标已被抢先落盘时,AclFile 清临时并静默返回),主流程改走读路径
            AclFile.MoveIntoPlace(tempPath, FilePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 临时文件已由 AclFile 清理
            throw new IdentityStoreException(
                $"节点身份文件无法落位:{FilePath}({exception.Message})。" +
                "检查路径占用/权限/磁盘后重试。", exception);
        }
    }

    /// <summary>尽力删除文件(临时文件清理);失败留给运维指引,不打断主异常路径(T1 同款)。</summary>
    private static void TryDeleteFile(string path)
    {
        try
        {
            IoFile.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
