using System.Security.AccessControl;
using System.Security.Principal;
using IoDirectory = System.IO.Directory;
using IoFile = System.IO.File;

namespace Qingniao.Core.Security;

/// <summary>
/// 受限 ACL 文件落盘共享助手(M3A-T2,自 IdentityStore / YggdrasilKeyFile 的私有实现原样提取):
/// 目录与文件一律「禁用继承,仅 SYSTEM / Administrators / 当前用户 FullControl」,写入一律
/// 「受限 ACL 临时文件 + File.Move 落位」原子写(ACL 先于内容、WriteThrough 落盘、并发竞争让位)。
/// 身份文件(IdentityStore / YggdrasilKeyFile)与 M3A-T4/T8/T10 的 known-hosts / devices 落盘
/// 全部消费本类,同一 ACL 纪律。失败原样抛出 IO 异常,异常措辞(领域语义)归调用方。
/// <para><b>助手日志目录特例(<see cref="EnsureHelperLogsDirectory"/>)</b>:WTS(服务)形态的会话助手
/// 进程以<b>交互用户</b>身份运行,其 stdout/stderr 由助手进程自行追加到
/// <c>%ProgramData%\Qingniao\logs\helper\helper-&lt;date&gt;.log</c>(路径经命令行 <c>--log</c> 传入,见
/// Qingniao.SessionHelper.HelperLogRedirect;写入失败静默丢弃是设计行为,不会有任何报错)。
/// 若该目录也按受限 ACL 锁死(三主体不含交互用户),助手日志会从此静默写不进去且无迹可查——
/// 故<b>专用的 helper 子目录</b>在三主体 FullControl 之外,额外授予 Interactive 组 Modify
/// (随继承覆盖其下文件),其余纪律(禁继承等)不变。<b>特例只到该专用子目录为止</b>(M3A 终审 F2):
/// 父级 <c>logs</c> 目录承载 <c>service.log</c>(信任审批 / 撤销的审计日志),对交互用户不授予任何条目,
/// 否则交互用户可删 / 截断审计日志。身份目录与其下文件不受影响,仍为纯受限 ACL。</para>
/// </summary>
public static class AclFile
{
    private const string WindowsOnlyMessage = "受限 ACL 文件操作仅支持 Windows(项目硬约束:Windows-only)。";

    // -------------------------------------------------------------- 原子写

    /// <summary>
    /// 把字节原子落盘到 <paramref name="path"/>(与旧身份写路径同款):先写受限 ACL 临时文件
    /// (<c>&lt;path&gt;.&lt;guid&gt;.tmp</c>,CreateNew + 安全描述符,ACL 先于内容,WriteThrough 落盘),
    /// 再 File.Move 落位。落位发现目标已存在(并发写入竞争失败)时删除临时文件并<b>静默返回</b>——
    /// 由调用方读既有目标;写入/落位失败清临时文件后原样抛出 IO 异常(措辞归调用方)。
    /// </summary>
    public static void WriteWithAcl(string path, byte[] bytes)
    {
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            WriteTempWithAcl(tempPath, bytes);
            MoveIntoPlace(tempPath, path);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    /// <summary>把字节写到 <paramref name="tempPath"/>:建文件即挂受限 ACL(CreateNew + 安全描述符),WriteThrough 落盘。失败不清临时文件(调用方清理)。</summary>
    public static void WriteTempWithAcl(string tempPath, byte[] bytes)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(WindowsOnlyMessage);
        var security = new FileSecurity();
        ApplyFullControlAcl(security, isDirectory: false);
        using var stream = new FileInfo(tempPath).Create(
            FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
            bufferSize: 4096, FileOptions.WriteThrough, security);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>把临时文件 File.Move(overwrite:false) 落位到 <paramref name="path"/>:目标已存在 = 并发抢先,清临时静默返回;其他 IO 失败清临时后原样抛出。</summary>
    public static void MoveIntoPlace(string tempPath, string path)
    {
        try
        {
            IoFile.Move(tempPath, path, overwrite: false);
        }
        catch (IOException) when (IoFile.Exists(path))
        {
            // 并发写入竞争:目标已被抢先落盘——删临时,调用方按「目标已存在」处理(读既有目标)
            TryDeleteFile(tempPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    // -------------------------------------------------------------- 目录

    /// <summary>
    /// 确保目录存在且为受限 ACL:缺失按受限 ACL 创建;已存在时幂等重挂同一受限 ACL
    /// (防早期版本以继承 ACL 建目录);重挂失败降级为忽略并继续——文件自身的 ACL 已保护内容,
    /// 不得因目录 ACL 失败 fail-closed 拒启。创建失败原样抛 IO 异常(措辞归调用方);
    /// 被并发抢先创建时直接使用既有目录(ACL 由抢先者应用)。
    /// </summary>
    public static void EnsureDirectoryAcl(string directory)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(WindowsOnlyMessage);

        var security = new DirectorySecurity();
        ApplyFullControlAcl(security, isDirectory: true);

        if (IoDirectory.Exists(directory))
        {
            try
            {
                new DirectoryInfo(directory).SetAccessControl(security); // 幂等重挂
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // 降级忽略:目录 ACL 挂不上不阻启动(取舍见 XML 文档)
            }
            return;
        }

        try
        {
            // 并发安全:目录已存在时按 CreateDirectory 语义幂等返回
            new DirectoryInfo(directory).Create(security);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (IoDirectory.Exists(directory))
                return; // 被并发抢先创建:直接使用既有目录(ACL 由抢先者应用)
            throw; // 创建失败原样抛出(异常措辞归调用方)
        }
    }

    /// <summary>
    /// 确保助手日志<b>专用目录</b>就绪(特例 ACL,取舍与边界见类注释:调用方必须传入专用的
    /// <c>logs\helper\</c> 子目录,不得传承载 <c>service.log</c> 审计日志的父级 <c>logs</c> 目录——
    /// 交互用户的放开以该子目录为界,F2):缺失即建、已存在幂等重挂——
    /// 三主体 FullControl 之外授予 Interactive 组 Modify(ContainerInherit | ObjectInherit,
    /// 其下文件随之继承),禁继承不变。<b>父目录先行受限 ACL</b>(F2,实测 .NET 会把叶子的同一份
    /// 安全描述符外溢到缺失的中间目录,且升级机上旧版可能在父级遗留 Interactive 条目):缺失按
    /// 受限建、已存在幂等重挂纯受限 ACL,特例只落在叶子。返回 false = 目录或 ACL 未就绪
    /// (日志故障不打断业务,调用方记 Warn 供操作者追查助手日志为何缺失)。
    /// </summary>
    public static bool EnsureHelperLogsDirectory(string directory)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(WindowsOnlyMessage);

        // F2:父目录先行受限 ACL(叶子创建时 .NET 把同一描述符外溢到缺失的中间层;已存在的父级
        // 幂等重挂可清掉旧版遗留的 Interactive 条目)。父目录失败按未就绪处理(与叶子同口径:尽力而为,不抛)。
        var parent = Path.GetDirectoryName(directory);
        if (!string.IsNullOrEmpty(parent) && !TryEnsureRestrictedDirectoryAcl(parent))
            return false;

        var security = new DirectorySecurity();
        ApplyFullControlAcl(security, isDirectory: true);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, domainSid: null),
            FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));

