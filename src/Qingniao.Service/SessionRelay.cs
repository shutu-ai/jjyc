using Qingniao.Core.Ipc;
using Qingniao.Core.Logging;
using Qingniao.Core.Transport;
using Qingniao.Service.Ipc;
using Qingniao.Service.Session;

namespace Qingniao.Service;

/// <summary>一次会话的结束信号:<see cref="Reason"/>(<see cref="SessionEndReasons"/>)、可记日志的细节与底层异常。</summary>
internal readonly record struct SessionEnd(string Reason, string Detail, Exception? Exception);

/// <summary>
/// 会话结束信号(M2-T7):三条泵中任何一条发现会话无法继续时置位,先到者胜出;协调器据此进入关停次序。
/// </summary>
internal sealed class SessionEndSignal
{
    private readonly TaskCompletionSource<SessionEnd> _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>会话结束时完成,结果为首个结束原因。</summary>
    public Task<SessionEnd> Task => _signal.Task;

    /// <summary>尝试以 <paramref name="reason"/> 结束会话;已有结束原因时忽略。</summary>
    public void TrySet(string reason, string detail, Exception? exception = null) =>
        _signal.TrySetResult(new SessionEnd(reason, detail, exception));
}

/// <summary>
/// 会话中继(M2-T7,方向规范 M2-B):查看端(QUIC 会话)↔ 服务 ↔ 助手(命名管道)之间的三条泵与查看端泵的宿主。
/// <list type="bullet">
/// <item><b>查看端输入泵</b>(输入流唯一读者):Active 之前收到的输入<b>一律丢弃</b>(未受信 / 助手未就绪期间的输入不得在
/// 之后被补发注入);Active 期间每个批次包装为管道 <c>InputBatch</c> 原样透传给助手;批次不是约定的 JSON 信封即结束会话。</item>
/// <item><b>查看端控制泵</b>(控制流唯一读者):自会话被认领起持续运行,用来感知查看端断开;M2 中查看端在协商之后没有
/// 服务须处理的上行控制消息,收到一律记录后忽略——受信之前尤其不处理任何查看端控制消息。</item>
/// <item><b>助手上行泵</b>(管道唯一读者):视频帧 → 查看端 <c>SendVideoFrameAsync</c>(顺序发送,天然保序);
/// 控制行 → 查看端控制流原样透传(InputAck 等,M2-G 的输入响应通路);助手报告 SessionEnded → 透传后结束会话。</item>
/// </list>
/// 泵从不向调用方抛异常:一切失败都转成 <see cref="SessionEndSignal"/>,调用方只需等信号。
/// </summary>
internal sealed class SessionRelay(ISessionConnection viewer, SessionEndSignal end, ILog log)
{
    /// <summary>输入下行目的地;null = 尚未进入 Active,输入丢弃。引用赋值原子。</summary>
    private volatile IHelperEndpoint? _helper;

    /// <summary>进入 Active:自此查看端的输入批次转发给该助手。</summary>
    public void AttachHelper(IHelperEndpoint helper)
    {
        ArgumentNullException.ThrowIfNull(helper);
        _helper = helper;
    }

    /// <summary>查看端输入泵:直到查看端关闭、会话被取消,或必须结束会话的失败。</summary>
    public async Task RunInputPumpAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            byte[] batch;
            try
            {
                batch = await viewer.ReceiveInputAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                end.TrySet(SessionEndReasons.ViewerDisconnected, "查看端输入流结束", exception);
                return;
            }

            if (_helper is not { } helper)
            {
                log.Debug($"[session] 会话尚未进入活动状态,丢弃查看端输入批次({batch.Length} 字节)。");
                continue;
            }

