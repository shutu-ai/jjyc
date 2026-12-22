using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;
using Qingniao.Service.Ipc;

namespace Qingniao.Tests;

/// <summary>
/// 信任询问管道(服务 ↔ 托盘,M3A-T6)服务端测试,全部在真实本机命名管道上进行(客户端为同进程内的
/// <see cref="HelperPipeTestClient"/>;测试进程即 dev 形态下的「本机交互登录用户」)。
/// <list type="bullet">
/// <item><b>管道名与 DACL</b>:<c>qingniao-tray-control</c> 固定;DACL = SYSTEM + Administrators + Interactive,禁继承。</item>
/// <item><b>应答主体核验</b>(无 PID 钉扎,托盘是任意用户进程):连接时核验客户端进程令牌用户 SID ∈ 允许集合;
///   同机其他用户与 SYSTEM(不代答,审批修订)一律拒绝并计数,管道继续监听;首条消息后的模拟复核由复用的
///   <see cref="HelperConnection"/> 既有逻辑承担(TrustBrokerTests 的真实往返路径走到)。</item>
/// <item><b>应答主体解析</b>:WTS 活动会话用户(服务形态)→ 当前进程用户(dev 形态回落)→ SYSTEM 上空集合(无人可应答)。</item>
/// <item><b>协议形状</b>:trust-request / trust-answer JSON 行,v / requestId / approved 字段与迟到应答的分类。</item>
/// </list>
/// 所有等待带上限;管道流一律显式释放。
/// </summary>
[SupportedOSPlatform("windows")]
public class TrustIpcTests
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);

    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private static readonly SecurityIdentifier InteractiveSid = new(WellKnownSidType.InteractiveSid, null);

    private static string NewPipeName() => $"{TrustIpcServer.PipeName}-test-{Guid.NewGuid():N}";

    private static async Task<T> Within<T>(Task<T> task) => await task.WaitAsync(Short);

    private static SecurityIdentifier CurrentUserSid()
    {
        using var self = WindowsIdentity.GetCurrent();
        return self.User!;
    }

    // ---------------------------------------------------------------- 命名与 DACL

    [Fact]
    public void PipeName_IsFixedConstant()
    {
        Assert.Equal("qingniao-tray-control", TrustIpcServer.PipeName);
    }

    [Fact]
    public async Task Dacl_OnRealPipe_GrantsFullControlToSystemAdministratorsInteractive_WithoutInheritance()
    {
        // 应答主体核验集合与 DACL 解耦:DACL 恒为 SYSTEM + Administrators + Interactive(内核第一道闸,任意交互用户可打开),
        // 谁能「应答」由连接时的进程令牌用户 SID 核验决定(这里给一个不含本进程用户的核验集合以证明解耦)
        var stranger = new SecurityIdentifier("S-1-5-21-1000000001-1000000002-1000000003-1337");
        await using var server = new TrustIpcServer(NewPipeName(), [stranger], new CapturingLog());

        var handle = server.ListeningHandleForTests;
        Assert.NotNull(handle); // 无等待在途:监听实例仍在服务端
        var descriptor = PipeSecurityReader.ReadDescriptor(handle);

        Assert.Equal(ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected, // 禁继承:无 AutoInherited
            descriptor.ControlFlags & (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected | ControlFlags.DiscretionaryAclAutoInherited));
        var aces = descriptor.DiscretionaryAcl!.Cast<KnownAce>().ToList();
        Assert.Equal(3, aces.Count);
        Assert.All(aces, ace =>
        {
            Assert.Equal(AceType.AccessAllowed, ace.AceType); // 只有允许项,没有拒绝项
            Assert.Equal((int)PipeAccessRights.FullControl, ace.AccessMask);
        });
        Assert.Equal(new[] { SystemSid, AdministratorsSid, InteractiveSid }.Order(), aces.Select(ace => ace.SecurityIdentifier).Order());
    }

    // ---------------------------------------------------------------- 应答主体解析(审批修订:合法授权主体 = 本机交互登录用户)

    [Fact]
    public void ResolveAllowedAnswererSids_WithActiveSessionToken_AuthorizesSessionUser()
    {
        using var token = DuplicateCurrentTokenForIdentityRead();
        var api = new FakeHelperProcessApi { WtsError = 0, TokenToReturn = token };
        using var self = WindowsIdentity.GetCurrent();

        var answerers = TrustIpcServer.ResolveAllowedAnswererSids(api, SystemSid, new CapturingLog()); // 进程用户给 SYSTEM:证明走的是 WTS 令牌而非回落

        var answer = Assert.Single(answerers);
        Assert.Equal(self.User, answer);
    }

    [Fact]
    public void ResolveAllowedAnswererSids_WtsUnavailable_DevForm_FallsBackToProcessUser()
    {
        var api = new FakeHelperProcessApi { WtsError = 1008 }; // WTSQueryUserToken 不可用(dev 控制台形态,无 SE_TCB 特权)
        var processUser = CurrentUserSid();

        var answerers = TrustIpcServer.ResolveAllowedAnswererSids(api, processUser, new CapturingLog());

        Assert.Equal([processUser], answerers);
    }

    [Fact]
    public void ResolveAllowedAnswererSids_WtsUnavailable_OnSystem_AuthorizesNobody()
    {
        // 服务形态但无交互登录用户(登录界面):SYSTEM 不代答(审批修订)——空集合,任何客户端都被拒,询问一律失败关闭
        var api = new FakeHelperProcessApi { WtsError = 1367 }; // ERROR_NO_SUCH_LOGON_SESSION

        var answerers = TrustIpcServer.ResolveAllowedAnswererSids(api, SystemSid, new CapturingLog());

        Assert.Empty(answerers);
    }

    // ---------------------------------------------------------------- 连接时身份核验(无 PID 钉扎)

    [Fact]
    public async Task WaitForClient_AcceptsAllowedInteractiveUser_AndExposesIdentity()
    {
        var pipeName = NewPipeName();
        using var self = WindowsIdentity.GetCurrent();
        await using var server = new TrustIpcServer(pipeName, [self.User!], new CapturingLog());

        var waiting = server.WaitForClientAsync(Short, CancellationToken.None);
        await using var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short);
        await using var connection = await Within(waiting);

        Assert.Equal(self.User, connection.ClientUserSid);
        Assert.Equal(0, server.RejectedClientCount);
    }

    [Fact]
    public async Task WaitForClient_ForeignSidClient_IsRejectedCounted_ServerKeepsServing()
    {
        // 测试内构造「非允许 SID」:核验集合只含一个构造出来的陌生用户 SID(无管理员旁路,提权与否都不影响结论)
        var stranger = new SecurityIdentifier("S-1-5-21-1000000001-1000000002-1000000003-1337");
        var log = new CapturingLog();
        var pipeName = NewPipeName();
        await using var server = new TrustIpcServer(pipeName, [stranger], log);
        using var self = WindowsIdentity.GetCurrent();

        var waiting = server.WaitForClientAsync(TimeSpan.FromSeconds(1.2), CancellationToken.None);
        await using (var impostor = await HelperPipeTestClient.ConnectAsync(pipeName, Short))
        {
            try
            {
                await impostor.WriteControlAsync(AnswerLine("whatever", approved: true).Message, CancellationToken.None);
            }
            catch (IOException)
            {
                // 服务端可能在写入落地前就已关闭连接:同样属于「被拒」
            }

            // 被拒后连接被服务端关闭:读侧只剩 EOF / 管道已断
            await Assert.ThrowsAnyAsync<Exception>(() => impostor.ReadAsync(CancellationToken.None));
        }

        await Assert.ThrowsAsync<TimeoutException>(() => waiting);
        Assert.Equal(1, server.RejectedClientCount);
        Assert.Contains(log.Warnings, line => line.Contains(self.User!.Value, StringComparison.Ordinal)); // 被拒 SID 落日志(审计可追溯)

        // 管道重新进入监听:后续冒名者同样被拒、计数继续增长(服务端持续服答)
        var second = server.WaitForClientAsync(TimeSpan.FromSeconds(1.2), CancellationToken.None);
        await using (var impostor2 = await HelperPipeTestClient.ConnectAsync(pipeName, Short))
        {
            try
            {
                await impostor2.WriteControlAsync(AnswerLine("whatever", approved: false).Message, CancellationToken.None);
            }
            catch (IOException)
            {
            }

            await Assert.ThrowsAnyAsync<Exception>(() => impostor2.ReadAsync(CancellationToken.None));
        }

        await Assert.ThrowsAsync<TimeoutException>(() => second);
        Assert.Equal(2, server.RejectedClientCount);
    }

    [Fact]
    public async Task Dispose_WhileWaiting_CancelsWait_AndIsIdempotent()
    {
        var server = new TrustIpcServer(NewPipeName(), [CurrentUserSid()], new CapturingLog());
        var waiting = server.WaitForClientAsync(Short, CancellationToken.None);

        await server.DisposeAsync();
        await server.DisposeAsync(); // 幂等

        // 在途等待随监听实例的释放而结束:表现为取消或「已释放」(取决于释放落在等待的哪一步),不得是超时
        var ended = await Assert.ThrowsAnyAsync<Exception>(() => waiting);
        Assert.True(ended is OperationCanceledException or ObjectDisposedException, ended.ToString());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => server.WaitForClientAsync(Short, CancellationToken.None));
    }

    // ---------------------------------------------------------------- 协议形状

    [Fact]
    public void CreateRequestMessage_MatchesBriefPinnedShape()
    {
        var message = TrustIpcServer.CreateRequestMessage(
            fingerprint: "0123456789abcdef",
            proposedName: "设备-01234567",
            timeoutSeconds: 60,
            requestId: "7c9e6679-7425-40de-944b-e07fc1f90ae7");

        Assert.Equal(TrustIpcServer.RequestMessageType, message.Type);
        Assert.Equal(1, message.Body.GetProperty("v").GetInt32());
        Assert.Equal("7c9e6679-7425-40de-944b-e07fc1f90ae7", message.Body.GetProperty("requestId").GetString());
        Assert.Equal("0123456789abcdef", message.Body.GetProperty("fingerprint").GetString());
        Assert.Equal("设备-01234567", message.Body.GetProperty("proposedName").GetString());
        Assert.Equal(60, message.Body.GetProperty("timeoutSeconds").GetInt32());

        // 线上再解析一轮:JSON 行信封逐字段可还原(与 HelperPipeCodec 行协议互通)
        var reparsed = HelperControlMessage.Parse(message.ToUtf8());
        Assert.Equal(TrustIpcServer.RequestMessageType, reparsed.Type);
        Assert.Equal(1, reparsed.Body.GetProperty("v").GetInt32());
        Assert.Equal("0123456789abcdef", reparsed.Body.GetProperty("fingerprint").GetString());
    }

    [Fact]
    public void TryMatchAnswer_ClassifiesAnswerWrongRequestIdAndInvalid()
    {
        const string requestId = "7c9e6679-7425-40de-944b-e07fc1f90ae7";

        // 形状吻合且 requestId 相同:按应答采纳(true / false 都可达)
        Assert.Equal(TrustAnswerMatch.Answer, TrustIpcServer.TryMatchAnswer(AnswerLine(requestId, approved: true), requestId, out var approvedTrue));
        Assert.True(approvedTrue);
        Assert.Equal(TrustAnswerMatch.Answer, TrustIpcServer.TryMatchAnswer(AnswerLine(requestId, approved: false), requestId, out var approvedFalse));
        Assert.False(approvedFalse);

        // requestId 不符(迟到 / 串线的应答):不属于本询问——忽略、继续等,不按协议违例处理
        Assert.Equal(TrustAnswerMatch.WrongRequestId, TrustIpcServer.TryMatchAnswer(AnswerLine("迟到的应答", approved: true), requestId, out _));

        // 形状非法:错误类型、缺 v、v 不为 1、approved 不是布尔、视频帧——一律协议违例(连接不可信)
        Assert.Equal(TrustAnswerMatch.Invalid, TrustIpcServer.TryMatchAnswer(
            new HelperControlLine(new HelperControlMessage { Type = "别的消息", Body = JsonSerializer.SerializeToElement(new { v = 1, requestId, approved = true }) }), requestId, out _));
        Assert.Equal(TrustAnswerMatch.Invalid, TrustIpcServer.TryMatchAnswer(
            new HelperControlLine(new HelperControlMessage { Type = TrustIpcServer.AnswerMessageType, Body = JsonSerializer.SerializeToElement(new { requestId, approved = true }) }), requestId, out _));
        Assert.Equal(TrustAnswerMatch.Invalid, TrustIpcServer.TryMatchAnswer(
            new HelperControlLine(new HelperControlMessage { Type = TrustIpcServer.AnswerMessageType, Body = JsonSerializer.SerializeToElement(new { v = 2, requestId, approved = true }) }), requestId, out _));
        Assert.Equal(TrustAnswerMatch.Invalid, TrustIpcServer.TryMatchAnswer(
            new HelperControlLine(new HelperControlMessage { Type = TrustIpcServer.AnswerMessageType, Body = JsonSerializer.SerializeToElement(new { v = 1, requestId, approved = "true" }) }), requestId, out _));
        Assert.Equal(TrustAnswerMatch.Invalid, TrustIpcServer.TryMatchAnswer(
            new HelperControlLine(new HelperControlMessage { Type = TrustIpcServer.AnswerMessageType, Body = JsonSerializer.SerializeToElement(new { v = 1, approved = true }) }), requestId, out _));
        Assert.Equal(TrustAnswerMatch.Invalid, TrustIpcServer.TryMatchAnswer(
            new HelperVideoFrame(new FrameHeader { FrameId = 0, CaptureTimestampTicks = 0, Flags = 0 }, [1, 2, 3]), requestId, out _));
    }

    private static HelperControlLine AnswerLine(string requestId, bool approved) => new(new HelperControlMessage
    {
        Type = TrustIpcServer.AnswerMessageType,
        Body = JsonSerializer.SerializeToElement(new { v = 1, requestId, approved }),
    });

    /// <summary>复制当前进程令牌(TOKEN_QUERY | TOKEN_DUPLICATE):<see cref="WindowsIdentity"/> 的句柄构造须可复制(尖刺实证)。</summary>
    private static SafeAccessTokenHandle DuplicateCurrentTokenForIdentityRead()
    {
        using var self = WindowsIdentity.GetCurrent();
        if (!DuplicateTokenEx(self.AccessToken, TokenQuery | TokenDuplicate, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out var primary))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateTokenEx 失败。");
        return primary;
    }

    private const uint TokenQuery = 0x0008;

    private const uint TokenDuplicate = 0x0002;

    private const int SecurityImpersonation = 2;

    private const int TokenPrimary = 1;

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        SafeAccessTokenHandle existingToken,
        uint desiredAccess,
        IntPtr tokenAttributes,
        int impersonationLevel,
        int tokenType,
        out SafeAccessTokenHandle primaryToken);
}
