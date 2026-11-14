using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using IoDirectory = System.IO.Directory;
using IoFile = System.IO.File;

namespace Qingniao.Mesh;

/// <summary>节点长期身份不可用(密钥损坏/路径占用/生成失败等)时抛出。语义:fail-closed,绝不自动重生成已有身份。</summary>
public sealed class IdentityKeyException : Exception
{
    public IdentityKeyException(string message)
        : base(message)
    {
    }

    public IdentityKeyException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// 节点长期身份存储抽象(P0-1):<see cref="GetOrCreateKeyAsync"/> 确保长期私钥文件存在且合法,
/// 返回其绝对路径(供配置 <c>PrivateKeyPath</c> 引用);<see cref="Directory"/> 为身份目录。
/// </summary>
public interface IYggdrasilIdentity
{
    /// <summary>身份密钥所在目录(由配置 identityDir 决定)。</summary>
    string Directory { get; }

    /// <summary>
    /// 确保长期身份密钥存在:已有文件则 fail-closed 校验后复用(损坏即抛 <see cref="IdentityKeyException"/>,
    /// 绝不删除/重生成);缺失则经工厂生成并原子落盘(ACL 先于内容,File.Move 落位)。
    /// </summary>
    Task<string> GetOrCreateKeyAsync(CancellationToken ct);
}

/// <summary>
/// 基于文件的 Yggdrasil 节点长期身份存储(P0-1)。
/// 密钥文件 = <c>&lt;directory&gt;\yggdrasil.key</c>,内容恰为 PKCS#8 PEM(与 v0.5.15
/// <c>-exportkey</c> 输出逐格式一致:BEGIN/END PRIVATE KEY 行 + 48 字节 DER 的 base64 体,
/// 前 16 字节为 Ed25519 模板,余 32 字节为 seed)。读取端宽容空白差异;内容非法一律
/// <see cref="IdentityKeyException"/> fail-closed(绝不自动删除或重生成已有身份,防止信任断裂)。
/// </summary>
public sealed class YggdrasilKeyFile : IYggdrasilIdentity
{
    /// <summary>v0.5.15 离线子命令统一超时(-genconf/-exportkey/-publickey 均离线即时返回,实证)。</summary>
    internal static readonly TimeSpan OfflineCommandTimeout = TimeSpan.FromSeconds(10);

    private const string KeyFileName = "yggdrasil.key";
    private const string PemBegin = "-----BEGIN PRIVATE KEY-----";
    private const string PemEnd = "-----END PRIVATE KEY-----";

    /// <summary>PKCS#8 Ed25519 私钥 DER 模板(48 字节 DER 的前 16 字节,余 32 字节为 seed)。</summary>
    private static readonly byte[] DerTemplatePrefix =
        [0x30, 0x2E, 0x02, 0x01, 0x00, 0x30, 0x05, 0x06, 0x03, 0x2B, 0x65, 0x70, 0x04, 0x22, 0x04, 0x20];

    private readonly string _directory;
    private readonly Func<CancellationToken, Task<string>> _newKeyFactory;

    /// <param name="directory">身份目录(配置 identityDir);缺失时按受限 ACL 创建。</param>
    /// <param name="newKeyFactory">首启生成工厂(生产 = <see cref="YggdrasilExportKeyFactory"/>,测试 = 确定性假件)。</param>
    public YggdrasilKeyFile(string directory, Func<CancellationToken, Task<string>> newKeyFactory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(newKeyFactory);
        _directory = Path.GetFullPath(directory);
        _newKeyFactory = newKeyFactory;
    }

    /// <summary>身份目录(接口成员)。</summary>
    public string Directory => _directory;

    /// <summary>长期私钥文件绝对路径(供守护进程日志与运维指引)。</summary>
    public string FilePath => Path.Combine(_directory, KeyFileName);

    /// <inheritdoc />
    public async Task<string> GetOrCreateKeyAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); // 取消点 1:任何文件副作用发生之前
        EnsureIdentityDirectory();
        SweepStaleTempFiles();

        if (IoFile.Exists(FilePath))
        {
            ReadValidatedKey(); // 已有身份:fail-closed 校验(损坏即抛),绝不重生成
            return FilePath;
        }

        // 工厂输出先经同一 fail-closed 校验:损坏内容绝不落盘
        var pem = NormalizePem(await _newKeyFactory(ct), FilePath);
        var tempPath = Path.Combine(_directory, $"{KeyFileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            WriteKeyFileWithAcl(tempPath, pem); // ACL 先于内容落盘(文件自诞生起即最小权限)
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }

