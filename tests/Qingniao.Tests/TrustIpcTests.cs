using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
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
/// <item><b>应答主体核验</b>(无 PID 钉扎,托盘是任意用户进程):常驻接受循环(名称常驻,提示间隙不留空窗)
///   在连接时核验客户端进程令牌用户 SID ∈ 允许集合;同机其他用户与 SYSTEM(不代答,审批修订)一律拒绝并计数;
///   首条消息后的模拟复核由复用的 <see cref="HelperConnection"/> 既有逻辑承担(本文件含匿名 SQOS 的复核失败用例)。</item>
/// <item><b>应答主体解析</b>(每询问 / 每连接即时解析,不随构造冻结):WTS 活动会话用户(服务形态)→ 当前进程用户
///   (dev 形态回落,须为交互登录令牌)→ 空集合(SYSTEM 上无活动会话,或非交互令牌:无人可应答)。</item>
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
        // DACL 由 TrustIpcServer.CreatePipeDacl 单源给出(构造与常驻循环重建共用);在真实管道句柄上直读内核描述符断言。
        // 名称常驻后监听实例随时在循环手里,不再从服务端实例取句柄,而是以同一份描述符自建管道(等价断言)。
        await using var pipe = HelperPipeSecurity.CreateListeningPipe(NewPipeName(), TrustIpcServer.CreatePipeDacl());

        var descriptor = PipeSecurityReader.ReadDescriptor(pipe.SafePipeHandle);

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

        var answerers = TrustIpcServer.ResolveAllowedAnswererSids(api, SystemSid, processTokenIsInteractive: false, out var source);

        var answer = Assert.Single(answerers);
        Assert.Equal(self.User, answer);
        Assert.Contains("活动控制台会话用户", source); // 进程用户给 SYSTEM + 非交互:证明走的是 WTS 令牌而非回落
    }

    [Fact]
    public void ResolveAllowedAnswererSids_WtsUnavailable_DevForm_FallsBackToProcessUser()
    {
        var api = new FakeHelperProcessApi { WtsError = 1008 }; // WTSQueryUserToken 不可用(dev 控制台形态,无 SE_TCB 特权)
        var processUser = CurrentUserSid();

        var answerers = TrustIpcServer.ResolveAllowedAnswererSids(api, processUser, processTokenIsInteractive: true, out var source);

        Assert.Equal([processUser], answerers);
        Assert.Contains("当前进程用户", source);
    }

    [Fact]
    public void ResolveAllowedAnswererSids_WtsUnavailable_OnSystem_AuthorizesNobody()
    {
        // 服务形态但无交互登录用户(登录界面):SYSTEM 不代答(审批修订)——空集合,任何客户端都被拒,询问一律失败关闭
        var api = new FakeHelperProcessApi { WtsError = 1367 }; // ERROR_NO_SUCH_LOGON_SESSION

        var answerers = TrustIpcServer.ResolveAllowedAnswererSids(api, SystemSid, processTokenIsInteractive: false, out _);

        Assert.Empty(answerers);
    }

    [Fact]
    public void ResolveAllowedAnswererSids_NonInteractiveProcessToken_AuthorizesNobody()
    {
        // WTS 不可用且当前进程令牌非交互登录(如跑在服务会话里的普通用户):非「本机交互登录用户」,无人可应答
        var api = new FakeHelperProcessApi { WtsError = 1008 };
        var processUser = CurrentUserSid();

        var answerers = TrustIpcServer.ResolveAllowedAnswererSids(api, processUser, processTokenIsInteractive: false, out var source);

        Assert.Empty(answerers);
        Assert.Contains("非交互登录", source);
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

        // 在途等待随释放而结束:表现为取消或「已释放」(取决于释放落在等待的哪一步),不得是超时
        var ended = await Assert.ThrowsAnyAsync<Exception>(() => waiting);
        Assert.True(ended is OperationCanceledException or ObjectDisposedException, ended.ToString());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => server.WaitForClientAsync(Short, CancellationToken.None));
    }

    [Fact]
    public async Task ResidentListener_NameStaysRegistered_AfterClientsComeAndGo()
    {
        // 名称常驻:客户端连上并被取用、用毕断开后,管道名仍在注册——下一个客户端无须等服务端「重建监听」即可连上
        var pipeName = NewPipeName();
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new CapturingLog());

        var waiting = server.WaitForClientAsync(Short, CancellationToken.None);
        await using (var first = await HelperPipeTestClient.ConnectAsync(pipeName, Short))
        {
            await using var connection = await Within(waiting);
        } // 第一轮询问结束:服务端断开连接(用毕即断)

        var second = server.WaitForClientAsync(Short, CancellationToken.None);
        await using var secondClient = await HelperPipeTestClient.ConnectAsync(pipeName, Short);
        await using var secondConnection = await Within(second);
        Assert.Equal(0, server.RejectedClientCount);
    }

    [Fact]
    public async Task ImpersonationRecheckFailure_TerminatesConnection_FailClosed()
    {
        // 双闸之二:连接时进程令牌核验对匿名 SQOS 无感(同用户进程令牌),首条消息后的模拟复核必须拒绝该连接,
        // 且复核失败先于消息交付(fail-closed,M2-H 先例在信任管道上同样生效)
        var pipeName = NewPipeName();
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new CapturingLog());

        var waiting = server.WaitForClientAsync(Short, CancellationToken.None);
        // TokenImpersonationLevel.Anonymous = 匿名 SQOS(服务端无法借该连接模拟出客户端身份;None = 未指定 = 默认可模拟)
        using var anonymous = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        await anonymous.ConnectAsync((int)Short.TotalMilliseconds);
        await using var connection = await Within(waiting); // 连接时核验通过:匿名 SQOS 不改变进程令牌用户

        var line = Encoding.UTF8.GetBytes("""{"type":"trust-answer","v":1,"requestId":"x","approved":true}""" + "\n");
        await anonymous.WriteAsync(line, CancellationToken.None);

        await Assert.ThrowsAsync<HelperIdentityException>(() => connection.ReadAsync(CancellationToken.None));
        Assert.Equal(0, server.RejectedClientCount); // 复核失败属连接终止,不计入连接时核验的拒绝数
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
