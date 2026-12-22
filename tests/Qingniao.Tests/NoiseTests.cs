using System.Buffers.Binary;
using System.Security.Cryptography;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;
using static Qingniao.Tests.NoiseTestSupport;

namespace Qingniao.Tests;

/// <summary>
/// Noise_XX 会话加密单元测试(M2-T3 Step 1),方法名前缀 (a)–(i) 对应简报条目。
/// 规范向量取自 Noise 官方 wiki「Test vectors」页链接的 cacophony 与 noise-c 向量库(来源 URL、上游提交与
/// 文件 SHA-256 见 <c>TestAssets/noise-vectors-xx.json</c> 的 <c>_source</c>),逐字节比对握手消息、
/// handshake hash 与 split 后传输;握手类用例经自写测试用匿名管道双工流跑真实协议栈。
/// 断言只比较密文 / 公有的向量字节,失败输出不含任何密钥材料。
/// </summary>
public class NoiseTests
{
    private const string ProtocolName = "Noise_XX_25519_ChaChaPoly_SHA256";

    // ---------------------------------------------------------------- (a) 规范向量

    public static IEnumerable<object[]> SpecVectors() =>
        LoadSpecVectors().Select(vector => new object[] { vector });

    // (a) 规范向量全组:发起方/响应方每条握手消息与向量 ciphertext 逐字节一致,读端还原 payload;
    //     握手完成时双方 transcript hash = 向量 handshake_hash;split 后 3 条传输消息经 StreamCrypto
    //     (原始密钥缝)逐字节一致——同时钉死 split 密钥方向(c1 = 发起方→响应方)与 nonce 编码。
    [Theory]
    [MemberData(nameof(SpecVectors))]
    public void A_SpecVectors_XX25519ChaChaPolySHA256_HandshakeAndPostSplitTransportByteExact(SpecVector vector)
    {
        Assert.Equal(ProtocolName, vector.ProtocolName);

        using var initiator = new NoiseXxHandshake(isInitiator: true, vector.InitStatic, vector.InitEphemeral, vector.InitPrologue);
        using var responder = new NoiseXxHandshake(isInitiator: false, vector.RespStatic, vector.RespEphemeral, vector.RespPrologue);
        StreamCrypto initiatorSend = null!, initiatorReceive = null!, responderSend = null!, responderReceive = null!;

        for (var index = 0; index < vector.Messages.Count; index++)
        {
            var message = vector.Messages[index];
            var fromInitiator = index % 2 == 0; // 消息交替,发起方先行
            var writer = fromInitiator ? initiator : responder;
            var reader = fromInitiator ? responder : initiator;

            if (index >= HandshakeMessageCount)
            {
                // split 后传输消息(第 4..6 条):同一流密钥上 nonce 依次 0、1…,与向量密文逐字节一致
                var framed = fromInitiator ? initiatorSend.Protect(message.Payload) : responderSend.Protect(message.Payload);
                Assert.Equal(sizeof(uint) + message.Payload.Length + 16, framed.Length);
                Assert.Equal(message.Ciphertext, framed[sizeof(uint)..]);
                var received = fromInitiator ? responderReceive : initiatorReceive;
                Assert.Equal(message.Payload, received.Unprotect(framed));
                continue;
            }

            Assert.Equal(message.Ciphertext, writer.WriteMessage(message.Payload));
            Assert.Equal(message.Payload, reader.ReadMessage(message.Ciphertext));
            if (index != HandshakeMessageCount - 1)
                continue;

            // 第 3 条握手消息处理完毕:双方 transcript hash 等于向量 handshake_hash,split 得两方向传输密钥
            Assert.True(initiator.IsComplete);
            Assert.True(responder.IsComplete);
            Assert.Equal(vector.HandshakeHash, initiator.TranscriptHash.ToArray());
            Assert.Equal(vector.HandshakeHash, responder.TranscriptHash.ToArray());
            var initiatorKeys = initiator.Split();
            var responderKeys = responder.Split();
            Assert.Equal(initiatorKeys.InitiatorToResponder, responderKeys.InitiatorToResponder);
            Assert.Equal(initiatorKeys.ResponderToInitiator, responderKeys.ResponderToInitiator);
            initiatorSend = new StreamCrypto(initiatorKeys.InitiatorToResponder, session: null, initialNonce: 0);
            initiatorReceive = new StreamCrypto(initiatorKeys.ResponderToInitiator, session: null, initialNonce: 0);
            responderSend = new StreamCrypto(responderKeys.ResponderToInitiator, session: null, initialNonce: 0);
            responderReceive = new StreamCrypto(responderKeys.InitiatorToResponder, session: null, initialNonce: 0);
        }

        Assert.Equal(6, vector.Messages.Count); // 3 条握手 + 3 条 split 后传输,后者必须真实跑到
    }

    // ---------------------------------------------------------------- (b) 管道握手

    // (b) 双方经匿名管道双工流握手成功,互得指纹(= 对端 NodeIdentity.Fingerprint);
    //     握手消息定长:-> e = 32B、<- e,ee,s,es = 192B、-> s,se = 160B;
    //     握手只读定长、不多读:同一传输随后可直接承载 StreamCrypto 记录。
    [Fact]
    public async Task B_HandshakeOverAnonymousPipes_ExchangesFingerprints_FixedSizeMessages_StreamStaysUsable()
    {
        await using var pair = await SessionPair.ConnectAsync();

        Assert.Equal(pair.ResponderIdentity.Fingerprint, pair.Initiator.RemoteFingerprint);
        Assert.Equal(pair.InitiatorIdentity.Fingerprint, pair.Responder.RemoteFingerprint);
        Assert.Equal(new[] { 32, 160 }, pair.InitiatorTransport.WriteSizes);
        Assert.Equal(new[] { 192 }, pair.ResponderTransport.WriteSizes);

        var control = pair.Initiator.OpenStreamKey(streamKind: 0, senderStreamSeq: 0, sending: true);
        var record = control.Protect(Sample);
        await pair.InitiatorTransport.WriteAsync(record);
        var received = new byte[record.Length];
        await Within(pair.ResponderTransport.ReadExactlyAsync(received));
        Assert.Equal(
            Sample,
            pair.Responder.OpenStreamKey(streamKind: 0, senderStreamSeq: 0, sending: false).Unprotect(received));
    }

