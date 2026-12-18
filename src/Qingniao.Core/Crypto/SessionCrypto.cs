using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Qingniao.Core.Crypto;

/// <summary>
/// Noise 协议失败:握手消息认证/结构非法、握手被截断、流记录认证失败、重放或乱序、长度越界、记录数达上限等。
/// 语义:fail-closed——握手阶段即握手失败并关闭传输(绝无明文兜底);split 后即该流不可再用。
/// 消息只含可公开的诊断信息(阶段、记录序号、原因),绝不含密钥材料。
/// </summary>
public sealed class NoiseProtocolException : Exception
{
    public NoiseProtocolException(string message)
        : base(message)
    {
    }

    public NoiseProtocolException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Noise 密码函数的唯一实现点(握手对称状态与每流记录保护共用,杜绝复制粘贴的密码学代码),全部为 in-box
/// <c>System.Security.Cryptography</c>:HKDF-SHA256(RFC 5869;规范 HKDF 即 salt = chaining key、info 空)、
/// AEAD_CHACHA20_POLY1305(tag 附于密文之后)、nonce = 4 个零字节 ‖ 8 字节小端计数器(规范 §12.3)。
/// tag 校验由 in-box 原语以常量时间完成,失败抛 <see cref="AuthenticationTagMismatchException"/>,由调用方映射为协议失败。
/// </summary>
internal static class NoisePrimitives
{
    internal const int KeyLength = 32;

    internal const int TagLength = 16;

    internal const int NonceLength = 12;

    private const int NonceCounterOffset = 4;

    /// <summary>HKDF-SHA256:提取 salt、输入密钥材料与 info,展开填满 <paramref name="output"/>。</summary>
    internal static void Hkdf(
        ReadOnlySpan<byte> salt,
        ReadOnlySpan<byte> inputKeyMaterial,
        ReadOnlySpan<byte> info,
        Span<byte> output) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, inputKeyMaterial, output, salt, info);

    /// <summary>
    /// 每流密钥派生(M2-F):HKDF-SHA256(ikm = 方向主密钥,salt 空,
    /// info = [1B 方向] ‖ [1B streamKind] ‖ [8B senderStreamSeq 小端]),输出 32 字节 ChaCha20-Poly1305 密钥。
    /// </summary>
    internal static byte[] DeriveStreamKey(
        ReadOnlySpan<byte> directionMasterKey,
        byte direction,
        byte streamKind,
        ulong senderStreamSeq)
    {
        Span<byte> info = stackalloc byte[10];
        info[0] = direction;
        info[1] = streamKind;
        BinaryPrimitives.WriteUInt64LittleEndian(info[2..], senderStreamSeq);
        var key = new byte[KeyLength];
        Hkdf(ReadOnlySpan<byte>.Empty, directionMasterKey, info, key);
        return key;
    }

    /// <summary>规范 ENCRYPT:输出「密文 ‖ 16 字节 tag」写入 <paramref name="destination"/>(长度须为明文长度 + 16)。</summary>
    internal static void Encrypt(
        ReadOnlySpan<byte> key,
        ulong nonce,
        ReadOnlySpan<byte> associatedData,
        ReadOnlySpan<byte> plaintext,
        Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(destination.Length, checked(plaintext.Length + TagLength));
        Span<byte> nonceBytes = stackalloc byte[NonceLength];
        EncodeNonce(nonce, nonceBytes);
        using var cipher = new ChaCha20Poly1305(key);
        cipher.Encrypt(nonceBytes, plaintext, destination[..plaintext.Length], destination[plaintext.Length..], associatedData);
    }

    /// <summary>规范 DECRYPT:输入「密文 ‖ 16 字节 tag」;认证失败抛 <see cref="AuthenticationTagMismatchException"/>。</summary>
    internal static byte[] Decrypt(
        ReadOnlySpan<byte> key,
        ulong nonce,
        ReadOnlySpan<byte> associatedData,
        ReadOnlySpan<byte> ciphertextAndTag)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ciphertextAndTag.Length, TagLength);
        var plaintext = new byte[ciphertextAndTag.Length - TagLength];
        Span<byte> nonceBytes = stackalloc byte[NonceLength];
        EncodeNonce(nonce, nonceBytes);
        using var cipher = new ChaCha20Poly1305(key);
        cipher.Decrypt(nonceBytes, ciphertextAndTag[..^TagLength], ciphertextAndTag[^TagLength..], plaintext, associatedData);
        return plaintext;
    }

    /// <summary>nonce 编码:前 4 字节为零,后 8 字节为计数器的小端表示。</summary>
    private static void EncodeNonce(ulong nonce, Span<byte> destination)
    {
        destination.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(destination[NonceCounterOffset..], nonce);
    }
}

