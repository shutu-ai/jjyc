using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using NSec.Cryptography;
using Qingniao.Core.Identity;
using Qingniao.Core.Security;

namespace Qingniao.Core.Crypto;

/// <summary>
/// 对端身份被拒:其 Ed25519 公钥已通过握手签名验证,但指纹不在本端信任列表(响应方)或与期望指纹不符(发起方)。
/// 语义:握手失败、连接关闭、会话不确立。<see cref="Fingerprint"/> 为对端实际指纹(公开标识,供日志与 TOFU 信任询问使用)。
/// </summary>
public sealed class IdentityRejectedException : Exception
{
    public IdentityRejectedException(string message, string fingerprint)
        : base(message)
    {
        Fingerprint = fingerprint;
    }

    public IdentityRejectedException(string message, string fingerprint, Exception? innerException)
        : base(message, innerException)
    {
        Fingerprint = fingerprint;
    }

    /// <summary>被拒绝的对端实际指纹(16 个小写 hex 字符)。</summary>
    public string Fingerprint { get; }
}

/// <summary>
/// 发起方免预置指纹模式(<see cref="NoiseInitiatorOptions.VerifyFingerprint"/>):对端<b>实测指纹未通过发起方校验回调</b>。
/// 语义同 <see cref="IdentityRejectedException"/>(不重试):握手失败、连接关闭、会话不确立。
/// 与其区别:对端身份已经握手验签为真(实测指纹可信),只是本端策略(回调 / 钉扎裁决)拒绝该指纹;
/// <see cref="Fingerprint"/> 为对端实测指纹(公开标识,供日志与 GUI 呈现)。
/// </summary>
public sealed class NoiseFingerprintMismatchException : Exception
{
    public NoiseFingerprintMismatchException(string message, string fingerprint)
        : base(message)
    {
        Fingerprint = fingerprint;
    }

    public NoiseFingerprintMismatchException(string message, string fingerprint, Exception? innerException)
        : base(message, innerException)
    {
        Fingerprint = fingerprint;
    }

    /// <summary>未通过校验的对端实测指纹(16 个小写 hex 字符)。</summary>
    public string Fingerprint { get; }
}

/// <summary>握手 split 得到的两方向传输主密钥(各 32 字节):c1 = 发起方→响应方,c2 = 响应方→发起方(规范 §5.2)。</summary>
internal readonly record struct NoiseTransportKeys(byte[] InitiatorToResponder, byte[] ResponderToInitiator);

/// <summary>
/// Noise 侧指纹辅助:指纹公式(M3A-T2 归一后)唯一下放于 <see cref="NodeFingerprint"/>——
/// 握手验签后对对端公钥直接调用 <see cref="NodeFingerprint.Compute"/>,本类不再持有公式拷贝
/// (2026-12 审查裁定:删除同式拷贝 <c>Of</c>,防指纹公式漂移);这里只保留归一化。
/// </summary>
internal static class NoiseFingerprint
{
    internal const int HexLength = 16;

    /// <summary>校验并归一化为小写:必须是 16 个十六进制字符。</summary>
    internal static string Normalize(string fingerprint, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(fingerprint, parameterName);
        if (fingerprint.Length != HexLength || !fingerprint.All(Uri.IsHexDigit))
            throw new ArgumentException("节点指纹应为 16 个十六进制字符(如 0123456789abcdef)。", parameterName);
        return fingerprint.ToLowerInvariant();
    }
}