            try
            {
                await helper.WriteControlAsync(HelperControlMessage.FromInputEnvelope(batch), cancellationToken);
            }
            catch (FormatException exception)
            {
                end.TrySet(SessionEndReasons.InputRejected, "查看端输入批次不是约定的 JSON 信封", exception);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                end.TrySet(SessionEndReasons.HelperClosed, "向助手下行输入失败", exception);
                return;
            }
        }
    }

    /// <summary>查看端控制泵:直到查看端关闭或会话被取消。</summary>
    public async Task RunControlPumpAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            ControlMessage message;
            try
            {
                message = await viewer.ReceiveControlAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                end.TrySet(SessionEndReasons.ViewerDisconnected, "查看端控制流结束", exception);
                return;
            }

            log.Debug($"[session] 忽略查看端控制消息 {message.Type}(M2 无查看端上行控制消息)。");
        }
    }

    /// <summary>
    /// 助手上行泵:直到助手关闭管道、协议违例(含控制行不是合法 JSON、具名消息缺字段)、会话被取消,或必须结束会话的失败。
    /// <para><b>泵契约:绝不向调用方抛异常</b>——任何失败都转成结束信号。协调器靠该信号才进入关停次序;
    /// 泵若把异常抛出去,会话就悬在 Active、助手永远收不到 EOF(审查修复波 I-1)。</para>
    /// </summary>
    public async Task RunHelperUplinkAsync(IHelperEndpoint helper, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var message = await helper.ReadAsync(cancellationToken);
                switch (message)
                {
                    case HelperVideoFrame frame:
                        if (!await SendViewerFrameAsync(frame, cancellationToken))
                            return;
                        break;
                    case HelperControlLine line when line.Message.Type == HelperMessageTypes.SessionEnded:
                        // 先校验形状再转发:reason 缺失的 SessionEnded 是助手侧异常,不转给查看端(由下方兜底 catch 收口)
                        var reported = HelperSessionEnded.FromMessage(line.Message).Reason;
                        await SendViewerControlBestEffortAsync(line.Message.ToControlMessage(), cancellationToken);
                        end.TrySet(SessionEndReasons.HelperReported, $"助手报告会话结束:{reported}");
                        return;
                    case HelperControlLine line:
                        if (!await SendViewerControlAsync(line.Message.ToControlMessage(), cancellationToken))
                            return;
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 停泵:关停次序的第一步
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 助手关闭管道 / 管道协议违例 / 控制行非法 / 任何未预期的失败:一律转成结束信号
            end.TrySet(SessionEndReasons.HelperClosed, $"助手上行结束:{exception.Message}", exception);
        }
    }

    /// <summary>尽力向查看端发一条控制消息;失败不结束会话(返回 false,原因已记录)。</summary>
    public async Task<bool> TrySendViewerControlAsync(ControlMessage message, CancellationToken cancellationToken)
    {
        try
        {
            await viewer.SendControlAsync(message, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            log.Warn($"[session] 向查看端发送 {message.Type} 未送达:{exception.Message}");
            return false;
        }
    }

    private async Task<bool> SendViewerFrameAsync(HelperVideoFrame frame, CancellationToken cancellationToken)
    {
        try
        {
            await viewer.SendVideoFrameAsync(frame.Header, frame.H264Nals, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            end.TrySet(SessionEndReasons.ViewerDisconnected, "向查看端发送视频帧失败", exception);
            return false;
        }
    }

    private async Task<bool> SendViewerControlAsync(ControlMessage message, CancellationToken cancellationToken)
    {
        if (await TrySendViewerControlAsync(message, cancellationToken))
            return !cancellationToken.IsCancellationRequested;
        end.TrySet(SessionEndReasons.ViewerDisconnected, "向查看端转发助手控制消息失败");
        return false;
    }

    private async Task SendViewerControlBestEffortAsync(ControlMessage message, CancellationToken cancellationToken) =>
        _ = await TrySendViewerControlAsync(message, cancellationToken);
}

/// <summary>
/// 查看端泵的宿主(M2-T7):输入泵 + 控制泵(或只起控制泵,用于「回 SessionBusy」这种不认领会话的场合)。
/// 两条流各只有一个读者,泵一旦启动即独占,直到查看端关闭或 <see cref="StopAsync"/> 取消。
/// </summary>
internal sealed class ViewerPumps : IDisposable
{
    private readonly CancellationTokenSource _stop;

    private ViewerPumps(CancellationTokenSource stop, Task inputTask, Task controlTask)
    {
        _stop = stop;
        InputTask = inputTask;
        ControlTask = controlTask;
    }

    /// <summary>输入泵任务(只起控制泵时为已完成)。</summary>
    public Task InputTask { get; }

    /// <summary>控制泵任务:查看端关闭或被取消时结束。</summary>
    public Task ControlTask { get; }

    /// <summary>认领会话后:输入泵 + 控制泵(令牌与调用方的联动,<see cref="StopAsync"/> 可单独收停)。</summary>
    public static ViewerPumps Start(SessionRelay relay, CancellationToken cancellationToken)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        return new ViewerPumps(stop, relay.RunInputPumpAsync(stop.Token), relay.RunControlPumpAsync(stop.Token));
    }

    /// <summary>只起控制泵(用来感知查看端关闭,如「回 SessionBusy」这种不认领会话的场合)。</summary>
    public static ViewerPumps StartControlOnly(SessionRelay relay, CancellationToken cancellationToken)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        return new ViewerPumps(stop, Task.CompletedTask, relay.RunControlPumpAsync(stop.Token));
    }

    /// <summary>
    /// 等查看端自行关闭连接,最多 <paramref name="grace"/>:发出「拒绝 / 占用」类消息之后给查看端把消息读走的时间,
    /// 随后才释放会话(QUIC 与命名管道一样,先关的一方会让对端来不及读走缓冲里的数据)。
    /// </summary>
    public async Task WaitForViewerToCloseAsync(TimeSpan grace, CancellationToken cancellationToken)
    {
        await Task.WhenAny(ControlTask, Task.Delay(grace, cancellationToken));
    }

    /// <summary>取消两条泵并等它们退出(泵不抛异常)。</summary>
    public async Task StopAsync()
    {
        _stop.Cancel(); // 泵可能仍持有其令牌,故不释放 _stop(仅托管资源,与 T4 载体同口径)
        await Task.WhenAll(InputTask, ControlTask).WaitAsync(TimeSpan.FromSeconds(10));
    }

    public void Dispose() => _stop.Cancel();
}
