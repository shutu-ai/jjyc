using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;
using Qingniao.Service.Ipc;
using static Qingniao.Tests.NoiseTestSupport;

namespace Qingniao.Tests;

/// <summary>
/// 服务 ↔ 会话助手命名管道服务端(M2-T7,<c>ServiceIpcServer</c>)的端到端测试,全部在真实本机命名管道上进行
/// (真实的内核管道缓冲、连接与断开语义;客户端为同进程内的 <see cref="HelperPipeTestClient"/>)。
/// <list type="bullet">
/// <item><b>M2-H 管道 ACL</b>:真实管道句柄上的 DACL 禁继承,只给 SYSTEM / Administrators / 服务账户 FullControl;
/// 不含当前用户时非提权客户端被内核拒绝连接。</item>
/// <item><b>连接时身份核验</b>:客户端进程 PID 须等于被拉起的助手进程,其进程令牌用户须在允许集合内;
/// 冒名者被拒(连接关闭、计数、Warn),管道继续监听等真助手。</item>
/// <item><b>消息往返</b>:HelperReady → SessionStart → 多帧(1KB / 70KB / 200KB)按序字节完整 → InputBatch;
/// 服务结束会话时客户端先收到 SessionEnded 再见 EOF;客户端断开时服务端读得干净 EOF。</item>
/// </list>
/// 所有等待带上限;管道流一律显式释放。
/// </summary>
[SupportedOSPlatform("windows")]
public class ServiceIpcTests
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);

    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private static string NewPipeName() => ServiceIpcServer.CreatePipeName(Guid.NewGuid().ToString("N")[..16]);

    private static async Task<T> Within<T>(Task<T> task) => await task.WaitAsync(Short);

    private static async Task Within(Task task) => await task.WaitAsync(Short);

    private static byte[] Payload(int size, byte seed) =>
        Enumerable.Range(0, size).Select(index => (byte)(index * 11 + seed)).ToArray();

    // ---------------------------------------------------------------- 命名与允许集合

    [Fact]
    public void PipeName_IsPrefixPlusSessionId()
    {
        Assert.Equal("qingniao-helper-0f1e2d3c4b5a6978", ServiceIpcServer.CreatePipeName("0f1e2d3c4b5a6978"));
        Assert.StartsWith(ServiceIpcServer.PipeNamePrefix, NewPipeName());
    }

    [Fact]
    public async Task DefaultAllowedSids_AreSystemAdministratorsAndServiceAccount()
    {
        await using var server = new ServiceIpcServer(NewPipeName(), new RecordingLog());
        using var self = WindowsIdentity.GetCurrent();

        Assert.Equal([SystemSid, AdministratorsSid, self.User!], server.AllowedClientSids); // 服务账户 = 服务进程自身身份
    }

    // ---------------------------------------------------------------- M2-H:管道 ACL

    [Fact]
    public async Task Dacl_OnRealPipe_IsProtectedAndGrantsFullControlOnlyToAllowedPrincipals()
    {
        using var self = WindowsIdentity.GetCurrent();
        var allowed = new[] { SystemSid, AdministratorsSid, self.User! };
        await using var pipe = HelperPipeSecurity.CreateListeningPipe(NewPipeName(), allowed);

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
        Assert.Equal(allowed.Order(), aces.Select(ace => ace.SecurityIdentifier).Order());
    }

    [Fact]
    public async Task Dacl_WithoutCurrentUser_RejectsNonAdminClientConnection()
    {
        using var self = WindowsIdentity.GetCurrent();
        var elevated = new WindowsPrincipal(self).IsInRole(WindowsBuiltInRole.Administrator);
        await using var server = new ServiceIpcServer(NewPipeName(), [SystemSid, AdministratorsSid], new RecordingLog());

        if (elevated)
        {
            // 提权管理员令牌属于 Administrators:DACL 已允许,能连上属于预期
            await using var client = await HelperPipeTestClient.ConnectAsync(server.PipeName, Short);
            Assert.True(client is not null);
            return;
        }

        // 非提权:当前用户不在 DACL 内,内核在 CreateFile 阶段即拒绝(ACL 真实生效,而非仅是描述符文本)
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => HelperPipeTestClient.ConnectRawAsync(server.PipeName, TimeSpan.FromSeconds(3)));
        Assert.True(exception is UnauthorizedAccessException or IOException or TimeoutException, exception.ToString());
    }

    // ---------------------------------------------------------------- 连接时身份核验

    [Fact]
    public async Task WaitForConnection_VerifiesClientProcessIdAndUser()
    {
        await using var server = new ServiceIpcServer(NewPipeName(), new RecordingLog());
        using var self = WindowsIdentity.GetCurrent();

        var waiting = server.WaitForConnectionAsync(Environment.ProcessId, Short, CancellationToken.None);
        await using var client = await HelperPipeTestClient.ConnectAsync(server.PipeName, Short);
        await using var connection = await Within(waiting);

        Assert.Equal(Environment.ProcessId, connection.ClientProcessId);
        Assert.Equal(self.User, connection.ClientUserSid);
        Assert.Equal(0, server.RejectedConnectionCount);
    }

    [Fact]
    public async Task Impostor_WrongProcessId_IsRejected_ServerKeepsListeningForRealHelper()
    {
        var log = new RecordingLog();
        await using var server = new ServiceIpcServer(NewPipeName(), log);
        var expectedHelperPid = Environment.ProcessId + 1; // 不是本测试进程:冒名者
        var waiting = server.WaitForConnectionAsync(expectedHelperPid, TimeSpan.FromSeconds(1.5), CancellationToken.None);

        await using (var impostor = await HelperPipeTestClient.ConnectAsync(server.PipeName, Short))
        {
            try
            {
                await impostor.WriteControlAsync(HelperReadyMessage.ToMessage(), CancellationToken.None);
            }
            catch (IOException)
            {
                // 服务端可能在写入落地前就已关闭连接:同样属于「被拒」
            }

            // 被拒后连接被服务端关闭:读侧只剩 EOF / 管道已断
            await Assert.ThrowsAnyAsync<Exception>(() => impostor.ReadAsync(CancellationToken.None));
        }

        await Assert.ThrowsAsync<TimeoutException>(() => waiting); // 冒名者不满足期望,等待最终超时
        Assert.Equal(1, server.RejectedConnectionCount);
        Assert.Contains(log.Warnings, line => line.Contains(expectedHelperPid.ToString(), StringComparison.Ordinal));

        // 管道重新进入监听:身份吻合的「真助手」随后仍能连上
        var second = server.WaitForConnectionAsync(Environment.ProcessId, Short, CancellationToken.None);
        await using var real = await HelperPipeTestClient.ConnectAsync(server.PipeName, Short);
        await using var connection = await Within(second);
        Assert.Equal(Environment.ProcessId, connection.ClientProcessId);
    }

    [Fact]
    public async Task WaitForConnection_Timeout_ThrowsTimeoutException_AndServerStaysUsable()
    {
        await using var server = new ServiceIpcServer(NewPipeName(), new RecordingLog());

        await Assert.ThrowsAsync<TimeoutException>(
            () => server.WaitForConnectionAsync(Environment.ProcessId, TimeSpan.FromMilliseconds(300), CancellationToken.None));

        var waiting = server.WaitForConnectionAsync(Environment.ProcessId, Short, CancellationToken.None);
        await using var client = await HelperPipeTestClient.ConnectAsync(server.PipeName, Short);
        await using var connection = await Within(waiting); // 超时之后管道仍然可用
        Assert.Equal(Environment.ProcessId, connection.ClientProcessId);
    }

    // ---------------------------------------------------------------- 消息往返

    [Fact]
    public async Task RoundTrip_ReadyStartFramesInOrderInputBatch()
    {
        await using var server = new ServiceIpcServer(NewPipeName(), new RecordingLog());
        var waiting = server.WaitForConnectionAsync(Environment.ProcessId, Short, CancellationToken.None);
        await using var client = await HelperPipeTestClient.ConnectAsync(server.PipeName, Short);
        await using var service = await Within(waiting);

        // 助手 → 服务:HelperReady
        await client.WriteControlAsync(HelperReadyMessage.ToMessage(), CancellationToken.None);
        var ready = Assert.IsType<HelperControlLine>(await Within(service.ReadAsync(CancellationToken.None)));
        Assert.True(HelperReadyMessage.Is(ready.Message));

        // 服务 → 助手:SessionStart
        var start = new HelperSessionStart("0f1e2d3c4b5a6978", Width: 0, Height: 0, Fps: 30, BitrateKbps: 8000);
        await service.WriteControlAsync(start.ToMessage(), CancellationToken.None);
        var receivedStart = Assert.IsType<HelperControlLine>(await Within(client.ReadAsync(CancellationToken.None)));
        Assert.Equal(start, HelperSessionStart.FromMessage(receivedStart.Message));

        // 助手 → 服务:三帧按序上行(FrameBatch 保序,字节完整)
        var frames = new[]
        {
            new FrameHeader { FrameId = 0, CaptureTimestampTicks = 1000, Flags = FrameHeader.FlagKeyFrame },
            new FrameHeader { FrameId = 1, CaptureTimestampTicks = 1033, Flags = 0 },
            new FrameHeader { FrameId = 2, CaptureTimestampTicks = 1066, Flags = 0 },
        };
        var payloads = new[] { Payload(1024, seed: 1), Payload(70 * 1024, seed: 2), Payload(200 * 1024, seed: 3) };
        var sending = Task.WhenAll(frames.Select((header, index) => client.WriteFrameAsync(header, payloads[index], CancellationToken.None)));
        for (var index = 0; index < frames.Length; index++)
        {
            var frame = Assert.IsType<HelperVideoFrame>(await Within(service.ReadAsync(CancellationToken.None)));
            Assert.Equal(frames[index], frame.Header); // FrameId 递增 = 顺序保持
            Assert.Equal(payloads[index], frame.H264Nals);
        }

        await Within(sending);

        // 服务 → 助手:InputBatch(查看端输入信封透传)
        var batch = HelperControlMessage.FromInputEnvelope("""{"seq":7,"events":[{"k":"key"}]}"""u8.ToArray());
        await service.WriteControlAsync(batch, CancellationToken.None);
        var receivedBatch = Assert.IsType<HelperControlLine>(await Within(client.ReadAsync(CancellationToken.None)));
        Assert.Equal(HelperMessageTypes.InputBatch, receivedBatch.Message.Type);
        Assert.Equal("""{"seq":7,"events":[{"k":"key"}]}""", receivedBatch.Message.Body.GetRawText());
    }

    // ---------------------------------------------------------------- 会话结束

    /// <summary>
    /// 服务结束会话的关停次序(协议约定,源自一次实测失败):服务端先关管道句柄会丢弃管道缓冲里客户端尚未读走的数据
    /// (DisconnectNamedPipe / CloseHandle 语义),助手就只见 EOF 不见 SessionEnded。因此必须
    /// 「写出 SessionEnded → 等助手关闭其端(服务端读得 EOF)→ 再关管道」,助手才保证先看到 SessionEnded 再看到 EOF。
    /// </summary>
    [Fact]
    public async Task SessionEnd_ClientSeesSessionEndedThenEof_WhenServiceWaitsForClientClose()
    {
        await using var server = new ServiceIpcServer(NewPipeName(), new RecordingLog());
        var waiting = server.WaitForConnectionAsync(Environment.ProcessId, Short, CancellationToken.None);
        var client = await HelperPipeTestClient.ConnectAsync(server.PipeName, Short);
        await using var service = await Within(waiting);

        await service.WriteControlAsync(new HelperSessionEnded("viewerDisconnected").ToMessage(), CancellationToken.None);

        var ended = Assert.IsType<HelperControlLine>(await Within(client.ReadAsync(CancellationToken.None)));
        Assert.Equal(new HelperSessionEnded("viewerDisconnected"), HelperSessionEnded.FromMessage(ended.Message));
        await client.DisposeAsync(); // 助手收到 SessionEnded 后关闭其端
        await Assert.ThrowsAsync<EndOfStreamException>(() => service.ReadAsync(CancellationToken.None)); // 服务端读到 EOF,此刻才关管道
        await service.DisposeAsync();
    }

    [Fact]
    public async Task ClientDisconnects_ServiceReadGetsCleanEof()
    {
        await using var server = new ServiceIpcServer(NewPipeName(), new RecordingLog());
        var waiting = server.WaitForConnectionAsync(Environment.ProcessId, Short, CancellationToken.None);
        var client = await HelperPipeTestClient.ConnectAsync(server.PipeName, Short);
        await using var service = await Within(waiting);

        await client.DisposeAsync(); // 助手进程退出 / 关闭管道

        await Assert.ThrowsAsync<EndOfStreamException>(() => service.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Dispose_WhileWaiting_CancelsWait_AndIsIdempotent()
    {
        var server = new ServiceIpcServer(NewPipeName(), new RecordingLog());
        var waiting = server.WaitForConnectionAsync(Environment.ProcessId, Short, CancellationToken.None);

        await server.DisposeAsync();
        await server.DisposeAsync(); // 幂等

        // 在途等待随监听实例的释放而结束:表现为取消或「已释放」(取决于释放落在等待的哪一步),不得是超时
        var ended = await Assert.ThrowsAnyAsync<Exception>(() => waiting);
        Assert.True(ended is OperationCanceledException or ObjectDisposedException, ended.ToString());
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => server.WaitForConnectionAsync(Environment.ProcessId, Short, CancellationToken.None));
    }
}