    // 指纹比对不区分十六进制大小写(hex 不区分大小写;NodeIdentity.Fingerprint 为小写)。
    [Theory]
    [InlineData("lower")]
    [InlineData("upper")]
    public async Task Handshake_FingerprintMatchingIsCaseInsensitive(string letterCase)
    {
        var (initiatorTransport, responderTransport) = CreatePipePair();
        var initiatorIdentity = NewIdentity();
        var responderIdentity = NewIdentity();
        try
        {
            var upper = letterCase == "upper";
            var sessions = await Within(Task.WhenAll(
                NoiseHandshake.InitiatorAsync(
                    initiatorTransport, initiatorIdentity,
                    upper ? responderIdentity.Fingerprint.ToUpperInvariant() : responderIdentity.Fingerprint,
                    CancellationToken.None),
                NoiseHandshake.ResponderAsync(
                    responderTransport, responderIdentity,
                    upper ? [initiatorIdentity.Fingerprint.ToUpperInvariant()] : [initiatorIdentity.Fingerprint],
                    CancellationToken.None)));
            Assert.Equal(responderIdentity.Fingerprint, sessions[0].RemoteFingerprint);
            Assert.Equal(initiatorIdentity.Fingerprint, sessions[1].RemoteFingerprint);
            await sessions[0].DisposeAsync();
            await sessions[1].DisposeAsync();
        }
        finally
        {
            initiatorTransport.Dispose();
            responderTransport.Dispose();
        }
    }

    // 每次握手使用新鲜临时密钥(前向保密前提):-> e 的临时公钥与派生流密钥在两次会话间互异。
    [Fact]
    public async Task EachHandshake_UsesFreshEphemeralKeys()
    {
        await using var first = await SessionPair.ConnectAsync();
        await using var second = await SessionPair.ConnectAsync();

        Assert.NotEqual(first.InitiatorTransport.Written.ToArray()[..32], second.InitiatorTransport.Written.ToArray()[..32]);
        Assert.NotEqual(
            first.Initiator.OpenStreamKey(0, 0, sending: true).Protect(Sample),
            second.Initiator.OpenStreamKey(0, 0, sending: true).Protect(Sample));
    }

    // ---------------------------------------------------------------- (c) 指纹信任

    // (c) 响应方收到不在 accepted 列表的指纹 → 抛 IdentityRejectedException(携带被拒指纹)且连接关闭:
    //     响应方传输被握手层关闭,发起方读侧随即 EOF。Noise XX 无确认回执:发起方发完第 3 条消息即视为握手完成。
    [Fact]
    public async Task C_Responder_RejectsFingerprintOutsideAcceptedList_ThrowsIdentityRejected_ClosesConnection()
    {
        var (initiatorTransport, responderTransport) = CreatePipePair();
        var initiatorIdentity = NewIdentity();
        var responderIdentity = NewIdentity();
        try
        {
            var initiatorTask = NoiseHandshake.InitiatorAsync(
                initiatorTransport, initiatorIdentity, responderIdentity.Fingerprint, CancellationToken.None);
            var responderTask = NoiseHandshake.ResponderAsync(
                responderTransport, responderIdentity, [NewIdentity().Fingerprint], CancellationToken.None);

            var rejected = await Within(Assert.ThrowsAsync<IdentityRejectedException>(() => responderTask));
            Assert.Equal(initiatorIdentity.Fingerprint, rejected.Fingerprint);
            Assert.Contains(initiatorIdentity.Fingerprint, rejected.Message, StringComparison.Ordinal); // 日志可见是哪台设备被拒

            var initiatorSession = await Within(initiatorTask);
            Assert.Equal(0, await Within(initiatorTransport.ReadAsync(new byte[1], 0, 1, CancellationToken.None))); // 对端已关闭连接
            await AssertDisposedAsync(responderTransport); // 响应方传输已被关闭
            await initiatorSession.DisposeAsync();
        }
        finally
        {
            initiatorTransport.Dispose();
            responderTransport.Dispose();
        }
    }

    // (c) 对称面:发起方期望指纹 ≠ 响应方实际指纹 → 读毕第 2 条消息即拒绝,未发出第 3 条消息
    //     (-> s, se,自身静态密钥与身份不泄露给不受信对端);响应方等不到第 3 条消息,读到 EOF 后握手失败。
    [Fact]
    public async Task C_Initiator_RejectsMismatchedResponderFingerprint_BeforeRevealingOwnIdentity()
    {
        var (initiatorTransport, responderTransport) = CreatePipePair();
        var initiatorIdentity = NewIdentity();
        var responderIdentity = NewIdentity();
        try
        {
            var initiatorTask = NoiseHandshake.InitiatorAsync(
                initiatorTransport, initiatorIdentity, NewIdentity().Fingerprint, CancellationToken.None);
            var responderTask = NoiseHandshake.ResponderAsync(
                responderTransport, responderIdentity, [initiatorIdentity.Fingerprint], CancellationToken.None);

            var rejected = await Within(Assert.ThrowsAsync<IdentityRejectedException>(() => initiatorTask));
            Assert.Equal(responderIdentity.Fingerprint, rejected.Fingerprint);
            Assert.Equal(new[] { 32 }, initiatorTransport.WriteSizes);

            var failure = await Within(Assert.ThrowsAsync<NoiseProtocolException>(() => responderTask));
            Assert.IsType<EndOfStreamException>(failure.InnerException);
            await AssertDisposedAsync(initiatorTransport);
            await AssertDisposedAsync(responderTransport);
        }
        finally
        {
            initiatorTransport.Dispose();
            responderTransport.Dispose();
        }
    }

