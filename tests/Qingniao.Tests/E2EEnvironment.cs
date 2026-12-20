// 端到端(M2-T10)的环境装配:临时目录里的服务配置 / 信任列表 / 双方身份 / yggdrasil 副本与空闲端口。本文件不起任何进程,
// 因此可被非 Live 单元测试直接调用(yggdrasil 目录传 null 即可);Live 用例由 E2ELiveTests 驱动。
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Qingniao.Core;
using Qingniao.Core.Identity;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

/// <summary>取一个当前空闲的端口(绑定后立刻释放;只在装配测试环境时用,取与不取之间有极小的竞争窗口)。</summary>
internal static class FreePort
{
    /// <summary>TCP 空闲端口(admin socket 一类)。</summary>
    public static int Tcp()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>UDP 空闲端口(QUIC 会话端口一类);按与服务相同的 [::] 双栈套接字取号。</summary>
    public static int Udp()
    {
        using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
        return (socket.LocalEndPoint as IPEndPoint ?? throw new InvalidOperationException("UDP 套接字没有本地端点。")).Port;
    }
}

/// <summary>
/// 端到端环境:被控端服务进程的全部状态(配置、身份、信任列表、yggdrasil 副本)都落在一个临时目录里,运行结束整个删除——
/// 不触碰 %ProgramData%\Qingniao 与仓库的 tools\ 目录;端口全部现取空闲号,与本机可能已在运行的服务互不相扰。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class E2EEnvironment : IDisposable
{
    public const string ServiceExeName = "Qingniao.Service.exe";

    public const string HelperExeName = "Qingniao.SessionHelper.exe";

    public const string YggdrasilExeName = "yggdrasil.exe";

    public const string WintunDllName = "wintun.dll";

    public const string ViewerDisplayName = "e2e-viewer";

    private const int DeleteAttempts = 5;

    private E2EEnvironment(string rootDirectory)
    {
        RootDirectory = rootDirectory;
        var baseDirectory = AppContext.BaseDirectory;
        ServiceExePath = Path.Combine(baseDirectory, ServiceExeName);
        ExpectedHelperPath = Path.Combine(baseDirectory, HelperExeName); // 服务默认的助手路径 = 服务程序同目录(T7 打包引用)
        ConfigPath = Path.Combine(rootDirectory, "service-config.json");
        TrustListPath = Path.Combine(rootDirectory, "trust-list.json");
        ServiceIdentityDirectory = Path.Combine(rootDirectory, "service-identity");
        ViewerIdentityDirectory = Path.Combine(rootDirectory, "viewer-identity");
    }

    /// <summary>临时根目录。</summary>
    public string RootDirectory { get; }

    /// <summary>被测服务程序(测试输出目录里的那一份)。</summary>
    public string ServiceExePath { get; }

    /// <summary>服务默认的助手程序路径:服务 exe 同目录(不传 --helper 时应观察到它)。</summary>
    public string ExpectedHelperPath { get; }

    public string ConfigPath { get; }

    public string TrustListPath { get; }

    /// <summary>被控端服务的身份目录(yggdrasil 身份与应用身份都在这里,与生产同布局)。</summary>
    public string ServiceIdentityDirectory { get; }

    /// <summary>查看端(本测试)的身份目录。</summary>
    public string ViewerIdentityDirectory { get; }

    /// <summary>yggdrasil 副本的路径(跨次运行稳定的目录里;未复制时为 null)。</summary>
    public string? YggdrasilExePath { get; private set; }

    public int MeshPort { get; } = FreePort.Tcp();

    public int AdminPort { get; } = FreePort.Tcp();

    public int SessionPort { get; } = FreePort.Udp();

    /// <summary>查看端的节点身份(指纹已预置进被控端的信任列表)。</summary>
    public NodeIdentity ViewerIdentity { get; private set; } = null!;

    /// <summary>查看端指纹(小写 16 位十六进制)。</summary>
    public string ViewerFingerprint => ViewerIdentity.Fingerprint;

    /// <summary>会话端点:被控端在给定地址上的会话端口(本机回环用服务的 overlay 地址)。</summary>
    public IPEndPoint SessionEndPoint(IPAddress address) => new(address, SessionPort);

    /// <summary>
    /// 创建环境:取空闲端口 → 写配置 → 建查看端身份 → 用生产的 <see cref="TrustList"/> 把查看端指纹预置为受信
    /// (避开控制台询问)→(可选)把 yggdrasil 复制进临时目录。
    /// </summary>
    /// <param name="yggdrasilDirectory">
    /// 含 <c>yggdrasil.exe</c> 与 <c>wintun.dll</c> 的目录;非 null 时复制到一个稳定的目录并在配置里指向副本
    /// (见 <see cref="CopyYggdrasilToStableDirectory"/>)。
    /// </param>
    public static E2EEnvironment Create(string? yggdrasilDirectory)
    {
        var environment = new E2EEnvironment(Directory.CreateTempSubdirectory("qingniao-e2e-").FullName);
        try
        {
            if (yggdrasilDirectory is not null)
            {
                environment.YggdrasilExePath = CopyYggdrasilToStableDirectory(yggdrasilDirectory);
            }

            ConfigStore.Save(
                new MeshConfig
                {
                    MeshPort = environment.MeshPort,
                    AdminPort = environment.AdminPort,
                    SessionPort = environment.SessionPort,
                    YggdrasilExePath = environment.YggdrasilExePath ?? Path.Combine("tools", "yggdrasil", YggdrasilExeName),
                    VpnCidrs = [],
                    StunServers = [],
                    IdentityDir = environment.ServiceIdentityDirectory,
                    // 默认 TUN 模式(与生产一致):查看端连的是服务的 overlay 地址,只有 TUN 接口存在时它才可路由;
                    // 回环降级模式改用 headless(免 TUN 免管理员),查看端连 [::1]
                    YggdrasilHeadless = E2EPrerequisites.LoopbackModeRequested,
                    MulticastEnabled = false, // 单机回环:不与局域网上的其它 yggdrasil 对等
                },
                environment.ConfigPath);
            environment.ViewerIdentity = new IdentityStore(environment.ViewerIdentityDirectory).GetOrCreate();
            new TrustList(environment.TrustListPath).Trust(environment.ViewerIdentity.Fingerprint, ViewerDisplayName);
            return environment;
        }
        catch
        {
            environment.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 把 yggdrasil 复制到一个跨次运行稳定的目录(<c>%TEMP%\qingniao-e2e-yggdrasil-&lt;exe 字节数&gt;-&lt;修改时间&gt;</c>),
    /// 而不是每次运行的临时目录:服务的 yggdrasil 配置文件写在 exe 同目录——副本让它不落在仓库的 <c>tools\</c> 里;
    /// 路径稳定,Windows 防火墙对这个新程序(yggdrasil 的 mesh 监听)至多提示一次。文件已在且长度一致就不重复复制。
    /// </summary>
    private static string CopyYggdrasilToStableDirectory(string sourceDirectory)
    {
        var sourceExe = new FileInfo(Path.Combine(sourceDirectory, YggdrasilExeName));
        var sourceWintun = new FileInfo(Path.Combine(sourceDirectory, WintunDllName));
        if (!sourceExe.Exists || !sourceWintun.Exists)
        {
            throw new FileNotFoundException($"目录 {sourceDirectory} 须同时含 {YggdrasilExeName} 与 {WintunDllName}(TUN 模式需要 wintun)。");
        }

        var targetDirectory = Path.Combine(
            Path.GetTempPath(),
            $"qingniao-e2e-yggdrasil-{sourceExe.Length}-{sourceExe.LastWriteTimeUtc.Ticks}");
        Directory.CreateDirectory(targetDirectory);
        CopyIfDifferent(sourceExe, Path.Combine(targetDirectory, YggdrasilExeName));
        CopyIfDifferent(sourceWintun, Path.Combine(targetDirectory, WintunDllName));
        return Path.Combine(targetDirectory, YggdrasilExeName);
    }

    private static void CopyIfDifferent(FileInfo source, string target)
    {
        if (File.Exists(target) && new FileInfo(target).Length == source.Length)
        {
            return; // 已有同一份(按字节数认):不重复复制
        }

        File.Copy(source.FullName, target, overwrite: true);
    }

    /// <summary>删除临时目录(进程刚退出时文件可能仍被占用,短暂重试;仍失败则留给系统清理,不影响测试结论)。</summary>
    public void Dispose()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(RootDirectory, recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt >= DeleteAttempts)
                {
                    return;
                }

                Thread.Sleep(100);
            }
        }
    }
}

