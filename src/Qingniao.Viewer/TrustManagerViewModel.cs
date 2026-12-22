using System.ComponentModel;
using Qingniao.Core.Logging;
using Qingniao.Viewer.Tray;

namespace Qingniao.Viewer;

/// <summary>信任管理的一行(M3A-T12):受信或拉黑条目的呈现字段。身份是完整指纹,名称仅供显示(与 T11 同口径)。</summary>
/// <param name="Fingerprint">设备指纹全串(16 个十六进制字符)。</param>
/// <param name="DisplayName">显示名(拒绝条目可为空字符串)。</param>
/// <param name="IsDenied">是否在拉黑表(false = 受信表)。</param>
public sealed record TrustRow(string Fingerprint, string DisplayName, bool IsDenied)
{
    /// <summary>指纹前 8 位(列表呈现用;带外核对仍以全串为准)。</summary>
    public string FingerprintShort => Fingerprint.Length > 8 ? Fingerprint[..8] : Fingerprint;
}

/// <summary>
/// 信任管理界面的视图模型(M3A-T12):受信 / 拉黑两列的加载与行操作——撤销(→ 拉黑,<b>二次确认后才调用</b>,
/// 确认文案呈现裁定语义「撤销立即生效:新连接被拒,正在进行的会话被终止」)、解除拉黑(→ 未知,服务端同清
/// 重连退避窗 R12)、改名(空白名先拒,服务端语义=改名绝不创建受信)。命令经 <see cref="ITrustCommandClient"/>
/// 到服务端 T7 命令面;状态更新经注入的 marshal 归队界面线程(DeviceListViewModel 同款)。
/// <para><b>服务不可达</b>:加载或命令失败如实呈现在 <see cref="StatusText"/>;<see cref="ServiceAvailable"/> 为
/// false 时窗口禁用全部管理动作(列表可看,不可操作),绝不静默吞错。</para>
/// <para><b>单飞闸</b>:同一时刻至多一个在途操作(加载或行命令),重入调用直接忽略——命令连接短命(R13),
/// 闸保节奏不保顺序正确性之外的东西。</para>
/// </summary>
public sealed class TrustManagerViewModel : INotifyPropertyChanged
{
    private readonly ITrustCommandClient _commands;

    private readonly Func<TrustRow, Task<bool>> _confirmRevokeAsync;

    private readonly Action<Action> _marshal;

    private readonly ILog _log;

    private IReadOnlyList<TrustRow> _trustedRows = [];

    private IReadOnlyList<TrustRow> _deniedRows = [];

    private string _statusText = "正在连接信任服务…";

    private bool _busy;

    private bool _serviceAvailable;

