using Qingniao.Service.Session;

namespace Qingniao.Service.Ipc;

/// <summary>
/// 信任管理命令的执行缝(M3A-T7):<see cref="TrustIpcServer"/> 的命令面只做帧解析、应答与审计,
/// 语义委托给本接口的实现(生产 = <see cref="TrustCommandProcessor"/>)。命令经由同一条
/// <c>qingniao-tray-control</c> 管道到达,连接已通过连接时 SID 核验与首帧模拟复核。
/// </summary>
public interface ITrustCommandExecutor
{
    /// <summary><c>trust-list</c>:受信表与拒绝表的一致性快照(两表不出现「半次迁移」的撕裂视图)。</summary>
    (IReadOnlyList<TrustEntry> Trusted, IReadOnlyList<TrustEntry> Denied) List();

    /// <summary>
    /// <c>revoke</c>(审批修订 R4):撤销 = <see cref="TrustList.Deny"/>(trusted→denied,既有语义)<b>且</b>终止该指纹的
    /// 活动会话——撤销后新连接被拒与活动会话被终止同时成立。返回是否确有会话被终止(审计「撤销+会话终止」用;
    /// 撤销本就允许没有活动会话)。
    /// </summary>
    /// <exception cref="ArgumentException">指纹格式非法,或该指纹不在受信 / 拒绝表中(未知指纹)。</exception>
    /// <exception cref="TrustListException">落盘失败(内存状态不变)。</exception>
    Task<bool> RevokeAsync(string fingerprint);

    /// <summary><c>undeny</c>:把设备移出拒绝表(回未知)并落盘,且清除其 Denied 重连退避窗(R12,撤销语义的镜像);
    /// 返回是否确有在途退避窗被清除(审计用)。</summary>
    /// <exception cref="ArgumentException">指纹格式非法,或拒绝表中没有该指纹。</exception>
    /// <exception cref="TrustListException">落盘失败(内存状态不变)。</exception>
    Task<bool> UndenyAsync(string fingerprint);

    /// <summary><c>rename</c>:改受信设备的显示名并落盘(改名绝不创建受信,也不刷新信任记录时刻)。</summary>
    /// <exception cref="ArgumentException">指纹格式非法、显示名空白,或受信表中没有该指纹。</exception>
    /// <exception cref="TrustListException">落盘失败(内存状态不变)。</exception>
    void Rename(string fingerprint, string displayName);
}

/// <summary>
/// 信任管理命令的生产执行(M3A-T7,审批修订):语义 = TrustList 的受信 / 拒绝表操作 + 撤销时的会话终止(R4,
/// 经 <see cref="SessionCoordinator.DisconnectFingerprintAsync"/>)。
/// <para><b>授权口径</b>(审批修订):能到达命令面的连接已经过 <see cref="TrustIpcServer"/> 的连接时 SID 核验与
/// 首帧模拟复核——合法授权主体 = 本机交互登录用户,与控制台 Y/N 同级信任;「谁在何时对哪个指纹做了什么」的
/// 审计由命令面逐命令落日志(含操作者 SID 与 pid),本类不重复落审计。</para>
/// </summary>
public sealed class TrustCommandProcessor : ITrustCommandExecutor
{
    private readonly TrustList _trustList;

    /// <summary>撤销时按指纹终止活动会话;null = 测试缝(仅表操作,审计如实记「无活动会话」)。</summary>
    private readonly SessionCoordinator? _coordinator;

    /// <summary>构造(生产):命令作用于该信任列表,撤销经该协调器终止会话。</summary>
    public TrustCommandProcessor(TrustList trustList, SessionCoordinator? coordinator)
    {
        ArgumentNullException.ThrowIfNull(trustList);
        _trustList = trustList;
        _coordinator = coordinator;
    }

    /// <inheritdoc/>
    public (IReadOnlyList<TrustEntry> Trusted, IReadOnlyList<TrustEntry> Denied) List() => _trustList.Snapshot();

    /// <inheritdoc/>
    public async Task<bool> RevokeAsync(string fingerprint)
    {
        var normalized = TrustList.NormalizeFingerprint(fingerprint, nameof(fingerprint));
        if (_trustList.Classify(normalized) == TrustState.Unknown)
        {
            throw new ArgumentException(
                $"信任列表中没有该指纹:{normalized}(撤销仅适用于受信或已拒绝的设备)。", nameof(fingerprint));
        }

        _trustList.Deny(normalized); // 先落盘:撤销决定先于会话终止成立;写盘失败 TrustListException 上抛 → error 应答
        if (_coordinator is null)
            return false; // 测试缝:未接协调器,无会话可终止

        return await _coordinator.DisconnectFingerprintAsync(normalized); // R4:活动会话终止(无会话 → false)
    }

    /// <inheritdoc/>
    public async Task<bool> UndenyAsync(string fingerprint)
    {
        var normalized = TrustList.NormalizeFingerprint(fingerprint, nameof(fingerprint));
        _trustList.Undeny(normalized); // 移出拒绝表并落盘(不在拒绝表 → ArgumentException → error 应答)
        if (_coordinator is null)
            return false; // 测试缝:无协调器即无退避窗

        return _coordinator.ClearDeniedBackoff(normalized); // R12:解除拉黑须同时清除静默丢弃窗(验收 M4「解除拉黑后可再连」)
    }

    /// <inheritdoc/>
    public void Rename(string fingerprint, string displayName) => _trustList.Rename(fingerprint, displayName);
}
