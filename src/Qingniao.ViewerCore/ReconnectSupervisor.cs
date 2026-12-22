using System.Runtime.Versioning;
using Qingniao.Core.Logging;

namespace Qingniao.ViewerCore;

/// <summary>
/// 会话结束的重连裁决(M3A-T15):<see cref="ReconnectSupervisor.ClassifySessionEnd"/> 的出口。
/// <list type="bullet">
/// <item><see cref="Redial"/>:传输类结束(连接关闭 / 解码或呈现失败 / 控制消息不合法 / 被控端组件故障)——自动重拨,
/// 退避 2s/5s/10s 共 3 次;</item>
/// <item><see cref="Stop"/>:立即停止并如实呈现 <paramref name="Copy"/>,绝不自动重拨——用户主动断开(取消收场)、
/// 对端正忙(<c>SessionBusy</c>,不打扰对方)、对端正常关停(<c>shutdown</c>)、审批拒绝(<c>denied</c>/<c>timeout</c>,
/// 自动重拨会反复打扰对方的信任确认)。</item>
/// </list>
/// </summary>
public abstract record ReconnectVerdict
{
    /// <summary>传输类结束:自动重拨(退避重拨至多 3 次)。</summary>
    public sealed record Redial : ReconnectVerdict;

    /// <summary>立即停止:<paramref name="Copy"/> 为可直接呈现的诚实文案,不自动重拨。</summary>
    public sealed record Stop(string Copy) : ReconnectVerdict;
}