/// <summary>
/// Noise_XX_25519_ChaChaPoly_SHA256 握手(M2-T3)。协议固定:prologue 空、无 PSK、无 rekey;
/// 模式 <c>-&gt; e | &lt;- e, ee, s, es | -&gt; s, se</c>。
/// <para>**线上消息定长**(payload 布局固定,无需长度前缀):<c>-&gt; e</c> = 32 字节(payload 空);
/// <c>&lt;- e, ee, s, es</c> = 32 + 48 + 96 + 16 = 192 字节;<c>-&gt; s, se</c> = 48 + 96 + 16 = 160 字节。
/// 握手只按定长读取、绝不多读,同一传输在握手后可直接承载 <see cref="StreamCrypto"/> 记录(记录 I/O 由调用方负责)。</para>
/// <para>**身份绑定(M2-D)**:第 2 条消息 payload = 响应方的 <c>[32B Ed25519 公钥][64B 签名]</c>,第 3 条消息 payload =
/// 发起方的同构 payload;签名对象 = 协议名 ASCII(32 字节)‖ 该消息前的 transcript hash(32 字节)。X25519 静态密钥是
/// 身份文件的伴生密钥,其归属由签名锁定。验证顺序:先验签(失败 = <see cref="NoiseProtocolException"/>),再比对信任指纹
/// (失败 = <see cref="IdentityRejectedException"/>)。</para>
/// <para>**失败语义(fail-closed)**:任何握手失败(协议 / 认证失败、身份被拒、取消、传输异常)都先关闭 <c>transport</c>
/// 再抛出——不留可用连接,绝无明文兜底。对端提前关闭(EOF)归为 <see cref="NoiseProtocolException"/>(内含
/// <see cref="EndOfStreamException"/>);其余 I/O 异常与 <see cref="OperationCanceledException"/> 原样抛出。</para>
/// <para>**时序须知(Noise XX 无确认回执)**:发起方读毕第 2 条消息即完成对响应方的认证,未通过则不发第 3 条消息
/// (自身静态密钥与身份不泄露给不受信方);发起方发出第 3 条消息即视为握手完成,响应方此刻才认证发起方——
/// 响应方的拒绝对发起方只表现为连接关闭。</para>
/// <para>**算法来源**:X25519 / Ed25519 经 NSec(libsodium 绑定,裁定 R-M2-1,仅实现内部);SHA-256、HKDF、
/// ChaCha20-Poly1305 与随机源均为 in-box <c>System.Security.Cryptography</c>(见 <see cref="NoisePrimitives"/>)。</para>
/// </summary>
public static class NoiseHandshake
{
    /// <summary>固定协议名(32 字节 ASCII,恰为 HASHLEN,直接作为初始握手 hash h)。</summary>
    public const string ProtocolName = "Noise_XX_25519_ChaChaPoly_SHA256";

    /// <summary>XX 模式握手消息条数。</summary>
    internal const int HandshakeMessageCount = 3;

    /// <summary>身份绑定 payload 长度:32 字节 Ed25519 公钥 + 64 字节签名。</summary>
    internal const int BindingPayloadLength = 32 + 64;

    /// <summary>X25519 公钥 / DH 输出长度(DHLEN)。</summary>
    internal const int DhLength = 32;

    /// <summary>带密钥时静态公钥的线上长度:32 字节 + 16 字节 tag。</summary>
    internal const int EncryptedStaticLength = DhLength + NoisePrimitives.TagLength;

    /// <summary>第 1 条消息 <c>-&gt; e</c> 线上长度。</summary>
    internal const int Message1Length = DhLength;

    /// <summary>第 2 条消息 <c>&lt;- e, ee, s, es</c> 线上长度(payload = 响应方身份绑定)。</summary>
    internal const int Message2Length = DhLength + EncryptedStaticLength + BindingPayloadLength + NoisePrimitives.TagLength;

    /// <summary>第 3 条消息 <c>-&gt; s, se</c> 线上长度(payload = 发起方身份绑定)。</summary>
    internal const int Message3Length = EncryptedStaticLength + BindingPayloadLength + NoisePrimitives.TagLength;

    /// <summary>
    /// 发起方握手:<paramref name="expectedRemoteFingerprint"/> 是本端信任的响应方指纹(经配置 / 用户输入取得,发起前校验格式)。
    /// 读毕第 2 条消息即验证响应方身份绑定与指纹,未通过则不发第 3 条消息。
    /// </summary>
    /// <exception cref="IdentityRejectedException">响应方指纹与期望不符。</exception>
    /// <exception cref="NoiseProtocolException">握手消息认证 / 结构非法、对端中途关闭、响应方签名无效。</exception>
    public static Task<SessionCrypto> InitiatorAsync(
        Stream transport,
        NodeIdentity identity,
        string expectedRemoteFingerprint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(identity);
        ValidateTransport(transport);
        var expected = NoiseFingerprint.Normalize(expectedRemoteFingerprint, nameof(expectedRemoteFingerprint));
        return RunAsync(
            transport, isInitiator: true, identity.X25519StaticPrivate,
            new Ed25519IdentityBinding(identity, [expected]), cancellationToken);
    }