        try
        {
            ct.ThrowIfCancellationRequested(); // 取消点 2:落位前——目标要么不出现、要么完整(原子)
            IoFile.Move(tempPath, FilePath, overwrite: false);
        }
        catch (IOException) when (IoFile.Exists(FilePath))
        {
            // 并发首启:身份已被抢先落盘(overwrite:false 失败)——删临时、改走读路径
            TryDeleteFile(tempPath);
            ReadValidatedKey();
            return FilePath;
        }
        catch (UnauthorizedAccessException exception)
        {
            // 权限/只读/防病毒锁定等落盘拒绝:清晰报错不吞
            TryDeleteFile(tempPath);
            throw new IdentityKeyException(
                $"身份密钥落盘被拒绝:{FilePath}({exception.Message})。" +
                "检查权限/只读属性/防病毒锁定后人工恢复;方法见 README「身份与备份」。", exception);
        }
        catch (IOException exception)
        {
            // 如目标路径被同名目录占用、磁盘故障等:清晰报错不吞
            TryDeleteFile(tempPath);
            throw new IdentityKeyException(
                $"身份密钥无法落盘:{FilePath}({exception.Message})。" +
                "检查路径占用/权限/磁盘后人工恢复;方法见 README「身份与备份」。", exception);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(tempPath);
            throw;
        }

