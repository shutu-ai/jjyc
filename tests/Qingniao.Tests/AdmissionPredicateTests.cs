using System.Net;
using System.Runtime.Versioning;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;
using Qingniao.Core.Transport;
using static Qingniao.Tests.NoiseTestSupport;

namespace Qingniao.Tests;

/// <summary>
/// 握手层准入谓词重载(M2-T7 裁定 Option A,信任决策前移支持):响应方握手的信任判定可由
/// <c>Func&lt;string, bool&gt;</c> 准入谓词承担,而非仅构造期冻结的指纹列表——被控端据此让「已验签但尚未信任」
/// 的发起方完成握手并进入信任询问(TOFU),而 Denied 仍在握手期 fail-closed。
/// 钉死:谓词放行 → 会话确立且报告发起方真实指纹;谓词拒绝 → 与列表成员判定完全同式
/// (<see cref="IdentityRejectedException"/> 携带被拒指纹、连接关闭);谓词为真<b>不放宽验签</b>
/// (签名无效仍 <see cref="NoiseProtocolException"/>,且谓词根本不被咨询);谓词异常不留可用连接。
/// 既有列表重载的行为由 T3/T4 既有测试原样覆盖,此处不重复。
/// </summary>
[SupportedOSPlatform("windows")]
public class AdmissionPredicateTests
{
    // ---------------------------------------------------------------- T3:NoiseHandshake.ResponderAsync 谓词重载

    [Fact]
    public async Task ResponderPredicate_True_AdmitsUnlistedFingerprint_AndSessionReportsIt()
    {
        var (initiatorTransport, responderTransport) = CreatePipePair();
        var initiatorIdentity = NewIdentity();
        var responderIdentity = NewIdentity();
        var consulted = new List<string>();
        try
        {
            var initiatorTask = NoiseHandshake.InitiatorAsync(
                initiatorTransport, initiatorIdentity, responderIdentity.Fingerprint, CancellationToken.None);
            var responderTask = NoiseHandshake.ResponderAsync(
                responderTransport, responderIdentity,
                fingerprint => { consulted.Add(fingerprint); return true; },
                CancellationToken.None);

            await using var responderSession = await Within(responderTask);
            Assert.Equal(initiatorIdentity.Fingerprint, responderSession.RemoteFingerprint);
            Assert.Equal([initiatorIdentity.Fingerprint], consulted); // 谓词拿到的是已验签、已归一化的小写指纹

            await using var initiatorSession = await Within(initiatorTask);
            Assert.Equal(responderIdentity.Fingerprint, initiatorSession.RemoteFingerprint);
        }
        finally
        {
            initiatorTransport.Dispose();
            responderTransport.Dispose();
        }
    }

    [Fact]
    public async Task ResponderPredicate_False_RejectsExactlyLikeListMembership()
    {
        var (initiatorTransport, responderTransport) = CreatePipePair();
        var initiatorIdentity = NewIdentity();
        var responderIdentity = NewIdentity();
        try
        {
            var initiatorTask = NoiseHandshake.InitiatorAsync(
                initiatorTransport, initiatorIdentity, responderIdentity.Fingerprint, CancellationToken.None);
            var responderTask = NoiseHandshake.ResponderAsync(
                responderTransport, responderIdentity, _ => false, CancellationToken.None);

            var rejected = await Within(Assert.ThrowsAsync<IdentityRejectedException>(() => responderTask));
            Assert.Equal(initiatorIdentity.Fingerprint, rejected.Fingerprint);
            Assert.Contains(initiatorIdentity.Fingerprint, rejected.Message, StringComparison.Ordinal); // 日志可见是哪台设备被拒

            var initiatorSession = await Within(initiatorTask);
            Assert.Equal(0, await Within(initiatorTransport.ReadAsync(new byte[1], 0, 1, CancellationToken.None))); // 对端已关闭连接
            await AssertDisposedAsync(responderTransport); // 响应方传输已被握手层关闭
            await initiatorSession.DisposeAsync();
        }
        finally
        {
            initiatorTransport.Dispose();
            responderTransport.Dispose();
        }
    }

    [Fact]
    public async Task ResponderPredicate_True_DoesNotBypassSignatureVerification()
    {
        var (initiatorTransport, responderTransport) = CreatePipePair();
        var honest = NewIdentity();
        var rogue = NewIdentity();
        var thirdParty = NewIdentity();
        var consulted = false;
        try
        {
            // 流氓发起方:Noise 状态机、X25519、签名者全部真实,仅第 3 条消息的身份绑定签名区为随机字节
            var rogueTask = NoiseHandshake.RunAsync(
                initiatorTransport, isInitiator: true, rogue.X25519StaticPrivate,
                RogueBinding(rogue, honest, thirdParty.Ed25519PublicKey, "initiator-signature-garbage"),
                CancellationToken.None);
            // 诚实响应方:准入谓词「放行一切」——必须仍然因验签失败而拒绝
            var honestTask = NoiseHandshake.ResponderAsync(
                responderTransport, honest, _ => { consulted = true; return true; }, CancellationToken.None);

            var failure = await Within(Assert.ThrowsAsync<NoiseProtocolException>(() => honestTask));
            Assert.Null(failure.InnerException); // 纯验签失败:既非 AEAD 失败,也非 EOF
            Assert.False(consulted);             // 验签先于准入判定:签名无效时谓词根本不被咨询

            await using var rogueSession = await Within(rogueTask); // 流氓自认为握手完成,实则对端已拒绝并关闭
            Assert.Equal(0, await Within(initiatorTransport.ReadAsync(new byte[1], 0, 1, CancellationToken.None)));
            await AssertDisposedAsync(responderTransport);
        }
        finally
        {
            initiatorTransport.Dispose();
            responderTransport.Dispose();
        }
    }