/// <summary>
/// Noise_XX 握手 split 后的会话密钥容器(M2-T3):持有两方向主密钥(发起方→响应方 / 响应方→发起方)与已认证的
/// 对端指纹,按流派生独立密钥——调用方经 <see cref="OpenStreamKey"/> 取 <see cref="StreamCrypto"/>(T4 的 QUIC 每流)。
/// <para>每流密钥(M2-F):<c>HKDF-SHA256(方向 split 主密钥, info = 方向 ‖ streamKind ‖ senderStreamSeq)</c>,
/// 精确布局见 <see cref="NoisePrimitives.DeriveStreamKey"/>;双方对同一流用同一组输入派生:发起方
/// <c>sending=true</c> 与响应方 <c>sending=false</c> 取同一方向主密钥。</para>
/// <para>安全语义:同一 (streamKind, senderStreamSeq, 方向) 只允许开钥一次——重复开钥会让两条流共用密钥并各自从
/// nonce 0 起步,等价于 nonce 重用(ChaCha20-Poly1305 的灾难性失效),故二次开钥抛 <see cref="NoiseProtocolException"/>;
/// <see cref="DisposeAsync"/> 后会话整体不可用(主密钥清零,已开流与后续开钥一律拒绝)。</para>
/// </summary>
public sealed class SessionCrypto : IAsyncDisposable
{
    /// <summary>方向标记(info 首字节):发起方→响应方。</summary>
    internal const byte DirectionInitiatorToResponder = 0x01;

    /// <summary>方向标记(info 首字节):响应方→发起方。</summary>
    internal const byte DirectionResponderToInitiator = 0x02;

    private readonly Lifetime _lifetime;

    /// <summary>由握手 split 密钥构造(握手状态机与规范向量测试共用)。</summary>
    internal SessionCrypto(
        ReadOnlySpan<byte> initiatorToResponder,
        ReadOnlySpan<byte> responderToInitiator,
        bool isInitiator,
        string fingerprint)
    {
        _lifetime = new Lifetime(initiatorToResponder, responderToInitiator, isInitiator);
        RemoteFingerprint = fingerprint;
    }

    /// <summary>已认证的对端节点指纹:SHA-256(对端 Ed25519 公钥) 前 16 个小写 hex 字符(与 <c>NodeIdentity.Fingerprint</c> 同式)。</summary>
    public string RemoteFingerprint { get; }

    /// <summary>
    /// 为一条流开钥(M2-F):<paramref name="sending"/> 决定方向——本端发送取「本端→对端」方向的主密钥,接收取
    /// 「对端→本端」方向;<paramref name="streamKind"/> 与 <paramref name="senderStreamSeq"/> 是流的公开标识
    /// (发端指定,收端以同值开钥)。同一流同一方向只能开钥一次。
    /// </summary>
    /// <exception cref="NoiseProtocolException">同一 (streamKind, senderStreamSeq, 方向) 重复开钥。</exception>
    /// <exception cref="ObjectDisposedException">会话已释放。</exception>
    public StreamCrypto OpenStreamKey(byte streamKind, ulong senderStreamSeq, bool sending)
    {
        var (masterKey, direction) = _lifetime.ReserveStreamKey(streamKind, senderStreamSeq, sending);
        try
        {
            return new StreamCrypto(NoisePrimitives.DeriveStreamKey(masterKey, direction, streamKind, senderStreamSeq), _lifetime);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey); // 主密钥副本用毕即清
        }
    }

    /// <summary>释放会话:主密钥清零,已开出的流与后续开钥一律不可用。幂等。</summary>
    public ValueTask DisposeAsync()
    {
        _lifetime.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>会话级共享状态(由会话与其开出的全部 <see cref="StreamCrypto"/> 共享):两方向主密钥、存活标志、已开流登记。</summary>
    internal sealed class Lifetime : IDisposable
    {
        private readonly byte[] _initiatorToResponder;
        private readonly byte[] _responderToInitiator;
        private readonly bool _isInitiator;
        private readonly object _gate = new();
        private readonly HashSet<(byte StreamKind, ulong SenderStreamSeq, bool Sending)> _opened = [];
        private volatile bool _disposed;

        internal Lifetime(ReadOnlySpan<byte> initiatorToResponder, ReadOnlySpan<byte> responderToInitiator, bool isInitiator)
        {
            _initiatorToResponder = initiatorToResponder.ToArray();
            _responderToInitiator = responderToInitiator.ToArray();
            _isInitiator = isInitiator;
        }

        /// <summary>登记一次开流并返回该方向主密钥的副本(调用方用毕清零);同一流同一方向重复开钥即拒绝。</summary>
        internal (byte[] MasterKey, byte Direction) ReserveStreamKey(byte streamKind, ulong senderStreamSeq, bool sending)
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                if (!_opened.Add((streamKind, senderStreamSeq, sending)))
                    throw new NoiseProtocolException(
                        $"流密钥重复打开:streamKind={streamKind}, senderStreamSeq={senderStreamSeq}, sending={sending}。" +
                        "同一流同一方向二次开钥会使两条流共用密钥并各自从 nonce 0 起步(等价 nonce 重用),已拒绝。");
                var towardResponder = sending == _isInitiator;
                return (
                    towardResponder ? _initiatorToResponder.ToArray() : _responderToInitiator.ToArray(),
                    towardResponder ? DirectionInitiatorToResponder : DirectionResponderToInitiator);
            }
        }

        /// <summary>会话已释放即抛(已开出的流随之不可用)。</summary>
        internal void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SessionCrypto), "会话已释放:其全部流密钥随之不可用。");
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _opened.Clear();
                CryptographicOperations.ZeroMemory(_initiatorToResponder);
                CryptographicOperations.ZeroMemory(_responderToInitiator);
            }
        }
    }
}

