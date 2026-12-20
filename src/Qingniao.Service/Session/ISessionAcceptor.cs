using Qingniao.Core.Transport;

namespace Qingniao.Service.Session;

/// <summary>
/// 会话载体的传输缝(M2-T7):协调器只面对「接受查看端连接」与「一条已认证的查看端连接」两个抽象。
/// 生产实现 <see cref="QuicSessionAcceptor"/> 包装 T4 的 QUIC + Noise 载体;测试以假件注入(状态机不碰网络)。
/// </summary>
public interface ISessionAcceptor : IAsyncDisposable
{
    /// <summary>等待监听就绪;监听失败(端口被占等)在此以异常暴露——调用方须按 fail-closed 处置。</summary>
    Task WaitForListenAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 接受一条连接并完成认证。握手期拒绝(Denied 指纹在握手层即被拒)抛 <see cref="Qingniao.Core.Crypto.IdentityRejectedException"/>;
    /// 握手失败抛 <see cref="Qingniao.Core.Crypto.NoiseProtocolException"/> / <see cref="System.Net.Quic.QuicException"/>;
    /// 两者由协调器记录后继续接受,不影响服务。
    /// </summary>
    Task<ISessionConnection> AcceptAsync(CancellationToken cancellationToken);
}

/// <summary>
/// 一条已认证的查看端连接(M2-T7):与 T4 <c>AuthenticatedSession</c> 同形的最小面。
/// <para>线程约定:输入流与控制流各自只允许一个读者在任一时刻读(协调器的两个泵各占其一);
/// 对端关闭时读以异常失败;多条视频帧流可并发。</para>
/// </summary>
public interface ISessionConnection : IAsyncDisposable
{
    /// <summary>已认证的查看端节点指纹(小写 16 位十六进制)。</summary>
    string RemoteFingerprint { get; }

    /// <summary>向查看端控制流发送一条控制消息。</summary>
    Task SendControlAsync(ControlMessage message, CancellationToken cancellationToken);

    /// <summary>从查看端控制流接收一条控制消息。</summary>
    Task<ControlMessage> ReceiveControlAsync(CancellationToken cancellationToken);

    /// <summary>向查看端发送一帧视频(方向规范 M2-B:被控端 → 主控端)。</summary>
    Task SendVideoFrameAsync(FrameHeader header, ReadOnlyMemory<byte> h264Nals, CancellationToken cancellationToken);

    /// <summary>接收查看端发来的一个输入批次(方向规范 M2-B:主控端 → 被控端;对服务是不透明字节)。</summary>
    Task<byte[]> ReceiveInputAsync(CancellationToken cancellationToken);
}
