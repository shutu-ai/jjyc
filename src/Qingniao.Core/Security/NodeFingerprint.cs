using System.Security.Cryptography;

namespace Qingniao.Core.Security;

/// <summary>
/// 节点指纹的唯一公式点(M3A-T2 指纹公式归一):指纹 = SHA-256(Ed25519 公钥) 前 16 个 hex 字符(小写)。
/// <see cref="Qingniao.Core.Identity.NodeIdentity"/> 的 <c>Fingerprint</c> 由本公式派生,与 TrustList
/// 所存/所比对的指纹串同源(三来源一个公式);M3A-T4/T8/T10 的 known-hosts / devices 持久化与指纹展示
/// 一律经本类计算,不得各自手写公式。
/// </summary>
public static class NodeFingerprint
{
    /// <summary>指纹长度(16 个小写 hex 字符)。</summary>
    public const int HexLength = 16;

    /// <summary>节点指纹 = SHA-256(<paramref name="ed25519PublicKey"/>) 前 <see cref="HexLength"/> 个 hex 字符(小写)。</summary>
    public static string Compute(ReadOnlySpan<byte> ed25519PublicKey) =>
        Convert.ToHexString(SHA256.HashData(ed25519PublicKey))[..HexLength].ToLowerInvariant();
}
