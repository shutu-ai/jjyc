using System.Runtime.Versioning;
using System.Threading.Channels;
using Qingniao.Core.Ipc;
using Qingniao.Core.Transport;
using Qingniao.Service.Ipc;
using Qingniao.Service.Session;

namespace Qingniao.Tests;

/// <summary>
/// 会话协调器测试的装配(M2-T7):把被测协调器接到假传输端(或测试给定的传输)与进程内假助手上并启动接受循环。
/// 状态跃迁经 <see cref="SessionCoordinator.StateChanged"/> 逐条排队,测试按「等到某状态」断言时序;
/// 「某事不发生」类断言用带上限的条件轮询(负空间等待),不依赖固定睡眠。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class CoordinatorHarness : IAsyncDisposable
{
    public static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    private readonly CancellationTokenSource _stop = new();

    private readonly Channel<SessionState> _transitions = Channel.CreateUnbounded<SessionState>();

    private readonly ISessionAcceptor _acceptor;

    private readonly SessionCoordinator _coordinator;

    private CoordinatorHarness(ISessionAcceptor acceptor, SessionCoordinator coordinator, TrustList trustList, string trustListPath)
    {
        _acceptor = acceptor;
        _coordinator = coordinator;
        _trustList = trustList;
        TrustListPath = trustListPath;
        coordinator.StateChanged += (_, args) => _transitions.Writer.TryWrite(args.Current);
        RunTask = coordinator.RunAsync(_stop.Token);
    }

    public string TrustListPath { get; }

    private readonly TrustList _trustList;

    /// <summary>协调器正在使用的信任列表实例(M3A-T7 起,撤销等带外变更须经它进行——文件是持久层,不是共享总线,
    /// 另建实例改文件不会反映到协调器的内存状态)。</summary>
    public TrustList TrustList => _trustList;

    /// <summary>协调器的接受循环:正常在取消后完成;监听失败等致命故障以异常结束。</summary>
    public Task RunTask { get; }

    public SessionCoordinator Coordinator => _coordinator;

    public SessionState State => _coordinator.State;

    public CapturingLog Log { get; private init; } = new();

    public PromptScript Prompt { get; private init; } = new();

    public InProcessFakeHelperLauncher HelperLauncher { get; private init; } = new();

    /// <summary>启动协调器:<paramref name="seed"/> 预置信任列表,<paramref name="options"/> 覆盖选项;
    /// 默认用假传输端(<paramref name="configureAcceptor"/> 在接受循环启动前预置其行为,如监听失败);
    /// 真实 QUIC 测试经 <paramref name="acceptor"/> 传入生产适配器;<paramref name="promptOverride"/> 用别的询问委托
    /// 替掉默认脚本(如接真实的 <see cref="ConsoleTrustPrompt"/> 配假的标准输入)。</summary>
    public static CoordinatorHarness Start(
        Action<TrustList>? seed = null,
        SessionCoordinatorOptions? options = null,
        ISessionAcceptor? acceptor = null,
        InProcessFakeHelperLauncher? launcher = null,
        Action<FakeSessionAcceptor>? configureAcceptor = null,
        string? trustListPath = null,
        TimeSpan? gracefulCloseTimeout = null,
        TrustPromptDelegate? promptOverride = null)
    {
        // 临时目录只在需要落信任列表时才建(外部给定路径时不留空目录)
        trustListPath ??= Path.Combine(
            Directory.CreateTempSubdirectory("qingniao-coordinator-test-").FullName, "trust-list.json");
        var trustList = new TrustList(trustListPath);
        seed?.Invoke(trustList);
        var log = new CapturingLog();
        var prompt = new PromptScript();
        var helperLauncher = launcher ?? new InProcessFakeHelperLauncher();
        var resolvedAcceptor = acceptor ?? new FakeSessionAcceptor();
        if (resolvedAcceptor is FakeSessionAcceptor fake)
            configureAcceptor?.Invoke(fake);
        var coordinator = new SessionCoordinator(
            options ?? new SessionCoordinatorOptions { RefusalGracePeriod = TimeSpan.FromMilliseconds(150) }, // 拒绝宽限取短:假查看端不会自己断开
            resolvedAcceptor,
            trustList,
            promptOverride ?? prompt.AskAsync,
            // 助手关停宽限默认给得很长:会话能在时限内回到 Idle 就证明是「助手收到 SessionEnded 后自己关端」,不是靠宽限到期强杀
            new LaunchedHelperEndpointFactory(
                new HelperEndpointOptions { GracefulCloseTimeout = gracefulCloseTimeout ?? TimeSpan.FromSeconds(10) },
                helperLauncher,
                log),
            log);
        return new CoordinatorHarness(resolvedAcceptor, coordinator, trustList, trustListPath)
        {
            Log = log,
            Prompt = prompt,
            HelperLauncher = helperLauncher,
        };
    }

    /// <summary>假传输端(仅当装配用的是假件)。</summary>
    public FakeSessionAcceptor FakeAcceptor => _acceptor as FakeSessionAcceptor
        ?? throw new InvalidOperationException("本装配使用的不是假传输端。");

    /// <summary>一台查看端连上来:返回其假连接供测试驱动。</summary>
    public FakeSessionConnection Connect(string fingerprint)
    {
        var connection = new FakeSessionConnection(fingerprint);
        FakeAcceptor.Enqueue(connection);
        return connection;
    }

    /// <summary>按序消费状态跃迁直到出现 <paramref name="expected"/>(带上限;超时抛 TimeoutException)。</summary>
    public async Task<SessionState> NextStateAsync(SessionState expected, TimeSpan? timeout = null)
    {
        var deadline = timeout ?? Short;
        using var cancellation = new CancellationTokenSource(deadline);
        try
        {
            while (true)
            {
                var state = await _transitions.Reader.ReadAsync(cancellation.Token);
                if (state == expected)
                    return state;
            }
        }
        catch (OperationCanceledException exception)
        {
            throw new TimeoutException($"等待状态 {expected} 超时(当前 {_coordinator.State})。", exception);
        }
    }

    /// <summary>丢弃已排队的全部跃迁(之后只看新的)。</summary>
    public async Task DrainTransitionsAsync()
    {
        while (_transitions.Reader.TryRead(out _))
            await Task.CompletedTask;
    }

    /// <summary>等查看端收到指定类型的一条控制消息并返回之(带上限)。</summary>
    public Task<ControlMessage> WaitControlAsync(FakeSessionConnection viewer, string type, TimeSpan? timeout = null) =>
        WaitUntilAsync(() => viewer.SentControls.FirstOrDefault(message => message.Type == type), timeout);

    /// <summary>轮询直到条件给出非 null 值并返回之(负空间 / 异步到达的等待统一走这里)。</summary>
    public async Task<T> WaitUntilAsync<T>(Func<T?> probe, TimeSpan? timeout = null) where T : class
    {
        var deadline = DateTime.UtcNow + (timeout ?? Short);
        while (true)
        {
            if (probe() is { } value)
                return value;
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("等待条件在时限内未满足。");
            await Task.Delay(10);
        }
    }

    /// <summary>取消接受循环并等协调器收尾(活动会话随之以 shutdown 结束)。接受循环若已故障(监听失败),
    /// 其异常由测试自行经 <see cref="RunTask"/> 断言,这里不再重抛。幂等。</summary>
    public async Task StopAsync()
    {
        if (_stopped)
            return;
        _stopped = true;
        _stop.Cancel();
        try
        {
            await RunTask.WaitAsync(Short);
        }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException or IOException)
        {
            // 取消收场,或运行任务带故障结束:都不是收尾阶段的失败
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await StopAsync();
        await _coordinator.DisposeAsync();
        await _acceptor.DisposeAsync();
        _stop.Dispose();
        DeleteTempDirectoryQuietly(Path.GetDirectoryName(TrustListPath));
    }

    /// <summary>测试自己的临时目录用毕即删(不向 %TEMP% 泄漏);删除失败不影响测试结论。</summary>
    private static void DeleteTempDirectoryQuietly(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
            return;
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 仍有文件被占用等:留给系统清理
        }
    }

    private bool _stopped;

    private bool _disposed;
}