        ReadValidatedKey(); // 写后复核(读端 fail-closed 校验兜底)
        return FilePath;
    }

    // -------------------------------------------------------------- 读与校验

    /// <summary>读取并 fail-closed 校验密钥文件;合法返回其 PEM 文本。</summary>
    private string ReadValidatedKey()
    {
        byte[] bytes;
        try
        {
            bytes = IoFile.ReadAllBytes(FilePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new IdentityKeyException(
                $"身份密钥文件读取失败:{FilePath}({exception.Message})。" +
                "拒绝继续启动;恢复方法见 README「身份与备份」。", exception);
        }

        return NormalizePem(Encoding.UTF8.GetString(bytes), FilePath);
    }

    /// <summary>
    /// fail-closed 校验 PEM 并返回规范形态(BEGIN 换行 base64 体换行 END 换行)。
    /// 校验:完整 BEGIN/END 行;base64 体恰 48 字节;前 16 字节匹配 Ed25519 模板。
    /// 非法抛 <see cref="IdentityKeyException"/>(含路径、原因、恢复指引),内容绝不进异常文本。
    /// </summary>
    internal static string NormalizePem(string text, string sourcePath)
    {
        void Fail(string reason, Exception? inner = null) => throw new IdentityKeyException(
            $"身份密钥损坏,拒绝自动重生成(fail-closed):{sourcePath}(原因:{reason})。" +
            "绝不自动删除或重生成已有身份;恢复方法见 README「身份与备份」。", inner);

        var trimmed = text.Trim();
        if (!trimmed.StartsWith(PemBegin, StringComparison.Ordinal)
            || !trimmed.EndsWith(PemEnd, StringComparison.Ordinal))
            Fail("不是完整的 PKCS#8 PEM(缺 BEGIN/END PRIVATE KEY 行)");

        var body = new StringBuilder(trimmed.Length);
        for (var i = PemBegin.Length; i < trimmed.Length - PemEnd.Length; i++)
            if (!char.IsWhiteSpace(trimmed[i]))
                body.Append(trimmed[i]); // 剥掉换行/空白后再解码(宽容合法的 PEM 分行差异)

        byte[] der;
        try
        {
            der = Convert.FromBase64String(body.ToString());
        }
        catch (FormatException exception)
        {
            Fail("base64 体非法", exception);
            return null!; // 不可达(Fail 必抛)
        }

        if (der.Length != 48)
            Fail($"DER 体为 {der.Length} 字节,应为 48(PKCS#8 Ed25519:16 模板 + 32 seed)");
        if (!der.AsSpan(0, DerTemplatePrefix.Length).SequenceEqual(DerTemplatePrefix))
            Fail("DER 头不匹配 PKCS#8 Ed25519 模板(可能是其他算法或已损坏)");

        return $"{PemBegin}\n{Convert.ToBase64String(der)}\n{PemEnd}\n";
    }

    /// <summary>admin/离线命令公钥文本归一:去可选 0x 前缀 + 小写(getSelf key 真实格式本会话未实证,先按此容错)。</summary>
    internal static string NormalizeKeyHex(string value)
    {
        var trimmed = value.Trim();
        return (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? trimmed[2..]
                : trimmed)
            .ToLowerInvariant();
    }

    // -------------------------------------------------------------- 写与 ACL

    /// <summary>
    /// 确保身份目录存在;缺失则按受限 ACL 创建(SYSTEM/Administrators/当前用户,禁用继承)。
    /// 已存在时幂等重挂同一受限 ACL(防早期版本以继承 ACL 建目录);重挂失败降级为忽略并继续——
    /// 密钥文件自身的 ACL 已保护内容,不得因目录 ACL 失败 fail-closed 拒启。
    /// 取舍:操作者对目录的定制 ACL 可能被重挂覆盖;如需彻底定制,先停守护进程再调整目录。
    /// </summary>
    private void EnsureIdentityDirectory()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("节点身份 ACL 仅支持 Windows(项目硬约束:Windows-only)。");

        var security = new DirectorySecurity();
        ApplyFullControlAcl(security, isDirectory: true);

        if (IoDirectory.Exists(_directory))
        {
            try
            {
                new DirectoryInfo(_directory).SetAccessControl(security); // 幂等重挂
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // 降级忽略(见 XML 文档取舍):目录 ACL 挂不上不阻启动
            }
            return;
        }

        try
        {
            // 并发首启安全:目录已存在时按 CreateDirectory 语义幂等返回
            new DirectoryInfo(_directory).Create(security);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (IoDirectory.Exists(_directory))
                return; // 被并发抢先创建:直接使用既有目录(ACL 由抢先者应用)
            throw new IdentityKeyException(
                $"身份目录创建失败:{_directory}({exception.Message})。" +
                "检查权限后人工创建;方法见 README「身份与备份」。", exception);
        }
    }

    /// <summary>
    /// 清扫超龄(≥1 小时)遗留的密钥临时文件(崩溃残留)。只动明显遗留,不碰并发在写的临时文件;
    /// 尽力而为:枚举/删除失败不影响主路径。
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

    /// <summary>受限 ACL:禁用继承,仅 SYSTEM / Administrators / 当前用户 = FullControl。</summary>
    private static void ApplyFullControlAcl(FileSystemSecurity security, bool isDirectory)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("节点身份 ACL 仅支持 Windows(项目硬约束:Windows-only)。");
        security.SetAccessRuleProtection(true, false);
        IdentityReference?[] identities =
        [
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, domainSid: null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, domainSid: null),
            WindowsIdentity.GetCurrent().User, // 服务账户运行时即该服务账户,权限边界可解释
        ];
        foreach (var identity in identities)
        {
            if (identity is null)
                continue;
            security.AddAccessRule(isDirectory
                ? new FileSystemAccessRule(identity, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow)
                : new FileSystemAccessRule(identity, FileSystemRights.FullControl, AccessControlType.Allow));
        }
    }

    /// <summary>把 PEM 写到 <paramref name="path"/>:建文件即挂受限 ACL(CreateNew + 安全描述符),WriteThrough 落盘。</summary>
    private static void WriteKeyFileWithAcl(string path, string pem)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("节点身份 ACL 仅支持 Windows(项目硬约束:Windows-only)。");
        var security = new FileSecurity();
        ApplyFullControlAcl(security, isDirectory: false);
        using var stream = new FileInfo(path).Create(
            FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
            bufferSize: 4096, FileOptions.WriteThrough, security);
        var bytes = Encoding.ASCII.GetBytes(pem); // 恰为 ASCII,无 BOM 无多余字节
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    internal static void TryDeleteFile(string path)
    {
        try
        {
            IoFile.Delete(path);
        }
        catch (IOException)
        {
            // 尽力而为:临时文件删除失败留给运维指引,不打断主异常路径
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ------------------------------------------------- 离线子命令(genconf/exportkey/publickey)

    /// <summary>
    /// 运行一次 yggdrasil 离线子命令并取 stdout(10s 超时;实证均离线可用、免管理员)。
    /// 启动失败/超时/非零退出抛 <see cref="IdentityKeyException"/>;stdout 仅返回给调用方,
    /// 绝不进日志或异常文本(可能含私钥材料)。
    /// </summary>
    internal static async Task<string> RunOfflineAsync(
        string exePath, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo
        {
            FileName = Path.GetFullPath(exePath),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true, // 排空 stderr 防管道背压;内容一律丢弃
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(OfflineCommandTimeout);
        using var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Exception exception) when (exception is Win32Exception or IOException)
        {
            throw new IdentityKeyException(
                $"无法运行 yggdrasil({info.FileName},参数:{string.Join(' ', arguments)}):{exception.Message}。" +
                "恢复方法见 README「身份与备份」。", exception);
        }

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(process);
            throw new IdentityKeyException(
                $"yggdrasil 离线调用超时({OfflineCommandTimeout.TotalSeconds:0}s,参数:{string.Join(' ', arguments)})。" +
                "恢复方法见 README「身份与备份」。", new TimeoutException());
        }
        catch (OperationCanceledException)
        {
            TryKill(process); // 外部取消:先杀子进程再原样传播
            throw;
        }

        var output = await stdout;
        _ = await stderr;
        if (process.ExitCode != 0)
            throw new IdentityKeyException(
                $"yggdrasil 离线调用以退出码 {process.ExitCode} 失败(参数:{string.Join(' ', arguments)})。" +
                "恢复方法见 README「身份与备份」。");
        return output;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // 恰好已自行退出
        }
        catch (Win32Exception)
        {
            // 访问被拒等系统级拒绝:超时路径已放弃该进程,不再打断主异常
        }
    }

    /// <summary>
    /// 离线查询某配置(含 PrivateKeyPath)对应节点的公钥 hex:<c>-useconffile &lt;conf&gt; -publickey</c>。
    /// 输出经 <see cref="NormalizeKeyHex"/> 归一;空输出/非 hex 抛 <see cref="IdentityKeyException">(fail-closed)。
    /// </summary>
    public static async Task<string> QueryPublicKeyHexAsync(
        string exePath, string confPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(confPath);
        var output = await RunOfflineAsync(exePath, ["-useconffile", confPath, "-publickey"], ct);
        var key = NormalizeKeyHex(output);
        if (key.Length != 64 || !IsHex(key))
            throw new IdentityKeyException(
                $"yggdrasil -publickey 离线输出不是 64 位十六进制(conf:{confPath})。" +
                "身份交叉校验无法进行,拒绝启动;恢复方法见 README「身份与备份」。");
        return key;
    }

    private static bool IsHex(string value) => Hex64Regex.IsMatch(value);

    private static readonly Regex Hex64Regex = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled);
}