/// <summary>Live 端到端的前置条件探查(供跳过条件与环境装配用;全部只读,不启动任何进程)。</summary>
[SupportedOSPlatform("windows")]
internal static class E2EPrerequisites
{
    /// <summary>可用环境变量改指 yggdrasil 所在目录(含 yggdrasil.exe 与 wintun.dll);未设则在仓库的 tools\yggdrasil 下找。</summary>
    public const string YggdrasilDirectoryVariable = "QNG_E2E_YGGDRASIL_DIR";

    /// <summary>
    /// 降级开关(非简报口径的备选):置为非空且非 "0" 时,端到端用例改用 headless 的 yggdrasil(免 TUN、免管理员)并连本机回环
    /// <c>[::1]</c>,而不是服务的 overlay 地址。留给「overlay 地址路由不通」时的验收备选;默认不设 = 连 overlay 地址。
    /// </summary>
    public const string LoopbackModeVariable = "QNG_E2E_LOOPBACK";

    private const string SolutionFileName = "Qingniao.sln";

    /// <summary>自测试输出目录向上找到仓库根(含 Qingniao.sln);找不到返回 null。</summary>
    public static string? FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, SolutionFileName)))
            {
                return directory.FullName;
            }
        }

        return null;
    }

    /// <summary>定位 yggdrasil 目录:先看环境变量,再看仓库的 tools\yggdrasil;须同时有 yggdrasil.exe 与 wintun.dll。</summary>
    public static string? LocateYggdrasilDirectory()
    {
        var candidates = new List<string?>();
        var fromEnvironment = Environment.GetEnvironmentVariable(YggdrasilDirectoryVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            candidates.Add(fromEnvironment);
        }

        if (FindRepositoryRoot() is { } repositoryRoot)
        {
            candidates.Add(Path.Combine(repositoryRoot, "tools", "yggdrasil"));
        }

        return candidates.FirstOrDefault(directory => directory is not null
            && File.Exists(Path.Combine(directory, E2EEnvironment.YggdrasilExeName))
            && File.Exists(Path.Combine(directory, E2EEnvironment.WintunDllName)));
    }

    /// <summary>是否请求了回环降级模式(见 <see cref="LoopbackModeVariable"/>)。</summary>
    public static bool LoopbackModeRequested =>
        Environment.GetEnvironmentVariable(LoopbackModeVariable) is { Length: > 0 } value && value.Trim() != "0";

    /// <summary>当前进程是否以管理员身份运行。</summary>
    public static bool IsAdministrator()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    /// <summary>
    /// Live 端到端此刻不能运行的原因;null = 可以运行。只读探查:管理员(TUN 模式装 wintun 虚拟网卡)、交互式桌面会话、
    /// yggdrasil 二进制、测试输出目录里的服务与助手程序。
    /// </summary>
    public static string? UnavailableReason()
    {
        if (!IsAdministrator() && !LoopbackModeRequested)
        {
            return
                "需要管理员权限:yggdrasil TUN 模式要安装 wintun 虚拟网卡(AGENTS.md:Live 用例需管理员,请以管理员身份运行终端后重试;" +
                $"或设环境变量 {LoopbackModeVariable}=1 改走免管理员的回环降级模式)";
        }

        if (!Environment.UserInteractive)
        {
            return "需要交互式桌面会话(助手在交互会话内采集与注入)";
        }

        var yggdrasil = LocateYggdrasilDirectory();
        if (yggdrasil is null)
        {
            return $"未找到 yggdrasil 二进制(tools/yggdrasil 下的 yggdrasil.exe 与 wintun.dll;自备方法见 README,或用环境变量 {YggdrasilDirectoryVariable} 改指)";
        }

        var serviceExe = Path.Combine(AppContext.BaseDirectory, E2EEnvironment.ServiceExeName);
        if (!File.Exists(serviceExe))
        {
            return $"测试输出目录缺少 {E2EEnvironment.ServiceExeName}({serviceExe})";
        }

        var helperExe = Path.Combine(AppContext.BaseDirectory, E2EEnvironment.HelperExeName);
        if (!File.Exists(helperExe))
        {
            return $"测试输出目录缺少 {E2EEnvironment.HelperExeName}({helperExe})";
        }

        return null;
    }
}

/// <summary>
/// Live 端到端用例:前置条件不满足时以可见原因跳过而不是失败(与 <c>HardwareEncoderFact</c> 同一做法)。
/// 构造期的探查只读、不启动任何进程。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class LiveE2EFactAttribute : FactAttribute
{
    public LiveE2EFactAttribute()
    {
        try
        {
            if (E2EPrerequisites.UnavailableReason() is { } reason)
            {
                Skip = reason;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Skip = "探查 Live 端到端前置条件失败:" + exception.Message;
        }
    }
}
