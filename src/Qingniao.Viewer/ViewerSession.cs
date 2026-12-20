using System.Net;
using Qingniao.Core.Identity;
using Qingniao.Core.Input;
using Qingniao.Core.Logging;
using Qingniao.ViewerCore;
using Qingniao.ViewerCore.Input;

namespace Qingniao.Viewer;

/// <summary>
/// 主控端的一次查看会话(M2-T10):把窗口与 ViewerCore 接起来——建 <see cref="ViewClient"/>(带呈现器,渲染区 HWND)、连接、
/// 启动接收循环,并持有输入通道(<see cref="InputBatchSender"/>)。窗口只跟这个类打交道。
/// <para><b>线程</b>:Connect / Disconnect 可从界面线程 await(ViewClient 的创建在线程池上);<see cref="FramePresented"/> /
/// <see cref="SessionEnded"/> / <see cref="TrustPrompt"/> 在查看端的泵线程上引发,界面须自行切回自己的线程;
/// <see cref="SendInput"/> 可从任意线程调用且不阻塞。</para>
/// <para><b>一会话一对象</b>:会话结束后重连须新建(T9:M2 没有中途请求关键帧的机制)。</para>
/// </summary>
internal sealed class ViewerSession : IAsyncDisposable
{
    private readonly ILog _log;

    private readonly CancellationTokenSource _lifetime = new();

    private ViewClient? _client;

    private InputBatchSender? _input;

    private Task? _run;

    private int _disposed;

    public ViewerSession(ILog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
    }

    /// <summary>查看客户端;未连接 / 已释放为 null。</summary>
    public ViewClient? Client => _client;

    /// <summary>一帧已呈现(泵线程)。</summary>
    public event EventHandler<FramePresentedEventArgs>? FramePresented;

    /// <summary>会话结束(泵线程)。</summary>
    public event EventHandler<ViewSessionEndedEventArgs>? SessionEnded;

    /// <summary>被控端正在询问它的用户是否信任本机(泵线程)。</summary>
    public event EventHandler<TrustPromptEventArgs>? TrustPrompt;

    /// <summary>
    /// 创建查看客户端(呈现器挂在 <paramref name="windowHandle"/> 上)、连接并启动接收循环。
    /// 连接在总时限内重试;失败时不留半成品(已建好的客户端一并释放)。
    /// </summary>
    public async Task ConnectAsync(
        EndPoint remote,
        NodeIdentity identity,
        string expectedRemoteFingerprint,
        IntPtr windowHandle,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_client is not null)
        {
            throw new InvalidOperationException("本会话对象已承载过一次连接:重连须新建 ViewerSession。");
        }

        var client = await Task.Run(() => new ViewClient(windowHandle, _log), cancellationToken).ConfigureAwait(false);
        try
        {
            await ViewConnection.ConnectAsync(client, remote, identity, expectedRemoteFingerprint, _log, cancellationToken).ConfigureAwait(false);
            client.FramePresented += (_, args) => FramePresented?.Invoke(this, args);
            client.SessionEnded += (_, args) => SessionEnded?.Invoke(this, args);
            client.TrustPrompt += (_, args) => TrustPrompt?.Invoke(this, args);
            _input = new InputBatchSender((events, token) => client.SendInputAsync(events, token), _log);
            _client = client;
            _run = client.RunAsync(_lifetime.Token);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>入队一条输入事件(不阻塞);会话未连接 / 输入通道已停止时返回 false。</summary>
    public bool SendInput(InputEvent inputEvent) => _input?.Enqueue(inputEvent) ?? false;

    /// <summary>断开:先停输入通道,再让接收循环收场,最后释放查看客户端(被控端随即察觉断开并回到 Idle)。幂等。</summary>
    public async Task DisconnectAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _lifetime.Cancel(); // 泵可能仍持有其令牌,故只取消不释放(与 ViewClient 同口径)
        var input = _input;
        if (input is not null)
        {
            input.Complete();
            await input.StopAsync().ConfigureAwait(false);
        }

        if (_run is not null)
        {
            try
            {
                await _run.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _log.Error("接收循环异常结束(契约:不应抛出)。", exception);
            }
        }

        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
        }
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync().ConfigureAwait(false);
}