    // ---------------------------------------------------------------- (d) 身份绑定签名

    // (d) payload 签名错(公钥换 / 签名换)→ 握手拒绝。流氓对端的 Noise 状态机、X25519 密钥、签名者全部真实,
    //     仅身份绑定 payload 被篡改——保证消息能通过 AEAD 到达验签环节,证明确实是签名验证在把关:
    //     诚实一方抛 NoiseProtocolException(认证失败),绝不是 IdentityRejectedException,更不会确立会话。
    [Theory]
    [InlineData("responder-pubkey-swapped")]            // 流氓响应方:第 2 条消息 payload 换成第 3 方公钥,签名仍是自己的
    [InlineData("responder-signature-stale")]           // 流氓响应方:签名对象换成本会话以外的 transcript(如旧会话签名重放)
    [InlineData("initiator-pubkey-swapped-to-trusted")] // 流氓发起方:第 3 条消息冒充受信身份的公钥,签名却是自己私钥所签
    [InlineData("initiator-signature-stale")]           // 流氓发起方:签名对象不符
    [InlineData("initiator-signature-garbage")]         // 流氓发起方:签名区为随机字节
    public async Task D_TamperedIdentityBindingPayload_HandshakeRejected(string scenario)
    {
        var rogueIsResponder = scenario.StartsWith("responder", StringComparison.Ordinal);
        var (initiatorTransport, responderTransport) = CreatePipePair();
        var honest = NewIdentity();
        var rogue = NewIdentity();
        var thirdParty = NewIdentity();
        try
        {
            // 「冒充受信身份」场景:诚实响应方只信任第 3 方;其余流氓发起方场景:诚实响应方本应信任流氓(失败只能来自签名)
            var honestAccepted = scenario == "initiator-pubkey-swapped-to-trusted"
                ? new[] { thirdParty.Fingerprint }
                : new[] { rogue.Fingerprint };
            var rogueTask = NoiseHandshake.RunAsync(
                rogueIsResponder ? responderTransport : initiatorTransport,
                isInitiator: !rogueIsResponder,
                rogue.X25519StaticPrivate,
                RogueBinding(rogue, honest, thirdParty.Ed25519PublicKey, scenario),
                CancellationToken.None);
            var honestTask = rogueIsResponder
                ? NoiseHandshake.InitiatorAsync(initiatorTransport, honest, rogue.Fingerprint, CancellationToken.None)
                : NoiseHandshake.ResponderAsync(responderTransport, honest, honestAccepted, CancellationToken.None);

            var failure = await Within(Assert.ThrowsAsync<NoiseProtocolException>(() => honestTask));
            Assert.Null(failure.InnerException); // 纯验签失败:既非 AEAD 失败(inner = AuthenticationTagMismatch),也非 EOF
            if (rogueIsResponder)
            {
                // 诚实发起方读毕第 2 条消息即拒绝并关闭:流氓侧等不到第 3 条消息;双方传输均已被握手层关闭
                Assert.Equal(new[] { 32 }, initiatorTransport.WriteSizes);
                var rogueFailure = await Within(Assert.ThrowsAsync<NoiseProtocolException>(() => rogueTask));
                Assert.IsType<EndOfStreamException>(rogueFailure.InnerException);
                await AssertDisposedAsync(initiatorTransport);
                await AssertDisposedAsync(responderTransport);
            }
            else
            {
                // 流氓发起方发出第 3 条消息后自认为握手完成,但诚实响应方已拒绝并关闭:
                // 响应方传输被握手层关闭,流氓侧传输仍开着、读侧只剩 EOF(对端已关闭)
                await using var rogueSession = await Within(rogueTask);
                Assert.Equal(new[] { 32, 160 }, initiatorTransport.WriteSizes);
                await AssertDisposedAsync(responderTransport);
                Assert.Equal(0, await Within(initiatorTransport.ReadAsync(new byte[1], 0, 1, CancellationToken.None)));
            }
        }
        finally
        {
            initiatorTransport.Dispose();
            responderTransport.Dispose();
        }
    }

    // M2-D 签名对象的已知答案,钉死简报原文「签名对象 = 协议名 ASCII ‖ 该消息前的 transcript hash」与 payload 布局:
    // 用 RFC 8032 测试向量 1 的 seed,transcript hash 取 32 个 0x00。期望签名由 OpenSSL 3.5 独立生成
    // (PKCS#8 = 302e020100300506032b657004220420 ‖ seed;openssl pkeyutl -sign -rawin),不是本实现自证;
    // 另附「只签 h(缺协议名)」的签名,证明协议名确实验证在内。
    [Fact]
    public void IdentityBinding_MatchesIndependentOpenSslKnownAnswer()
    {
        var identity = new NodeIdentity(
            Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60"),
            RandomNumberGenerator.GetBytes(NodeIdentity.X25519StaticPrivateLength));
        var publicKey = Convert.FromHexString("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a");
        var signedWithProtocolName = Convert.FromHexString(
            "34e85b220626957ae56d084fde244cbc68fbd0bd67bf401fae5c486a2de26bff80636352e5da30d700467a1fd828b28f80fbf57c250a47d27c4d892ec870950b");
        var signedHashOnly = Convert.FromHexString(
            "355c74053a380ab58b298de23adcca49f39b7ca50a2cec5b861f6c7fddf87c8a53b78c7bb3959268c0db1edeb0440786839ef5defaad623290076198560b3c02");
        var transcriptHash = new byte[32];
        var binding = new Ed25519IdentityBinding(identity, trustedFingerprints: [identity.Fingerprint]);

        Assert.Equal(identity.Fingerprint, binding.VerifyPayload([.. publicKey, .. signedWithProtocolName], transcriptHash));
        Assert.Equal([.. publicKey, .. signedWithProtocolName], binding.CreatePayload(transcriptHash));
        Assert.Throws<NoiseProtocolException>(() => binding.VerifyPayload([.. publicKey, .. signedHashOnly], transcriptHash));
    }