/// <summary>
/// 单流记录保护(Noise CipherState 的传输期形态,M2-T3/M2-F):每流独立 32 字节 ChaCha20-Poly1305 密钥 + 独立 8 字节
/// 小端计数器 nonce(左补 4 个零字节成 12 字节,规范 ChaChaPoly 编码,官方向量已验)。
/// <para>记录格式:<c>[4 字节小端明文长度][密文 + 16 字节 tag]</c>;单条明文上限 <see cref="MaxPlaintextLength"/>(1MB);
/// 每流记录数上限 <see cref="MaxRecordsPerStream"/>(2^31,无 rekey)。</para>
/// <para>失败语义(fail-closed,绝无明文兜底):长度越界(发送明文超上限 / 声明长度与记录不符 / 超上限)、认证失败、
/// 重放或乱序(计数器只前进,重复与错位的记录必然认证失败)、记录数达上限 → 抛 <see cref="NoiseProtocolException"/>
/// 并立即清零流密钥,该流此后任何调用同样抛出;所属会话释放后抛 <see cref="ObjectDisposedException"/>。
/// 并发置死同样不留窗口:<see cref="Protect"/> 在加密之后复查存活,若期间该流已被置死(密钥已就地清零),
/// 则丢弃记录并抛出,绝不返回在全零密钥下加密的记录。</para>
/// <para>并发:<see cref="Protect"/>/<see cref="Unprotect"/> 可多线程调用,nonce 经原子预留绝不重用;并发 Protect
/// 的记录先后顺序由调用方保证(流内必须按生成顺序发送)。</para>
/// </summary>
public sealed class StreamCrypto
{
    /// <summary>单条记录明文上限(字节):1MB = 1024 × 1024。</summary>
    public const int MaxPlaintextLength = 1024 * 1024;

    /// <summary>每流记录数上限(2^31,无 rekey):达到后 Protect / Unprotect 一律拒绝。</summary>
    public const ulong MaxRecordsPerStream = 1UL << 31;

    /// <summary>记录头:4 字节小端明文长度。</summary>
    internal const int LengthPrefixLength = 4;

    /// <summary>记录固定开销:长度前缀 + 16 字节 tag。</summary>
    internal const int OverheadLength = LengthPrefixLength + NoisePrimitives.TagLength;

    private readonly byte[] _key;
    private readonly SessionCrypto.Lifetime? _session;
    private ulong _nextNonce;
    private int _dead;

    /// <summary>
    /// 由 32 字节密钥构造(会话开钥与规范向量测试共用);<paramref name="initialNonce"/> 仅供上限边界测试预设计数器。
    /// 入参数组防御性复制:流死亡时只清零自有副本。
    /// </summary>
    internal StreamCrypto(byte[] key, SessionCrypto.Lifetime? session, ulong initialNonce = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(key.Length, NoisePrimitives.KeyLength);
        _key = [.. key];
        _session = session;
        _nextNonce = initialNonce;
    }

