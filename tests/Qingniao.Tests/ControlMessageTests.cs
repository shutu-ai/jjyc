using System.Text.Json;
using Qingniao.Core.Transport;

namespace Qingniao.Tests;

/// <summary>
/// 控制协议信封与帧头序列化(M2-T4 Step 1 (g) 及信封单元):ControlMessage UTF-8 JSON 往返逐字段相等、
/// 非法信封 fail-closed;SessionHello 协议版本;FrameHeader 24 字节定长小端布局、尾 7 字节保留恒 0。
/// </summary>
public class ControlMessageTests
{
    // ---------------------------------------------------------------- ControlMessage 信封

    [Fact]
    public void ToUtf8_Parse_RoundTripsTypeAndBody()
    {
        var body = JsonSerializer.SerializeToElement(new
        {
            sequence = 7,
            text = "青鸟控制消息",
            nested = new { ok = true, items = new[] { 1, 2, 3 } },
        });
        var message = new ControlMessage { Type = "test.ping", Body = body };

        var parsed = ControlMessage.Parse(message.ToUtf8());

        Assert.Equal("test.ping", parsed.Type);
        Assert.True(JsonElement.DeepEquals(parsed.Body, body));
    }

    [Fact]
    public void Parse_RejectsMalformedEnvelope()
    {
        Assert.Throws<FormatException>(() => ControlMessage.Parse("""{"Body":{"x":1}}"""u8.ToArray())); // 缺 Type
        Assert.Throws<FormatException>(() => ControlMessage.Parse("""{"Type":"","Body":{"x":1}}"""u8.ToArray())); // 空 Type
        Assert.Throws<FormatException>(() => ControlMessage.Parse("""{"Type":"t"}"""u8.ToArray())); // 缺 Body
        Assert.Throws<FormatException>(() => ControlMessage.Parse("[]"u8.ToArray())); // 非对象
        Assert.Throws<FormatException>(() => ControlMessage.Parse("not json"u8.ToArray())); // 非法 JSON
    }

    [Fact]
    public void SessionHello_CarriesCurrentProtocolVersion_AndReadsBack()
    {
        var hello = ControlProtocol.CreateSessionHello();

        Assert.Equal(ControlProtocol.HelloType, hello.Type);
        Assert.Equal(ControlProtocol.CurrentVersion, ControlProtocol.ReadProtocolVersion(hello));
    }

    [Fact]
    public void ReadProtocolVersion_MissingField_ThrowsFormat()
    {
        var bad = new ControlMessage
        {
            Type = ControlProtocol.HelloType,
            Body = JsonSerializer.SerializeToElement(new { other = 1 }),
        };
        Assert.Throws<FormatException>(() => ControlProtocol.ReadProtocolVersion(bad));
    }

    // ---------------------------------------------------------------- FrameHeader(简报 (g))

    /// <summary>(g) 24 字节定长、小端布局、尾 7 字节保留恒 0:逐字节钉死。</summary>
    [Fact]
    public void Serialize_Is24Bytes_LittleEndian_TailSevenBytesZero()
    {
        var header = new FrameHeader
        {
            FrameId = 0x0102030405060708UL,
            CaptureTimestampTicks = unchecked((long)0x1122334455667788UL),
            Flags = 0x81,
        };

        var bytes = header.Serialize();

        Assert.Equal(24, bytes.Length);
        var expected = new byte[]
        {
            // FrameId 小端
            0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01,
            // CaptureTimestampTicks 小端
            0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11,
            // Flags
            0x81,
            // 7 字节保留恒 0
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        };
        Assert.Equal(expected, bytes);
    }

    [Fact]
    public void Serialize_Parse_RoundTrips_AllFieldExtremes()
    {
        var header = new FrameHeader
        {
            FrameId = ulong.MaxValue,
            CaptureTimestampTicks = long.MinValue,
            Flags = 0xFF,
        };

        Assert.Equal(header, FrameHeader.Parse(header.Serialize()));
        Assert.Equal(0, header.Serialize()[17..].ToArray().Sum(b => b)); // 序列化尾 7 字节恒 0,Flags 0xFF 也不外溢
    }

    [Theory]
    [InlineData(23)]
    [InlineData(25)]
    public void Parse_RejectsWrongLength(int length)
    {
        Assert.Throws<FormatException>(() => FrameHeader.Parse(new byte[length]));
    }

    [Fact]
    public void Parse_RejectsNonZeroReservedBytes()
    {
        var bytes = new FrameHeader { FrameId = 1, CaptureTimestampTicks = 2, Flags = 0 }.Serialize();
        bytes[20] = 0x01; // 保留区任一非零字节都拒绝(fail-closed,尽早暴露写入方缺陷)

        Assert.Throws<FormatException>(() => FrameHeader.Parse(bytes));
    }

    [Theory]
    [InlineData(0x00, false)]
    [InlineData(0x01, true)]
    [InlineData(0x02, false)]
    [InlineData(0x03, true)]
    public void FlagKeyFrame_Bit0DrivesIsKeyFrame(byte flags, bool expected)
    {
        Assert.Equal(expected, new FrameHeader { Flags = flags }.IsKeyFrame);
    }
}
