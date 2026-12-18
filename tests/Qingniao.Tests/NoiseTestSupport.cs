using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Qingniao.Core.Crypto;
using Qingniao.Core.Identity;

namespace Qingniao.Tests;

/// <summary>规范向量的一条消息(payload / ciphertext 均为向量原文字节)。</summary>
public sealed record SpecMessage(byte[] Payload, byte[] Ciphertext);

/// <summary>
/// 规范向量的一条用例:双方静态 / 临时私钥、prologue、期望 handshake_hash 与全部消息
/// (Noise_XX:前 3 条为握手,其后为 split 后传输)。条目字段原样来自 <c>TestAssets/noise-vectors-xx.json</c>。
/// </summary>
public sealed record SpecVector(
    string Source,
    string ProtocolName,
    byte[] InitPrologue,
    byte[] InitStatic,
    byte[] InitEphemeral,
    byte[] RespPrologue,
    byte[] RespStatic,
    byte[] RespEphemeral,
    byte[] HandshakeHash,
    IReadOnlyList<SpecMessage> Messages);

/// <summary>
/// Noise 测试构件(与 <c>NoiseTests.cs</c> 配套;为满足单文件 800 行上限自测试类拆出):有界等待、匿名管道双工流、
/// 在线中继、会话对、静默传输、规范向量读取、流氓身份绑定等。仅测试工程内部使用。
/// </summary>
internal static class NoiseTestSupport
{
    // ---------------------------------------------------------------- 共享常量

    /// <summary>各测试共用的小样本明文。</summary>
    internal static readonly byte[] Sample = Encoding.UTF8.GetBytes("qingniao noise record");

    /// <summary>单次等待上限:对端在握手失败后不关闭连接之类的回归必须快速失败,而不是让测试挂死。</summary>
    internal static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>XX 模式握手消息条数;规范向量中其后的消息即 split 后传输。</summary>
    internal const int HandshakeMessageCount = 3;

    /// <summary>规范向量资产(随生成输出复制)相对测试程序目录的路径。</summary>
    internal const string SpecVectorPath = "TestAssets/noise-vectors-xx.json";

    // ---------------------------------------------------------------- 规范向量