    /// <summary>加密一条记录:返回 <c>[4 字节小端明文长度][密文 + tag]</c>。</summary>
    /// <exception cref="NoiseProtocolException">明文超过 1MB、记录数达上限,或该流 / 会话已不可用。</exception>
    public byte[] Protect(ReadOnlyMemory<byte> plaintext)
    {
        EnsureUsable();
        // 明文跨度刻意在存活检查之后才取:这也是「加密期间流被置死」回归测试的确定性注入点(I-1)
        var plain = plaintext.Span;
        if (plain.Length > MaxPlaintextLength)
            Die($"Protect 明文 {plain.Length} 字节超过单条记录上限 {MaxPlaintextLength} 字节(1MB)。");

        var nonce = ReserveNonce();
        var record = new byte[OverheadLength + plain.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(record, (uint)plain.Length);
        NoisePrimitives.Encrypt(_key, nonce, associatedData: ReadOnlySpan<byte>.Empty, plain, record.AsSpan(LengthPrefixLength));

        // 加密后的存活复查(I-1):并发线程可能在上面的存活检查之后调用 Die 并就地清零流密钥——
        // 那样这条记录是在全零密钥下加密的,任何人都能解开,绝不能返回。
        // Die 先置死再清零,且置死与本次复查都是全栅栏:凡读到被清零密钥的线程,这里必能看到死亡标志。
        if (Interlocked.CompareExchange(ref _dead, 0, 0) != 0)
        {
            CryptographicOperations.ZeroMemory(record);
            throw new NoiseProtocolException("该流在加密期间已因协议失败不可用(fail-closed,绝无明文兜底),本次记录已丢弃。");
        }
        return record;
    }

    /// <summary>解密一条记录:校验声明长度后认证解密,返回明文。</summary>
    /// <exception cref="NoiseProtocolException">记录截断 / 长度不符 / 超上限、认证失败(含重放与乱序)、记录数达上限,或该流 / 会话已不可用。</exception>
    public byte[] Unprotect(ReadOnlyMemory<byte> record)
    {
        var span = record.Span;
        EnsureUsable();
        if (span.Length < OverheadLength)
            Die($"Unprotect 记录仅 {span.Length} 字节,短于最小记录长度 {OverheadLength}。");

        var declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(span);
        if (declaredLength > MaxPlaintextLength)
            Die($"Unprotect 声明明文长度 {declaredLength} 超过单条记录上限 {MaxPlaintextLength} 字节(1MB)。");
        if (span.Length != OverheadLength + (long)declaredLength)
            Die($"Unprotect 记录实际 {span.Length} 字节,与声明长度 {declaredLength} 不符。");

        var nonce = ReserveNonce();
        try
        {
            // 解密侧无需加密后那种存活复查:被清零或撕裂的密钥必然通不过 tag 校验,不可能交出明文
            return NoisePrimitives.Decrypt(_key, nonce, ReadOnlySpan<byte>.Empty, span[LengthPrefixLength..]);
        }
        catch (AuthenticationTagMismatchException exception)
        {
            // 计数器只前进:重复投递(重放)或错位(乱序)的记录在这里认证失败
            Die($"Unprotect 第 {nonce + 1} 条记录认证失败(密文 / tag 被篡改,或记录重放、乱序)。", exception);
            throw; // 不可达:Die 必抛
        }
    }

    /// <summary>原子预留下一个 nonce;达到每流上限即失败。</summary>
    private ulong ReserveNonce()
    {
        var nonce = Interlocked.Increment(ref _nextNonce) - 1;
        if (nonce >= MaxRecordsPerStream)
            Die($"记录数已达每流上限 {MaxRecordsPerStream}(2^31,无 rekey),拒绝继续使用该流。");
        return nonce;
    }

    private void EnsureUsable()
    {
        _session?.ThrowIfDisposed();
        if (Volatile.Read(ref _dead) != 0)
            throw new NoiseProtocolException("该流已因协议失败不可再用(fail-closed,绝无明文兜底)。");
    }

    /// <summary>
    /// 协议失败:置死该流并清零流密钥,随后抛出。置死用全栅栏(Interlocked),保证其它线程不会先看到被清零的密钥、
    /// 后看到死亡标志——<see cref="Protect"/> 的加密后复查正是以此把「并发置死」的窗口关死。
    /// </summary>
    private void Die(string message, Exception? innerException = null)
    {
        Interlocked.Exchange(ref _dead, 1);
        CryptographicOperations.ZeroMemory(_key);
        throw new NoiseProtocolException(message, innerException);
    }
}
