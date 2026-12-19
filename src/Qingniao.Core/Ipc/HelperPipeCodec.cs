using System.Buffers.Binary;
using System.Buffers;
using Qingniao.Core.Crypto;
using Qingniao.Core.Transport;

namespace Qingniao.Core.Ipc;

/// <summary>管道上已解帧的一条消息(M2-T7):控制行或视频帧。</summary>
public abstract record HelperPipeMessage;

/// <summary>控制行:一条 JSON 消息(两个方向都有)。</summary>
public sealed record HelperControlLine(HelperControlMessage Message) : HelperPipeMessage;

/// <summary>视频帧(助手→服务,二进制):帧头与 H.264 NAL 字节。</summary>
public sealed record HelperVideoFrame(FrameHeader Header, byte[] H264Nals) : HelperPipeMessage;

/// <summary>
/// 管道协议违例(M2-T7):未知首字节、长度越界、帧头非法、行超限,或对端在消息中途关闭(内含
/// <see cref="EndOfStreamException"/>)。语义:该管道连接不可继续使用(fail-closed),调用方应结束会话。
/// </summary>
public sealed class HelperPipeProtocolException : Exception
{
    public HelperPipeProtocolException(string message)
        : base(message)
    {
    }

    public HelperPipeProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// 服务 ↔ 会话助手管道的帧编解码器(M2-T7,修订 M2-I 两类消息)。包在一条双工字节流(命名管道)上,
/// 服务端(<c>Qingniao.Service</c> 的 <c>ServiceIpcServer</c>)与助手端(T8 的 <c>HelperChannel</c>)共用同一份实现,
/// 保证两端线上形状逐字节一致。<see cref="HelperPipeCodec"/> 不拥有底层流。
/// <para><b>线上格式</b></para>
/// <list type="bullet">
/// <item><b>控制消息 = JSON 行</b>:<c>{"type":"…", …消息体字段}\n</c>(UTF-8,紧凑,type 在首位;见 <see cref="HelperControlMessage"/>)。
/// 以 <c>{</c>(0x7B)开头。</item>
/// <item><b>帧消息 = 长度前缀二进制</b>(助手→服务):<c>0x02 ‖ [4 字节小端长度 L] ‖ [L 字节 = 24 字节
/// <see cref="FrameHeader"/>(与 T4 线上同布局、同字节序)‖ H.264 NAL]</c>,L ∈ [24, 24 + 单帧上限 16 MiB]。
/// 1 字节标签把帧与 JSON 行区分开——纯长度前缀的首字节可能是 0x7B,与 <c>{</c> 有歧义。</item>
/// </list>
/// <para><b>读侧 fail-closed</b>:未知首字节、长度越界、帧头保留位非零、控制行超过 <see cref="MaxControlLineBytes"/>,
/// 或对端在消息中途关闭,一律 <see cref="HelperPipeProtocolException"/>,不产出半成品消息;
/// 对端恰在消息边界上关闭抛 <see cref="EndOfStreamException"/>(干净 EOF:会话正常结束的信号)。</para>
/// <para><b>并发</b>:多个写者经内部闸串行化(每条消息完整写出后才轮到下一个);读侧须单读者。</para>
/// </summary>
public sealed class HelperPipeCodec
{
    /// <summary>帧消息首字节标签。</summary>
    public const byte FrameTag = 0x02;

    /// <summary>长度前缀字节数(小端 int32)。</summary>
    public const int LengthPrefixLength = 4;

    /// <summary>帧消息中帧头的起始偏移:1 字节标签 + 4 字节长度。</summary>
    public const int FrameMessageHeaderLength = 1 + LengthPrefixLength;

    /// <summary>控制行上限(含消息体):QUIC 输入记录上限 1 MiB 加透传余量。</summary>
    public const int MaxControlLineBytes = StreamCrypto.MaxPlaintextLength + 64 * 1024;