    /// <summary>
    /// 发起方握手(校验模式重载,M3A-T8):<paramref name="options"/> 携带二者其一(恰给其一,入口复查——
    /// <c>with</c> 表达式可绕过构造校验)。
    /// <list type="bullet">
    /// <item><see cref="NoiseInitiatorOptions.ExpectedFingerprint"/>:精确钉扎,与既有字符串重载同式
    /// (期望指纹不符抛 <see cref="IdentityRejectedException"/>)。</item>
    /// <item><see cref="NoiseInitiatorOptions.VerifyFingerprint"/>:免预置指纹——读毕第 2 条消息、对端静态密钥
    /// 已验签为真后,以实测指纹调用回调;false 抛 <see cref="NoiseFingerprintMismatchException"/>。</item>
    /// </list>
    /// <para><b>校验点位置(两种模式一致,earliest-safe)</b>:都在收到响应消息 2、验出对端身份之后,<b>发出第 3 条
    /// 消息之前</b>——被拒对端拿不到发起方静态密钥与身份绑定,自身身份不泄露给不可信对端;失败沿既有握手失败链
    /// 关闭传输,无半成品会话。回调异常原样上抛并断链(与响应方准入谓词同纪律)。</para>
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="options"/> 的两种模式同时给出或都不给。</exception>
    /// <exception cref="IdentityRejectedException">精确钉扎模式:响应方指纹与期望不符。</exception>
    /// <exception cref="NoiseFingerprintMismatchException">免预置模式:校验回调对实测指纹返回 false。</exception>
    /// <exception cref="NoiseProtocolException">握手消息认证 / 结构非法、对端中途关闭、响应方签名无效。</exception>
    public static Task<SessionCrypto> InitiatorAsync(
        Stream transport,
        NodeIdentity identity,
        NoiseInitiatorOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(options);
        NoiseInitiatorOptions.ValidateExactlyOne(options.ExpectedFingerprint, options.VerifyFingerprint);
        if (options.ExpectedFingerprint is { } expectedFingerprint)
            return InitiatorAsync(transport, identity, expectedFingerprint, cancellationToken);

        var verifyFingerprint = options.VerifyFingerprint!;
        return RunAsync(
            transport, isInitiator: true, identity.X25519StaticPrivate,
            new Ed25519IdentityBinding(identity, measuredFingerprint => verifyFingerprint(measuredFingerprint)
                ? true
                : throw new NoiseFingerprintMismatchException(
                    $"对端实测指纹 {measuredFingerprint} 未通过发起方校验(免预置指纹模式),拒绝握手并关闭连接。",
                    measuredFingerprint)), cancellationToken);
    }

    /// <summary>
    /// 响应方握手:<paramref name="acceptedFingerprints"/> 是本端信任的发起方指纹集合(空集合 = 尚未信任任何设备,一律拒绝)。
    /// 读毕第 3 条消息即验证发起方身份绑定与指纹;指纹不在集合内抛 <see cref="IdentityRejectedException"/> 并关闭连接。
    /// </summary>
    /// <exception cref="IdentityRejectedException">发起方指纹不在 <paramref name="acceptedFingerprints"/> 内。</exception>
    /// <exception cref="NoiseProtocolException">握手消息认证 / 结构非法、对端中途关闭、发起方签名无效。</exception>
    public static Task<SessionCrypto> ResponderAsync(
        Stream transport,
        NodeIdentity identity,
        IReadOnlyCollection<string> acceptedFingerprints,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(acceptedFingerprints);
        ValidateTransport(transport);
        var accepted = new string[acceptedFingerprints.Count];
        var index = 0;
        foreach (var fingerprint in acceptedFingerprints)
            accepted[index++] = NoiseFingerprint.Normalize(fingerprint, $"{nameof(acceptedFingerprints)}[{index}]");
        return RunAsync(
            transport, isInitiator: false, identity.X25519StaticPrivate,
            new Ed25519IdentityBinding(identity, accepted), cancellationToken);
    }

    /// <summary>
    /// 响应方握手(M2-T7 裁定 Option A,准入谓词重载):<paramref name="admissionPredicate"/> 决定<b>已验签</b>的发起方指纹
    /// 是否准入会话。返回 false 与列表重载的「指纹不在集合内」同式——抛 <see cref="IdentityRejectedException"/>
    /// 并关闭连接(fail-closed,无会话无通道);返回 true 即确立会话,信任决策(如 TOFU 询问)由调用方在会话确立后完成。
    /// <para>谓词只在<b>签名验证通过之后</b>被咨询(入参为已归一化的小写指纹),绝不替代验签;谓词抛出的异常原样上抛,
    /// 传输同样被关闭,不留可用连接。</para>
    /// </summary>
    /// <exception cref="IdentityRejectedException"><paramref name="admissionPredicate"/> 对发起方指纹返回 false。</exception>
    /// <exception cref="NoiseProtocolException">握手消息认证 / 结构非法、对端中途关闭、发起方签名无效。</exception>
    public static Task<SessionCrypto> ResponderAsync(
        Stream transport,
        NodeIdentity identity,
        Func<string, bool> admissionPredicate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(admissionPredicate);
        ValidateTransport(transport);
        return RunAsync(
            transport, isInitiator: false, identity.X25519StaticPrivate,
            new Ed25519IdentityBinding(identity, admissionPredicate), cancellationToken);
    }

    private static void ValidateTransport(Stream transport)
    {
        if (!transport.CanRead || !transport.CanWrite)
            throw new ArgumentException("握手传输必须是可读写的双工流。", nameof(transport));
    }