        if (IoDirectory.Exists(directory))
            return TryReapplyHelperLogsAcl(security, directory);

        try
        {
            new DirectoryInfo(directory).Create(security);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 被并发抢先创建:补挂同一 ACL;仍不可得按未就绪处理(尽力而为,不抛)
            return IoDirectory.Exists(directory) && TryReapplyHelperLogsAcl(security, directory);
        }
    }

    /// <summary>幂等重挂助手日志目录 ACL;失败返回 false(降级,不抛)。</summary>
    private static bool TryReapplyHelperLogsAcl(DirectorySecurity security, string directory)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(WindowsOnlyMessage);
        try
        {
            new DirectoryInfo(directory).SetAccessControl(security);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>确保目录为受限 ACL(缺失建、已存在幂等重挂);创建失败返回 false(降级,不抛)——
    /// 助手日志目录的父链就位用(重挂失败由 <see cref="EnsureDirectoryAcl"/> 自行降级忽略,不算失败)。</summary>
    private static bool TryEnsureRestrictedDirectoryAcl(string directory)
    {
        try
        {
            EnsureDirectoryAcl(directory);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // -------------------------------------------------------------- 读路径校验与纠正

    /// <summary>
    /// <paramref name="path"/> 处文件的安全描述符是否恰为受限 ACL:禁继承,且显式规则全部为
    /// SYSTEM / Administrators / 当前用户 FullControl Allow(无其他任何主体、无其他任何权限)。
    /// </summary>
    public static bool HasFullControlAcl(string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(WindowsOnlyMessage);
        return HasFullControlAcl(new FileInfo(path).GetAccessControl());
    }

    /// <summary><see cref="HasFullControlAcl(string)"/> 的安全描述符形态(测试与调用方复用)。</summary>
    public static bool HasFullControlAcl(FileSystemSecurity security)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(WindowsOnlyMessage);
        if (!security.AreAccessRulesProtected)
            return false;
        var actual = new HashSet<string>(StringComparer.Ordinal);
        foreach (FileSystemAccessRule rule in security.GetAccessRules(
            includeExplicit: true, includeInherited: false, targetType: typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow
                || rule.FileSystemRights != FileSystemRights.FullControl)
                return false; // 多出的主体或非 FullControl 规则 = 不符
            actual.Add(rule.IdentityReference.Value);
        }
        return actual.SetEquals(RestrictedIdentitySet());
    }

    /// <summary>把既有文件重挂受限 ACL(SetAccessControl 替换其显式规则并禁继承);失败原样抛出,纠正语义归调用方。</summary>
    public static void ApplyFileAcl(string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(WindowsOnlyMessage);
        var security = new FileSecurity();
        ApplyFullControlAcl(security, isDirectory: false);
        new FileInfo(path).SetAccessControl(security);
    }

    // -------------------------------------------------------------- 内部

    /// <summary>受限 ACL:禁用继承,仅 SYSTEM / Administrators / 当前用户 = FullControl(与 T1/T2 旧私有实现逐字同款)。</summary>
    private static void ApplyFullControlAcl(FileSystemSecurity security, bool isDirectory)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(WindowsOnlyMessage);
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

    /// <summary>受限 ACL 的三主体 SID 集合(校验用;当前用户为 null 时与挂载侧一致地跳过)。</summary>
    private static HashSet<string> RestrictedIdentitySet()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(WindowsOnlyMessage);
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, domainSid: null).Value,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, domainSid: null).Value,
        };
        var currentUser = WindowsIdentity.GetCurrent().User?.Value;
        if (currentUser is not null)
            expected.Add(currentUser);
        return expected;
    }

    /// <summary>尽力删除文件(临时文件清理);失败不打断主异常路径(T1/T2 同款)。</summary>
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