    public TrustManagerViewModel(
        ITrustCommandClient commands,
        Func<string?> ownFingerprint,
        Func<TrustRow, Task<bool>> confirmRevokeAsync,
        Action<Action> marshal,
        ILog log)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(ownFingerprint);
        ArgumentNullException.ThrowIfNull(confirmRevokeAsync);
        ArgumentNullException.ThrowIfNull(marshal);
        ArgumentNullException.ThrowIfNull(log);
        _commands = commands;
        _confirmRevokeAsync = confirmRevokeAsync;
        _marshal = marshal;
        _log = log;
        // 本机指纹(带外核对锚点):读不到(身份损坏 fail-closed)如实显示,不编造
        OwnFingerprintText = ownFingerprint() is { Length: > 0 } fingerprint ? fingerprint : "不可用";
    }

    /// <summary>本机指纹(带外核对锚点:对端批准本机前应核对此串;不可用时如实显示「不可用」)。</summary>
    public string OwnFingerprintText { get; }

    /// <summary>受信列表行(按名次之、指纹定稳;整体替换并通知)。</summary>
    public IReadOnlyList<TrustRow> TrustedRows => _trustedRows;

    /// <summary>拉黑列表行(同上)。</summary>
    public IReadOnlyList<TrustRow> DeniedRows => _deniedRows;

    /// <summary>状态 / 错误文案(加载结果、操作结局、服务不可达提示都在这里如实呈现)。</summary>
    public string StatusText
    {
        get => _statusText;
        private set
        {
            _statusText = value;
            RaisePropertyChanged(nameof(StatusText));
        }
    }

    /// <summary>是否有操作在途(界面据此禁用动作按钮;单飞闸的观察面)。</summary>
    public bool IsBusy
    {
        get => _busy;
        private set
        {
            _busy = value;
            RaisePropertyChanged(nameof(IsBusy));
        }
    }

    /// <summary>服务是否可达(最近一次加载 / 命令的结局):false 时窗口禁用全部管理动作并提示。</summary>
    public bool ServiceAvailable
    {
        get => _serviceAvailable;
        private set
        {
            _serviceAvailable = value;
            RaisePropertyChanged(nameof(ServiceAvailable));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>撤销立即生效的裁定语义(审批修订,T7 revoke = Deny + 活动会话终止):确认文案必须逐字呈现。</summary>
    public const string RevokeEffectiveCopy = "撤销立即生效:新连接被拒,正在进行的会话被终止";

    /// <summary>撤销确认文案(窗口的对话框呈现;测试钉住裁定句逐字在场)。</summary>
    public static string RevokeConfirmText(TrustRow row) =>
        $"撤销对「{row.DisplayName}」(指纹 {row.Fingerprint})的信任?\n\n"
        + $"{RevokeEffectiveCopy}。\n\n设备移入拉黑列表后仍可「解除拉黑」,但重新连接需要再次批准。";

    // ------------------------------------------------------------ 列表加载

    /// <summary>加载信任列表(窗口打开 / 刷新):两列整体替换;失败 = 服务不可达禁用态。</summary>
    public Task RefreshAsync() => RunExclusiveAsync(() => LoadCoreAsync(successStatus: null));

    /// <summary>
    /// 单飞闸内的执行框架:占闸 → 执行 → 任何漏网异常兜底收闸。operation 自身的已知失败路径(命令失败 /
    /// 加载失败 / 取消)必须自已在 marshal 里 <see cref="EndOperation"/>——闸的收场与结局文案同处一步,不会错位。
    /// </summary>
    private async Task RunExclusiveAsync(Func<Task> operation)
    {
        if (!BeginOperation())
            return;

        try
        {
            await operation().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 防御性兜底:operation 内已处理已知失败;漏网的在此收闸并如实呈现,绝不让 IsBusy 卡死
            _log.Error("[trust-manager] 操作出现未预期异常(已收闸,界面如实呈现)。", exception);
            _marshal(() =>
            {
                StatusText = $"操作失败:{exception.Message}";
                EndOperation();
            });
        }
    }

    /// <summary>
    /// 加载核心(闸内):两列整体替换 + 计数(或行命令后的结局)文案;失败 = 服务不可达禁用态。
    /// <paramref name="successStatus"/> 非空时覆盖默认计数文案(行命令成功后的结局文案)。
    /// 两条路径都以 <see cref="EndOperation"/> 收场——命令成功后的重载走这里,不再过闸。
    /// </summary>
    private async Task LoadCoreAsync(string? successStatus)
    {
        try
        {
            var entries = await _commands.ListAsync().ConfigureAwait(false);
            _marshal(() =>
            {
                ReplaceRows(entries);
                ServiceAvailable = true;
                StatusText = successStatus
                    ?? $"已加载:受信 {_trustedRows.Count} 台,拉黑 {_deniedRows.Count} 台。";
                EndOperation();
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Warn($"[trust-manager] 信任列表加载失败(服务不可达?):{exception.GetType().Name}:{exception.Message}");
            _marshal(() =>
            {
                ServiceAvailable = false;
                StatusText = $"无法连接信任服务:{exception.Message}\n"
                    + "管理动作已禁用;请确认本机的 jjyc 服务正在运行后重试。";
                EndOperation();
            });
        }
    }

    // ------------------------------------------------------------ 行命令(撤销 / 解除拉黑 / 改名)

    /// <summary>
    /// 撤销(→ 拉黑):<b>二次确认后才调用</b>服务端命令(revoke 立即生效:新连接被拒,正在进行的会话被终止);
    /// 确认拒绝不产生任何调用。命令成功后重载列表;服务端 error(如未知指纹)如实呈现,不改列表。
    /// </summary>
    public Task RevokeAsync(TrustRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return RunExclusiveAsync(async () =>
        {
            if (!await _confirmRevokeAsync(row).ConfigureAwait(false))
            {
                _marshal(() =>
                {
                    StatusText = "已取消撤销。";
                    EndOperation();
                });
                return;
            }

            _log.Info($"[trust-manager] 撤销已确认,调用服务端 revoke(指纹 {row.Fingerprint})。");
            try
            {
                await _commands.RevokeAsync(row.Fingerprint).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ReportCommandFailure("撤销", row.Fingerprint, exception);
                return;
            }

            await LoadCoreAsync("已撤销:设备已移入拉黑(立即生效)。").ConfigureAwait(false); // 重载即见两列迁移
        });
    }

    /// <summary>解除拉黑(→ 未知;服务端同时清除其重连退避窗,R12)。命令成功后重载列表。</summary>
    public Task UndenyAsync(TrustRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return RunExclusiveAsync(async () =>
        {
            _log.Info($"[trust-manager] 解除拉黑,调用服务端 undeny(指纹 {row.Fingerprint})。");
            try
            {
                await _commands.UndenyAsync(row.Fingerprint).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ReportCommandFailure("解除拉黑", row.Fingerprint, exception);
                return;
            }

            await LoadCoreAsync("已解除拉黑:设备回到未知(重连退避已清除),下次连接将重新询问。").ConfigureAwait(false);
        });
    }

    /// <summary>改名(仅受信设备;改名绝不创建受信):空白名客户端先拒,不劳服务端。命令成功后重载列表。</summary>
    public Task RenameAsync(TrustRow row, string displayName)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (string.IsNullOrWhiteSpace(displayName))
        {
            _marshal(() => StatusText = "显示名不能为空白,未改名。");
            return Task.CompletedTask;
        }

        return RunExclusiveAsync(async () =>
        {
            _log.Info($"[trust-manager] 改名,调用服务端 rename(指纹 {row.Fingerprint} → 「{displayName}」)。");
            try
            {
                await _commands.RenameAsync(row.Fingerprint, displayName).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ReportCommandFailure("改名", row.Fingerprint, exception);
                return;
            }

            await LoadCoreAsync($"已改名:显示名更新为「{displayName}」。").ConfigureAwait(false);
        });
    }

    /// <summary>命令失败的诚实呈现:服务端 / 连接的 message 原样可见,列表与可用性不动(语义拒绝 ≠ 服务不可达);收闸。</summary>
    private void ReportCommandFailure(string action, string fingerprint, Exception exception)
    {
        _log.Warn($"[trust-manager] {action}失败(指纹 {fingerprint}):{exception.GetType().Name}:{exception.Message}");
        _marshal(() =>
        {
            StatusText = $"操作失败({action}):{exception.Message}";
            EndOperation();
        });
    }

    // ------------------------------------------------------------ 状态机(全部状态变更在 marshal 上执行)

    /// <summary>单飞闸:同一时刻至多一个在途操作;重入直接忽略。true = 闸已占住(必须 EndOperation 收场)。</summary>
    private bool BeginOperation()
    {
        if (_busy)
        {
            _log.Info("[trust-manager] 已有操作在途,忽略本次请求(单飞闸)。");
            return false;
        }

        IsBusy = true;
        return true;
    }

    private void EndOperation() => IsBusy = false;

    /// <summary>按 IsDenied 拆两列并排序(名次之、指纹定稳);整体替换并通知(行对象不可变,无就地改)。</summary>
    private void ReplaceRows(IReadOnlyList<TrustEntryDto> entries)
    {
        _trustedRows = [.. entries
            .Where(entry => !entry.IsDenied)
            .Select(entry => new TrustRow(entry.Fingerprint, entry.DisplayName, IsDenied: false))
            .OrderBy(row => row.DisplayName, StringComparer.Ordinal)
            .ThenBy(row => row.Fingerprint, StringComparer.Ordinal)];
        _deniedRows = [.. entries
            .Where(entry => entry.IsDenied)
            .Select(entry => new TrustRow(entry.Fingerprint, entry.DisplayName, IsDenied: true))
            .OrderBy(row => row.DisplayName, StringComparer.Ordinal)
            .ThenBy(row => row.Fingerprint, StringComparer.Ordinal)];
        RaisePropertyChanged(nameof(TrustedRows));
        RaisePropertyChanged(nameof(DeniedRows));
    }

    private void RaisePropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
