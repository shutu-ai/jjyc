using System.IO.Pipes;
using System.Runtime.Versioning;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;

namespace Qingniao.SessionHelper;

/// <summary>
/// 会话助手一侧的管道客户端(裁定 R-P4:助手侧管道客户端封装在 T8 内实现并命名 <c>HelperChannel</c>;协议形状以
/// T7 的 <see cref="HelperPipeCodec"/> / <see cref="HelperControlMessage"/> 文本为准)。它是被控端服务
/// (<c>Qingniao.Service</c> 的 <c>ServiceIpcServer</c>)建出的命名管道 <c>qingniao-helper-&lt;sessionId&gt;</c> 的客户端:
/// 只负责「连上、按协议读写、关端」,不含任何会话逻辑(那在 <see cref="HelperSessionWorker"/>)。
/// <list type="bullet">
/// <item><b>连接方式是硬性要求</b>(T7 §5):用 <see cref="NamedPipeClientStream"/> 的默认构造——不指定模拟级别、不用匿名 SQOS,
/// 否则服务端首条消息之后的模拟复核会拒绝这条连接(本类与 T7 的真实 <c>ServiceIpcServer</c> 的对接有集成测试)。</item>
/// <item><b>不自己重试</b>:实测 <see cref="NamedPipeClientStream.ConnectAsync(int, CancellationToken)"/> 对尚不存在的管道会
/// 一直等到它出现或超时,时限内建出管道即可连上;超时抛 <see cref="TimeoutException"/>,由调用方决定退出码。</item>
/// <item><b>线程约定</b>:读侧只允许一个读者;写者可多个(编解码器内部有闸串行化)。</item>
/// <item><b>关端</b>:<see cref="DisposeAsync"/> 关闭管道句柄,服务随即读到干净 EOF(实测客户端先写后关,
/// 已写入的数据对服务端仍可读——先关一方丢弃缓冲的现象只发生在服务端先关时)。幂等。</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HelperChannel : IAsyncDisposable
{
    private const string LocalServerName = ".";

    private readonly object _gate = new();

    private NamedPipeClientStream? _pipe;

    private HelperPipeCodec? _codec;

    private int _disposed;

    /// <summary>创建尚未连接的通道。</summary>
    /// <param name="pipeName">管道名(不含 <c>\\.\pipe\</c> 前缀),即服务建出的 <c>qingniao-helper-&lt;sessionId&gt;</c>。</param>
    /// <exception cref="ArgumentException">管道名为空或空白。</exception>
    public HelperChannel(string pipeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        PipeName = pipeName;
    }

    /// <summary>管道名。</summary>
    public string PipeName { get; }

    /// <summary>是否已连接(释放后恒为 false)。</summary>
    public bool IsConnected => Volatile.Read(ref _codec) is not null;

    /// <summary>通道是否已释放。</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>连接服务建出的管道。一条通道只能连接一次。</summary>
    /// <param name="timeout">等待时限:管道尚未建出时一直等到它出现或到期。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="TimeoutException">时限内没有连上。</exception>
    /// <exception cref="IOException">管道拒绝连接(如 ACL 不允许本用户)。</exception>
    /// <exception cref="InvalidOperationException">通道已连接。</exception>
    /// <exception cref="ObjectDisposedException">通道已释放。</exception>
    public async Task ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "连接时限须为正,或 Timeout.InfiniteTimeSpan。");
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (IsConnected)
            throw new InvalidOperationException($"管道 {PipeName} 已连接。");

        var pipe = new NamedPipeClientStream(LocalServerName, PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync((int)timeout.TotalMilliseconds, cancellationToken);
        }
        catch
        {
            pipe.Dispose(); // 没连上就不留半开的句柄
            throw;
        }

        lock (_gate)
        {
            if (IsDisposed)
            {
                pipe.Dispose(); // 连接期间被释放:目标状态(不留句柄)一致
                throw new ObjectDisposedException(nameof(HelperChannel), "通道在连接期间已被释放。");
            }

            _pipe = pipe;
            _codec = new HelperPipeCodec(pipe);
        }
    }

    /// <summary>读服务下发的下一条消息(应是控制行;帧只上行,收到帧属协议违例,由 worker 处置)。</summary>
    /// <exception cref="EndOfStreamException">服务恰在消息边界上关闭管道(干净 EOF)。</exception>
    /// <exception cref="HelperPipeProtocolException">线上形状非法,或消息中途被截断。</exception>
    /// <exception cref="FormatException">控制行不是合法的管道控制消息。</exception>
    public Task<HelperPipeMessage> ReadAsync(CancellationToken cancellationToken) =>
        RequireCodec().ReadAsync(cancellationToken);

    /// <summary>写出一条控制消息(助手 → 服务,JSON 行)。</summary>
    public Task WriteControlAsync(HelperControlMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        return RequireCodec().WriteControlAsync(message, cancellationToken);
    }

    /// <summary>写出一帧视频(助手 → 服务,二进制帧消息)。</summary>
    public Task WriteFrameAsync(FrameHeader header, ReadOnlyMemory<byte> h264Nals, CancellationToken cancellationToken) =>
        RequireCodec().WriteFrameAsync(header, h264Nals, cancellationToken);

    /// <summary>关闭管道端(服务随即读到 EOF)并释放;幂等。</summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        NamedPipeClientStream? pipe;
        lock (_gate)
        {
            pipe = _pipe;
            _pipe = null;
            _codec = null;
        }

        pipe?.Dispose();
        return ValueTask.CompletedTask;
    }

    private HelperPipeCodec RequireCodec()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return Volatile.Read(ref _codec)
            ?? throw new InvalidOperationException($"管道 {PipeName} 尚未连接。");
    }
}