    /// <summary>读取已落库的规范向量资产(缺失即失败,绝不静默跳过)。条目字段原样:cacophony 用 protocol_name,noise-c 用 name。</summary>
    internal static IReadOnlyList<SpecVector> LoadSpecVectors()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, SpecVectorPath)));
        return document.RootElement.GetProperty("vectors").EnumerateArray()
            .Select(entry => new SpecVector(
                entry.GetProperty("_source").GetString()!,
                entry.TryGetProperty("protocol_name", out var protocolName)
                    ? protocolName.GetString()!
                    : entry.GetProperty("name").GetString()!,
                Hex(entry, "init_prologue"),
                Hex(entry, "init_static"),
                Hex(entry, "init_ephemeral"),
                Hex(entry, "resp_prologue"),
                Hex(entry, "resp_static"),
                Hex(entry, "resp_ephemeral"),
                Hex(entry, "handshake_hash"),
                entry.GetProperty("messages").EnumerateArray()
                    .Select(message => new SpecMessage(Hex(message, "payload"), Hex(message, "ciphertext")))
                    .ToList()))
            .ToList();
    }

    /// <summary>取向量条目的十六进制字段为字节。</summary>
    internal static byte[] Hex(JsonElement element, string name) => Convert.FromHexString(element.GetProperty(name).GetString()!);

    /// <summary>用向量密钥跑完 3 条握手消息,返回发起方 split 密钥(确定性,供 HKDF 派生测试复用)。</summary>
    internal static NoiseTransportKeys RunSpecHandshake(SpecVector vector)
    {
        using var initiator = new NoiseXxHandshake(isInitiator: true, vector.InitStatic, vector.InitEphemeral, vector.InitPrologue);
        using var responder = new NoiseXxHandshake(isInitiator: false, vector.RespStatic, vector.RespEphemeral, vector.RespPrologue);
        for (var index = 0; index < HandshakeMessageCount; index++)
        {
            var message = vector.Messages[index];
            if (index % 2 == 0)
                responder.ReadMessage(initiator.WriteMessage(message.Payload));
            else
                initiator.ReadMessage(responder.WriteMessage(message.Payload));
        }
        return initiator.Split();
    }

    // ---------------------------------------------------------------- 有界等待与传输夹具

    internal static async Task<T> Within<T>(Task<T> task) => await task.WaitAsync(TestTimeout);

    internal static Task Within(Task task) => task.WaitAsync(TestTimeout);

    internal static Task Within(ValueTask task) => task.AsTask().WaitAsync(TestTimeout);

    /// <summary>断言传输已被释放:读操作立即抛 ObjectDisposedException(带上限——未释放的管道读会一直阻塞)。</summary>
    internal static async Task AssertDisposedAsync(Stream transport) =>
        await Within(Assert.ThrowsAsync<ObjectDisposedException>(() => transport.ReadAsync(new byte[1], 0, 1, CancellationToken.None)));

    internal static NodeIdentity NewIdentity() =>
        new(RandomNumberGenerator.GetBytes(NodeIdentity.Ed25519SeedLength), RandomNumberGenerator.GetBytes(NodeIdentity.X25519StaticPrivateLength));

    /// <summary>按(流类型, 序号)确定、长度在 8..57 字节间变化的测试载荷(并发的两流互不相同)。</summary>
    internal static byte[] Payload(byte streamKind, int index)
    {
        var payload = new byte[8 + index % 50];
        payload[0] = streamKind;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(1), index);
        return payload;
    }

    /// <summary>按场景篡改一条记录(密文 / tag / 长度前缀单字节翻转,或截断、追加)。</summary>
    internal static byte[] Tamper(byte[] record, string tamper) => tamper switch
    {
        "ciphertext-byte-flipped" => FlipByte(record, sizeof(uint)),
        "tag-byte-flipped" => FlipByte(record, record.Length - 1),
        "length-prefix-byte-flipped" => FlipByte(record, 0),
        "truncated" => record[..^1],
        "extended" => [.. record, 0x00],
        _ => throw new ArgumentOutOfRangeException(nameof(tamper)),
    };

    internal static byte[] FlipByte(byte[] bytes, int index) => [.. bytes[..index], (byte)(bytes[index] ^ 0x01), .. bytes[(index + 1)..]];

    /// <summary>经匿名管道对跑真实握手得到的会话对(双方会话、传输与身份),测试结束统一释放。</summary>
    internal sealed class SessionPair : IAsyncDisposable
    {
        private SessionPair(
            SessionCrypto initiator,
            SessionCrypto responder,
            PipeDuplexStream initiatorTransport,
            PipeDuplexStream responderTransport,
            NodeIdentity initiatorIdentity,
            NodeIdentity responderIdentity)
        {
            Initiator = initiator;
            Responder = responder;
            InitiatorTransport = initiatorTransport;
            ResponderTransport = responderTransport;
            InitiatorIdentity = initiatorIdentity;
            ResponderIdentity = responderIdentity;
        }

        internal SessionCrypto Initiator { get; }

        internal SessionCrypto Responder { get; }

        internal PipeDuplexStream InitiatorTransport { get; }

        internal PipeDuplexStream ResponderTransport { get; }

        internal NodeIdentity InitiatorIdentity { get; }

        internal NodeIdentity ResponderIdentity { get; }

        internal static async Task<SessionPair> ConnectAsync()
        {
            var (initiatorTransport, responderTransport) = CreatePipePair();
            var initiatorIdentity = NewIdentity();
            var responderIdentity = NewIdentity();
            try
            {
                var sessions = await Within(Task.WhenAll(
                    NoiseHandshake.InitiatorAsync(initiatorTransport, initiatorIdentity, responderIdentity.Fingerprint, CancellationToken.None),
                    NoiseHandshake.ResponderAsync(responderTransport, responderIdentity, [initiatorIdentity.Fingerprint], CancellationToken.None)));
                return new SessionPair(sessions[0], sessions[1], initiatorTransport, responderTransport, initiatorIdentity, responderIdentity);
            }
            catch
            {
                initiatorTransport.Dispose();
                responderTransport.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Initiator.DisposeAsync();
            await Responder.DisposeAsync();
            InitiatorTransport.Dispose();
            ResponderTransport.Dispose();
        }
    }

    /// <summary>一对互连的匿名管道双工流:Left 写入的字节由 Right 读到,反之亦然;任一侧释放后对端读侧 EOF。</summary>
    internal static (PipeDuplexStream Left, PipeDuplexStream Right) CreatePipePair()
    {
        var leftToRight = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
        var rightToLeft = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
        var leftRead = new AnonymousPipeClientStream(PipeDirection.In, rightToLeft.ClientSafePipeHandle);
        var rightRead = new AnonymousPipeClientStream(PipeDirection.In, leftToRight.ClientSafePipeHandle);
        // 不调用 DisposeLocalCopyOfClientHandle():那是把句柄移交给子进程的用法,同进程内会连客户端流共用的高效句柄一并关闭
        // (首个写入即 "Pipe is broken");保留副本不影响 EOF 判定——读侧 EOF 只取决于对端写句柄是否全部关闭
        return (new PipeDuplexStream(leftRead, leftToRight), new PipeDuplexStream(rightRead, rightToLeft));
    }

    /// <summary>
    /// 自写测试用匿名管道双工流(简报 (b)):读端与写端各为一条匿名管道;留底每次写入的字节数与内容
    /// (用于断言握手消息定长与临时公钥新鲜)。
    /// </summary>
    internal sealed class PipeDuplexStream : Stream
    {
        private readonly Stream _read;
        private readonly Stream _write;
        private readonly object _writeGate = new();

        internal PipeDuplexStream(Stream read, Stream write)
        {
            _read = read;
            _write = write;
        }

        internal List<int> WriteSizes { get; } = [];

        internal MemoryStream Written { get; } = new();

        public override bool CanRead => true;

        public override bool CanWrite => true;

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <summary>只关闭写端:对端读侧随即 EOF(中继传播连接关闭用)。</summary>
        internal void CloseWriteEnd() => _write.Dispose();

        public override void Flush() => _write.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _write.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => _read.Read(buffer, offset, count);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _read.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _read.ReadAsync(buffer, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count)
        {
            Record(buffer.AsSpan(offset, count));
            _write.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Record(buffer.AsSpan(offset, count));
            return _write.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Record(buffer.Span);
            return _write.WriteAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        private void Record(ReadOnlySpan<byte> written)
        {
            lock (_writeGate)
            {
                WriteSizes.Add(written.Length);
                Written.Write(written);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _read.Dispose();
                _write.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// 测试用在线中继:两侧各接一对匿名管道,双向搬运字节,可按「方向 + 绝对偏移」翻转单个比特;
    /// 任一侧读到 EOF 即关闭另一侧写端(传播连接关闭)。
    /// </summary>
    internal sealed class WireRelay : IAsyncDisposable
    {
        private readonly PipeDuplexStream _initiatorEnd;
        private readonly PipeDuplexStream _responderEnd;
        private readonly HashSet<long> _initiatorToResponderFlips = [];
        private readonly HashSet<long> _responderToInitiatorFlips = [];
        private readonly Task _initiatorToResponder;
        private readonly Task _responderToInitiator;

        internal WireRelay()
        {
            (InitiatorSide, _initiatorEnd) = CreatePipePair();
            (_responderEnd, ResponderSide) = CreatePipePair();
            _initiatorToResponder = PumpAsync(_initiatorEnd, _responderEnd, _initiatorToResponderFlips);
            _responderToInitiator = PumpAsync(_responderEnd, _initiatorEnd, _responderToInitiatorFlips);
        }

        internal PipeDuplexStream InitiatorSide { get; }

        internal PipeDuplexStream ResponderSide { get; }

        /// <summary>在指定方向的字节流上,自 0 起第 <paramref name="offset"/> 个字节经过时翻转 1 个比特。</summary>
        internal void FlipByte(bool initiatorToResponder, long offset)
        {
            var flips = initiatorToResponder ? _initiatorToResponderFlips : _responderToInitiatorFlips;
            lock (flips)
                flips.Add(offset);
        }

        private static async Task PumpAsync(PipeDuplexStream from, PipeDuplexStream to, HashSet<long> flips)
        {
            var buffer = new byte[4096];
            long offset = 0;
            try
            {
                while (true)
                {
                    var read = await from.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None);
                    if (read == 0)
                        break;
                    for (var index = 0; index < read; index++)
                    {
                        lock (flips)
                        {
                            if (flips.Remove(offset + index))
                                buffer[index] ^= 0x01;
                        }
                    }
                    await to.WriteAsync(buffer.AsMemory(0, read));
                    offset += read;
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                // 一侧已关闭:停止搬运
            }
            finally
            {
                to.CloseWriteEnd();
            }
        }

        public async ValueTask DisposeAsync()
        {
            InitiatorSide.Dispose();
            ResponderSide.Dispose();
            // 尽力等待泵退出(带上限):清理阶段不因残留泵挂死,也不掩盖测试体内的原始失败
            await Task.WhenAny(Task.WhenAll(_initiatorToResponder, _responderToInitiator), Task.Delay(TestTimeout));
            _initiatorEnd.Dispose();
            _responderEnd.Dispose();
        }
    }

    /// <summary>永不返回数据的双工传输:读操作只随取消令牌结束(确定性验证取消路径)。</summary>
    internal sealed class SilentTransport : Stream
    {
        internal bool WasDisposed { get; private set; }

        public override bool CanRead => true;

        public override bool CanWrite => true;

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    // ---------------------------------------------------------------- 其它测试专用构件

    /// <summary>一条流的收发车道:生产线程逐条 Protect 送入通道,消费线程按序 Unprotect 并比对(两车道并发即交错)。</summary>
    internal static async Task RunLaneAsync(SessionPair pair, byte streamKind, int records)
    {
        var sender = pair.Initiator.OpenStreamKey(streamKind, senderStreamSeq: 0, sending: true);
        var receiver = pair.Responder.OpenStreamKey(streamKind, senderStreamSeq: 0, sending: false);
        var channel = Channel.CreateUnbounded<byte[]>();
        var producer = Task.Run(async () =>
        {
            for (var index = 0; index < records; index++)
            {
                channel.Writer.TryWrite(sender.Protect(Payload(streamKind, index)));
                await Task.Yield(); // 让出线程,促成两流交错
            }
            channel.Writer.Complete();
        });
        var consumer = Task.Run(async () =>
        {
            var index = 0;
            await foreach (var record in channel.Reader.ReadAllAsync())
                Assert.Equal(Payload(streamKind, index++), receiver.Unprotect(record));
            Assert.Equal(records, index);
        });
        await Within(Task.WhenAll(producer, consumer));
    }

    /// <summary>独立于实现、直接按 M2-F 字节布局重算的一条记录。</summary>
    internal static byte[] IndependentRecord(
        byte[] directionMasterKey, byte direction, byte streamKind, ulong senderStreamSeq, byte[] plaintext)
    {
        var info = new byte[10];
        info[0] = direction;
        info[1] = streamKind;
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(2), senderStreamSeq);
        var key = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, directionMasterKey, key, ReadOnlySpan<byte>.Empty, info);

        var record = new byte[sizeof(uint) + plaintext.Length + 16];
        BinaryPrimitives.WriteUInt32LittleEndian(record, (uint)plaintext.Length);
        using var cipher = new ChaCha20Poly1305(key);
        cipher.Encrypt(new byte[12], plaintext, record.AsSpan(4, plaintext.Length), record.AsSpan(4 + plaintext.Length), ReadOnlySpan<byte>.Empty);
        return record;
    }

    /// <summary>用给定密钥与 nonce 试解一条记录:认证失败返回 false(用于逐 nonce 清点)。</summary>
    internal static bool TryDecrypt(byte[] key, ulong nonce, byte[] record)
    {
        try
        {
            NoisePrimitives.Decrypt(key, nonce, ReadOnlySpan<byte>.Empty, record[sizeof(uint)..]);
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
    }

    /// <summary>
    /// 在另一线程上令该流协议失败(发送超限明文):置死并就地清零流密钥;返回时该线程已经结束。
    /// 与 <see cref="KillerMemoryManager"/> 配合,可确定性地复现「Protect 通过存活检查之后流被置死」的窗口。
    /// </summary>
    internal static void KillFromAnotherThread(StreamCrypto stream, ManualResetEventSlim killed)
    {
        var killer = new Thread(() =>
        {
            try
            {
                stream.Protect(new byte[StreamCrypto.MaxPlaintextLength + 1]);
            }
            catch (NoiseProtocolException)
            {
            }
            finally
            {
                killed.Set();
            }
        });
        killer.Start();
        if (!killed.Wait(TestTimeout))
            throw new TimeoutException("置死线程未在等待上限内结束。");
    }

    /// <summary>
    /// 取明文跨度即回调的内存:<see cref="StreamCrypto.Protect"/> 在存活检查之后才读取 plaintext.Span,
    /// 因而回调恰好落在「已通过检查、尚未加密」的窗口内(I-1 回归测试的确定性注入点,无需在实现里埋测试钩子)。
    /// </summary>
    internal sealed class KillerMemoryManager(byte[] plaintext, Action onGetSpan) : MemoryManager<byte>
    {
        /// <summary>由 MemoryManager 承载的内存:读取其 Span 必经 <see cref="GetSpan"/>(即回调)。</summary>
        internal ReadOnlyMemory<byte> AsMemory() => CreateMemory(0, plaintext.Length);

        public override Span<byte> GetSpan()
        {
            onGetSpan();
            return plaintext;
        }

        public override MemoryHandle Pin(int elementIndex) => throw new NotSupportedException();

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }

    // ---------------------------------------------------------------- 身份绑定流氓装饰器

    /// <summary>
    /// 流氓对端用的身份绑定:生成时按场景篡改 payload,验证逻辑照常(并信任诚实一方,
    /// 使流氓发起方能走完第 2 条消息、真正发出被篡改的第 3 条消息)。
    /// </summary>
    internal static INoiseIdentityBinding RogueBinding(
        NodeIdentity rogue, NodeIdentity honest, byte[] swappedPublicKey, string scenario)
    {
        var genuine = new Ed25519IdentityBinding(rogue, trustedFingerprints: [honest.Fingerprint]);
        Func<ReadOnlySpan<byte>, ReadOnlySpan<byte>, byte[]> corrupt = scenario switch
        {
            "responder-pubkey-swapped" or "initiator-pubkey-swapped-to-trusted" =>
                (payload, _) => [.. swappedPublicKey, .. payload[32..]],
            "responder-signature-stale" or "initiator-signature-stale" =>
                (_, transcriptHash) => genuine.CreatePayload(WithOneBitFlipped(transcriptHash)),
            _ => (payload, _) => [.. payload[..32], .. RandomNumberGenerator.GetBytes(64)],
        };
        return new CorruptingBinding(genuine, corrupt);
    }

    /// <summary>首比特翻转后的副本(制造「另一份 transcript」)。</summary>
    internal static byte[] WithOneBitFlipped(ReadOnlySpan<byte> bytes)
    {
        var flipped = bytes.ToArray();
        flipped[0] ^= 0x01;
        return flipped;
    }

    /// <summary>装饰器:payload 生成后篡改,其余委托给真实绑定。</summary>
    internal sealed class CorruptingBinding(
        Ed25519IdentityBinding inner,
        Func<ReadOnlySpan<byte>, ReadOnlySpan<byte>, byte[]> corrupt) : INoiseIdentityBinding
    {
        public byte[] CreatePayload(ReadOnlySpan<byte> transcriptHashBefore) =>
            corrupt(inner.CreatePayload(transcriptHashBefore), transcriptHashBefore);

        public string VerifyPayload(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> transcriptHashBefore) =>
            inner.VerifyPayload(payload, transcriptHashBefore);
    }
}