    /// <summary>
    /// 握手主流程(两个公共入口与测试共用;身份绑定以缝注入,流氓对端测试借此篡改 payload 而其余协议栈真实)。
    /// 任何失败都先关闭传输再抛出。
    /// </summary>
    internal static async Task<SessionCrypto> RunAsync(
        Stream transport,
        bool isInitiator,
        ReadOnlyMemory<byte> staticPrivate,
        INoiseIdentityBinding binding,
        CancellationToken cancellationToken)
    {
        try
        {
            using var handshake = new NoiseXxHandshake(isInitiator, staticPrivate);
            var remoteFingerprint = isInitiator
                ? await RunInitiatorAsync(transport, handshake, binding, cancellationToken)
                : await RunResponderAsync(transport, handshake, binding, cancellationToken);
            return SplitToSession(handshake, isInitiator, remoteFingerprint);
        }
        catch (EndOfStreamException exception)
        {
            // 对端在握手完成前关闭连接:与主动拒绝、网络中断不作区分,一律按协议失败 fail-closed
            CloseQuietly(transport);
            throw new NoiseProtocolException("对端在握手完成前关闭连接(握手消息被截断),握手失败。", exception);
        }
        catch
        {
            CloseQuietly(transport); // 握手失败即关闭传输:不留可用连接(绝无明文兜底)
            throw;
        }
    }

    /// <summary>发起方:-&gt; e;读 &lt;- e, ee, s, es 并验证响应方身份绑定(未通过则不发第 3 条消息);-&gt; s, se。</summary>
    private static async Task<string> RunInitiatorAsync(
        Stream transport, NoiseXxHandshake handshake, INoiseIdentityBinding binding, CancellationToken cancellationToken)
    {
        await WriteHandshakeMessageAsync(transport, handshake.WriteMessage(ReadOnlySpan<byte>.Empty), Message1Length, cancellationToken);

        // 先取「该消息前的 transcript hash」,读毕再验证响应方身份绑定
        var hashBeforeMessage2 = handshake.TranscriptHash.ToArray();
        var message2 = new byte[Message2Length];
        await transport.ReadExactlyAsync(message2, cancellationToken);
        var remoteFingerprint = binding.VerifyPayload(handshake.ReadMessage(message2), hashBeforeMessage2);

        // 签名对象 = 协议名 ‖ 本消息前的 transcript hash
        var bindingPayload = binding.CreatePayload(handshake.TranscriptHash);
        await WriteHandshakeMessageAsync(transport, handshake.WriteMessage(bindingPayload), Message3Length, cancellationToken);
        return remoteFingerprint;
    }

    /// <summary>响应方:读 -&gt; e(payload 必须为空);&lt;- e, ee, s, es;读 -&gt; s, se 并验证发起方身份绑定。</summary>
    private static async Task<string> RunResponderAsync(
        Stream transport, NoiseXxHandshake handshake, INoiseIdentityBinding binding, CancellationToken cancellationToken)
    {
        var message1 = new byte[Message1Length];
        await transport.ReadExactlyAsync(message1, cancellationToken);
        if (handshake.ReadMessage(message1).Length != 0)
            throw new NoiseProtocolException("握手消息 1(-> e)的 payload 应为空。");

        // 签名对象 = 协议名 ‖ 本消息前的 transcript hash
        var bindingPayload = binding.CreatePayload(handshake.TranscriptHash);
        await WriteHandshakeMessageAsync(transport, handshake.WriteMessage(bindingPayload), Message2Length, cancellationToken);

        // 先取「该消息前的 transcript hash」,读毕再验证发起方身份绑定
        var hashBeforeMessage3 = handshake.TranscriptHash.ToArray();
        var message3 = new byte[Message3Length];
        await transport.ReadExactlyAsync(message3, cancellationToken);
        return binding.VerifyPayload(handshake.ReadMessage(message3), hashBeforeMessage3);
    }

    private static SessionCrypto SplitToSession(NoiseXxHandshake handshake, bool isInitiator, string remoteFingerprint)
    {
        var keys = handshake.Split();
        try
        {
            return new SessionCrypto(keys.InitiatorToResponder, keys.ResponderToInitiator, isInitiator, remoteFingerprint);
        }
        finally
        {
            // 会话持有自己的副本;握手侧的 split 密钥用毕即清
            CryptographicOperations.ZeroMemory(keys.InitiatorToResponder);
            CryptographicOperations.ZeroMemory(keys.ResponderToInitiator);
        }
    }

    private static async Task WriteHandshakeMessageAsync(
        Stream transport, byte[] message, int expectedLength, CancellationToken cancellationToken)
    {
        if (message.Length != expectedLength)
            throw new InvalidOperationException($"握手消息长度 {message.Length} 与协议定长 {expectedLength} 不符(实现缺陷)。");
        await transport.WriteAsync(message, cancellationToken);
        await transport.FlushAsync(cancellationToken); // 经带缓冲的传输包装时不至于握手互相等待
    }