    // ---------------------------------------------------------------- (e)(f)(g)(h)(i) 流记录保护

    // (e) 流内单字节密文翻转 → Unprotect 抛 NoiseProtocolException;tag / 长度前缀翻转、截断、追加同理;
    //     失败后该流不可再用(其后的合法记录同样拒绝),绝无明文兜底。
    [Theory]
    [InlineData("ciphertext-byte-flipped")]
    [InlineData("tag-byte-flipped")]
    [InlineData("length-prefix-byte-flipped")]
    [InlineData("truncated")]
    [InlineData("extended")]
    public async Task E_TamperedRecord_UnprotectThrowsNoiseProtocolException_AndStreamStaysDead(string tamper)
    {
        await using var pair = await SessionPair.ConnectAsync();
        var sender = pair.Initiator.OpenStreamKey(streamKind: 2, senderStreamSeq: 1, sending: true);
        var receiver = pair.Responder.OpenStreamKey(streamKind: 2, senderStreamSeq: 1, sending: false);
        var plaintext = RandomNumberGenerator.GetBytes(300);
        var record = sender.Protect(plaintext);

        Assert.Throws<NoiseProtocolException>(() => receiver.Unprotect(Tamper(record, tamper)));
        Assert.Throws<NoiseProtocolException>(() => receiver.Unprotect(sender.Protect(plaintext)));
    }

    // I-1:Protect 通过存活检查之后,另一线程令该流协议失败并就地清零密钥——加密只能在全零密钥下完成,
    //      这条记录绝不能返回(否则任何知道记录序号的人都能解开)。加密后的存活复查必须抛出。
    //      确定性注入点:明文由自定义 MemoryManager 承载,Protect 在存活检查之后才读取 plaintext.Span。
    [Fact]
    public void Protect_WhenStreamDiesDuringEncryption_ThrowsInsteadOfReturningZeroKeyRecord()
    {
        var stream = new StreamCrypto(RandomNumberGenerator.GetBytes(NoisePrimitives.KeyLength), session: null);
        using var killed = new ManualResetEventSlim();
        var plaintext = new KillerMemoryManager(Sample, () => KillFromAnotherThread(stream, killed));

        var failure = Assert.Throws<NoiseProtocolException>(() => stream.Protect(plaintext.AsMemory()));

        Assert.Contains("加密期间", failure.Message, StringComparison.Ordinal); // 命中的是加密后的复查,而非入口检查
        Assert.Throws<NoiseProtocolException>(() => stream.Protect(Sample)); // 该流此后不可再用
    }

    // (f) 流内序号重放 → 抛:计数器只前进,重复投递的记录必然认证失败;乱序(序号回退)同理。
    [Fact]
    public async Task F_InStreamReplayAndReorder_ThrowNoiseProtocolException()
    {
        await using var pair = await SessionPair.ConnectAsync();
        var sender = pair.Initiator.OpenStreamKey(streamKind: 2, senderStreamSeq: 2, sending: true);
        var receiver = pair.Responder.OpenStreamKey(streamKind: 2, senderStreamSeq: 2, sending: false);
        var first = sender.Protect(Sample);
        var second = sender.Protect(Sample);

        Assert.Equal(Sample, receiver.Unprotect(first));
        Assert.Equal(Sample, receiver.Unprotect(second));
        Assert.Throws<NoiseProtocolException>(() => receiver.Unprotect(first)); // 重放第 1 条
        Assert.Throws<NoiseProtocolException>(() => receiver.Unprotect(second)); // 该流已不可再用

        var reorderSender = pair.Initiator.OpenStreamKey(streamKind: 2, senderStreamSeq: 3, sending: true);
        var reorderReceiver = pair.Responder.OpenStreamKey(streamKind: 2, senderStreamSeq: 3, sending: false);
        reorderSender.Protect(Sample);
        Assert.Throws<NoiseProtocolException>(() => reorderReceiver.Unprotect(reorderSender.Protect(Sample))); // 首条即第 2 条
    }

    [Fact]
    public async Task Records_EmptyAndSingleByte_RoundTrip()
    {
        await using var pair = await SessionPair.ConnectAsync();
        var sender = pair.Initiator.OpenStreamKey(streamKind: 1, senderStreamSeq: 0, sending: true);
        var receiver = pair.Responder.OpenStreamKey(streamKind: 1, senderStreamSeq: 0, sending: false);

        var empty = sender.Protect(ReadOnlyMemory<byte>.Empty);
        var single = sender.Protect(new byte[] { 0x5a });
        Assert.Equal(20, empty.Length); // 4 字节长度前缀 + 16 字节 tag
        Assert.Equal(ReadOnlyMemory<byte>.Empty, receiver.Unprotect(empty));
        Assert.Equal(new byte[] { 0x5a }, receiver.Unprotect(single));
    }

    // (g) 两流并发交错 Protect/Unprotect:各自计数器互不干扰,每流记录按序还原。
    [Fact]
    public async Task G_TwoStreamsInterleavedConcurrently_CountersIndependent()
    {
        await using var pair = await SessionPair.ConnectAsync();
        const int recordsPerStream = 200;

        await Within(Task.WhenAll(
            RunLaneAsync(pair, streamKind: 0, recordsPerStream), RunLaneAsync(pair, streamKind: 1, recordsPerStream)));
    }

