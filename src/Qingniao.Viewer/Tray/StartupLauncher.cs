using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Qingniao.Viewer.Tray;

/// <summary>
/// 开机自启(M3A-T10,brief Produces 逐字):HKCU <c>Software\Microsoft\Windows\CurrentVersion\Run</c> 下
/// 值名 <c>jjyc</c> → 当前 exe 路径 + <c>--tray</c>。<see cref="Enable"/> / <see cref="Disable"/> / <see cref="IsEnabled"/>
/// 皆为幂等;删值不存在不算错(DeleteValue throwOnMissingValue: false)。
/// <para><b>作用域</b>:HKCU 即当前登录用户——托盘是 per-user 资源,服务(SCM)自启归 T13 的 sc 配置,两者互不相干。
/// <b>调用时机</b>:本类只提供 API(安装器 T14 / 信任管理界面 T12 接线),托盘不自作主张在首次运行时启用。</para>
/// <para>值形态:<c>"C:\...\Qingniao.Viewer.exe" --tray</c>(带引号路径 + 托盘开关;路径含空格也安全)。</para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class StartupLauncher
{
    /// <summary>Run 键路径(HKCU 下)。</summary>
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>生产值名(brief 契约:jjyc)。</summary>
    public const string ValueName = "jjyc";

    /// <summary>自启命令的托盘开关。</summary>
    public const string TrayArgument = "--tray";

    /// <summary>当前 exe 是否已登记自启(值存在且非空)。</summary>
    public static bool IsEnabled() => IsEnabled(ValueName);

    /// <summary>登记自启:值 = 当前进程 exe 路径 + <see cref="TrayArgument"/>(覆盖既有值)。</summary>
    /// <exception cref="InvalidOperationException">取不到当前进程的 exe 路径(极端宿主形态)。</exception>
    public static void Enable() => Enable(Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前进程的 exe 路径,不能登记自启。"));

    /// <summary>登记自启:值 = 指定 exe 路径 + <see cref="TrayArgument"/>(覆盖既有值)。</summary>
    public static void Enable(string exePath) => Enable(ValueName, exePath);

    /// <summary>取消自启:删除值;值不存在同样收场(幂等)。</summary>
    public static void Disable() => Disable(ValueName);

    /// <summary>自启命令形态:带引号 exe 路径 + <c>--tray</c>(路径含空格也安全)。</summary>
    public static string BuildCommand(string exePath) => $"\"{exePath}\" {TrayArgument}";

    // ------------------------------------------------------------ 显式值名缝(测试用真实 Run 键 + 专用值名,不碰生产条目)

    internal static bool IsEnabled(string valueName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(valueName);
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(valueName) is string command && command.Length > 0;
    }

    internal static void Enable(string valueName, string exePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(valueName);
        ArgumentException.ThrowIfNullOrWhiteSpace(exePath);
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        key.SetValue(valueName, BuildCommand(exePath));
    }

    internal static void Disable(string valueName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(valueName);
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }

    /// <summary>读当前登记的命令(测试断言用);未登记返回 null。</summary>
    internal static string? ReadCommand(string valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(valueName) as string;
    }
}
