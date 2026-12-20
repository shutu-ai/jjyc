using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;

namespace Qingniao.Tests;

/// <summary>
/// 测试用管道客户端(模拟助手端,M2-T7):真实 <see cref="NamedPipeClientStream"/>(与服务端不同的进程句柄、真实的内核管道
/// 缓冲与断开语义)+ 与生产同一份 <see cref="HelperPipeCodec"/>。采用默认构造(不指定模拟级别),
/// 与 T8 的 HelperChannel 预期用法一致。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class HelperPipeTestClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;

    private readonly HelperPipeCodec _codec;

    private HelperPipeTestClient(NamedPipeClientStream pipe, HelperPipeCodec codec)
    {
        _pipe = pipe;
        _codec = codec;
    }

    /// <summary>连接本机命名管道(带上限)。</summary>
    public static async Task<HelperPipeTestClient> ConnectAsync(string pipeName, TimeSpan timeout)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync((int)timeout.TotalMilliseconds);
            return new HelperPipeTestClient(pipe, new HelperPipeCodec(pipe));
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    /// <summary>只连接、不包装(用于需要断言「连不上」的用例)。失败时流已释放并抛出底层异常。</summary>
    public static async Task<NamedPipeClientStream> ConnectRawAsync(string pipeName, TimeSpan timeout)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync((int)timeout.TotalMilliseconds);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    public Task<HelperPipeMessage> ReadAsync(CancellationToken cancellationToken) => _codec.ReadAsync(cancellationToken);

    public Task WriteControlAsync(HelperControlMessage message, CancellationToken cancellationToken) =>
        _codec.WriteControlAsync(message, cancellationToken);

    public Task WriteFrameAsync(FrameHeader header, ReadOnlyMemory<byte> h264Nals, CancellationToken cancellationToken) =>
        _codec.WriteFrameAsync(header, h264Nals, cancellationToken);

    /// <summary>绕过编解码器直接写管道(制造协议违例:非 JSON 行、缺字段的消息等)。</summary>
    public Task WriteRawAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken) =>
        _pipe.WriteAsync(bytes, cancellationToken).AsTask(); // Stream 的 ReadOnlyMemory 重载返回 ValueTask

    public ValueTask DisposeAsync() => _pipe.DisposeAsync();

    public void Dispose() => _pipe.Dispose();
}

/// <summary>
/// 独立核验真实命名管道句柄上的安全描述符(M2-H):不经被测代码,直接 <c>GetSecurityInfo</c> 读取内核对象当前的 DACL。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class PipeSecurityReader
{
    private const int SeKernelObject = 6;

    private const uint DaclSecurityInformation = 0x00000004;

    /// <summary>读取句柄当前的自相对安全描述符。</summary>
    public static RawSecurityDescriptor ReadDescriptor(SafePipeHandle handle)
    {
        var error = GetSecurityInfo(
            handle, SeKernelObject, DaclSecurityInformation, IntPtr.Zero, IntPtr.Zero, out _, IntPtr.Zero, out var descriptor);
        if (error != 0)
            throw new Win32Exception(error, "GetSecurityInfo 失败。");
        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            return new RawSecurityDescriptor(bytes, 0);
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern int GetSecurityInfo(
        SafePipeHandle handle,
        int objectType,
        uint securityInfo,
        IntPtr pSidOwner,
        IntPtr pSidGroup,
        out IntPtr pDacl,
        IntPtr pSacl,
        out IntPtr pSecurityDescriptor);

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);
}

/// <summary>
/// 内存回环双工流对(M2-T7 管道协议单元测试用):两端各持一条可读写流,一端写入的字节块按序由另一端读到;
/// 写入永不阻塞(无界缓冲)——编解码器测试因此不受内核管道缓冲区大小的牵制,先写后读也不会死锁。
/// <see cref="CompleteWrites"/> 关闭写端,对端读侧随即 EOF(模拟「对端关闭管道」)。
/// 真实命名管道的端到端行为由 ServiceIpcTests 覆盖;少量用例另用真实匿名管道交叉验证。
/// </summary>
internal sealed class LoopbackStream : Stream
{
    private readonly Channel<byte[]> _inbound;

    private readonly Channel<byte[]> _outbound;

    private byte[]? _chunk;

    private int _offset;

    private LoopbackStream(Channel<byte[]> inbound, Channel<byte[]> outbound)
    {
        _inbound = inbound;
        _outbound = outbound;
    }

    /// <summary>创建一对互连的回环流:Left 写入的由 Right 读到,反之亦然。</summary>
    public static (LoopbackStream Left, LoopbackStream Right) CreatePair()
    {
        var leftToRight = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        var rightToLeft = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        return (new LoopbackStream(rightToLeft, leftToRight), new LoopbackStream(leftToRight, rightToLeft));
    }

    /// <summary>关闭本端写侧:已写入的字节仍可被对端读完,之后对端读侧得到 EOF。</summary>
    public void CompleteWrites() => _outbound.Writer.TryComplete();

    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>按块交付:每次最多返回对端一次写入中尚未读完的字节(不超过缓冲区大小)。</summary>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_chunk is null || _offset >= _chunk.Length)
        {
            _chunk = null;
            if (!await _inbound.Reader.WaitToReadAsync(cancellationToken))
                return 0; // 对端已关闭写侧且数据已读完:EOF
            if (!_inbound.Reader.TryRead(out var chunk))
                continue;

            _chunk = chunk;
            _offset = 0;
        }

        var count = Math.Min(buffer.Length, _chunk!.Length - _offset);
        _chunk.AsMemory(_offset, count).CopyTo(buffer);
        _offset += count;
        return count;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_outbound.Writer.TryWrite(buffer.ToArray()))
            throw new IOException("回环流的写端已关闭。");
        return ValueTask.CompletedTask;
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
