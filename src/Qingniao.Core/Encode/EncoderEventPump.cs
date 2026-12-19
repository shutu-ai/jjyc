using System.Collections.Concurrent;
using System.Runtime.Versioning;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace Qingniao.Core.Encode;

/// <summary>
/// 异步 MFT 的事件泵(M2-T6 内部实现)。Media Foundation 的硬件编码器是异步 MFT,靠事件驱动:
/// <c>METransformNeedInput</c>(可以提交输入)与 <c>METransformHaveOutput</c>(可以取输出)。
/// </summary>
/// <remarks>
/// <para><b>同一时刻至多一个在途的 BeginGetEvent</b>;回调在 MF 工作线程上把事件交给等待方。等待是真正的异步等待
/// (不占线程、可取消)——实测阻塞式 <c>GetEvent</c> 取同样的输出要 10–15ms,事件泵 1ms 内取到。
/// 取消后在途请求保留,事件到达时暂存,下次等待立即取走。</para>
/// <para><b>所有权</b>:接管 <see cref="IMFMediaEventGenerator"/> 的独占引用,<see cref="Dispose"/> 时释放。
/// 托管回调(经 SharpGen 的 CallbackBase 暴露为原生回调)被原生侧引用;<see cref="Dispose"/> 先把它标记为失效,
/// 此后迟到的回调直接返回、不再触碰任何对象。MFT 关闭时会完成在途的 BeginGetEvent(实测 Intel 硬编如此);
/// 其它驱动若不完成,泵经 <see cref="KeepAlive"/> 保活到进程结束,避免迟到回调落在已回收的托管对象上。</para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class EncoderEventPump : IDisposable
{
    /// <summary>关闭时仍有在途请求的泵:保活到进程结束(见 <see cref="KeepAlive"/>)。</summary>
    private static readonly ConcurrentQueue<EncoderEventPump> Orphaned = new();

    private readonly object _sync = new();
    private readonly IMFMediaEventGenerator _generator; // 独占引用
    private readonly EventCallback _callback;            // 托管回调(原生侧持有其 CCW 引用)
    private TaskCompletionSource _signal = NewSignal();
    private IMFMediaEvent? _ready; // 已取到、尚未被等待方领走的事件(独占引用)
    private Exception? _failure;
    private bool _requestOutstanding;
    private bool _disposed;

    /// <summary>创建事件泵,接管 <paramref name="generator"/> 的独占引用。</summary>
    public EncoderEventPump(IMFMediaEventGenerator generator)
    {
        _generator = generator;
        _callback = new EventCallback(this);
    }

    /// <summary>是否有尚未完成的 BeginGetEvent。</summary>
    public bool RequestOutstanding
    {
        get
        {
            lock (_sync)
            {
                return _requestOutstanding;
            }
        }
    }

    /// <summary>等待下一个 MFT 事件(返回的事件归调用方释放)。没有在途请求时自动发起一个。</summary>
    public async Task<IMFMediaEvent> NextAsync(CancellationToken cancellationToken)
    {
        Request();
        while (true)
        {
            TaskCompletionSource signal;
            lock (_sync)
            {
                if (_failure is not null)
                {
                    var failure = _failure;
                    _failure = null;
                    throw failure;
                }

                if (_ready is not null)
                {
                    var ready = _ready;
                    _ready = null;
                    return ready;
                }

                signal = _signal;
            }

            await signal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>回调先失效,再释放暂存的事件、托管回调与事件生成器引用;幂等。</summary>
    public void Dispose()
    {
        _callback.Detached = true; // 迟到的回调从此直接返回,不再触碰任何对象
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _ready?.Dispose();
            _ready = null;
            _signal.TrySetResult();
        }

        _callback.Dispose();  // 归还我们对回调对象的引用
        _generator.Dispose(); // 释放 IMFMediaEventGenerator 引用(变换本身由会话释放)
    }

    /// <summary>把仍有在途请求的泵保活到进程结束:原生侧还引用着回调对象,托管对象不能被回收。</summary>
    public static void KeepAlive(EncoderEventPump pump) => Orphaned.Enqueue(pump);

    private void Request()
    {
        lock (_sync)
        {
            if (_disposed || _requestOutstanding || _ready is not null)
            {
                return;
            }

            _requestOutstanding = true;
        }

        try
        {
            _generator.BeginGetEvent(_callback, null);
        }
        catch (SharpGenException ex)
        {
            Deliver(null, new EncoderException($"IMFMediaEventGenerator::BeginGetEvent 失败:{CodecApi.Describe(ex.ResultCode.Code)}", ex.ResultCode.Code, ex));
        }
    }

    /// <summary>把事件(所有权随之转移)或失败交给等待方。</summary>
    private void Deliver(IMFMediaEvent? mediaEvent, Exception? failure)
    {
        lock (_sync)
        {
            _requestOutstanding = false;
            if (mediaEvent is not null)
            {
                _ready?.Dispose();
                _ready = mediaEvent;
            }
            else
            {
                _failure ??= failure;
            }

            _signal.TrySetResult();
            _signal = NewSignal();
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>托管 IMFAsyncCallback(经 SharpGen 的 CallbackBase 暴露为原生回调)。</summary>
    private sealed class EventCallback(EncoderEventPump pump) : CallbackBase, IMFAsyncCallback
    {
        /// <summary>置位后迟到的回调不再触碰事件泵(泵可能已释放)。</summary>
        public volatile bool Detached;

        /// <inheritdoc />
        public Result GetParameters(out AsyncCallbackFlags pdwFlags, out int pdwQueue)
        {
            pdwFlags = AsyncCallbackFlags.None;
            pdwQueue = 0;
            return Result.NotImplemented; // E_NOTIMPL:无特殊的工作队列要求
        }

        /// <inheritdoc />
        public Result Invoke(IMFAsyncResult asyncResult)
        {
            if (Detached)
            {
                return Result.Ok;
            }

            // 与 Dispose 的锁段互斥:Dispose 出锁后不会再有回调触碰事件生成器
            lock (pump._sync)
            {
                if (pump._disposed)
                {
                    return Result.Ok;
                }

                try
                {
                    // EndGetEvent 返回独占引用,所有权移交泵;asyncResult 是借用指针,不得释放
                    pump.Deliver(pump._generator.EndGetEvent(asyncResult), null);
                    return Result.Ok;
                }
                catch (SharpGenException ex)
                {
                    pump.Deliver(null, new EncoderException($"IMFMediaEventGenerator::EndGetEvent 失败:{CodecApi.Describe(ex.ResultCode.Code)}", ex.ResultCode.Code, ex));
                    return ex.ResultCode;
                }
            }
        }
    }
}
