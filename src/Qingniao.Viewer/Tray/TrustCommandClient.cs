namespace Qingniao.Viewer.Tray;

/// <summary>信任列表的一个条目(M3A-T12,trust-list-result 的解出结果)。</summary>
/// <param name="Fingerprint">设备指纹全串(16 个十六进制字符,小写)。</param>
/// <param name="DisplayName">显示名(拒绝条目可为空字符串)。</param>
/// <param name="IsDenied">是否在拒绝(拉黑)表;false = 受信表。同一个指纹只会在其中一表。</param>
public sealed record TrustEntryDto(string Fingerprint, string DisplayName, bool IsDenied);

/// <summary>
/// 服务状态快照(M3A-T12 R17,status-result 的解出结果):托盘 Active(会话中)/ Degraded 图标的数据源。
/// </summary>
/// <param name="MeshState">
/// mesh 子系统状态名(Starting/Active/Degraded/Stopped;字符串跨进程);null = 服务侧 mesh 运行时未接线
/// (测试缝)——按「未知」呈现,不推断为健康。
/// </param>
/// <param name="Reason">进入 Degraded 的原因(仅 Degraded 态非 null)。</param>
/// <param name="SessionActive">是否有会话正在进行(服务侧协调器状态,安全攸关事实)。</param>
public sealed record ServiceStatusDto(string? MeshState, string? Reason, bool SessionActive)
{
    /// <summary>mesh 是否处于降级态(托盘 Degraded 图标的输入;仅与字符串「Degraded」精确相等,未知状态不算降级)。</summary>
    public bool MeshDegraded => string.Equals(MeshState, "Degraded", StringComparison.Ordinal);
}

/// <summary>
/// 信任管理命令的失败(M3A-T12):服务不可达、服务端核验未过、「无应答即 EOF」、error 应答或应答形状非法——
/// 一律以此类型上抛,调用方据此如实呈现,<b>绝不静默当作成功</b>(R13:「无应答然后 EOF」= 失败)。
/// </summary>
public sealed class TrustCommandFailedException : Exception
{
    public TrustCommandFailedException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// 信任管理命令的客户端缝(M3A-T12):视图模型 / 托盘宿主经此消费 T7 命令面(生产 = <see cref="TrustPromptClient"/>,
/// 测试注入假件)。每个方法 = 一条<b>短命命令连接</b>(R13):连接 → 服务端 PID 核验 → 立即发命令 → 读一条应答 →
/// 断开;失败以 <see cref="TrustCommandFailedException"/> 上抛。
/// </summary>
public interface ITrustCommandClient
{
    /// <summary>取信任列表(受信 + 拉黑合并返回,以 <see cref="TrustEntryDto.IsDenied"/> 区分)。</summary>
    Task<IReadOnlyList<TrustEntryDto>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>撤销(→ 拉黑,立即生效:新连接被拒,正在进行的会话被终止——服务端语义,审计在服务侧)。</summary>
    Task RevokeAsync(string fingerprint, CancellationToken cancellationToken = default);

    /// <summary>解除拉黑(→ 未知,服务端同时清除其重连退避窗——R12)。</summary>
    Task UndenyAsync(string fingerprint, CancellationToken cancellationToken = default);

    /// <summary>改受信设备的显示名(改名绝不创建受信)。</summary>
    Task RenameAsync(string fingerprint, string displayName, CancellationToken cancellationToken = default);

    /// <summary>查询服务状态(mesh 状态 + 会话进行中;R17:托盘状态的数据源)。</summary>
    Task<ServiceStatusDto> QueryStatusAsync(CancellationToken cancellationToken = default);
}