/// <summary>
/// 首启身份生成工厂(生产实现):两步全离线、免管理员(实证)——
/// ① <c>-genconf</c> 产出含随机身份的参考配置;② 把参考配置写到进程临时目录后
/// <c>-useconffile &lt;conf&gt; -exportkey</c> 导出 PKCS#8 PEM。零自研密码学代码;
/// 临时 conf 含随机私钥,finally 必删;PEM 原文返回(落盘前由 <see cref="YggdrasilKeyFile.NormalizePem"/> 校验)。
/// </summary>
public sealed class YggdrasilExportKeyFactory
{
    private readonly string _exePath;
    private readonly string? _tempDirectory;

    /// <param name="exePath">yggdrasil 可执行文件路径。</param>
    /// <param name="tempDirectory">
    /// 参考 conf 的落盘目录;默认 %TEMP%。生产调用方应传身份目录(identityDir):
    /// 参考 conf 含随机生成的私钥,崩溃遗留时落在 ACL 受限的身份目录比公共 %TEMP% 更安全
    /// (该目录在工厂被调用前已由 <see cref="YggdrasilKeyFile.GetOrCreateKeyAsync"/> 确保存在)。
    /// </param>
    public YggdrasilExportKeyFactory(string exePath, string? tempDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exePath);
        _exePath = exePath;
        _tempDirectory = string.IsNullOrWhiteSpace(tempDirectory) ? null : tempDirectory;
    }

    public async Task<string> GenerateAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tempConf = Path.Combine(
            _tempDirectory ?? Path.GetTempPath(), $"qingniao-genconf-{Guid.NewGuid():N}.conf");
        try
        {
            var referenceConf = await YggdrasilKeyFile.RunOfflineAsync(_exePath, ["-genconf"], ct);
            IoFile.WriteAllText(tempConf, referenceConf); // UTF-8 无 BOM
            return await YggdrasilKeyFile.RunOfflineAsync(
                _exePath, ["-useconffile", tempConf, "-exportkey"], ct);
        }
        finally
        {
            YggdrasilKeyFile.TryDeleteFile(tempConf);
        }
    }
}