    private static void CloseQuietly(Stream transport)
    {
        try
        {
            transport.Dispose();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // 关闭失败不掩盖握手的原始失败
        }
    }

}

/// <summary>
/// 身份绑定(M2-D)的生成与验证缝:第 2 / 3 条握手消息的 payload = <c>[32B Ed25519 公钥][64B 签名]</c>,
/// 签名对象 = 协议名 ASCII ‖ 该消息前的 transcript hash。生产实现为 <see cref="Ed25519IdentityBinding"/>;
/// 以缝注入是为了让测试在其余协议栈完全真实的前提下只篡改 payload,证明验签环节确实把关。
/// </summary>
internal interface INoiseIdentityBinding
{
    /// <summary>生成本端的身份绑定 payload。</summary>
    byte[] CreatePayload(ReadOnlySpan<byte> transcriptHashBefore);

    /// <summary>验证对端 payload:先验签(失败抛 <see cref="NoiseProtocolException"/>),再比对信任指纹(失败抛 <see cref="IdentityRejectedException"/>);返回已认证的对端指纹。</summary>
    string VerifyPayload(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> transcriptHashBefore);
}

/// <summary>
/// Ed25519 身份绑定:用 <see cref="NodeIdentity"/> 的 Ed25519 seed 对「协议名 ‖ transcript hash」签名;
/// 验证用 payload 内出示的公钥,再按指纹比对信任集合(十六进制大小写不敏感,已归一化为小写)。
/// X25519 静态密钥为身份文件的伴生密钥,其归属由本签名锁定。
/// <para>M2-T7 裁定 Option A:信任判定可改由准入谓词承担(见谓词构造);两种形态都只在验签通过之后才做判定。</para>
/// </summary>
internal sealed class Ed25519IdentityBinding : INoiseIdentityBinding
{
    private const int PublicKeyLength = 32;

    private const int SignatureLength = 64;

    private static readonly byte[] ProtocolNameAscii = Encoding.ASCII.GetBytes(NoiseHandshake.ProtocolName);

    private readonly NodeIdentity _identity;
    private readonly IReadOnlySet<string> _trustedFingerprints;

    /// <summary>准入谓词(null = 列表成员判定,既有语义)。</summary>
    private readonly Func<string, bool>? _admissionPredicate;

    internal Ed25519IdentityBinding(NodeIdentity identity, IEnumerable<string> trustedFingerprints)
    {
        _identity = identity;
        _trustedFingerprints = new HashSet<string>(trustedFingerprints, StringComparer.Ordinal);
    }

    /// <summary>准入谓词形态:验签通过后交由 <paramref name="admissionPredicate"/> 判定是否准入(信任决策前移到调用方)。</summary>
    internal Ed25519IdentityBinding(NodeIdentity identity, Func<string, bool> admissionPredicate)
    {
        _identity = identity;
        _trustedFingerprints = new HashSet<string>(StringComparer.Ordinal);
        _admissionPredicate = admissionPredicate;
    }

    public byte[] CreatePayload(ReadOnlySpan<byte> transcriptHashBefore)
    {
        var signed = SignedObject(transcriptHashBefore);
        using var signingKey = Key.Import(SignatureAlgorithm.Ed25519, _identity.Ed25519Seed, KeyBlobFormat.RawPrivateKey);
        var signature = SignatureAlgorithm.Ed25519.Sign(signingKey, signed);
        return [.. _identity.Ed25519PublicKey, .. signature];
    }

    public string VerifyPayload(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> transcriptHashBefore)
    {
        if (payload.Length != PublicKeyLength + SignatureLength)
            throw new NoiseProtocolException(
                $"身份绑定 payload 长度应为 {PublicKeyLength + SignatureLength} 字节({PublicKeyLength} 公钥 + {SignatureLength} 签名),实际 {payload.Length}。");

        var publicKey = payload[..PublicKeyLength];
        var fingerprint = NodeFingerprint.Compute(publicKey);
        if (!Verify(publicKey, SignedObject(transcriptHashBefore), payload[PublicKeyLength..]))
            throw new NoiseProtocolException(
                $"对端出示指纹 {fingerprint} 的身份签名验证失败(公钥与签名不匹配,或签名对象非本会话 transcript)。");

        if (_admissionPredicate is { } isAdmitted)
        {
            if (isAdmitted(fingerprint))
                return fingerprint;

            throw new IdentityRejectedException(
                $"对端指纹 {fingerprint} 未获准入(准入谓词未放行),拒绝握手并关闭连接。", fingerprint);
        }

        if (_trustedFingerprints.Contains(fingerprint))
            return fingerprint;

        // 单一期望指纹(发起方)时在消息中给出,便于发现「连错设备 / 遭遇中间人」
        var expectation = _trustedFingerprints.Count == 1
            ? $"(期望指纹 {_trustedFingerprints.Single()})"
            : $"(信任列表共 {_trustedFingerprints.Count} 项)";
        throw new IdentityRejectedException($"对端指纹 {fingerprint} 不受信任{expectation},拒绝握手并关闭连接。", fingerprint);
    }

