// 端到端单机全链路的 Live 验收(M2-T10 Step 1)。Category=Live:会捕获操作者的真实桌面并向当前交互会话注入按键,
// 不在自动提交门(dotnet test --filter Category!=Live)内,由操作者在验收时手工执行(本任务只写不跑:NOT_RUN)。
// 断言全部来自任务简报,逐条对应;延迟只「测得并记录」(输入响应 RTT P50 记录且 > 0 是测量,不是阈值——M2-G / M2-L 口径)。
using System.Net;
using System.Net.Quic;
using System.Runtime.Versioning;
using Qingniao.Core.Input;
using Qingniao.Service.Session;
using Qingniao.ViewerCore;
using Xunit.Abstractions;

namespace Qingniao.Tests;

/// <summary>
/// 三进程全链路第一次在一条流程里跑通:被控端服务(真实进程,临时目录配置,信任列表预置查看端指纹)→ 服务自己拉起会话助手
/// (R-P6 的 dev 降级路径)→ 查看端(本测试,经 <see cref="HeadlessViewRunner"/>)连服务的本机 overlay 地址 → 采集 → 编码 →
/// QUIC + Noise → 解码 → 释放,输入经服务中继到助手注入。
/// <para><b>手工运行</b>(仓库根目录;<b>管理员</b>终端 + 交互式桌面会话 + <c>tools/yggdrasil/</c> 已就位;先停掉本机其它
/// <c>Qingniao.Service</c> 实例——两个 yggdrasil 抢同一块 TUN 网卡会让被测服务起不来)。前置不满足时用例以可见原因<b>跳过</b>。
/// 备选:设环境变量 <c>QNG_E2E_LOOPBACK=1</c> 走回环降级模式(headless yggdrasil、免管理员,查看端连 <c>[::1]</c> 而不是
/// overlay 地址——不属于简报口径,只在 overlay 地址路由不通时救急):
/// <c>dotnet test tests/Qingniao.Tests --filter "Category=Live&amp;FullyQualifiedName~E2ELiveTests" --logger "console;verbosity=detailed"</c>
/// </para>
/// <para><b>过程</b>:约 1 分钟。屏幕左上四分之一处会弹出一个置顶的换色小窗(制造画面变化,约 15 秒后自动关闭);
/// 会话进行到第 2–3 秒时注入 3 次按键(F13 / F14 / F15 各按下并抬起——这些键没有任何系统绑定,前台窗口不受影响)。
/// 期间请不要遮挡动画窗口。</para>
/// <para><b>断言</b>(简报 Step 1 逐条):8 秒会话呈现 ≥ 100 帧;输入响应 RTT P50 记录且 &gt; 0;3 次扫描码按键注入无异常;
/// 查看端 <c>DisposeAsync</c> 后服务回到 <c>Idle</c>(协调器状态跃迁经服务日志可查)且助手进程随之退出;重连的第二次会话成功。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class E2ELiveTests
{
    private const int MinimumFirstSessionFrames = 100;

    private static readonly TimeSpan FirstSessionDuration = TimeSpan.FromSeconds(8);

    private static readonly TimeSpan SecondSessionDuration = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan InputProbeInterval = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan HelperExitTimeout = TimeSpan.FromSeconds(10);

    private readonly ITestOutputHelper _output;

    private readonly RecordingLog _viewerLog = new();

    public E2ELiveTests(ITestOutputHelper output) => _output = output;

    [LiveE2EFact]
    [Trait("Category", "Live")]
    public async Task SingleMachine_FullPipeline_StreamsFramesAndInputAcks_ReturnsToIdle_AndReconnects()
    {
        using var environment = E2EEnvironment.Create(E2EPrerequisites.LocateYggdrasilDirectory());
        await using var service = LiveServiceProcess.Start(environment);
        try
        {
            // ---- 被控端就绪:overlay 地址 / 指纹 / 助手路径 取自真实服务的启动横幅
            var startup = await service.WaitForStartupAsync(StartupTimeout);
            _output.WriteLine($"被控端:overlay {startup.OverlayAddress} 指纹 {startup.Fingerprint};助手程序 {startup.HelperPath}");
            _output.WriteLine($"查看端指纹 {environment.ViewerFingerprint}(已预置为受信);配置 {environment.ConfigPath};会话端口 {environment.SessionPort}");

            // 助手程序 = 服务 exe 同目录(T7 的打包引用):服务不传 --helper 时的默认路径,也是 T8 报告要求验证一次的布局
            Assert.Equal(environment.ExpectedHelperPath, startup.HelperPath);
            Assert.True(File.Exists(startup.HelperPath), $"助手程序不存在:{startup.HelperPath}");

            using var animation = await ScreenAnimation.StartAsync();
            // 默认连服务的本机 overlay 地址(TUN 接口上的路由);回环降级模式(headless yggdrasil)连 [::1]
            var targetAddress = E2EPrerequisites.LoopbackModeRequested ? IPAddress.IPv6Loopback : startup.OverlayAddress;
            var remote = environment.SessionEndPoint(targetAddress);

            // ---- 会话一(8 秒):期间注入 3 次扫描码按键;同时趁助手在运行拿到它的进程句柄
            var script = new KeyTapScript();
            var transitionsBefore = service.Transitions.Count;
            var linesBefore = service.Lines.Count;
            var helperWatch = service.WaitForHelperAsync(linesBefore, IdleTimeout);
            _ = helperWatch.ContinueWith(
                task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default); // 会话没起来时这个等待会超时:它的异常不留成无人观察
            var first = await HeadlessViewRunner.RunAsync(
                SessionOptions(environment, startup.Fingerprint, remote, FirstSessionDuration),
                script.RunAsync,
                CancellationToken.None);
            WriteMeasurements("会话一(8 s)", first);
            using var helper = await helperWatch;

            Assert.True(first.CompletedDuration, $"会话一未跑满 {FirstSessionDuration.TotalSeconds} s:结束原因 {first.SessionEndReason}");
            Assert.True(
                first.FramesPresented >= MinimumFirstSessionFrames,
                $"8 秒仅呈现 {first.FramesPresented} 帧(要求 ≥ {MinimumFirstSessionFrames};动画换色 {animation.TickCount} 次)");
            Assert.True(first.Latency.Count > 0, "输入响应 RTT 没有任何样本:探测批次没有收到 InputAck 回执");
            Assert.True(
                first.Latency.P50Ms > 0,
                $"输入响应 RTT P50 = {first.Latency.P50Ms} ms:没有测得往返(要求记录且 > 0;这是测量,不是阈值)");
            Assert.Equal(KeyTapScript.TapCount, script.TapsSent); // 3 次扫描码按键注入无异常(注入抛异常会让 RunAsync 直接抛出)
            Assert.True(_viewerLog.ErrorCount == 0, string.Join(Environment.NewLine, _viewerLog.Errors));

            // ---- 服务侧:信任列表预置生效(没有询问)、助手经 dev 降级路径拉起、会话进入 Active
            Assert.False(service.TrustPromptSeen, "预置的信任列表没有生效:被控端向它的本机用户发起了信任询问");
            var active = await service.WaitForStateAsync(SessionState.Active, transitionsBefore, IdleTimeout);
            Assert.True(
                service.Lines.Any(line => line.Contains("降级为当前进程身份直接拉起", StringComparison.Ordinal)),
                "未见 R-P6 的 dev 降级拉起日志(WTS 路径在控制台形态下应失败后降级)");
            _output.WriteLine($"会话一的服务状态:{string.Join(" → ", service.Transitions.SkipWhile(t => t.Index < transitionsBefore).Select(t => t.To))};助手 pid {helper.Id}");

            // ---- 查看端 DisposeAsync 之后:服务回到 Idle(协调器状态跃迁经服务日志可查),助手进程随之退出
            var idle = await service.WaitForStateAsync(SessionState.Idle, active.Index, IdleTimeout);
            Assert.Equal(SessionState.Active, idle.From);
            await service.WaitForValueAsync<bool>(
                () => helper.HasExited ? true : null,
                "会话结束后助手进程退出(采集 / 编码资源释放)",
                HelperExitTimeout);

            // ---- 会话二:重连成功(Review Focus 3:回到可再连状态)
            // afterIndex = 此刻已见到的跃迁数(跃迁序号按跃迁计、从 0 起):只认会话二的跃迁,会话一的不算
            transitionsBefore = service.Transitions.Count;
            var second = await HeadlessViewRunner.RunAsync(
                SessionOptions(environment, startup.Fingerprint, remote, SecondSessionDuration),
                during: null,
                CancellationToken.None);
            WriteMeasurements("会话二(3 s,重连)", second);
            Assert.True(second.CompletedDuration, $"重连的第二次会话未跑满:结束原因 {second.SessionEndReason}");
            Assert.True(second.FramesPresented > 0, "重连后没有任何帧");

            var activeAgain = await service.WaitForStateAsync(SessionState.Active, transitionsBefore, IdleTimeout);
            await service.WaitForStateAsync(SessionState.Idle, activeAgain.Index, IdleTimeout);
        }
        finally
        {
            foreach (var warning in _viewerLog.Warnings)
            {
                _output.WriteLine($"[查看端 WARN] {warning}");
            }

            foreach (var error in _viewerLog.Errors)
            {
                _output.WriteLine($"[查看端 ERROR] {error}");
            }

            _output.WriteLine($"---- 被控端服务输出尾迹(进程 {(service.HasExited ? $"已退出,退出码 {service.ExitCode?.ToString() ?? "未知"}" : "仍在运行")}) ----");
            _output.WriteLine(service.Tail(120));
        }
    }

    private ViewerOptions SessionOptions(E2EEnvironment environment, string fingerprint, EndPoint remote, TimeSpan duration) => new()
    {
        Remote = remote,
        Identity = environment.ViewerIdentity,
        ExpectedRemoteFingerprint = fingerprint,
        Duration = duration,
        InputProbeInterval = InputProbeInterval,
        Log = _viewerLog,
    };

    /// <summary>把测得的数字写进测试输出(M2-L:只测得并记录,逐列分列)。</summary>
    private void WriteMeasurements(string title, HeadlessResult result)
    {
        _output.WriteLine($"{title}:{result.Duration.TotalSeconds:F2} s,呈现 {result.FramesPresented} 帧({result.FramesPerSecond:F1} fps)");
        _output.WriteLine($"  输入响应 RTT(查看端时钟):P50 {result.Latency.P50Ms:F2} / P95 {result.Latency.P95Ms:F2} / P99 {result.Latency.P99Ms:F2} ms(样本 {result.Latency.Count})");
        _output.WriteLine($"  查看端呈现段(解码,无窗):P50 {result.PresentSegment.P50Ms:F2} / P95 {result.PresentSegment.P95Ms:F2} / P99 {result.PresentSegment.P99Ms:F2} ms(样本 {result.PresentSegment.Count})");
        _output.WriteLine($"  帧间隔(发送端域 captureTicks):P50 {result.FrameIntervals.P50Ms:F2} / P95 {result.FrameIntervals.P95Ms:F2} / P99 {result.FrameIntervals.P99Ms:F2} ms(样本 {result.FrameIntervals.Count})");
        _output.WriteLine("  网络 RTT(ping):M2 控制协议没有 ping / pong 载体,未测得(空批次探测覆盖的是网络 + 服务 / 助手中继全程)");
        _output.WriteLine($"  会话结束原因:{result.SessionEndReason}");
    }

    /// <summary>
    /// 会话期间的输入脚本:第 2 秒起每 500 ms 注入一次按键(F13 / F14 / F15:按下 + 抬起,共 3 次)。
    /// 这三个键没有任何系统或常见应用绑定,前台窗口不受影响;每次按键是一次完整的一按一抬,不留按键状态。
    /// 注入抛出的异常原样上抛(由 RunAsync 交给测试失败);会话已收场时不再注入。
    /// </summary>
    private sealed class KeyTapScript
    {
        public const int TapCount = 3;

        private static readonly ushort[] ScanCodes = [0x64, 0x66, 0x67]; // F13 / F14 / F15(PS/2 set 1)

        public int TapsSent { get; private set; }

        public async Task RunAsync(ViewClient client, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            for (var tap = 0; tap < TapCount; tap++)
            {
                if (!client.IsConnected)
                {
                    return;
                }

                var scanCode = ScanCodes[tap];
                try
                {
                    await client.SendInputAsync([new KeyScan(scanCode, up: false), new KeyScan(scanCode, up: true)], cancellationToken);
                }
                catch (Exception exception) when (exception is InvalidOperationException or QuicException or IOException)
                {
                    return; // 会话在注入的一瞬收场:结束原因由结果交出,这里不把它伪装成注入失败
                }

                TapsSent++;
                await Task.Delay(500, cancellationToken);
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); // 待到会话结束
        }
    }
}