    // (h) HKDF 派生:同输入同密钥(发起方发送方向 = 响应方接收方向;确定性 split 下两个会话同输入 ⇒ 同密文);
    //     不同 streamKind / seq / 方向 ⇒ 密钥互异(同明文同 nonce 下密文两两不同)。
    [Fact]
    public async Task H_PerStreamKeyDerivation_DeterministicAndDistinct()
    {
        await using var pair = await SessionPair.ConnectAsync();
        // 同输入同密钥 ①:发起方「发送方向」与响应方「接收方向」对同一流派生同一密钥 ⇒ 双向互通
        Assert.Equal(
            Sample,
            pair.Responder.OpenStreamKey(streamKind: 2, senderStreamSeq: 7, sending: false)
                .Unprotect(pair.Initiator.OpenStreamKey(streamKind: 2, senderStreamSeq: 7, sending: true).Protect(Sample)));
        Assert.Equal(
            Sample,
            pair.Initiator.OpenStreamKey(streamKind: 3, senderStreamSeq: 9, sending: false)
                .Unprotect(pair.Responder.OpenStreamKey(streamKind: 3, senderStreamSeq: 9, sending: true).Protect(Sample)));
        // ②:同 nonce 同明文 ⇒ 同密文(逐字节;两角色对称)
        Assert.Equal(
            pair.Initiator.OpenStreamKey(streamKind: 2, senderStreamSeq: 14, sending: true).Protect(Sample),
            pair.Responder.OpenStreamKey(streamKind: 2, senderStreamSeq: 14, sending: false).Protect(Sample));
        Assert.Equal(
            pair.Responder.OpenStreamKey(streamKind: 3, senderStreamSeq: 15, sending: true).Protect(Sample),
            pair.Initiator.OpenStreamKey(streamKind: 3, senderStreamSeq: 15, sending: false).Protect(Sample));

        var variants = new[]
        {
            pair.Initiator.OpenStreamKey(streamKind: 2, senderStreamSeq: 10, sending: true),  // 基准
            pair.Initiator.OpenStreamKey(streamKind: 3, senderStreamSeq: 10, sending: true),  // streamKind 不同
            pair.Initiator.OpenStreamKey(streamKind: 2, senderStreamSeq: 11, sending: true),  // senderStreamSeq 不同
            pair.Initiator.OpenStreamKey(streamKind: 2, senderStreamSeq: 10, sending: false), // 方向不同
        };
        var ciphertexts = variants.Select(stream => Convert.ToHexString(stream.Protect(Sample))).ToArray();
        Assert.Equal(
            ciphertexts.Distinct(StringComparer.Ordinal).OrderBy(text => text, StringComparer.Ordinal),
            ciphertexts.OrderBy(text => text, StringComparer.Ordinal)); // 无重复 ⇒ 四把密钥两两互异

        // 不同流的记录无法被另一流解开(密钥不串扰)
        var otherLane = pair.Responder.OpenStreamKey(streamKind: 3, senderStreamSeq: 10, sending: false);
        var laneRecord = pair.Initiator.OpenStreamKey(streamKind: 2, senderStreamSeq: 12, sending: true).Protect(Sample);
        Assert.Throws<NoiseProtocolException>(() => otherLane.Unprotect(laneRecord));

        // 确定性:同一组 split 主密钥独立构造的会话,同输入 ⇒ 同密钥;角色对称(响应方的接收方向 = 发起方的发送方向)
        var keys = RunSpecHandshake(LoadSpecVectors()[0]);
        await using var deterministicA = new SessionCrypto(keys.InitiatorToResponder, keys.ResponderToInitiator, isInitiator: true, fingerprint: "0123456789abcdef");
        await using var deterministicB = new SessionCrypto(keys.InitiatorToResponder, keys.ResponderToInitiator, isInitiator: true, fingerprint: "0123456789abcdef");
        await using var deterministicResponder = new SessionCrypto(keys.InitiatorToResponder, keys.ResponderToInitiator, isInitiator: false, fingerprint: "0123456789abcdef");
        Assert.Equal(
            deterministicA.OpenStreamKey(streamKind: 2, senderStreamSeq: 7, sending: true).Protect(Sample),
            deterministicB.OpenStreamKey(streamKind: 2, senderStreamSeq: 7, sending: true).Protect(Sample));
        Assert.Equal(
            deterministicA.OpenStreamKey(streamKind: 2, senderStreamSeq: 8, sending: true).Protect(Sample),
            deterministicResponder.OpenStreamKey(streamKind: 2, senderStreamSeq: 8, sending: false).Protect(Sample));
    }

    // (h) 每流密钥派生的已知答案:在测试内用 in-box HKDF + ChaCha20-Poly1305 按 M2-F 布局独立重算整条记录——
    //     key = HKDF-SHA256(salt 空, ikm = 方向 split 主密钥, info = [方向 0x01/0x02][streamKind][senderStreamSeq 小端 8 字节]),
    //     密文 = ChaCha20Poly1305(key, nonce = 4 零字节 ‖ LE64(0), AD 空)。钉死 salt / ikm / info 含方向字节。
    [Fact]
    public async Task H_PerStreamKeyDerivation_MatchesIndependentKnownAnswer()
    {
        var keys = RunSpecHandshake(LoadSpecVectors()[0]); // 确定性 split
        await using var initiator = new SessionCrypto(keys.InitiatorToResponder, keys.ResponderToInitiator, isInitiator: true, fingerprint: "0123456789abcdef");
        await using var responder = new SessionCrypto(keys.InitiatorToResponder, keys.ResponderToInitiator, isInitiator: false, fingerprint: "0123456789abcdef");

        foreach (var (streamKind, senderStreamSeq) in new[] { ((byte)0, 0UL), ((byte)2, 7UL), ((byte)255, ulong.MaxValue) })
        {
            var expected = IndependentRecord(keys.InitiatorToResponder, direction: 0x01, streamKind, senderStreamSeq, Sample);
            Assert.Equal(expected, initiator.OpenStreamKey(streamKind, senderStreamSeq, sending: true).Protect(Sample));
            Assert.Equal(expected, responder.OpenStreamKey(streamKind, senderStreamSeq, sending: false).Protect(Sample));
        }

        var reverse = IndependentRecord(keys.ResponderToInitiator, direction: 0x02, streamKind: 1, senderStreamSeq: 3, plaintext: Sample);
        Assert.Equal(reverse, responder.OpenStreamKey(1, 3, sending: true).Protect(Sample));
        Assert.Equal(reverse, initiator.OpenStreamKey(1, 3, sending: false).Protect(Sample));
    }