/// <summary>
/// 断线自动重连监理(M3A-T15,查看端):会话<b>非正常</b>结束后按裁决自动重拨——重连即重新走完整的一键连接流程
/// (T11 的 <see cref="ConnectFlow"/>:目录候选重算、钉扎规则表重裁决、确认对话框如实弹出),不绕过任何安全出口。
/// <list type="bullet">
/// <item>传输类失败(<see cref="IsTransportClass"/>:不可达 / 超时 / 无候选)→ 计入次数,按退避 2s→5s→10s
/// (每次尝试<b>之前</b>等待)重拨至多 3 次,期间状态条「重连中(n/3)」;</item>
/// <item>三败 → 停止 + 诚实失败态(点名最后一次失败)+ <see cref="Stopped"/>(canRetry=true,GUI 亮「重连」按钮);
/// 「重连」= <see cref="RetryOnceAsync"/> 手动单次重拨(全流程,不自动退避——用户在场,不替人撒网);</item>
/// <item>安全类失败(身份被拒 / 指纹校验失败 / 信任文件不可用)与本端错误、用户在重连弹出的确认框上拒绝 →
/// 立即停止(沿 <see cref="ViewConnection"/> 既有重试口径:配置与安全问题重试无济于事,绝不重试);</item>
/// <item>对端正忙(<c>SessionBusy</c>)→ 立即停止并如实显示(不打扰对方);用户主动断开、对端正常关停、
/// 审批拒绝 → 由 <see cref="ClassifySessionEnd"/> 判定不重拨。</item>
/// </list>
/// <para><b>取消纪律</b>:<see cref="Cancel"/>(返回列表 / 关窗)取消在途退避与拨号,静默收场不留失败态;
/// 取消后才抵达的成功结局不得交付调用方——孤儿客户端就地释放(R2①:拨号交付的会话句柄无人接管即泄漏)。</para>
/// <para><b>线程</b>:GUI 无关——<paramref name="status"/> 回调与 <see cref="Reconnected"/> / <see cref="Stopped"/>
/// 在循环(或手动重拨)的执行线程上引发,调用方自行归队界面线程;Start / Cancel / RetryOnceAsync 幂等且可从界面线程调。
/// 时间经注入的 <see cref="TimeProvider"/>(测试假时钟确定性驱动退避);拨号缝与失败分类全部复用 T9 / T11 契约。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ReconnectSupervisor
{
    /// <summary>
    /// 一次重拨的缝:重连 = 重新走完整连接流程(T11),成功交出 <see cref="ConnectFlowResult.Reached"/>(携带
    /// 已确立会话句柄,R2①),失败按诚实分类交出,调用方取消交出 <see cref="ConnectFlowResult.Cancelled"/>。
    /// 生产装配见 Qingniao.Viewer 的会话视图(目录重查条目 + ConnectFlow);测试注入脚本假件。
    /// </summary>
    public delegate Task<ConnectFlowResult> RedialAsync(CancellationToken cancellationToken);

    /// <summary>默认退避序列:2s → 5s → 10s(每次尝试之前等待,三档对应三次尝试)。</summary>
    public static readonly IReadOnlyList<TimeSpan> DefaultBackoff =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
    ];

    private readonly RedialAsync _redial;

    private readonly Action<string> _status;

    private readonly ILog _log;

    private readonly TimeProvider _clock;

    private readonly IReadOnlyList<TimeSpan> _schedule;

    private readonly CancellationTokenSource _cts = new();

    private readonly object _gate = new();

    private Task _loop = Task.CompletedTask;

    private bool _active;

    private string? _lastFailure;

    /// <summary>重拨确立(自动重连或手动重连成功):调用方以<b>新建</b>的 ViewerSession 采用拨号交付的会话句柄
    /// (一会话一对象),并重挂输入 / 事件桥。循环执行线程上引发。</summary>
    public event Action<DialResult>? Reconnected;

    /// <summary>重拨循环收场:<paramref name="copy"/> 为可直接呈现的诚实文案,<paramref name="canRetry"/> 仅在
    /// 「自动重连三败」或「手动重连传输类失败」时为 true(GUI 亮「重连」按钮);安全类 / 本端错误 / 用户刚在确认框
    /// 拒绝时为 false(不给重复追问的入口)。取消收场不引发本事件。循环执行线程上引发。</summary>
    public event Action<string, bool>? Stopped;

    /// <summary>以给定的重拨缝构造。<paramref name="status"/> 收连接中进展(「重连中(n/3)」等,直接呈现)。</summary>
    /// <param name="redial">重拨缝(全流程 T11)。</param>
    /// <param name="status">进展文案出口(调用方自行归队界面线程)。</param>
    /// <param name="log">日志;null 时用查看端组件日志。</param>
    /// <param name="clock">时间源;null 时用系统时钟(退避等待)。</param>
    /// <param name="backoffSchedule">退避序列;null 时用 <see cref="DefaultBackoff"/>。须非空且每档为正。</param>
    public ReconnectSupervisor(
        RedialAsync redial,
        Action<string> status,
        ILog? log = null,
        TimeProvider? clock = null,
        IReadOnlyList<TimeSpan>? backoffSchedule = null)
    {
        ArgumentNullException.ThrowIfNull(redial);
        ArgumentNullException.ThrowIfNull(status);
        _redial = redial;
        _status = status;
        _log = log ?? Log.ForComponent("viewer.reconnect");
        _clock = clock ?? TimeProvider.System;
        _schedule = backoffSchedule ?? DefaultBackoff;
        if (_schedule.Count == 0)
        {
            throw new ArgumentException("退避序列不能为空(至少一档)。", nameof(backoffSchedule));
        }

        foreach (var delay in _schedule)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(delay, TimeSpan.Zero);
        }
    }

    /// <summary>自动重拨循环(或手动重拨)进行中;收场后为 false。</summary>
    public bool IsActive
    {
        get { lock (_gate) { return _active; } }
    }

    /// <summary>当前循环(或手动重拨)收场的任务;不在进行中时为已完成任务。收场不抛(一切结局都在事件与文案里)。</summary>
    public Task Completion
    {
        get { lock (_gate) { return _loop; } }
    }

    /// <summary>
    /// 会话结束的重连裁决:用户主动断开(取消收场)→ 停;对端正忙 → 停并如实点名;对端正常关停与审批拒绝
    /// (<c>denied</c> / <c>timeout</c>,字面量与 Qingniao.Service 的 SessionEndReasons 同源透传,ViewerCore 不引用
    /// Service)→ 停;其余(连接关闭 / 解码或呈现失败 / 控制消息不合法 / 被控端组件故障 / 远端原因透传)→ 重拨。
    /// </summary>
    public static ReconnectVerdict ClassifySessionEnd(ViewSessionEndedEventArgs end)
    {
        ArgumentNullException.ThrowIfNull(end);
        if (end.Reason == ViewSessionEndReasons.Cancelled)
        {
            // 用户主动断开(ViewerSession 释放 → 取消收场):绝不自动重连
            return new ReconnectVerdict.Stop(SessionEndCopy.Describe(end.Reason, end.Origin));
        }

        if (end.Reason == ViewSessionEndReasons.SessionBusy)
        {
            // 对端正忙(T7):立即停止并如实显示——自动重拨只会反复敲门,不打扰对方
            return new ReconnectVerdict.Stop("对端正忙:对方已有会话在进行,已停止自动重连(不打扰对方)。");
        }

        if (end.Origin == ViewSessionEndOrigin.Remote)
        {
            return end.Reason switch
            {
                // 审批拒绝 / 超时(对端明确说了不)与对端正常关停:文案沿 SessionEndCopy 如实点名,不自动重拨
                // (字面量与 Qingniao.Service 的 SessionEndReasons:denied / timeout / shutdown,经控制消息原样透传)
                "denied" or "timeout" or "shutdown" =>
                    new ReconnectVerdict.Stop(SessionEndCopy.Describe(end.Reason, end.Origin)),
                // 被控端组件故障(助手管道 / 启动失败)与远端原因透传:可恢复,重拨重启链路
                _ => new ReconnectVerdict.Redial(),
            };
        }

        // 本端判定:取消已在上面排除,其余(连接关闭 / 解码或呈现失败 / 控制消息不合法)都是可恢复故障
        return new ReconnectVerdict.Redial();
    }

    /// <summary>
    /// 重拨失败是否属传输类(计入退避次数,继续重拨):沿 <see cref="ViewConnection"/> 既有重试口径——
    /// 网络 / 超时 / 无候选可再试;身份被拒、指纹校验失败、信任文件不可用(fail-closed)、本端错误与用户拒绝
    /// 确认框属配置或安全问题 / 明确意愿,重试无济于事,立即停止。
    /// </summary>
    public static bool IsTransportClass(ConnectFailureKind kind) => kind is
        ConnectFailureKind.NoCandidates or
        ConnectFailureKind.Unreachable or
        ConnectFailureKind.TimedOut;

    /// <summary>
    /// 重连条目解析:优先按指纹取<b>同一身份</b>的目录条目(候选重算——重连时目录可能已换端点 / 端口);
    /// 指纹不在目录(对端换身份重通告)时按设备名取「同名异指纹」条目,交钉扎规则表如实裁决
    /// (② 身份变化在拨号之前阻断,绝不静默换目标);两者皆无即设备已不在目录(诚实失败)。
    /// </summary>
    public static Directory.DeviceEntry? ResolveEntry(
        IReadOnlyList<Directory.DeviceEntry> snapshot,
        string fingerprint,
        string deviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceName);
        return snapshot.FirstOrDefault(entry => entry.Fingerprint == fingerprint)
            ?? snapshot.FirstOrDefault(entry => entry.Name == deviceName && entry.Fingerprint != fingerprint);
    }

    /// <summary>启动自动重拨循环(单飞:已在进行中则拒绝并留痕,不叠加拨号)。状态条随即进入「重连中(1/3)」。</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_active)
            {
                _log.Warn("忽略自动重连启动请求(重连已在进行中):同一时刻只允许一条重拨循环。");
                return;
            }

            _active = true;
            _loop = RunAutoLoopAsync();
        }
    }

    /// <summary>
    /// 「重连」按钮的手动单次重拨:立即一次完整流程,不再自动退避(用户在场,不替人撒网)。传输类失败回到
    /// 诚实失败态(canRetry=true,按钮仍在);安全类 / 本端错误照旧立即停;取消静默收场。循环在途时拒绝。
    /// </summary>
    public async Task RetryOnceAsync()
    {
        Task loop;
        lock (_gate)
        {
            if (_active)
            {
                _log.Warn("忽略手动重连请求(重连已在进行中)。");
                return;
            }

            _active = true;
            loop = _loop = RunManualRetryAsync();
        }

        await loop.ConfigureAwait(false);
    }

    /// <summary>取消(返回列表 / 关窗):取消在途退避与拨号,静默收场——不发失败态、不交付会话;幂等。</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            if (!_active)
            {
                return;
            }
        }

        _cts.Cancel(); // 在途拨号经令牌取消(拨号缝自清理);退避等待随即收场
    }

    // ------------------------------------------------------------ 循环

    private async Task RunAutoLoopAsync()
    {
        try
        {
            for (var attempt = 1; attempt <= _schedule.Count; attempt++)
            {
                _status($"重连中({attempt}/{_schedule.Count})");
                try
                {
                    await Task.Delay(_schedule[attempt - 1], _clock, _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return; // 取消收场(返回列表 / 关窗):静默,不打失败态
                }

                var result = await DialQuietlyAsync().ConfigureAwait(false);
                if (!await TryContinueAsync(result).ConfigureAwait(false))
                {
                    return;
                }
            }

            MarkInactive();
            // 三败:诚实失败态(点名最后一次失败)+ 亮「重连」按钮(手动重试入口)
            RaiseStopped(
                $"自动重连失败:已重试 {_schedule.Count} 次仍未连上(最后失败:{_lastFailure ?? "原因未知"})。可点「重连」手动再试。",
                canRetry: true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 循环契约:绝不向调用方抛;意外故障转成诚实失败态
            _log.Error("自动重连循环出现未预期异常。", exception);
            RaiseStopped($"自动重连失败(本端错误):{exception.Message}。可点「重连」手动再试。", canRetry: true);
        }
        finally
        {
            MarkInactive(); // 任何出口(含退避中的取消)都必须归还单飞闸
        }
    }

    private async Task RunManualRetryAsync()
    {
        try
        {
            _status("重连中(手动)…");
            var result = await DialQuietlyAsync().ConfigureAwait(false);
            if (await TryContinueAsync(result).ConfigureAwait(false))
            {
                // 单次尝试的传输类失败:如实收场并保留「重连」入口(用户可再点)
                MarkInactive();
                RaiseStopped(
                    $"手动重连失败(最后失败:{_lastFailure ?? "原因未知"})。可再点「重连」重试。", canRetry: true);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Error("手动重连出现未预期异常。", exception);
            RaiseStopped($"手动重连失败(本端错误):{exception.Message}。可再点「重连」重试。", canRetry: true);
        }
        finally
        {
            MarkInactive(); // 任何出口(含取消)都必须归还单飞闸
        }
    }

    /// <summary>一次重拨:取消即静默收场;本端意外故障转成诚实的内部错误分类(不吞细节)。</summary>
    private async Task<ConnectFlowResult> DialQuietlyAsync()
    {
        try
        {
            return await _redial(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            return new ConnectFlowResult.Cancelled();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Error("重拨出现未预期异常。", exception);
            return new ConnectFlowResult.Failed(
                ConnectFailureKind.InternalError, $"重连失败(本端错误):{exception.Message}");
        }
    }

    /// <summary>
    /// 结局处置:传输类失败记下最后一次失败并继续(返回 true);重连确立 → 取消后不交付(孤儿客户端就地释放)、
    /// 正常交付 <see cref="Reconnected"/>;其余失败(安全类 / 本端错误 / 用户刚拒绝)与取消 → 停止(返回 false)。
    /// </summary>
    private async Task<bool> TryContinueAsync(ConnectFlowResult result)
    {
        switch (result)
        {
            case ConnectFlowResult.Reached reached:
                if (_cts.IsCancellationRequested)
                {
                    // 取消后才抵达的成功结局:调用方已不在会话态,交付即泄漏(R2①)——就地释放,静默收场
                    await DisposeQuietlyAsync(reached.Dial.Client).ConfigureAwait(false);
                    MarkInactive();
                    return false;
                }

                MarkInactive();
                RaiseReconnected(reached.Dial);
                return false;

            case ConnectFlowResult.Failed failed when IsTransportClass(failed.Kind):
                _lastFailure = failed.Message; // 记住最后一次失败,收场时如实点名
                return true; // 继续退避重拨

            case ConnectFlowResult.Failed failed:
                // 身份被拒 / 指纹校验失败 / 信任文件不可用 / 本端错误 / 用户在确认框拒绝:立即停止,绝不重试
                MarkInactive();
                RaiseStopped(failed.Message, canRetry: false);
                return false;

            default: // ConnectFlowResult.Cancelled:调用方取消,静默收场
                MarkInactive();
                return false;
        }
    }

    /// <summary>结局事件上抛:订阅者的异常不外泄(循环契约绝不向调用方抛,不得拖崩 async void 的调用方)。</summary>
    private void RaiseStopped(string copy, bool canRetry)
    {
        try
        {
            Stopped?.Invoke(copy, canRetry);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Error("重连收场回调异常(已忽略,结局照常成立)。", exception);
        }
    }

    private void RaiseReconnected(DialResult dial)
    {
        try
        {
            Reconnected?.Invoke(dial);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Error("重连确立回调异常(已忽略,会话句柄已交付)。", exception);
        }
    }

    private void MarkInactive()
    {
        lock (_gate)
        {
            _active = false;
        }
    }

    private async Task DisposeQuietlyAsync(ViewClient? client)
    {
        if (client is null)
        {
            return;
        }

        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Warn($"释放未交付的重连客户端时出错:{exception.GetType().Name}:{exception.Message}");
        }
    }
}
