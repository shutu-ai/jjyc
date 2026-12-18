using System.Buffers.Binary;

namespace Qingniao.Core.Transport;

/// <summary>
/// 视频帧头(M2-T4 修订 M2-A):<b>24 字节定长</b>,小端。布局:
/// <c>FrameId(8 字节)‖ CaptureTimestampTicks(8 字节)‖ Flags(1 字节)‖ 保留(7 字节,恒 0)</c>。
/// <para><see cref="CaptureTimestampTicks"/> 仅发送端域内使用(帧间隔 / 抖动 / 采集→编码耗时),
/// 禁止跨机求差(M2-G); Flags 的 bit0 = 关键帧(<see cref="FlagKeyFrame"/>),其余位保留;
/// 保留 7 字节序列化恒写 0,解析发现非零即拒绝(fail-closed,尽早暴露写入方缺陷)。</para>
/// </summary>
public readonly record struct FrameHeader
{
    /// <summary>序列化定长:24 字节。</summary>
    public const int ByteLength = 24;

    /// <summary>Flags bit0:关键帧。</summary>
    public const byte FlagKeyFrame = 0x01;

    private const int ReservedLength = 7;

    /// <summary>帧标识(发送端单调递增,接收端按其保序)。</summary>
    public ulong FrameId { get; init; }

    /// <summary>采集时刻(Stopwatch 域,仅发送端域内使用,M2-G)。</summary>
    public long CaptureTimestampTicks { get; init; }

    /// <summary>标志位:bit0 = 关键帧,其余保留。</summary>
    public byte Flags { get; init; }

    /// <summary>是否关键帧(bit0)。</summary>
    public bool IsKeyFrame => (Flags & FlagKeyFrame) != 0;

    /// <summary>精确序列化为 24 字节小端:FrameId ‖ CaptureTimestampTicks ‖ Flags ‖ 7 字节保留(恒 0)。</summary>
    public byte[] Serialize()
    {
        var bytes = new byte[ByteLength];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, FrameId);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), CaptureTimestampTicks);
        bytes[16] = Flags;
        return bytes; // 尾 7 字节保持默认 0,即「保留恒 0」
    }

    /// <summary>解析 24 字节帧头;长度不符或保留字节非零抛 <see cref="FormatException"/>(fail-closed)。</summary>
    public static FrameHeader Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length != ByteLength)
            throw new FormatException($"帧头须为 {ByteLength} 字节定长,实际 {data.Length} 字节。");
        for (var index = ByteLength - ReservedLength; index < ByteLength; index++)
        {
            if (data[index] != 0)
                throw new FormatException($"帧头保留字节(第 {index} 字节)非零,拒绝解析。");
        }

        return new FrameHeader
        {
            FrameId = BinaryPrimitives.ReadUInt64LittleEndian(data),
            CaptureTimestampTicks = BinaryPrimitives.ReadInt64LittleEndian(data[8..]),
            Flags = data[16],
        };
    }
}