    // (i) > 1MB 明文拒绝且该流不可再用;恰 1MB 允许并往返;接收侧声明长度超上限的记录拒绝。
    [Fact]
    public async Task I_PlaintextOverOneMegabyte_Rejected_ExactlyOneMegabyteAccepted()
    {
        await using var pair = await SessionPair.ConnectAsync();
        var sender = pair.Initiator.OpenStreamKey(streamKind: 2, senderStreamSeq: 8, sending: true);
        var receiver = pair.Responder.OpenStreamKey(streamKind: 2, senderStreamSeq: 8, sending: false);
        var oneMegabyte = RandomNumberGenerator.GetBytes(StreamCrypto.MaxPlaintextLength);

        var record = sender.Protect(oneMegabyte);
        Assert.Equal(sizeof(uint) + StreamCrypto.MaxPlaintextLength + 16, record.Length);
        Assert.Equal(SHA256.HashData(oneMegabyte), SHA256.HashData(receiver.Unprotect(record)));

        Assert.Throws<NoiseProtocolException>(() => sender.Protect(new byte[StreamCrypto.MaxPlaintextLength + 1]));
        Assert.Throws<NoiseProtocolException>(() => sender.Protect(oneMegabyte));

        var oversized = new byte[sizeof(uint) + StreamCrypto.MaxPlaintextLength + 1 + 16];
        BinaryPrimitives.WriteUInt32LittleEndian(oversized, (uint)StreamCrypto.MaxPlaintextLength + 1);
        Assert.Throws<NoiseProtocolException>(() => receiver.Unprotect(oversized));
        Assert.Throws<NoiseProtocolException>(() => receiver.Unprotect(record));
    }

    // 每流 2^31 记录上限(无 rekey):第 2^31 条仍可用,第 2^31 + 1 条起拒绝且流不可再用(收发两侧)。
    [Fact]
    public void Stream_RejectsRecordBeyondTwoToTheThirtyOne_ExactBoundary()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var lastTwo = StreamCrypto.MaxRecordsPerStream - 2;
        var sender = new StreamCrypto(key, session: null, initialNonce: lastTwo);
        var receiver = new StreamCrypto(key, session: null, initialNonce: lastTwo);
        var first = sender.Protect(new byte[] { 1 });
        var second = sender.Protect(new byte[] { 2 });
        Assert.Equal(new byte[] { 1 }, receiver.Unprotect(first));
        Assert.Equal(new byte[] { 2 }, receiver.Unprotect(second));