    [Fact]
    public void ResponderPredicate_Null_ThrowsBeforeAnyIo()
    {
        var identity = NewIdentity();
        var (transport, peer) = CreatePipePair();
        try
        {
            // 公共入口非 async:入参异常在任何 I/O 之前同步抛出(以 Action 包装,避免返回 Task 被当作异步异常)
            void Respond() =>
                _ = NoiseHandshake.ResponderAsync(transport, identity, (Func<string, bool>)null!, CancellationToken.None);

            Assert.Throws<ArgumentNullException>(Respond);
            Assert.Equal(0, transport.Written.Length); // 未产生任何网络 I/O
        }
        finally
        {
            transport.Dispose();
            peer.Dispose();
        }
    }

    // ---------------------------------------------------------------- T4:QuicSessionServer 谓词构造重载

    [Fact]
    public async Task QuicServerPredicate_AdmitsUnlistedFingerprint_ProducesUsableSession()
    {
        var clientIdentity = NewIdentity();
        var serverIdentity = NewIdentity();
        var admitted = new List<string>();
        await using var server = new QuicSessionServer(
            new IPEndPoint(IPAddress.Loopback, 0), serverIdentity,
            fingerprint => { admitted.Add(fingerprint); return true; });
        var endPoint = await Within(server.WaitForListenAsync());

        var serverAccept = Within(server.AcceptAsync(CancellationToken.None));
        await using var client = await Within(QuicSessionClient.ConnectAsync(
            endPoint, clientIdentity, serverIdentity.Fingerprint, CancellationToken.None));
        await using var accepted = await serverAccept;

        Assert.Equal(clientIdentity.Fingerprint, accepted.Crypto.RemoteFingerprint);
        Assert.Equal([clientIdentity.Fingerprint], admitted);
        Assert.Equal(serverIdentity.Fingerprint, client.Crypto.RemoteFingerprint);

        // 会话确实可用:控制消息逐字段往返
        var body = System.Text.Json.JsonSerializer.SerializeToElement(new { ok = true });
        await accepted.SendControlAsync(new ControlMessage { Type = "predicate.admit", Body = body }, CancellationToken.None);
        var echoed = await Within(client.ReceiveControlAsync(CancellationToken.None));
        Assert.Equal("predicate.admit", echoed.Type);
        Assert.True(System.Text.Json.JsonElement.DeepEquals(echoed.Body, body));
    }

    [Fact]
    public async Task QuicServerPredicate_False_RejectsBothSidesWithIdentityRejected()
    {
        var clientIdentity = NewIdentity();
        var serverIdentity = NewIdentity();
        await using var server = new QuicSessionServer(
            new IPEndPoint(IPAddress.Loopback, 0), serverIdentity, _ => false);
        var endPoint = await Within(server.WaitForListenAsync());

        var serverAccept = Within(server.AcceptAsync(CancellationToken.None));
        var clientConnect = Within(QuicSessionClient.ConnectAsync(
            endPoint, clientIdentity, serverIdentity.Fingerprint, CancellationToken.None));

        var clientException = await Assert.ThrowsAsync<IdentityRejectedException>(() => clientConnect);
        var serverException = await Assert.ThrowsAsync<IdentityRejectedException>(() => serverAccept);
        Assert.Equal(clientIdentity.Fingerprint, serverException.Fingerprint); // 服务端拒的是发起方
        Assert.Equal(serverIdentity.Fingerprint, clientException.Fingerprint);  // 客户端知道是哪个对端拒绝了自己
    }

    [Fact]
    public async Task QuicServerPredicate_Throws_HandshakeFailsClosed_NoSessionRemains()
    {
        var clientIdentity = NewIdentity();
        var serverIdentity = NewIdentity();
        await using var server = new QuicSessionServer(
            new IPEndPoint(IPAddress.Loopback, 0), serverIdentity,
            _ => throw new InvalidOperationException("信任列表不可读(测试)"));
        var endPoint = await Within(server.WaitForListenAsync());

        var serverAccept = Within(server.AcceptAsync(CancellationToken.None));
        var clientConnect = Within(QuicSessionClient.ConnectAsync(
            endPoint, clientIdentity, serverIdentity.Fingerprint, CancellationToken.None));

        // 谓词异常原样上抛给接受方(调用方须按 fail-closed 处置);对端只看到连接关闭
        await Assert.ThrowsAsync<InvalidOperationException>(() => serverAccept);
        await Assert.ThrowsAnyAsync<Exception>(() => clientConnect);
    }

    [Fact]
    public void QuicServerPredicate_Null_ThrowsAtConstruction()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new QuicSessionServer(new IPEndPoint(IPAddress.Loopback, 0), NewIdentity(), (Func<string, bool>)null!));
    }
}
