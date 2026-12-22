using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Qingniao.Service.Ipc;

/// <summary>管道客户端的身份(连接时核验所得,M2-T7):进程 Id、进程令牌的用户 SID、是否管理员。</summary>
public readonly record struct HelperClientIdentity(int ProcessId, SecurityIdentifier UserSid, bool IsAdministrator);

/// <summary>
/// 服务 ↔ 会话助手管道的安全基座(M2-T7,硬约束 M2-H)。
/// <para><b>管道 ACL</b>:安全描述符仅允许 SYSTEM、Administrators 与服务账户 FullControl,DACL 禁继承
/// (<c>SetAccessRuleProtection(true, false)</c>:不继承父容器、不保留继承项)。服务账户默认 = 服务进程自身的用户 SID
/// (dev 控制台形态即当前用户;服务形态为服务账户),调用方可显式给出允许集合。内核在客户端打开管道时即按此 DACL 把关。</para>
/// <para><b>连接时身份核验</b>(「命名管道模拟或等价核验」的等价做法,连接即刻可做且不依赖客户端配合):
/// <c>GetNamedPipeClientProcessId</c> 取客户端进程 → 必须等于被拉起的助手进程 → <c>OpenProcess</c> +
/// <c>OpenProcessToken</c> 读其进程令牌的用户 SID → 须在允许集合内,或客户端令牌带管理员组。
/// 只信 DACL 不够:同一允许身份下的任何本地进程都能连上,进程 PID 钉死才把「连上来的就是助手进程」坐实。</para>
/// <para><b>实证依据</b>(2026-12-19 尖刺):所需 API 在 net10.0 零包引用下全部 in-box;禁继承 DACL 下同用户客户端可连,
/// 不含当前用户时非提权客户端得到 <c>UnauthorizedAccessException</c>;<c>RunAsClient</c> 在读到任何数据之前抛
/// <see cref="IOException"/>,故模拟复核只能放在首条消息之后(见 <see cref="HelperConnection"/>)。</para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class HelperPipeSecurity
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private const uint TokenQuery = 0x0008;

    private const uint TokenDuplicate = 0x0002;

    /// <summary>助手→服务方向(视频帧)的管道缓冲建议值。</summary>
    private const int InBufferBytes = 256 * 1024;

    /// <summary>服务→助手方向(控制行)的管道缓冲建议值。</summary>
    private const int OutBufferBytes = 64 * 1024;

    /// <summary>默认允许的客户端主体:SYSTEM、Administrators、服务进程自身的用户 SID(去重保序)。</summary>
    internal static IReadOnlyList<SecurityIdentifier> DefaultAllowedClientSids()
    {
        using var self = WindowsIdentity.GetCurrent();
        return [.. Distinct(
        [
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            self.User!,
        ])];
    }

    /// <summary>构造管道安全描述符:每个允许主体一条 FullControl 允许项,无拒绝项,DACL 禁继承。</summary>
    internal static PipeSecurity BuildPipeSecurity(IReadOnlyCollection<SecurityIdentifier> allowedSids)
    {
        ArgumentNullException.ThrowIfNull(allowedSids);
        if (allowedSids.Count == 0)
            throw new ArgumentException("管道允许的客户端主体不能为空。", nameof(allowedSids));

        var security = new PipeSecurity();
        foreach (var sid in Distinct(allowedSids))
            security.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        return security;
    }

    /// <summary>
    /// 创建首个(也是唯一的)管道服务端实例并开始监听:句柄不可继承(助手子进程不得持有服务端的管道句柄),
    /// 最多 1 个服务端实例(管道名已被占用即失败——冒名者无法抢先建出同名管道)。
    /// </summary>
    internal static NamedPipeServerStream CreateListeningPipe(string pipeName, IReadOnlyCollection<SecurityIdentifier> allowedSids) =>
        CreateListeningPipe(pipeName, BuildPipeSecurity(allowedSids));

    /// <summary>以显式安全描述符创建首个(也是唯一的)管道服务端实例并开始监听
    /// (信任管道 M3A-T6:DACL 主体与连接时核验的应答主体解耦,描述符单独给定)。</summary>
    internal static NamedPipeServerStream CreateListeningPipe(string pipeName, PipeSecurity pipeSecurity, int maxServerInstances = 1) =>
        NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: InBufferBytes,
            outBufferSize: OutBufferBytes,
            pipeSecurity: pipeSecurity);

    /// <summary>客户端是否属于允许主体:用户 SID 在允许集合内,或其令牌带管理员组。</summary>
    internal static bool IsClientAllowed(HelperClientIdentity client, IReadOnlyCollection<SecurityIdentifier> allowedSids) =>
        client.IsAdministrator || allowedSids.Contains(client.UserSid);

    /// <summary>
    /// 连接即刻核验客户端身份:进程 PID 须等于 <paramref name="expectedProcessId"/>,其进程令牌用户须属于允许主体。
    /// 不通过时返回 false 并给出可记入日志的拒绝原因(仅含 PID / SID 这类公开标识)。
    /// </summary>
    internal static bool TryVerifyClient(
        SafePipeHandle pipe,
        int expectedProcessId,
        IReadOnlyCollection<SecurityIdentifier> allowedSids,
        out HelperClientIdentity identity,
        out string rejection)
    {
        identity = default;
        rejection = string.Empty;
        if (!GetNamedPipeClientProcessId(pipe, out var clientProcessId))
        {
            rejection = $"管道客户端进程查询失败(Win32={Marshal.GetLastWin32Error()}),拒绝连接。";
            return false;
        }

        if (clientProcessId != (uint)expectedProcessId)
        {
            rejection = $"管道客户端进程 {clientProcessId} 不是被拉起的助手进程 {expectedProcessId},拒绝连接。";
            return false;
        }

        try
        {
            identity = QueryProcessIdentity(clientProcessId);
        }
        catch (Win32Exception exception)
        {
            rejection = $"管道客户端进程 {clientProcessId} 的身份查询失败:{exception.Message} 拒绝连接。";
            return false;
        }

        if (!IsClientAllowed(identity, allowedSids))
        {
            rejection = $"管道客户端进程 {clientProcessId} 的用户 {identity.UserSid.Value} 不在管道允许主体内,拒绝连接。";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 连接即刻核验信任管道客户端身份(M3A-T6,<b>无 PID 钉扎</b>——托盘是任意用户进程,不同于被钉死 PID 的会话助手):
    /// 读客户端进程令牌的用户 SID,须属于 <paramref name="allowedAnswererSids"/>(本机交互登录用户)。不通过时返回 false
    /// 并给出可记入日志的拒绝原因(仅含 PID / SID 这类公开标识)。
    /// <para>注意:会话助手侧 <see cref="IsClientAllowed"/> 的管理员旁路在此<b>不适用</b>——审批修订钉死合法授权主体 =
    /// 本机交互登录用户:同机其他用户会话的提权进程(SID 不同)同样拒绝,SYSTEM 不代答审批。</para>
    /// </summary>
    internal static bool TryVerifyTrustClient(
        SafePipeHandle pipe,
        IReadOnlyCollection<SecurityIdentifier> allowedAnswererSids,
        out HelperClientIdentity identity,
        out string rejection)
    {
        identity = default;
        rejection = string.Empty;
        if (!GetNamedPipeClientProcessId(pipe, out var clientProcessId))
        {
            rejection = $"管道客户端进程查询失败(Win32={Marshal.GetLastWin32Error()}),拒绝连接。";
            return false;
        }

        try
        {
            identity = QueryProcessIdentity(clientProcessId);
        }
        catch (Win32Exception exception)
        {
            rejection = $"管道客户端进程 {clientProcessId} 的身份查询失败:{exception.Message} 拒绝连接。";
            return false;
        }

        if (!allowedAnswererSids.Contains(identity.UserSid))
        {
            rejection = $"管道客户端进程 {clientProcessId} 的用户 {identity.UserSid.Value} 不是本机交互登录用户(允许应答主体之外),拒绝连接。";
            return false;
        }

        return true;
    }

    private static HelperClientIdentity QueryProcessIdentity(uint processId)
    {
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenProcess 失败。");

        // WindowsIdentity 的句柄构造需要 TOKEN_DUPLICATE;仅 TOKEN_QUERY 时会以「拒绝访问」失败(尖刺实证)
        if (!OpenProcessToken(process, TokenQuery | TokenDuplicate, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenProcessToken 失败。");

        using (token)
        using (var user = new WindowsIdentity(token.DangerousGetHandle()))
        {
            return new HelperClientIdentity(
                (int)processId,
                user.User!,
                new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator));
        }
    }

    private static IEnumerable<SecurityIdentifier> Distinct(IEnumerable<SecurityIdentifier> sids) =>
        sids.DistinctBy(sid => sid.Value);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint desiredAccess, out SafeAccessTokenHandle token);
}