    /// <summary>
    /// 单帧 H.264 载荷上限(16 MiB),与 T4 载体的单帧载荷上限同值——T4 的那个常量所在类型标注为 Windows 专用,
    /// 平台中立的编解码器不得引用它,故此处独立声明。
    /// </summary>
    public const int MaxFramePayloadBytes = 16 * 1024 * 1024;

    /// <summary>帧消息单条上限(帧头 + 载荷)。</summary>
    public const int MaxFrameMessageBytes = MaxFramePayloadBytes + FrameHeader.ByteLength;

    /// <summary>JSON 行首字节(<c>{</c>)。</summary>
    public const byte ControlLineStart = (byte)'{';

    private const int ReadBufferSize = 64 * 1024;

    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly byte[] _readBuffer = new byte[ReadBufferSize];
    private int _readStart;
    private int _readEnd;

    /// <summary>构造:流须可读写双工(命名管道、匿名管道对)。</summary>
    /// <exception cref="ArgumentException">流不可读或不可写。</exception>
    public HelperPipeCodec(Stream duplexStream)
    {
        ArgumentNullException.ThrowIfNull(duplexStream);
        if (!duplexStream.CanRead || !duplexStream.CanWrite)
            throw new ArgumentException("管道编解码器需要可读写的双工流。", nameof(duplexStream));
        _stream = duplexStream;
    }

    /// <summary>读下一条消息(控制行或帧)。</summary>
    /// <exception cref="EndOfStreamException">对端恰在消息边界上关闭管道(干净 EOF)。</exception>
    /// <exception cref="HelperPipeProtocolException">线上形状非法,或对端在消息中途关闭。</exception>
    /// <exception cref="FormatException">控制行不是合法的管道控制消息。</exception>
    public async Task<HelperPipeMessage> ReadAsync(CancellationToken cancellationToken)
    {
        var first = await ReadByteOrEofAsync(cancellationToken);
        if (first < 0)
            throw new EndOfStreamException("管道已关闭(对端在消息边界上结束)。");
        if (first == FrameTag)
            return await ReadFrameAsync(cancellationToken);
        if (first == ControlLineStart)
            return new HelperControlLine(HelperControlMessage.Parse(await ReadLineAsync(first, cancellationToken)));

        throw new HelperPipeProtocolException(
            $"管道消息首字节 0x{first:X2} 非法(应为 JSON 行首字节 0x{ControlLineStart:X2} 或帧标签 0x{FrameTag:X2}),连接终止。");
    }

    /// <summary>写出一条控制消息(单次写入整行,含行尾换行)。与其他写者串行化。</summary>
    public async Task WriteControlAsync(HelperControlMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var line = message.ToUtf8();
        var framed = new byte[line.Length + 1];
        line.CopyTo(framed, 0);
        framed[^1] = (byte)'\n';
        await WriteUnderGateAsync(framed, cancellationToken);
    }

    /// <summary>写出一帧:标签 ‖ 长度 ‖ 帧头 ‖ H.264 字节(帧头与首块载荷同属一次持闸写入)。</summary>
    /// <exception cref="ArgumentOutOfRangeException">载荷超过单帧上限。</exception>
    public async Task WriteFrameAsync(FrameHeader header, ReadOnlyMemory<byte> h264Nals, CancellationToken cancellationToken)
    {
        if (h264Nals.Length > MaxFrameMessageBytes - FrameHeader.ByteLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(h264Nals), h264Nals.Length, $"单帧载荷超过上限 {MaxFrameMessageBytes - FrameHeader.ByteLength} 字节。");
        }