        Assert.Throws<NoiseProtocolException>(() => sender.Protect(new byte[] { 3 }));
        var third = new StreamCrypto(key, session: null, initialNonce: lastTwo).Protect(new byte[] { 3 });
        Assert.Throws<NoiseProtocolException>(() => receiver.Unprotect(third));
        Assert.Throws<NoiseProtocolException>(() => receiver.Unprotect(first));
    }

    // 同一流上的并发 Protect:nonce 经原子预留,绝不重用(每个 nonce 恰有一条记录可解)。
    [Fact]
    public async Task ConcurrentProtectOnOneStream_NeverReusesNonce()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var stream = new StreamCrypto(key, session: null, initialNonce: 0);
        const int workers = 4;
        const int perWorker = 50;
        var records = new byte[workers * perWorker][];
        await Task.WhenAll(Enumerable.Range(0, workers).Select(worker => Task.Run(() =>
        {
            for (var index = 0; index < perWorker; index++)
                records[worker * perWorker + index] = stream.Protect(Payload((byte)worker, index));
        })));

        for (ulong nonce = 0; nonce < (ulong)records.Length; nonce++)
            Assert.Single(records, record => TryDecrypt(key, nonce, record));
    }

    // ---------------------------------------------------------------- 握手传输失败与生命周期

    // 在线中间人改写第 2 条消息的任一字节(对端临时公钥区 / 加密区)→ 发起方认证失败;双方均不确立会话,连接关闭。
    [Theory]
    [InlineData(5)] // e 区:后续 DH 与密钥全部错位
    [InlineData(100)] // 加密区(静态密钥 / payload 密文 / tag)
    public async Task HandshakeMessageTamperedOnWire_BothSidesFail_NoSessionEstablished(int offset)
    {
        await using var relay = new WireRelay();
        relay.FlipByte(initiatorToResponder: false, offset);
        var initiatorIdentity = NewIdentity();
        var responderIdentity = NewIdentity();

        var initiatorTask = NoiseHandshake.InitiatorAsync(relay.InitiatorSide, initiatorIdentity, responderIdentity.Fingerprint, CancellationToken.None);
        var responderTask = NoiseHandshake.ResponderAsync(relay.ResponderSide, responderIdentity, [initiatorIdentity.Fingerprint], CancellationToken.None);

        var failure = await Within(Assert.ThrowsAsync<NoiseProtocolException>(() => initiatorTask));
        Assert.IsType<AuthenticationTagMismatchException>(failure.InnerException);
        await Within(Assert.ThrowsAsync<NoiseProtocolException>(() => responderTask));
        await AssertDisposedAsync(relay.InitiatorSide);
        await AssertDisposedAsync(relay.ResponderSide);
    }

    // 对端在握手完成前关闭连接(消息被截断):双方各自抛 NoiseProtocolException(内含 EndOfStreamException),传输关闭。
    [Fact]
    public async Task PeerClosesMidHandshake_InitiatorFailsWithWrappedEndOfStream_TransportClosed()
    {
        var (initiatorTransport, peerTransport) = CreatePipePair();
        try
        {
            var initiatorTask = NoiseHandshake.InitiatorAsync(initiatorTransport, NewIdentity(), NewIdentity().Fingerprint, CancellationToken.None);
            await Within(peerTransport.ReadExactlyAsync(new byte[32])); // 读完 -> e
            await peerTransport.WriteAsync(new byte[10]); // 第 2 条消息只发 10 字节即断开
            peerTransport.Dispose();

            var failure = await Within(Assert.ThrowsAsync<NoiseProtocolException>(() => initiatorTask));
            Assert.IsType<EndOfStreamException>(failure.InnerException);
            await AssertDisposedAsync(initiatorTransport);
        }
        finally
        {
            initiatorTransport.Dispose();
            peerTransport.Dispose();
        }
    }

    [Fact]
    public async Task PeerClosesMidHandshake_ResponderFailsWithWrappedEndOfStream_TransportClosed()
    {
        var (peerTransport, responderTransport) = CreatePipePair();
        try
        {
            var responderTask = NoiseHandshake.ResponderAsync(responderTransport, NewIdentity(), [], CancellationToken.None);
            await peerTransport.WriteAsync(new byte[20]); // 第 1 条消息(应 32 字节)只到 20 字节就断开
            peerTransport.Dispose();

            var failure = await Within(Assert.ThrowsAsync<NoiseProtocolException>(() => responderTask));
            Assert.IsType<EndOfStreamException>(failure.InnerException);
            await AssertDisposedAsync(responderTransport);
        }
        finally
        {
            peerTransport.Dispose();
            responderTransport.Dispose();
        }
    }

    // 取消:抛 OperationCanceledException,传输同样被关闭(半截握手绝不被继续使用)。
    [Fact]
    public async Task CancelledHandshake_ThrowsOperationCanceled_ClosesTransport()
    {
        using var cancellation = new CancellationTokenSource();
        var transport = new SilentTransport();
        var handshake = NoiseHandshake.ResponderAsync(transport, NewIdentity(), [], cancellation.Token);
        cancellation.Cancel();

        await Within(Assert.ThrowsAnyAsync<OperationCanceledException>(() => handshake));
        Assert.True(transport.WasDisposed);
    }

    // 会话生命周期:同流同方向重复开钥 → 拒绝(防 nonce 重用);DisposeAsync 后会话整体不可用;释放幂等。
    [Fact]
    public async Task Session_RejectsDuplicateStreamKeyOpen_DisposeKillsStreams()
    {
        await using var pair = await SessionPair.ConnectAsync();
        await using var initiatorScope = pair.Initiator;
        await using var responderScope = pair.Responder;
        var initiator = pair.Initiator;
        var stream = initiator.OpenStreamKey(streamKind: 0, senderStreamSeq: 0, sending: true);

        Assert.Throws<NoiseProtocolException>(() => initiator.OpenStreamKey(streamKind: 0, senderStreamSeq: 0, sending: true));
        initiator.OpenStreamKey(streamKind: 0, senderStreamSeq: 0, sending: false); // 另一方向:允许
        initiator.OpenStreamKey(streamKind: 1, senderStreamSeq: 0, sending: true); // 另一 streamKind:允许
        initiator.OpenStreamKey(streamKind: 0, senderStreamSeq: 1, sending: true); // 另一 seq:允许

        await initiator.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => initiator.OpenStreamKey(streamKind: 2, senderStreamSeq: 0, sending: true));
        Assert.Throws<ObjectDisposedException>(() => stream.Protect(Sample));
        await initiator.DisposeAsync();
    }

    // 入参在有任何网络 I/O 之前校验:空引用、非双工传输、指纹格式非法(本端期望指纹与信任列表项)。
    [Fact]
    public void HandshakeArguments_ValidatedBeforeAnyIo()
    {
        var identity = NewIdentity();
        var (transport, peer) = CreatePipePair();
        using var readOnly = new MemoryStream([1, 2, 3], writable: false);
        // 包装为 Action:公共入口非 async,入参异常在任何 I/O 之前同步抛出
        void Initiate(Stream stream, NodeIdentity node, string? fingerprint) =>
            _ = NoiseHandshake.InitiatorAsync(stream, node, fingerprint!, CancellationToken.None);

        void Respond(Stream stream, NodeIdentity node, IReadOnlyCollection<string>? accepted) =>
            _ = NoiseHandshake.ResponderAsync(stream, node, accepted!, CancellationToken.None);

        try
        {
            Assert.Throws<ArgumentNullException>(() => Initiate(null!, identity, identity.Fingerprint));
            Assert.Throws<ArgumentNullException>(() => Initiate(transport, null!, identity.Fingerprint));
            Assert.Throws<ArgumentNullException>(() => Initiate(transport, identity, null));
            Assert.Throws<ArgumentNullException>(() => Respond(transport, identity, null));
            Assert.Throws<ArgumentException>(() => Initiate(readOnly, identity, identity.Fingerprint));
            Assert.Throws<ArgumentException>(() => Respond(readOnly, identity, []));
            foreach (var malformed in new[] { "", "   ", "0123456789abcde", "0123456789abcdef0", "0123456789abcde@", "不是十六进制指纹" })
            {
                Assert.Throws<ArgumentException>(() => Initiate(transport, identity, malformed));
                Assert.Throws<ArgumentException>(() => Respond(transport, identity, [identity.Fingerprint, malformed]));
            }
            Assert.Throws<ArgumentNullException>(() => Respond(transport, identity, [identity.Fingerprint, null!]));
            Assert.Empty(transport.WriteSizes); // 校验失败不产生任何线上字节
        }
        finally
        {
            transport.Dispose();
            peer.Dispose();
        }
    }

    // ---------------------------------------------------------------- 发起方校验模式(M3A-T8,免预置指纹)

    // (a) 免预置指纹:verifier 以对端实测指纹被调用(true)→ 会话确立,双方 RemoteFingerprint 一致;
    //     校验点在第 3 条消息之前——verifier 已收到实测指纹后才发出自身静态密钥(WriteSizes = [32, 160])。
    [Fact]
    public async Task InitiatorVerifyFingerprint_True_EstablishesSession_VerifierSeesMeasuredFingerprint()
    {
        var (initiatorTransport, responderTransport) = CreatePipePair();
        var initiatorIdentity = NewIdentity();
        var responderIdentity = NewIdentity();
        var verifiedFingerprints = new List<string>();
        try
        {
            var initiatorTask = NoiseHandshake.InitiatorAsync(
                initiatorTransport,
                initiatorIdentity,
                new NoiseInitiatorOptions(null, fingerprint =>
                {
                    verifiedFingerprints.Add(fingerprint);
                    return true;
                }),
                CancellationToken.None);
            var responderTask = NoiseHandshake.ResponderAsync(
                responderTransport, responderIdentity, [initiatorIdentity.Fingerprint], CancellationToken.None);

            var sessions = await Within(Task.WhenAll(initiatorTask, responderTask));
            Assert.Equal([responderIdentity.Fingerprint], verifiedFingerprints); // 恰一次、实为对端实测指纹
            Assert.Equal(responderIdentity.Fingerprint, sessions[0].RemoteFingerprint);
            Assert.Equal(initiatorIdentity.Fingerprint, sessions[1].RemoteFingerprint);
            Assert.Equal(new[] { 32, 160 }, initiatorTransport.WriteSizes); // 第 3 条消息在校验通过后才发出

            await sessions[0].DisposeAsync();
            await sessions[1].DisposeAsync();
        }
        finally
        {
            initiatorTransport.Dispose();
            responderTransport.Dispose();
        }
    }

    // (b) verifier false → NoiseFingerprintMismatchException(携带实测指纹,语义同 IdentityRejectedException:
    //     不重试);校验点在第 3 条消息之前,自身静态密钥不泄露(WriteSizes 只剩第 1 条 [32]);发起方传输被握手层
    //     关闭,响应方读侧 EOF 握手失败——无任何一侧确立半成品会话。
    [Fact]
    public async Task InitiatorVerifyFingerprint_False_ThrowsFingerprintMismatch_NoHalfSession()
    {
        var (initiatorTransport, responderTransport) = CreatePipePair();
        var initiatorIdentity = NewIdentity();
        var responderIdentity = NewIdentity();
        try
        {
            var initiatorTask = NoiseHandshake.InitiatorAsync(
                initiatorTransport, initiatorIdentity, new NoiseInitiatorOptions(null, _ => false), CancellationToken.None);
            var responderTask = NoiseHandshake.ResponderAsync(
                responderTransport, responderIdentity, [initiatorIdentity.Fingerprint], CancellationToken.None);

            var rejected = await Within(Assert.ThrowsAsync<NoiseFingerprintMismatchException>(() => initiatorTask));
            Assert.Equal(responderIdentity.Fingerprint, rejected.Fingerprint);
            Assert.Contains(responderIdentity.Fingerprint, rejected.Message, StringComparison.Ordinal);
            Assert.Equal(new[] { 32 }, initiatorTransport.WriteSizes); // 第 3 条消息未发出:自身身份未泄露

            var failure = await Within(Assert.ThrowsAsync<NoiseProtocolException>(() => responderTask));
            Assert.IsType<EndOfStreamException>(failure.InnerException);
            await AssertDisposedAsync(initiatorTransport); // 握手失败链:传输已被关闭,无半成品
            await AssertDisposedAsync(responderTransport);
        }
        finally
        {
            initiatorTransport.Dispose();
            responderTransport.Dispose();
        }
    }

    // (c) ExpectedFingerprint 与 VerifyFingerprint 恰给其一:同给 / 都不给 → ArgumentException(构造时即拒绝);
    //     with 表达式可绕过构造校验(属性逐个复制),故 InitiatorAsync 入口复查同规则。
    [Fact]
    public void InitiatorOptions_RequiresExactlyOneMode()
    {
        var identity = NewIdentity();
        Func<string, bool> verifier = _ => true;

        var exact = new NoiseInitiatorOptions(identity.Fingerprint, null);
        Assert.Equal(identity.Fingerprint, exact.ExpectedFingerprint);
        Assert.Null(exact.VerifyFingerprint);

        var verified = new NoiseInitiatorOptions(null, verifier);
        Assert.Null(verified.ExpectedFingerprint);
        Assert.Same(verifier, verified.VerifyFingerprint);

        Assert.Throws<ArgumentException>(() => new NoiseInitiatorOptions(identity.Fingerprint, verifier));
        Assert.Throws<ArgumentException>(() => new NoiseInitiatorOptions(null, null));

        // 绕过构造校验的实例(如 with 表达式)在握手入口被拒绝,任何网络 I/O 之前
        var bypassed = exact with { VerifyFingerprint = verifier };
        var (transport, peer) = CreatePipePair();
        try
        {
            // 包装为 Action:公共入口非 async,入参异常在任何 I/O 之前同步抛出
            void Initiate(Stream stream, NodeIdentity node, NoiseInitiatorOptions options) =>
                _ = NoiseHandshake.InitiatorAsync(stream, node, options, CancellationToken.None);

            Assert.Throws<ArgumentException>(() => Initiate(transport, identity, bypassed));
            Assert.Empty(transport.WriteSizes);
        }
        finally
        {
            transport.Dispose();
            peer.Dispose();
        }
    }
}
