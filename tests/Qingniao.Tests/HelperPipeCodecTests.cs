using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;
using static Qingniao.Tests.NoiseTestSupport;

namespace Qingniao.Tests;

/// <summary>
/// 服务 ↔ 会话助手命名管道协议(M2-T7,M2-I 两类消息)的编解码单元测试。协议文本以 <c>HelperPipeCodec</c> 为准
/// (T8 的 HelperChannel 按此消费),此处钉死线上形状:
/// <list type="bullet">
/// <item>控制消息 = JSON 行 <c>{"type":"…", …其余顶层字段即消息体}\n</c>;type 恒在首位;非法形状一律
/// <see cref="FormatException"/>(fail-closed,不产出半成品消息)。</item>
/// <item>帧消息(助手→服务)= <c>0x02 ‖ [4 字节小端长度] ‖ [24 字节 FrameHeader(T4 同款)‖ H.264]</c>;
/// 1 字节标签把它与以 <c>{</c> 开头的 JSON 行区分开。</item>
/// <item>InputBatch:查看端 QUIC 输入流上的记录(对服务不透明)须为 JSON 对象,服务强制 type=InputBatch 并逐字段透传。</item>
/// <item>读侧 fail-closed:未知首字节 / 超限长度 / 帧短于帧头 / 帧头保留位非零 / 行超限 → <see cref="HelperPipeProtocolException"/>;
/// 干净 EOF → <see cref="EndOfStreamException"/>;消息中途被截断 → <see cref="HelperPipeProtocolException"/>。</item>
/// </list>
/// 收发在内存回环流对上进行(两段编解码器各执一端;写入不阻塞,先写后读不死锁),EOF 类用例另在真实匿名管道上
/// 交叉验证;真实命名管道的端到端行为见 ServiceIpcTests。所有等待带上限。
/// </summary>
public class HelperPipeCodecTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    private static byte[] Payload(int size, byte seed) =>
        Enumerable.Range(0, size).Select(index => (byte)(index * 7 + seed)).ToArray();

    private static async Task<T> Within<T>(Task<T> task) => await task.WaitAsync(TestTimeout);

    private static async Task Within(Task task) => await task.WaitAsync(TestTimeout);

    private static async Task Within(ValueTask task) => await task.AsTask().WaitAsync(TestTimeout);

    // ---------------------------------------------------------------- 控制消息(JSON 行)

    [Fact]
    public void ControlMessage_ToUtf8_IsCompactJsonLine_TypeFirst_BodyFieldsVerbatim()
    {
        var message = new HelperControlMessage
        {
            Type = HelperMessageTypes.InputBatch,
            Body = JsonSerializer.SerializeToElement(new { seq = 7, tick = 1234567890L, events = new[] { new { k = "key", p = "AAAA" } } }),
        };

        var utf8 = message.ToUtf8();

        Assert.Equal(
            """{"type":"InputBatch","seq":7,"tick":1234567890,"events":[{"k":"key","p":"AAAA"}]}""",
            Encoding.UTF8.GetString(utf8)); // 无空白、type 在首位、消息体字段逐个原样写出(嵌套结构保持)
    }

    [Fact]
    public void ControlMessage_Parse_RoundTrips_TypeAndBody()
    {
        var original = new HelperControlMessage
        {
            Type = HelperMessageTypes.SessionEnded,
            Body = JsonSerializer.SerializeToElement(new { reason = "resized" }),
        };

        var parsed = HelperControlMessage.Parse(original.ToUtf8());

        Assert.Equal(HelperMessageTypes.SessionEnded, parsed.Type);
        Assert.Equal(JsonValueKind.Object, parsed.Body.ValueKind);
        Assert.True(JsonElement.DeepEquals(original.Body, parsed.Body));
        Assert.Equal(original.ToUtf8(), parsed.ToUtf8());
    }

    [Fact]
    public void ControlMessage_Parse_ToleratesTrailingNewlineAndCarriageReturn()
    {
        var parsed = HelperControlMessage.Parse(Encoding.UTF8.GetBytes("{\"type\":\"HelperReady\"}\r\n"));

        Assert.Equal(HelperMessageTypes.HelperReady, parsed.Type);
        Assert.Empty(parsed.Body.EnumerateObject());
    }

    [Theory]
    [InlineData("这不是 JSON")]
    [InlineData("[]")]
    [InlineData("""{"reason":"x"}""")]
    [InlineData("""{"type":""}""")]
    [InlineData("""{"type":5}""")]
    [InlineData("""{"type":"SessionEnded"} trailing""")]
    public void ControlMessage_Parse_RejectsMalformedShapes(string text)
    {
        Assert.Throws<FormatException>(() => HelperControlMessage.Parse(Encoding.UTF8.GetBytes(text)));
    }

    [Fact]
    public void ControlMessage_UndefinedOrNonObjectBody_RejectedOnWrite()
    {
        Assert.Throws<FormatException>(() => new HelperControlMessage { Type = "x", Body = default }.ToUtf8());
        Assert.Throws<FormatException>(() => new HelperControlMessage { Type = "x", Body = JsonSerializer.SerializeToElement(5) }.ToUtf8());
        Assert.Throws<FormatException>(() => new HelperControlMessage { Type = "", Body = JsonSerializer.SerializeToElement(new { }) }.ToUtf8());
    }

    [Fact]
    public void InputEnvelope_ForcesInputBatchType_PassesOtherTopLevelFieldsVerbatim()
    {
        // 查看端的输入信封:对服务不透明,这里用一个带 seq/tick/events 的对象代表;信封自带的 type(无论是何值)被覆盖
        var envelope = """{"type":"whatever","seq":7,"tick":123,"events":[{"k":"mouse","p":"AQID"}]}"""u8.ToArray();

        var message = HelperControlMessage.FromInputEnvelope(envelope);

        Assert.Equal(HelperMessageTypes.InputBatch, message.Type);
        var expected = JsonDocument.Parse("""{"seq":7,"tick":123,"events":[{"k":"mouse","p":"AQID"}]}""").RootElement;
        Assert.True(JsonElement.DeepEquals(expected, message.Body));
        Assert.Equal("""{"type":"InputBatch","seq":7,"tick":123,"events":[{"k":"mouse","p":"AQID"}]}""", Encoding.UTF8.GetString(message.ToUtf8()));
    }

    [Theory]
    [InlineData(0, 1, 2, 3)]                         // 二进制垃圾
    [InlineData((byte)'[', (byte)'1', (byte)']')]    // JSON 数组
    [InlineData((byte)'{')]                          // 截断的 JSON
    public void InputEnvelope_RejectsNonJsonObjects(params byte[] record)
    {
        Assert.Throws<FormatException>(() => HelperControlMessage.FromInputEnvelope(record));
    }

    // ---------------------------------------------------------------- 具名消息

    [Fact]
    public void SessionStart_RoundTrips_AndWireShapeIsPinned()
    {
        var start = new HelperSessionStart("0f1e2d3c4b5a6978", Width: 0, Height: 0, Fps: 30, BitrateKbps: 8000);

        var message = start.ToMessage();

        Assert.Equal(HelperMessageTypes.SessionStart, message.Type);
        Assert.Equal(
            """{"type":"SessionStart","sessionId":"0f1e2d3c4b5a6978","width":0,"height":0,"fps":30,"bitrateKbps":8000}""",
            Encoding.UTF8.GetString(message.ToUtf8()));
        Assert.Equal(start, HelperSessionStart.FromMessage(message));
    }

    [Theory]
    [InlineData("""{"type":"SessionStart","width":0,"height":0,"fps":30,"bitrateKbps":8000}""")]      // 缺 sessionId
    [InlineData("""{"type":"SessionStart","sessionId":"","width":0,"height":0,"fps":30,"bitrateKbps":8000}""")]
    [InlineData("""{"type":"SessionStart","sessionId":"s","width":-1,"height":0,"fps":30,"bitrateKbps":8000}""")]
    [InlineData("""{"type":"SessionStart","sessionId":"s","width":0,"height":0,"fps":0,"bitrateKbps":8000}""")]
    [InlineData("""{"type":"SessionStart","sessionId":"s","width":0,"height":0,"fps":30,"bitrateKbps":25000}""")]
    [InlineData("""{"type":"SessionStart","sessionId":"s","width":0,"height":0,"fps":30}""")]           // 缺 bitrateKbps
    [InlineData("""{"type":"SessionEnded","sessionId":"s","width":0,"height":0,"fps":30,"bitrateKbps":8000}""")] // 类型不符
    public void SessionStart_RejectsInvalidShapes(string json)
    {
        Assert.Throws<FormatException>(() => HelperSessionStart.FromMessage(HelperControlMessage.Parse(Encoding.UTF8.GetBytes(json))));
    }

    [Fact]
    public void SessionEnded_RoundTrips_AndRejectsBlankReason()
    {
        var ended = new HelperSessionEnded("resized").ToMessage();

        Assert.Equal("""{"type":"SessionEnded","reason":"resized"}""", Encoding.UTF8.GetString(ended.ToUtf8()));
        Assert.Equal(new HelperSessionEnded("resized"), HelperSessionEnded.FromMessage(ended));

        Assert.Throws<FormatException>(() => HelperSessionEnded.FromMessage(HelperControlMessage.Parse("""{"type":"SessionEnded"}"""u8.ToArray())));
        Assert.Throws<FormatException>(() => HelperSessionEnded.FromMessage(HelperReadyMessage.ToMessage())); // 类型不符
    }

    [Fact]
    public void HelperReady_HasEmptyBody()
    {
        var ready = HelperReadyMessage.ToMessage();

        Assert.Equal("""{"type":"HelperReady"}""", Encoding.UTF8.GetString(ready.ToUtf8()));
        Assert.True(HelperReadyMessage.Is(ready));
    }

    // ---------------------------------------------------------------- 帧消息(长度前缀二进制)

    [Fact]
    public async Task FrameMessage_WireLayout_IsTagLengthHeaderPayload()
    {
        var (left, right) = LoopbackStream.CreatePair();
        try
        {
            var header = new FrameHeader { FrameId = 42, CaptureTimestampTicks = 1234567890123, Flags = FrameHeader.FlagKeyFrame };
            var payload = Payload(1000, seed: 9);
            var write = new HelperPipeCodec(left).WriteFrameAsync(header, payload, CancellationToken.None);

            var raw = new byte[HelperPipeCodec.FrameMessageHeaderLength + FrameHeader.ByteLength + payload.Length]; // 1 标签 + 4 长度 + 24 帧头 + 载荷
            await Within(right.ReadExactlyAsync(raw)); // 旁路直接读线上字节,钉死布局
            await Within(write);

            Assert.Equal(HelperPipeCodec.FrameTag, raw[0]);
            Assert.Equal(FrameHeader.ByteLength + payload.Length, BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(1)));
            Assert.Equal(header.Serialize(), raw.Skip(5).Take(FrameHeader.ByteLength).ToArray());
            Assert.Equal(payload, raw[(HelperPipeCodec.FrameMessageHeaderLength + FrameHeader.ByteLength)..]);
        }
        finally
        {
            left.Dispose();
            right.Dispose();
        }
    }

    [Fact]
    public async Task ControlAndFrameMessages_RoundTripInOrder_BytesIntact()
    {
        var (left, right) = LoopbackStream.CreatePair();
        try
        {
            var writer = new HelperPipeCodec(left);
            var reader = new HelperPipeCodec(right);
            var large = Payload(70 * 1024, seed: 3); // 跨多个读缓冲块
            var frames = new[]
            {
                new FrameHeader { FrameId = 0, CaptureTimestampTicks = 100, Flags = FrameHeader.FlagKeyFrame },
                new FrameHeader { FrameId = 1, CaptureTimestampTicks = 104, Flags = 0 },
                new FrameHeader { FrameId = 2, CaptureTimestampTicks = 108, Flags = 0 },
            };
            var payloads = new[] { Payload(1024, seed: 1), large, Payload(200 * 1024, seed: 5) };

            await Within(writer.WriteControlAsync(HelperReadyMessage.ToMessage(), CancellationToken.None));
            for (var index = 0; index < frames.Length; index++)
                await Within(writer.WriteFrameAsync(frames[index], payloads[index], CancellationToken.None));
            await Within(writer.WriteControlAsync(new HelperSessionEnded("done").ToMessage(), CancellationToken.None));

            var ready = Assert.IsType<HelperControlLine>(await Within(reader.ReadAsync(CancellationToken.None)));
            Assert.Equal(HelperMessageTypes.HelperReady, ready.Message.Type);
            for (var index = 0; index < frames.Length; index++)
            {
                var frame = Assert.IsType<HelperVideoFrame>(await Within(reader.ReadAsync(CancellationToken.None)));
                Assert.Equal(frames[index], frame.Header);
                Assert.Equal((ulong)index, frames[index].FrameId); // FrameBatch 转发顺序保序
                Assert.Equal(payloads[index], frame.H264Nals);
            }

            var last = Assert.IsType<HelperControlLine>(await Within(reader.ReadAsync(CancellationToken.None)));
            Assert.Equal(new HelperSessionEnded("done"), HelperSessionEnded.FromMessage(last.Message));
        }
        finally
        {
            left.Dispose();
            right.Dispose();
        }
    }

    [Fact]
    public async Task EmptyPayloadFrame_RoundTrips()
    {
        var (left, right) = LoopbackStream.CreatePair();
        try
        {
            var header = new FrameHeader { FrameId = 7, CaptureTimestampTicks = 1, Flags = 0 };
            var write = new HelperPipeCodec(left).WriteFrameAsync(header, ReadOnlyMemory<byte>.Empty, CancellationToken.None);

            var frame = Assert.IsType<HelperVideoFrame>(await Within(new HelperPipeCodec(right).ReadAsync(CancellationToken.None)));
            await Within(write);

            Assert.Equal(header, frame.Header);
            Assert.Empty(frame.H264Nals);
        }
        finally
        {
            left.Dispose();
            right.Dispose();
        }
    }

    [Fact]
    public async Task ConcurrentWriters_ControlLinesAreNotInterleaved()
    {
        var (left, right) = LoopbackStream.CreatePair();
        try
        {
            var writer = new HelperPipeCodec(left);
            var writerIds = Enumerable.Range(0, 8).ToArray();
            var writes = Task.WhenAll(writerIds.Select(id => writer.WriteControlAsync(
                new HelperControlMessage
                {
                    Type = "bulk",
                    Body = JsonSerializer.SerializeToElement(new { padding = new string((char)('A' + id), 4000) }),
                },
                CancellationToken.None)));

            var reader = new HelperPipeCodec(right);
            var seen = new List<int>();
            for (var index = 0; index < writerIds.Length; index++)
            {
                var line = Assert.IsType<HelperControlLine>(await Within(reader.ReadAsync(CancellationToken.None)));
                var padding = line.Message.Body.GetProperty("padding").GetString()!;
                seen.Add(padding[0] - 'A');
                Assert.All(padding, character => Assert.Equal(padding[0], character)); // 每一行自成一体:没有任何别的写者插进来
            }

            await Within(writes);
            Assert.Equal(writerIds.Order(), seen.Order());
        }
        finally
        {
            left.Dispose();
            right.Dispose();
        }
    }

    // ---------------------------------------------------------------- 读侧 fail-closed

    [Fact]
    public async Task UnknownLeadingByte_ThrowsProtocolException()
    {
        var (left, right) = LoopbackStream.CreatePair();
        try
        {
            await left.WriteAsync(new byte[] { 0x7F, 0x01, 0x02 });
            left.CompleteWrites();

            await Assert.ThrowsAsync<HelperPipeProtocolException>(() => new HelperPipeCodec(right).ReadAsync(CancellationToken.None));
        }
        finally
        {
            left.Dispose();
            right.Dispose();
        }
    }

    [Fact]
    public async Task OversizeFrameLength_ThrowsProtocolException()
    {
        var (left, right) = LoopbackStream.CreatePair();
        try
        {
            var declared = HelperPipeCodec.MaxFrameMessageBytes + 1;
            await left.WriteAsync(new byte[] { HelperPipeCodec.FrameTag, (byte)declared, (byte)(declared >> 8), (byte)(declared >> 16), (byte)(declared >> 24) });

            await Assert.ThrowsAsync<HelperPipeProtocolException>(() => new HelperPipeCodec(right).ReadAsync(CancellationToken.None));
        }
        finally
        {
            left.Dispose();
            right.Dispose();
        }
    }

    [Fact]
    public async Task FrameShorterThanHeaderLength_ThrowsProtocolException()
    {
        var (left, right) = LoopbackStream.CreatePair();
        try
        {
            await left.WriteAsync(new byte[] { HelperPipeCodec.FrameTag, 23, 0, 0, 0 }); // 长度 23 < 24 字节帧头

            await Assert.ThrowsAsync<HelperPipeProtocolException>(() => new HelperPipeCodec(right).ReadAsync(CancellationToken.None));
        }
        finally
        {
            left.Dispose();
            right.Dispose();
        }
    }

    [Fact]
    public async Task FrameHeaderWithNonZeroReservedBytes_ThrowsProtocolException()
    {
        var (left, right) = LoopbackStream.CreatePair();
        try
        {
            var header = new FrameHeader { FrameId = 1, CaptureTimestampTicks = 1 }.Serialize();
            header[^1] = 0xFF; // 保留字节必须恒 0(T4 fail-closed)
            await left.WriteAsync(new byte[] { HelperPipeCodec.FrameTag, 24, 0, 0, 0 }.Concat(header).ToArray());

            await Assert.ThrowsAsync<HelperPipeProtocolException>(() => new HelperPipeCodec(right).ReadAsync(CancellationToken.None));
        }
        finally
        {
            left.Dispose();
            right.Dispose();
        }
    }

    [Fact]
    public async Task ControlLineExceedingLimit_ThrowsProtocolException()
    {
        var (left, right) = LoopbackStream.CreatePair();
        try
        {
            var line = new byte[HelperPipeCodec.MaxControlLineBytes + 1];
            line[0] = (byte)'{';
            await left.WriteAsync(line);

            await Assert.ThrowsAsync<HelperPipeProtocolException>(() => new HelperPipeCodec(right).ReadAsync(CancellationToken.None));
        }
        finally
        {
            left.Dispose();
            right.Dispose();
        }
    }

    [Fact]
    public async Task CleanEof_ThrowsEndOfStream()
    {
        var (left, right) = CreatePipePair();
        try
        {
            left.CloseWriteEnd(); // 对端在消息边界上关闭管道(服务结束会话 / 助手退出)

            await Assert.ThrowsAsync<EndOfStreamException>(() => new HelperPipeCodec(right).ReadAsync(CancellationToken.None));
        }
        finally
        {
            left.Dispose();
            right.Dispose();
        }
    }

    [Theory]
    [InlineData(0, false)] // 帧消息只写到长度前缀
    [InlineData(1, false)] // 帧载荷写到一半
    [InlineData(2, false)] // 控制行写到一半(未遇换行)
    [InlineData(0, true)]  // 控制行带换行后紧接半截帧
    public async Task MessageTruncatedByEof_ThrowsProtocolException(int stage, bool controlFirst)
    {
        var (left, right) = CreatePipePair();
        try
        {
            if (controlFirst)
                await left.WriteAsync("""{"type":"HelperReady"}"""u8.ToArray().Concat(new byte[] { (byte)'\n' }).ToArray());
            byte[] tail = stage switch
            {
                0 => [HelperPipeCodec.FrameTag],
                1 => [HelperPipeCodec.FrameTag, 64, 0, 0, 0, .. new byte[10]],
                _ => """{"type":"HelperReady"}"""u8.ToArray(), // 没有换行就 EOF
            };
            await left.WriteAsync(tail);
            left.CloseWriteEnd();

            var reader = new HelperPipeCodec(right);
            if (controlFirst)
            {
                // 先到的完整控制行照常交付,截断发生在其后那条消息上
                Assert.IsType<HelperControlLine>(await Within(reader.ReadAsync(CancellationToken.None)));
            }

            var exception = await Assert.ThrowsAsync<HelperPipeProtocolException>(
                () => reader.ReadAsync(CancellationToken.None));
            Assert.IsType<EndOfStreamException>(exception.InnerException);
        }
        finally
        {
            left.Dispose();
            right.Dispose();
        }
    }

    [Fact]
    public void Codec_RequiresDuplexStream_AndNullsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new HelperPipeCodec(null!));
        using var readOnly = new MemoryStream([1], writable: false);
        Assert.Throws<ArgumentException>(() => new HelperPipeCodec(readOnly));
    }
}