        var prefix = new byte[FrameMessageHeaderLength + FrameHeader.ByteLength];
        prefix[0] = FrameTag;
        BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(1), FrameHeader.ByteLength + h264Nals.Length);
        header.Serialize().CopyTo(prefix, FrameMessageHeaderLength);

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await _stream.WriteAsync(prefix, cancellationToken);
            if (!h264Nals.IsEmpty)
                await _stream.WriteAsync(h264Nals, cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // ---------------------------------------------------------------- 读

    /// <summary>读 1 字节;干净 EOF 返回 -1。</summary>
    private async Task<int> ReadByteOrEofAsync(CancellationToken cancellationToken)
    {
        if (Available == 0 && await FillAsync(cancellationToken) == 0)
            return -1;
        return _readBuffer[_readStart++];
    }

    /// <summary>读到行尾换行为止(不含换行),返回整行;<paramref name="firstByte"/> 是已在 <see cref="ReadAsync"/> 消费掉的行首字节。</summary>
    private async Task<byte[]> ReadLineAsync(int firstByte, CancellationToken cancellationToken)
    {
        var line = new ArrayBufferWriter<byte>(initialCapacity: 256);
        line.Write([(byte)firstByte]);
        while (true)
        {
            if (Available == 0)
            {
                if (await FillAsync(cancellationToken) == 0)
                    throw Truncated("控制行尚未结束,对端已关闭管道。");
                continue;
            }

            var chunk = _readBuffer.AsSpan(_readStart, Available);
            var newline = chunk.IndexOf((byte)'\n');
            var taken = newline >= 0 ? newline : chunk.Length;
            line.Write(chunk[..taken]);
            _readStart += newline >= 0 ? newline + 1 : taken;
            if (line.WrittenCount > MaxControlLineBytes)
                throw new HelperPipeProtocolException($"控制行超过上限 {MaxControlLineBytes} 字节,连接终止。");
            if (newline >= 0)
                return line.WrittenSpan.ToArray();
        }
    }

    private async Task<HelperVideoFrame> ReadFrameAsync(CancellationToken cancellationToken)
    {
        var lengthBytes = new byte[LengthPrefixLength];
        await ReadExactlyAsync(lengthBytes, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
        if (length < FrameHeader.ByteLength || length > MaxFrameMessageBytes)
        {
            throw new HelperPipeProtocolException(
                $"帧消息声明长度 {length} 越界(应为 [{FrameHeader.ByteLength}, {MaxFrameMessageBytes}]),连接终止。");
        }

        var message = new byte[length];
        await ReadExactlyAsync(message, cancellationToken);

        FrameHeader header;
        try
        {
            header = FrameHeader.Parse(message.AsSpan(0, FrameHeader.ByteLength)); // 24 字节定长,保留位须恒 0(与 T4 同一 fail-closed 判定)
        }
        catch (FormatException exception)
        {
            throw new HelperPipeProtocolException("帧消息的帧头非法,连接终止。", exception);
        }

        return new HelperVideoFrame(header, message[FrameHeader.ByteLength..]);
    }

    /// <summary>读满缓冲;EOF 时抛「消息中途被截断」。</summary>
    private async Task ReadExactlyAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        while (!destination.IsEmpty)
        {
            if (Available == 0)
            {
                if (await FillAsync(cancellationToken) == 0)
                    throw Truncated("消息尚未读完,对端已关闭管道。");
                continue;
            }

            var copied = Math.Min(Available, destination.Length);
            _readBuffer.AsSpan(_readStart, copied).CopyTo(destination.Span);
            _readStart += copied;
            destination = destination[copied..];
        }
    }

    /// <summary>从流补足读缓冲;返回读到的字节数(0 = EOF)。</summary>
    private async Task<int> FillAsync(CancellationToken cancellationToken)
    {
        _readStart = 0;
        _readEnd = await _stream.ReadAsync(_readBuffer, cancellationToken);
        return _readEnd;
    }

    private int Available => _readEnd - _readStart;

    private static HelperPipeProtocolException Truncated(string message) =>
        new(message, new EndOfStreamException());

    // ---------------------------------------------------------------- 写

    private async Task WriteUnderGateAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await _stream.WriteAsync(buffer, cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }
}
