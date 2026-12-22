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
using Qingniao.Service.Session;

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
public class TrustIpcTests : IDisposable
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    private const string FingerprintA = "0123456789abcdef";

    private const string FingerprintB = "fedcba9876543210";

    private const string FingerprintC = "aaaaaaaaaaaaaaaa";

    /// <summary>命令族测试的信任列表临时目录;测试结束时统一删除,不向 %TEMP% 泄漏。</summary>
    private readonly List<string> _tempDirectories = new();

    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);

    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private static readonly SecurityIdentifier InteractiveSid = new(WellKnownSidType.InteractiveSid, null);

    public void Dispose()
    {
        foreach (var directory in _tempDirectories)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 删除失败不影响测试结论
            }
        }
    }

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

    // ---------------------------------------------------------------- 常驻循环容错(M3A 终审 F1)

    [Fact]
    public async Task AcceptLoop_SurvivesAnswererResolutionThrow_PipeNameStaysServable()
    {
        // 核验后的处理段(应答主体解析,经覆盖缝注入)抛未预期异常:连接被就地关闭、循环退避重建,
        // 绝不静默退出(F1)——管道名恢复常驻,后续客户端照常走完 解析 → 核验 → 嗅探挂机 → 交付。
        var pipeName = NewPipeName();
        var log = new CapturingLog();
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], log);
        var throwOnce = 1;
        server.AnswererResolutionOverride = () =>
        {
            if (Interlocked.Exchange(ref throwOnce, 0) == 1)
                throw new InvalidOperationException("应答主体解析缝首轮抛出(注入的未预期异常)。");
            return ([CurrentUserSid()], "测试注入的固定集合");
        };

        // 首个客户端撞上抛异常的一轮:连接被服务端就地关闭(客户端读到断连),异常逐轮留痕诊断
        await using var first = await HelperPipeTestClient.ConnectAsync(pipeName, Short);
        await Assert.ThrowsAnyAsync<Exception>(() => first.ReadAsync(CancellationToken.None).WaitAsync(Short));

        // 退避(500ms)后监听重建:带重试等名称恢复可连(取走/重建机制的退避级空窗,不永久)
        HelperPipeTestClient? second = null;
        var deadline = DateTime.UtcNow + Short;
        while (second is null)
        {
            try
            {
                second = await HelperPipeTestClient.ConnectAsync(pipeName, TimeSpan.FromSeconds(2));
            }
            catch (Exception) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }
        }
        Assert.NotNull(second);

        var waiting = server.WaitForClientAsync(Short, CancellationToken.None);
        await using var connection = await Within(waiting);
        Assert.Equal(CurrentUserSid(), connection.ClientUserSid);
        Assert.Equal(0, server.RejectedClientCount); // 异常路径不冒充身份核验拒绝(计数口径不变)
        Assert.Contains(log.Warnings, line => line.Contains("处理一轮连接失败", StringComparison.Ordinal));
        Assert.Contains(log.Warnings, line => line.Contains("InvalidOperationException", StringComparison.Ordinal));
        await second.DisposeAsync();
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

    // ---------------------------------------------------------------- 信任管理命令面(M3A-T7:同管道多路复用,客户端请求-响应)

    [Fact]
    public async Task TrustListCommand_ReturnsBothTables_AsConsistentSnapshot()
    {
        var pipeName = NewPipeName();
        var (list, directory) = NewTempTrustList();
        _tempDirectories.Add(directory);
        var log = new CapturingLog();
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new TrustCommandProcessor(list, coordinator: null), log);
        await using var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short);

        // 空列表:两表俱空,数组形状仍在
        var empty = await RoundTripCommandAsync(client, Command(TrustIpcServer.ListCommandType));
        Assert.Equal(TrustIpcServer.ListResultMessageType, empty.Type);
        Assert.Equal(0, empty.Body.GetProperty("trusted").GetArrayLength());
        Assert.Equal(0, empty.Body.GetProperty("denied").GetArrayLength());

        // 种入受信与拒绝后再查:条目形状逐字段(fingerprint + displayName)
        list.Trust(FingerprintA, "办公室台式机");
        list.Deny(FingerprintB);
        var populated = await RoundTripCommandAsync(client, Command(TrustIpcServer.ListCommandType));
        var trusted = populated.Body.GetProperty("trusted");
        Assert.Equal(1, trusted.GetArrayLength());
        Assert.Equal(FingerprintA, trusted[0].GetProperty("fingerprint").GetString());
        Assert.Equal("办公室台式机", trusted[0].GetProperty("displayName").GetString());
        var denied = populated.Body.GetProperty("denied");
        Assert.Equal(1, denied.GetArrayLength());
        Assert.Equal(FingerprintB, denied[0].GetProperty("fingerprint").GetString());
    }

    [Fact]
    public async Task RevokeCommand_MovesTrustedToDenied_RepliesOk_AuditsWithOperatorSid()
    {
        var pipeName = NewPipeName();
        var (list, directory) = NewTempTrustList();
        _tempDirectories.Add(directory);
        list.Trust(FingerprintA, "pc");
        var log = new CapturingLog();
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new TrustCommandProcessor(list, coordinator: null), log);
        await using var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short);

        var reply = await RoundTripCommandAsync(client, Command(TrustIpcServer.RevokeCommandType, FingerprintA));

        Assert.Equal(TrustIpcServer.OkReplyType, reply.Type);
        Assert.Equal(TrustState.Denied, new TrustList(list.FilePath).Classify(FingerprintA)); // trusted → denied,落盘
        using var self = WindowsIdentity.GetCurrent();
        Assert.Contains(log.Warnings, line => // 审计:撤销 + 操作者 SID(公开标识)
            line.Contains("撤销", StringComparison.Ordinal)
            && line.Contains(FingerprintA, StringComparison.Ordinal)
            && line.Contains(self.User!.Value, StringComparison.Ordinal));

        var again = await RoundTripCommandAsync(client, Command(TrustIpcServer.RevokeCommandType, FingerprintA));
        Assert.Equal(TrustIpcServer.OkReplyType, again.Type); // 已在拒绝表:幂等 ok(与 TrustList.Deny 同语义)
    }

    [Fact]
    public async Task RevokeCommand_UnknownFingerprint_RepliesError_NoStateChange()
    {
        var pipeName = NewPipeName();
        var (list, directory) = NewTempTrustList();
        _tempDirectories.Add(directory);
        list.Trust(FingerprintA, "pc");
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new TrustCommandProcessor(list, coordinator: null), new CapturingLog());
        await using var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short);

        var reply = await RoundTripCommandAsync(client, Command(TrustIpcServer.RevokeCommandType, FingerprintC));

        Assert.Equal(TrustIpcServer.ErrorReplyType, reply.Type);
        Assert.Contains("指纹", reply.Body.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(TrustState.Trusted, list.Classify(FingerprintA)); // 不牵连其他条目
        Assert.Equal(TrustState.Unknown, list.Classify(FingerprintC)); // 未知指纹不被撤销动作创建
    }

    [Fact]
    public async Task UndenyCommand_RemovesDenial_RepliesOk_ThenErrorsWhenNotDenied()
    {
        var pipeName = NewPipeName();
        var (list, directory) = NewTempTrustList();
        _tempDirectories.Add(directory);
        list.Deny(FingerprintA);
        var log = new CapturingLog();
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new TrustCommandProcessor(list, coordinator: null), log);
        await using var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short);

        var reply = await RoundTripCommandAsync(client, Command(TrustIpcServer.UndenyCommandType, FingerprintA));
        Assert.Equal(TrustIpcServer.OkReplyType, reply.Type);
        Assert.Equal(TrustState.Unknown, new TrustList(list.FilePath).Classify(FingerprintA)); // denied 移除 → unknown,落盘
        Assert.Contains(log.Warnings, line => // 审计:解除拉黑 + 退避窗口径(R12)+ 操作者 SID
            line.Contains("解除拉黑", StringComparison.Ordinal)
            && line.Contains("退避窗", StringComparison.Ordinal)
            && line.Contains(FingerprintA, StringComparison.Ordinal)
            && line.Contains(CurrentUserSid().Value, StringComparison.Ordinal));

        var again = await RoundTripCommandAsync(client, Command(TrustIpcServer.UndenyCommandType, FingerprintA));
        Assert.Equal(TrustIpcServer.ErrorReplyType, again.Type); // 已不在拒绝表:错误应答(与 Undeny 的 ArgumentException 同口径)
        Assert.Contains("拒绝表", again.Body.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenameCommand_UpdatesDisplayName_RepliesOk_UnknownOrBlankRepliesError()
    {
        var pipeName = NewPipeName();
        var (list, directory) = NewTempTrustList();
        _tempDirectories.Add(directory);
        list.Trust(FingerprintA, "pc");
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new TrustCommandProcessor(list, coordinator: null), new CapturingLog());
        await using var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short);

        var renamed = await RoundTripCommandAsync(client, Command(TrustIpcServer.RenameCommandType, FingerprintA, displayName: "办公室-PC"));
        Assert.Equal(TrustIpcServer.OkReplyType, renamed.Type);
        Assert.Equal("办公室-PC", Assert.Single(new TrustList(list.FilePath).Trusted).DisplayName); // 落盘

        var blank = await RoundTripCommandAsync(client, Command(TrustIpcServer.RenameCommandType, FingerprintA, displayName: "   "));
        Assert.Equal(TrustIpcServer.ErrorReplyType, blank.Type); // 空白显示名

        var unknown = await RoundTripCommandAsync(client, Command(TrustIpcServer.RenameCommandType, FingerprintC, displayName: "别的设备"));
        Assert.Equal(TrustIpcServer.ErrorReplyType, unknown.Type); // 未知指纹:改名绝不创建受信
        Assert.Equal("办公室-PC", Assert.Single(new TrustList(list.FilePath).Trusted).DisplayName);
    }

    [Fact]
    public async Task InvalidFingerprintFormat_RepliesError_OnEveryFingerprintCommand()
    {
        var pipeName = NewPipeName();
        var (list, directory) = NewTempTrustList();
        _tempDirectories.Add(directory);
        list.Trust(FingerprintA, "pc");
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new TrustCommandProcessor(list, coordinator: null), new CapturingLog());
        await using var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short);

        const string malformed = "zzzzzzzzzzzzzzzz";
        foreach (var command in new[]
                 {
                     Command(TrustIpcServer.RevokeCommandType, malformed),
                     Command(TrustIpcServer.UndenyCommandType, malformed),
                     Command(TrustIpcServer.RenameCommandType, malformed, displayName: "pc"),
                 })
        {
            var reply = await RoundTripCommandAsync(client, command);
            Assert.Equal(TrustIpcServer.ErrorReplyType, reply.Type);
            Assert.Contains("十六进制", reply.Body.GetProperty("message").GetString(), StringComparison.Ordinal);
        }

        Assert.Equal("pc", Assert.Single(list.Trusted).DisplayName); // 非法入参不改变任何状态
    }

    [Fact]
    public async Task MultipleCommands_SequentiallyOnOneConnection_EachGetsItsReply()
    {
        var pipeName = NewPipeName();
        var (list, directory) = NewTempTrustList();
        _tempDirectories.Add(directory);
        list.Trust(FingerprintA, "pc");
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new TrustCommandProcessor(list, coordinator: null), new CapturingLog());
        await using var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short);

        Assert.Equal(TrustIpcServer.ListResultMessageType,
            (await RoundTripCommandAsync(client, Command(TrustIpcServer.ListCommandType))).Type);
        Assert.Equal(TrustIpcServer.OkReplyType,
            (await RoundTripCommandAsync(client, Command(TrustIpcServer.RenameCommandType, FingerprintA, displayName: "改名后"))).Type);
        Assert.Equal(TrustIpcServer.OkReplyType,
            (await RoundTripCommandAsync(client, Command(TrustIpcServer.RevokeCommandType, FingerprintA))).Type);

        var listing = await RoundTripCommandAsync(client, Command(TrustIpcServer.ListCommandType));
        Assert.Equal(0, listing.Body.GetProperty("trusted").GetArrayLength()); // 撤销已生效
        Assert.Equal(1, listing.Body.GetProperty("denied").GetArrayLength());
    }

    [Fact]
    public async Task MalformedCommandFrames_TerminateConnection_FailClosed_ServerKeepsServing()
    {
        var pipeName = NewPipeName();
        var (list, directory) = NewTempTrustList();
        _tempDirectories.Add(directory);
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new TrustCommandProcessor(list, coordinator: null), new CapturingLog());

        // 未知命令类型:协议违例,连接终止(fail-closed)
        await using (var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short))
        {
            await client.WriteControlAsync(Command("别的命令"), CancellationToken.None);
            await Assert.ThrowsAnyAsync<Exception>(() => client.ReadAsync(CancellationToken.None).WaitAsync(Short));
        }

        // 非 JSON 行(协议层违例)同样终止
        await using (var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short))
        {
            await client.WriteRawAsync(Encoding.UTF8.GetBytes("这不是 JSON\n"), CancellationToken.None);
            await Assert.ThrowsAnyAsync<Exception>(() => client.ReadAsync(CancellationToken.None).WaitAsync(Short));
        }

        // 帧消息(信任命令连接上不允许)同样终止
        await using (var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short))
        {
            await client.WriteFrameAsync(
                new FrameHeader { FrameId = 0, CaptureTimestampTicks = 0, Flags = 0 }, new byte[] { 1, 2, 3 }, CancellationToken.None);
            await Assert.ThrowsAnyAsync<Exception>(() => client.ReadAsync(CancellationToken.None).WaitAsync(Short));
        }

        // 服务端持续服务:新客户端的命令照常应答
        await using var survivor = await HelperPipeTestClient.ConnectAsync(pipeName, Short);
        var reply = await RoundTripCommandAsync(survivor, Command(TrustIpcServer.ListCommandType));
        Assert.Equal(TrustIpcServer.ListResultMessageType, reply.Type);
        Assert.Equal(0, server.RejectedClientCount); // 终止的是协议违例,不是身份核验拒绝
    }

    [Fact]
    public async Task CommandWithoutExecutor_RepliesError_ConfigurationVisible()
    {
        var pipeName = NewPipeName();
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new CapturingLog()); // 未接线命令执行件
        await using var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short);

        var reply = await RoundTripCommandAsync(client, Command(TrustIpcServer.ListCommandType));

        Assert.Equal(TrustIpcServer.ErrorReplyType, reply.Type);
        Assert.Contains("配置", reply.Body.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandsAreServedWhileNoPromptPending_AndPromptAttachStillParks()
    {
        // 多路复用的主用例:①命令客户端连上即被服务(无询问在途);②静默挂机的托盘仍被询问取用;
        // ③命令会话与停槽托盘并存:命令照常应答,询问交付的恰是静默托盘(命令连接不入槽)。
        // 实例上限为 2(名称常驻 + 取走/重建的下限,T6 既有口径):同一时刻至多「一条命令连接 + 一条挂机连接」,
        // 因此命令客户端按序来,不并发占满名额。
        var pipeName = NewPipeName();
        var (list, directory) = NewTempTrustList();
        _tempDirectories.Add(directory);
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new TrustCommandProcessor(list, coordinator: null), new CapturingLog());

        // ① 命令客户端:连上 → 发 trust-list → 得应答;用毕即断(询问连接同款,让出名额)
        await using (var commandClient = await HelperPipeTestClient.ConnectAsync(pipeName, Short))
        {
            var first = await RoundTripCommandAsync(commandClient, Command(TrustIpcServer.ListCommandType));
            Assert.Equal(TrustIpcServer.ListResultMessageType, first.Type);
        }

        // ② 询问在途 + 静默托盘连上(不发任何首帧:询问挂机的协议形态)
        var waiting = server.WaitForClientAsync(Short, CancellationToken.None);
        await using var tray = await HelperPipeTestClient.ConnectAsync(pipeName, Short);
        await Task.Delay(450); // 首帧嗅探窗(250ms)自然流逝:托盘被当作询问挂机连接停槽(负空间等待,带上限的断言在后面)

        // ③ 命令会话与停槽托盘并存:命令客户端在托盘停槽期间照常被服务(命令连接不入槽,不挤掉托盘)
        await using var secondCommand = await HelperPipeTestClient.ConnectAsync(pipeName, Short);
        var second = await RoundTripCommandAsync(secondCommand, Command(TrustIpcServer.ListCommandType));
        Assert.Equal(TrustIpcServer.ListResultMessageType, second.Type);

        // ④ 询问取用的恰是静默托盘:询问送达 → 应答裁决(T6 语义原样)
        await using var connection = await Within(waiting);
        await connection.WriteControlAsync(
            TrustIpcServer.CreateRequestMessage(FingerprintA, "设备-01234567", 60, "7c9e6679-7425-40de-944b-e07fc1f90ae7"),
            CancellationToken.None);
        var request = Assert.IsType<HelperControlLine>(await tray.ReadAsync(CancellationToken.None).WaitAsync(Short));
        Assert.Equal(TrustIpcServer.RequestMessageType, request.Message.Type);
        await tray.WriteControlAsync(AnswerLine("7c9e6679-7425-40de-944b-e07fc1f90ae7", approved: true).Message, CancellationToken.None);
        var answer = await connection.ReadAsync(CancellationToken.None).WaitAsync(Short);
        Assert.Equal(TrustAnswerMatch.Answer, TrustIpcServer.TryMatchAnswer(answer, "7c9e6679-7425-40de-944b-e07fc1f90ae7", out var approved));
        Assert.True(approved);

        // ⑤ 命令会话在询问交付后仍然活着:请求-响应循环不受询问路径影响
        var third = await RoundTripCommandAsync(secondCommand, Command(TrustIpcServer.ListCommandType));
        Assert.Equal(TrustIpcServer.ListResultMessageType, third.Type);
        Assert.Equal(0, server.RejectedClientCount);
    }

    [Fact]
    public async Task CommandsRaceConcurrentTrustMutations_NoDeadlock_RepliesStayConsistent()
    {
        // (d):命令与协调器线程的 TrustList 并发(Classify/Trust/Deny 模拟)——无死锁、每份 trust-list-result 两表互斥
        var pipeName = NewPipeName();
        var (list, directory) = NewTempTrustList();
        _tempDirectories.Add(directory);
        list.Trust(FingerprintA, "pc");
        list.Deny(FingerprintB);
        await using var server = new TrustIpcServer(pipeName, [CurrentUserSid()], new TrustCommandProcessor(list, coordinator: null), new CapturingLog());
        await using var client = await HelperPipeTestClient.ConnectAsync(pipeName, Short);

        using var stop = new CancellationTokenSource(Short);
        var churn = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                list.Trust(FingerprintC, "churn"); // 与协调器同型的并发变更(Classify 走同一把锁)
                list.Deny(FingerprintC);
                _ = list.Classify(FingerprintA);
                _ = list.Classify(FingerprintC);
            }
        });

        var snapshots = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var reply = await RoundTripCommandAsync(client, Command(TrustIpcServer.ListCommandType)).WaitAsync(Short);
                Assert.Equal(TrustIpcServer.ListResultMessageType, reply.Type);
                var trusted = reply.Body.GetProperty("trusted").EnumerateArray().Select(entry => entry.GetProperty("fingerprint").GetString()).ToArray();
                var denied = reply.Body.GetProperty("denied").EnumerateArray().Select(entry => entry.GetProperty("fingerprint").GetString()).ToArray();
                Assert.Empty(trusted.Intersect(denied)); // 快照一致:无「半次迁移」的撕裂视图
                Assert.All(trusted.Concat(denied), fingerprint => Assert.Matches("^[0-9a-f]{16}$", fingerprint!));
                snapshots++;
            }
        }
        finally
        {
            await churn.WaitAsync(Short); // 并发变更任务干净收尾(无死锁的另一半)
        }

        Assert.True(snapshots > 0, "并发窗口内至少应完成一次命令往返。");
    }

    private static (TrustList List, string Directory) NewTempTrustList()
    {
        var directory = Directory.CreateTempSubdirectory("qingniao-trustcmd-test-").FullName;
        return (new TrustList(Path.Combine(directory, "trust-list.json")), directory);
    }

    private static HelperControlMessage Command(string type, string? fingerprint = null, string? displayName = null)
    {
        var fields = new Dictionary<string, object?>();
        if (fingerprint is not null)
            fields["fingerprint"] = fingerprint;
        if (displayName is not null)
            fields["displayName"] = displayName;
        return new HelperControlMessage { Type = type, Body = JsonSerializer.SerializeToElement(fields) };
    }

    private static async Task<HelperControlMessage> RoundTripCommandAsync(HelperPipeTestClient client, HelperControlMessage command)
    {
        await client.WriteControlAsync(command, CancellationToken.None);
        var line = Assert.IsType<HelperControlLine>(await client.ReadAsync(CancellationToken.None).WaitAsync(Short));
        return line.Message;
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