    /// <summary>签名对象:协议名 ASCII(32 字节)‖ transcript hash(32 字节)。</summary>
    private static byte[] SignedObject(ReadOnlySpan<byte> transcriptHashBefore) => [.. ProtocolNameAscii, .. transcriptHashBefore];

    private static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> signed, ReadOnlySpan<byte> signature)
    {
        try
        {
            var key = PublicKey.Import(SignatureAlgorithm.Ed25519, publicKey, KeyBlobFormat.RawPublicKey);
            return SignatureAlgorithm.Ed25519.Verify(key, signed, signature);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            return false; // 非法公钥 / 签名编码 = 验证失败
        }
    }
}

/// <summary>
/// 规范 §5.1 CipherState + §5.2 SymmetricState(握手期单实例):链密钥 ck、握手 hash h、密钥 k 与计数器 n。
/// hash 函数固定 SHA-256(HASHLEN = 32)。实现逐条对照规范伪码,正确性由官方规范向量逐字节钉死。
/// </summary>
internal sealed class NoiseSymmetricState : IDisposable
{
    private readonly byte[] _chainingKey = new byte[NoisePrimitives.KeyLength];
    private byte[] _hash;
    private byte[]? _key;
    private ulong _nonce;

    /// <summary>InitializeSymmetric(protocol_name) 后 MixHash(prologue)。协议名不超过 HASHLEN 时直接零填充为 h,否则 h = HASH(协议名);ck = h。</summary>
    internal NoiseSymmetricState(ReadOnlySpan<byte> protocolName, ReadOnlySpan<byte> prologue)
    {
        _hash = new byte[NoisePrimitives.KeyLength];
        if (protocolName.Length <= _hash.Length)
            protocolName.CopyTo(_hash);
        else
            _hash = SHA256.HashData(protocolName);
        _hash.CopyTo(_chainingKey);
        MixHash(prologue);
    }

    /// <summary>当前握手 hash h;在处理某条消息之前取值即「该消息前的 transcript hash」。</summary>
    internal ReadOnlySpan<byte> Hash => _hash;

    /// <summary>HasKey():密钥 k 是否已初始化。</summary>
    internal bool HasKey => _key is not null;

    /// <summary>MixHash(data):h = HASH(h ‖ data)。</summary>
    internal void MixHash(ReadOnlySpan<byte> data)
    {
        using var hasher = System.Security.Cryptography.IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(_hash);
        hasher.AppendData(data);
        _hash = hasher.GetHashAndReset();
    }

    /// <summary>MixKey(ikm):ck, temp_k = HKDF(ck, ikm, 2);InitializeKey(temp_k)。</summary>
    internal void MixKey(ReadOnlySpan<byte> inputKeyMaterial)
    {
        Span<byte> output = stackalloc byte[2 * NoisePrimitives.KeyLength];
        NoisePrimitives.Hkdf(_chainingKey, inputKeyMaterial, ReadOnlySpan<byte>.Empty, output);
        output[..NoisePrimitives.KeyLength].CopyTo(_chainingKey);
        InitializeKey(output[NoisePrimitives.KeyLength..]);
    }

    /// <summary>EncryptAndHash(plaintext):ciphertext = EncryptWithAd(h, plaintext),MixHash(ciphertext)。k 为空时原样返回明文。</summary>
    internal byte[] EncryptAndHash(ReadOnlySpan<byte> plaintext)
    {
        var ciphertext = new byte[plaintext.Length + (_key is null ? 0 : NoisePrimitives.TagLength)];
        if (_key is null)
            plaintext.CopyTo(ciphertext);
        else
            NoisePrimitives.Encrypt(_key, _nonce++, _hash, plaintext, ciphertext);
        MixHash(ciphertext);
        return ciphertext;
    }

