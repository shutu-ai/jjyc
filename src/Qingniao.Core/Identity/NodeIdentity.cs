using System.Security.Cryptography;
using NSec.Cryptography;
using Qingniao.Core.Security;

namespace Qingniao.Core.Identity;

/// <summary>
/// 应用层节点身份(M2-T2):Ed25519 长期签名密钥(seed + 公钥)+ X25519 静态密钥交换私钥 + 指纹。
/// 指纹 = SHA-256(<see cref="Ed25519PublicKey"/>) 前 16 个 hex 字符(小写),经 <see cref="NodeFingerprint"/>
/// 计算(M3A-T2 公式归一:与 TrustList 所存指纹、T4/T8/T10 的 known-hosts / devices 展示同一公式),
/// 本身不含任何私钥材料。公共接口保持 <c>byte[]</c> 形状;Ed25519/X25519 原语经 NSec(libsodium 绑定)
/// 实现——裁定 R-M2-1(2026-12-17 实测门):net10.0 in-box 无 Ed25519/X25519(typeof 探针 CS0234),
/// NSec 类型只存在于实现内部,不出现在公共签名中。
/// </summary>
public sealed class NodeIdentity
{
    /// <summary>Ed25519 seed 长度(字节)。</summary>
    public const int Ed25519SeedLength = 32;

    /// <summary>X25519 静态私钥长度(字节)。</summary>
    public const int X25519StaticPrivateLength = 32;

    private readonly byte[] _ed25519PublicKey;
    private readonly byte[] _ed25519Seed;
    private readonly byte[] _x25519StaticPrivate;

    /// <summary>节点指纹 = SHA-256(Ed25519 公钥) 前 16 个 hex 字符(小写)。</summary>
    public string Fingerprint { get; }

    /// <summary>Ed25519 公钥(32 字节),由 <see cref="Ed25519Seed"/> 确定性派生;每次返回防御性副本。</summary>
    public byte[] Ed25519PublicKey => [.. _ed25519PublicKey];

    /// <summary>Ed25519 私钥种子(32 字节;签名密钥对由其确定性派生,T3 Noise 握手签名用);每次返回防御性副本。</summary>
    public byte[] Ed25519Seed => [.. _ed25519Seed];

    /// <summary>X25519 静态私钥(32 字节,T3 Noise 握手密钥交换用);每次返回防御性副本。</summary>
    public byte[] X25519StaticPrivate => [.. _x25519StaticPrivate];

    /// <summary>
    /// 由密钥材料构造节点身份:构造即经 NSec 导入校验两段材料(fail-closed:任何实例的密钥材料
    /// 都可被算法原语直接使用)并派生公钥/指纹——不存在公钥与 seed 不一致的身份(单一事实来源)。
    /// 入参数组防御性复制;实例不可变,密钥 getter 每次返回防御性副本(M3A-T2:调用方改写返回数组
    /// 不影响实例内部,密钥材料经返回值外泄也无法被反向篡改实例)。
    /// </summary>
    /// <exception cref="ArgumentException">密钥材料长度不为 32 字节。</exception>
    public NodeIdentity(byte[] ed25519Seed, byte[] x25519StaticPrivate)
    {
        ArgumentNullException.ThrowIfNull(ed25519Seed);
        ArgumentNullException.ThrowIfNull(x25519StaticPrivate);
        ArgumentOutOfRangeException.ThrowIfNotEqual(ed25519Seed.Length, Ed25519SeedLength);
        ArgumentOutOfRangeException.ThrowIfNotEqual(x25519StaticPrivate.Length, X25519StaticPrivateLength);

        _ed25519Seed = [.. ed25519Seed];
        _x25519StaticPrivate = [.. x25519StaticPrivate];
        using var signingKey = Key.Import(SignatureAlgorithm.Ed25519, _ed25519Seed, KeyBlobFormat.RawPrivateKey);
        _ed25519PublicKey = signingKey.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        using var agreementKey = Key.Import(
            KeyAgreementAlgorithm.X25519, _x25519StaticPrivate, KeyBlobFormat.RawPrivateKey);
        Fingerprint = NodeFingerprint.Compute(_ed25519PublicKey);
    }
}