    /// <summary>DecryptAndHash(ciphertext):plaintext = DecryptWithAd(h, ciphertext),MixHash(ciphertext)。k 为空时原样返回。</summary>
    /// <exception cref="NoiseProtocolException">密文短于 tag,或认证失败(此时 n 不递增,规范 §5.1)。</exception>
    internal byte[] DecryptAndHash(ReadOnlySpan<byte> ciphertext)
    {
        byte[] plaintext;
        if (_key is null)
        {
            plaintext = ciphertext.ToArray();
        }
        else
        {
            if (ciphertext.Length < NoisePrimitives.TagLength)
                throw new NoiseProtocolException("握手消息结构非法:加密字段短于 16 字节 tag。");
            try
            {
                plaintext = NoisePrimitives.Decrypt(_key, _nonce, _hash, ciphertext);
            }
            catch (AuthenticationTagMismatchException exception)
            {
                throw new NoiseProtocolException("握手消息认证失败(消息被篡改、截断或与本次握手不匹配)。", exception);
            }
            _nonce++;
        }
        MixHash(ciphertext);
        return plaintext;
    }

    /// <summary>Split():temp_k1, temp_k2 = HKDF(ck, 空, 2)。</summary>
    internal NoiseTransportKeys Split()
    {
        Span<byte> output = stackalloc byte[2 * NoisePrimitives.KeyLength];
        NoisePrimitives.Hkdf(_chainingKey, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty, output);
        return new NoiseTransportKeys(
            output[..NoisePrimitives.KeyLength].ToArray(), output[NoisePrimitives.KeyLength..].ToArray());
    }

    private void InitializeKey(ReadOnlySpan<byte> key)
    {
        _key ??= new byte[NoisePrimitives.KeyLength];
        key.CopyTo(_key);
        _nonce = 0;
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_chainingKey);
        if (_key is not null)
            CryptographicOperations.ZeroMemory(_key);
    }
}

/// <summary>
/// 规范 §5.3 HandshakeState 的 XX 实例:按令牌表 <c>[e] / [e, ee, s, es] / [s, se]</c> 处理三条消息。
/// DH 为 X25519(NSec);临时密钥默认取自 in-box 随机源,规范向量测试可注入确定性临时私钥与 prologue。
/// </summary>
internal sealed class NoiseXxHandshake : IDisposable
{
    private static readonly string[][] Messages = [["e"], ["e", "ee", "s", "es"], ["s", "se"]];

    private readonly NoiseSymmetricState _symmetric;
    private readonly bool _isInitiator;
    private readonly Key _static;
    private Key? _ephemeral;
    private PublicKey? _remoteStatic;
    private PublicKey? _remoteEphemeral;
    private int _nextMessage;

    internal NoiseXxHandshake(
        bool isInitiator,
        ReadOnlyMemory<byte> staticPrivate,
        ReadOnlyMemory<byte>? ephemeralPrivate = null,
        ReadOnlyMemory<byte> prologue = default)
    {
        _isInitiator = isInitiator;
        _static = Key.Import(KeyAgreementAlgorithm.X25519, staticPrivate.Span, KeyBlobFormat.RawPrivateKey);
        try
        {
            if (ephemeralPrivate is { } deterministic)
                _ephemeral = Key.Import(KeyAgreementAlgorithm.X25519, deterministic.Span, KeyBlobFormat.RawPrivateKey);
            _symmetric = new NoiseSymmetricState(Encoding.ASCII.GetBytes(NoiseHandshake.ProtocolName), prologue.Span);
        }
        catch
        {
            _static.Dispose();
            _ephemeral?.Dispose();
            throw;
        }
    }

    /// <summary>三条消息是否都已处理(此时才可 <see cref="Split"/>)。</summary>
    internal bool IsComplete => _nextMessage >= Messages.Length;

    /// <summary>当前 transcript hash(该消息前 / 后的 h,取决于在处理消息之前还是之后取值)。</summary>
    internal ReadOnlySpan<byte> TranscriptHash => _symmetric.Hash;

    /// <summary>WriteMessage(payload):按模式取下一条消息,逐令牌处理后追加 EncryptAndHash(payload)。</summary>
    internal byte[] WriteMessage(ReadOnlySpan<byte> payload)
    {
        var buffer = new ArrayBufferWriter<byte>();
        foreach (var token in TakePattern())
        {
            switch (token)
            {
                case "e":
                    _ephemeral ??= GenerateEphemeral();
                    var ephemeralPublic = _ephemeral.PublicKey.Export(KeyBlobFormat.RawPublicKey);
                    buffer.Write(ephemeralPublic);
                    _symmetric.MixHash(ephemeralPublic);
                    break;
                case "s":
                    buffer.Write(_symmetric.EncryptAndHash(_static.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
                    break;
                default:
                    MixSharedKey(token);
                    break;
            }
        }
        buffer.Write(_symmetric.EncryptAndHash(payload));
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>ReadMessage(message):按模式取下一条消息,逐令牌消费,余下字节即 payload 密文。</summary>
    /// <exception cref="NoiseProtocolException">消息结构非法(字节不足)或认证失败。</exception>
    internal byte[] ReadMessage(ReadOnlySpan<byte> message)
    {
        var remaining = message;
        foreach (var token in TakePattern())
        {
            switch (token)
            {
                case "e":
                    remaining = Take(remaining, NoiseHandshake.DhLength, out var ephemeralBytes);
                    _remoteEphemeral = ImportPublic(ephemeralBytes);
                    _symmetric.MixHash(ephemeralBytes);
                    break;
                case "s":
                    remaining = Take(
                        remaining,
                        _symmetric.HasKey ? NoiseHandshake.EncryptedStaticLength : NoiseHandshake.DhLength,
                        out var staticCiphertext);
                    _remoteStatic = ImportPublic(_symmetric.DecryptAndHash(staticCiphertext));
                    break;
                default:
                    MixSharedKey(token);
                    break;
            }
        }
        return _symmetric.DecryptAndHash(remaining);
    }

    /// <summary>握手完成后 split:返回 (c1 = 发起方→响应方, c2 = 响应方→发起方)。</summary>
    internal NoiseTransportKeys Split() =>
        IsComplete ? _symmetric.Split() : throw new InvalidOperationException("握手尚未完成,不能 Split。");

    private string[] TakePattern()
    {
        if (_nextMessage >= Messages.Length)
            throw new InvalidOperationException("握手已完成,不再有待处理的消息模式。");
        return Messages[_nextMessage++];
    }

    /// <summary>令牌 → DH 组合(规范 §5.3):ee = DH(e, re);es = 发起方 DH(e, rs) / 响应方 DH(s, re);se = 发起方 DH(s, re) / 响应方 DH(e, rs)。</summary>
    private byte[] Agree(string token) => token switch
    {
        "ee" => Agree(Require(_ephemeral, "e"), Require(_remoteEphemeral, "re")),
        "es" => _isInitiator
            ? Agree(Require(_ephemeral, "e"), Require(_remoteStatic, "rs"))
            : Agree(Require(_static, "s"), Require(_remoteEphemeral, "re")),
        "se" => _isInitiator
            ? Agree(Require(_static, "s"), Require(_remoteEphemeral, "re"))
            : Agree(Require(_ephemeral, "e"), Require(_remoteStatic, "rs")),
        _ => throw new InvalidOperationException($"XX 模式不含令牌 {token}。"),
    };

    /// <summary>MixKey(DH(...)):DH 输出是秘密材料,混入链密钥后立即清零。</summary>
    private void MixSharedKey(string token)
    {
        var sharedSecret = Agree(token);
        _symmetric.MixKey(sharedSecret);
        CryptographicOperations.ZeroMemory(sharedSecret);
    }

    /// <summary>X25519 DH。对端公钥为低阶点时 NSec 返回 null(规范 §12.1 允许以报错代替全零输出)→ 握手失败。</summary>
    private static byte[] Agree(Key local, PublicKey remote)
    {
        var parameters = new SharedSecretCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport };
        using var shared = KeyAgreementAlgorithm.X25519.Agree(local, remote, in parameters);
        return shared is null
            ? throw new NoiseProtocolException("X25519 共享秘密为全零(对端公钥为低阶点),握手失败。")
            : shared.Export(SharedSecretBlobFormat.RawSharedSecret);
    }

    private static T Require<T>(T? key, string name) where T : class =>
        key ?? throw new InvalidOperationException($"XX 模式违约:令牌处理时 {name} 尚未就绪(实现缺陷)。");

    private static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> source, int length, out ReadOnlySpan<byte> taken)
    {
        if (source.Length < length)
            throw new NoiseProtocolException($"握手消息结构非法:还需 {length} 字节,仅剩 {source.Length} 字节。");
        taken = source[..length];
        return source[length..];
    }

    private static PublicKey ImportPublic(ReadOnlySpan<byte> publicKey)
    {
        try
        {
            return PublicKey.Import(KeyAgreementAlgorithm.X25519, publicKey, KeyBlobFormat.RawPublicKey);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            throw new NoiseProtocolException("对端 X25519 公钥编码非法。", exception);
        }
    }

    private static Key GenerateEphemeral()
    {
        Span<byte> privateKey = stackalloc byte[NoiseHandshake.DhLength];
        RandomNumberGenerator.Fill(privateKey); // in-box 随机源:每次握手新鲜临时密钥(前向保密前提)
        try
        {
            return Key.Import(KeyAgreementAlgorithm.X25519, privateKey, KeyBlobFormat.RawPrivateKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
        }
    }

    public void Dispose()
    {
        _static.Dispose(); // NSec 的 PublicKey 不是 IDisposable(无秘密材料)
        _ephemeral?.Dispose();
        _symmetric.Dispose();
    }
}
