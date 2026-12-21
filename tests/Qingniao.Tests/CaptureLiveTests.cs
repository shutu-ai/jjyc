using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Xunit.Abstractions;
using Qingniao.Core.Capture;

namespace Qingniao.Tests;

/// <summary>
/// DXGI 桌面复制采集的 Live 验收(M2-T5 Step 4,三场景 [T4 修订 M2-J])。<c>Category=Live</c>:会捕获操作者的真实桌面,
/// 不在自动提交门(<c>dotnet test --filter Category!=Live</c>)内,由操作者在验收时手工执行,逐项运行:
/// <code>
/// dotnet test tests/Qingniao.Tests --filter "Category=Live&amp;FullyQualifiedName~CaptureLiveTests" --logger "console;verbosity=detailed"
/// </code>
/// 前置条件:本机有活动的交互式桌面会话与硬件显卡(WDDM 1.2+),未被远程桌面接管。建议每项单独跑(把筛选换成方法名):
/// <list type="number">
/// <item><see cref="ChangingScreen_FramesFlowAtPrimaryResolution_TimestampsIncrease"/>:自动在主屏中央弹出一个置顶小窗口来回跳动约 2 秒制造画面变化,结束后自动关闭。</item>
/// <item><see cref="StaticScreen_TimeoutReturnsNullWithoutThrowing_DistinctFromRealFailure"/>:运行约 6 秒,期间请保持桌面基本静止(不动鼠标;零星光标闪烁可容忍)。</item>
/// <item><see cref="LockScreen_TimeoutPathIsQuiet_RecoversAfterUnlock_SessionSurvives"/>:运行后工作站会被立即锁定,约 5–15 秒出现连续超时告警;请在 3 分钟内手动解锁。</item>
/// </list>
/// 断言失败时诊断信息(计数器、主屏分辨率、Warn/Error 行)随测试输出打印。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class CaptureLiveTests : IDisposable
{
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    private readonly ITestOutputHelper _output;
    private readonly RecordingLog _log = new();

    /// <summary>
    /// 同一显示输出的 Desktop Duplication 会话互斥:xunit.runner.visualstudio 3.x 不保证同类测试串行
    /// (2026-12-21 验收实测:三场景并发启动,后两个 DuplicateOutput1 得 DXGI_ERROR_UNSUPPORTED),
    /// 以此类静态信号量强制串行(验收执行口径:三个场景顺序跑)。
    /// </summary>
    private static readonly SemaphoreSlim DesktopDupGate = new(1, 1);

    public CaptureLiveTests(ITestOutputHelper output) => _output = output;

    public void Dispose()
    {
        foreach (var warning in _log.Warnings)
        {
            _output.WriteLine($"[WARN] {warning}");
        }

        foreach (var error in _log.Errors)
        {
            _output.WriteLine($"[ERROR] {error}");
        }
    }

    // ---------------------------------------------------------------- (1) 变化场景

    /// <summary>画面持续变化时:2 秒内取得 ≥10 帧非 null、尺寸等于主屏分辨率、时间戳严格单调递增、首帧为关键帧候选。</summary>
    [Fact]
    [Trait("Category", "Live")]
    public async Task ChangingScreen_FramesFlowAtPrimaryResolution_TimestampsIncrease()
    {
        await DesktopDupGate.WaitAsync();
        try
        {
            await ChangingScreenCore();
        }
        finally
        {
            DesktopDupGate.Release();
        }
    }

    /// <summary>
    /// 进程级 Per-Monitor-V2 DPI 感知声明(幂等,已定型时静默失败)。
    /// 2026-12-21 验收实测:DPI 不感知进程里 DuplicateOutput1 直接报 DXGI_ERROR_UNSUPPORTED
    /// (2560×1440 缩放显示;DesktopDuplicationSession.Create 抛 UNSUPPORTED)——采集 Live 测试
    /// 与采集会话建立前必须先声明。进程级粘滞,首个调用方定型后全进程生效。
    /// </summary>
    private static void EnsureProcessDpiAwareness()
    {
        SetProcessDpiAwarenessContext(new nint(-4)); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2;失败被忽略(已定型)
    }

    private async Task ChangingScreenCore()
    {
        EnsureProcessDpiAwareness();
        var processDpiSet = SetProcessDpiAwarenessContext(new nint(-4)) != nint.Zero;
        var (screenWidth, screenHeight) = PrimaryScreenPixels();
        _output.WriteLine($"主屏分辨率(GetSystemMetrics,线程级 DPI 感知)={screenWidth}x{screenHeight};进程级 DPI 感知设置={(processDpiSet ? "成功" : "未生效(宿主已定型)")}");
        using var animation = ScreenAnimation.Start();
        await using var capture = new DesktopDuplicationCapture(_log);
        await capture.StartAsync(CancellationToken.None);
        var frames = new List<CaptureFrame>();
        var stopwatch = Stopwatch.StartNew();
        try
        {
            while (stopwatch.Elapsed < TimeSpan.FromSeconds(2))
            {
                var frame = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(500), CancellationToken.None);
                if (frame is not null)
                {
                    frames.Add(frame);
                }
            }

            _output.WriteLine($"2 秒内取帧 {frames.Count};首尾帧间隔 {(frames.Count > 1 ? TimeSpan.FromTicks(frames[^1].CaptureTimestampTicks - frames[0].CaptureTimestampTicks).TotalMilliseconds : 0):F0}ms");
            _output.WriteLine($"计数器:帧={capture.FrameCount} 超时={capture.TimeoutCount} 超时告警={capture.TimeoutWarnCount} 重建={capture.RebuildCount} 重建失败={capture.RebuildFailureCount}");

            Assert.True(frames.Count >= 10, $"2 秒内仅取得 {frames.Count} 帧(要求 ≥10);画面可能没有持续变化");
            Assert.All(frames, frame => Assert.Equal((screenWidth, screenHeight), (frame.Width, frame.Height)));
            Assert.True(frames[0].IsKeyframeCandidate, "首帧应为关键帧候选");
            for (var i = 1; i < frames.Count; i++)
            {
                Assert.True(frames[i - 1].CaptureTimestampTicks < frames[i].CaptureTimestampTicks, $"第 {i} 帧时间戳未严格递增");
            }

            Assert.Equal(0, capture.RebuildFailureCount);
            Assert.Equal(0, _log.ErrorCount);
        }
        finally
        {
            foreach (var frame in frames)
            {
                frame.Dispose();
            }
        }
    }

    // ---------------------------------------------------------------- (2) 静止场景

    /// <summary>
    /// 画面静止时:WaitFrameAsync 超时返回 null 而不抛,与真故障区分——无重建、无 Warn/Error 日志,采集保持可用。
    /// 以 200ms 短等待连续采样 3 秒:只要桌面大体静止(允许个别闪烁光标之类的零星变化)就应多次观察到超时。
    /// </summary>
    [Fact]
    [Trait("Category", "Live")]
    public async Task StaticScreen_TimeoutReturnsNullWithoutThrowing_DistinctFromRealFailure()
    {
        await DesktopDupGate.WaitAsync();
        try
        {
            await StaticScreenCore();
        }
        finally
        {
            DesktopDupGate.Release();
        }
    }

    private async Task StaticScreenCore()
    {
        EnsureProcessDpiAwareness();
        // 2026-12-21 验收实测:Intel iGPU 桌面完全静止时 DuplicateOutput1 报 DXGI_ERROR_UNSUPPORTED(省电态),
        // 先以动画窗口保持桌面活跃完成会话建立,取得首帧后再停止动画进入静止采样(与产品真实使用形态一致)
        var animation = ScreenAnimation.Start();
        try
        {
            await using var capture = new DesktopDuplicationCapture(_log);
            await capture.StartAsync(CancellationToken.None);
            using var first = await capture.WaitFrameAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
            Assert.NotNull(first); // 复制接口建立后的首帧立即可得
            animation.Dispose();

            var timeouts = 0;
            var changes = 0;
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < TimeSpan.FromSeconds(3))
            {
                using var frame = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(200), CancellationToken.None);
                if (frame is null)
                {
                    timeouts++;
                }
                else
                {
                    changes++;
                }
            }

            _output.WriteLine($"静止采样 3s:{timeouts} 次超时(null)、{changes} 次画面变化;计数器:超时={capture.TimeoutCount} 超时告警={capture.TimeoutWarnCount} 重建={capture.RebuildCount} 重建失败={capture.RebuildFailureCount}");

            Assert.True(timeouts >= 3, $"3 秒静止采样只有 {timeouts} 次超时返回 null(画面变化 {changes} 次);请在桌面完全静止时重跑"); // 超时 = null,不是异常
            Assert.Equal(timeouts, capture.TimeoutCount);
            Assert.Equal(0, capture.TimeoutWarnCount); // 3s 未满 5s:不告警
            Assert.Equal(0, capture.RebuildCount); // 与真故障区分:无会话失效
            Assert.Equal(0, capture.RebuildFailureCount);
            Assert.Equal(0, _log.ErrorCount);
            Assert.Equal(0, _log.WarnCount);
            Assert.Equal(1 + changes, capture.FrameCount);
        }
        finally
        {
            animation.Dispose();
        }
    }

    // ---------------------------------------------------------------- (3) 锁屏场景

    /// <summary>
    /// 锁定工作站后:超时路径安静——不抛异常、无 Error,连续超时 ≥5s 产生 Warn 告警;
    /// 解锁后恢复出帧,会话不崩。
    /// </summary>
    [Fact]
    [Trait("Category", "Live")]
    public async Task LockScreen_TimeoutPathIsQuiet_RecoversAfterUnlock_SessionSurvives()
    {
        await DesktopDupGate.WaitAsync();
        try
        {
            await LockScreenCore();
        }
        finally
        {
            DesktopDupGate.Release();
        }
    }

    private async Task LockScreenCore()
    {
        EnsureProcessDpiAwareness();
        // 同静止场景:先以动画窗口保持桌面活跃完成会话建立(Intel iGPU 静止态 DuplicateOutput1 报 UNSUPPORTED),
        // 首帧取得后停止动画再锁屏(锁定桌面天然静止,超时路径即被触发)
        var animation = ScreenAnimation.Start();
        try
        {
            await using var capture = new DesktopDuplicationCapture(_log);
            await capture.StartAsync(CancellationToken.None);
            using var beforeLock = await capture.WaitFrameAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
            Assert.NotNull(beforeLock);
            animation.Dispose();

            if (!LockWorkStation())
            {
                Assert.Fail($"LockWorkStation 失败:Win32 错误 {Marshal.GetLastWin32Error()}");
            }

            // 锁定阶段:等待"连续 5s 超时"告警出现(上限 40s),期间每次等待都必须安静返回
            var lockWatch = Stopwatch.StartNew();
            while (capture.TimeoutWarnCount == 0 && lockWatch.Elapsed < TimeSpan.FromSeconds(40))
            {
                var locked = await capture.WaitFrameAsync(TimeSpan.FromMilliseconds(500), CancellationToken.None);
                using (locked) { }
            }

            _output.WriteLine($"锁定后 {lockWatch.Elapsed.TotalSeconds:F1}s 出现首个超时告警;计数器:超时={capture.TimeoutCount} 超时告警={capture.TimeoutWarnCount} 重建={capture.RebuildCount} 重建失败={capture.RebuildFailureCount}");

            Assert.True(capture.TimeoutWarnCount >= 1, "锁定 40s 内未出现连续超时告警(画面在锁定期间仍在更新?)");
            Assert.Equal(0, _log.ErrorCount); // 超时路径安静:无 Error

            // 解锁阶段:操作者在 3 分钟内解锁后应恢复出帧
            var unlockWatch = Stopwatch.StartNew();
            CaptureFrame? recovered = null;
            while (recovered is null && unlockWatch.Elapsed < TimeSpan.FromMinutes(3))
            {
                recovered = await capture.WaitFrameAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
            }

            using (recovered)
            {
                _output.WriteLine($"解锁后 {unlockWatch.Elapsed.TotalSeconds:F1}s 恢复出帧;尺寸 {(recovered is null ? "-" : $"{recovered.Width}x{recovered.Height}")};计数器:帧={capture.FrameCount} 重建={capture.RebuildCount} 重建失败={capture.RebuildFailureCount}");
                Assert.NotNull(recovered); // 解锁后恢复出帧、会话未崩(3 分钟内无帧 = 失败)
                Assert.Equal((beforeLock.Width, beforeLock.Height), (recovered.Width, recovered.Height));
            }

            Assert.Equal(0, _log.ErrorCount);
        }
        finally
        {
            animation.Dispose();
        }
    }

    // ---------------------------------------------------------------- Win32 辅助

    /// <summary>主屏物理像素分辨率:以 Per-Monitor-V2 DPI 感知线程上下文查询,避免 DPI 虚拟化后的缩放尺寸。</summary>
    private static (int Width, int Height) PrimaryScreenPixels()
    {
        var previous = SetThreadDpiAwarenessContext(new nint(-4)); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        try
        {
            return (GetSystemMetrics(SmCxScreen), GetSystemMetrics(SmCyScreen));
        }
        finally
        {
            if (previous != nint.Zero)
            {
                SetThreadDpiAwarenessContext(previous);
            }
        }
    }

    /// <summary>
    /// 自绘动画窗口:置顶工具窗口每隔 40ms 在两个位置间跳动,持续制造桌面图像变化;Dispose 时销毁。
    /// 窗口创建、消息泵与销毁都在专用线程上完成(user32 窗口有线程亲和)。
    /// </summary>
    private sealed class ScreenAnimation : IDisposable
    {
        private const int WindowWidth = 320;
        private const int WindowHeight = 200;
        private const int Jump = 400;
        private const int IntervalMilliseconds = 40;
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint PmRemove = 0x0001;
        private const int WsPopup = unchecked((int)0x80000000);
        private const int WsVisible = 0x10000000;
        private const int WsExTopmost = 0x00000008;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExNoActivate = 0x08000000;

        private readonly Thread _thread;
        private readonly ManualResetEventSlim _stopped = new();
        private readonly TaskCompletionSource<nint> _created = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private nint _hwnd; // 仅动画线程访问

        private ScreenAnimation()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "qn-live-animation" };
        }

        /// <summary>启动动画线程并等待窗口创建完成(创建失败即抛,原因可见)。</summary>
        public static ScreenAnimation Start()
        {
            var animation = new ScreenAnimation();
            animation._thread.Start();
            try
            {
                // 窗口创建在专用线程上,此处有界等待其结果(失败以异常形式带回)
                if (!animation._created.Task.Wait(NoiseTestSupport.TestTimeout))
                {
                    throw new TimeoutException("动画窗口创建超时");
                }

                return animation;
            }
            catch
            {
                animation.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            _stopped.Set();
            _thread.Join(TimeSpan.FromSeconds(5));
            _stopped.Dispose();
        }

        private void Run()
        {
            try
            {
                var screenWidth = GetSystemMetrics(SmCxScreen);
                var screenHeight = GetSystemMetrics(SmCyScreen);
                var originX = Math.Max(0, (screenWidth - WindowWidth) / 2 - Jump / 2);
                var originY = Math.Max(0, (screenHeight - WindowHeight) / 2);
                _hwnd = CreateWindowExW(
                    WsExTopmost | WsExToolWindow | WsExNoActivate,
                    "STATIC",
                    "qingniao live capture",
                    WsPopup | WsVisible,
                    originX,
                    originY,
                    WindowWidth,
                    WindowHeight,
                    nint.Zero,
                    nint.Zero,
                    GetModuleHandle(null),
                    nint.Zero);
                if (_hwnd == nint.Zero)
                {
                    _created.TrySetException(new Win32Exception(Marshal.GetLastWin32Error(), "创建动画窗口失败"));
                    return;
                }

                _created.TrySetResult(_hwnd);
                var jumped = false;
                while (!_stopped.Wait(IntervalMilliseconds))
                {
                    PumpMessages();
                    jumped = !jumped;
                    SetWindowPos(_hwnd, nint.Zero, originX + (jumped ? Jump : 0), originY, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
                }

                PumpMessages();
                DestroyWindow(_hwnd);
                _hwnd = nint.Zero;
            }
            catch (Exception ex)
            {
                _created.TrySetException(ex);
            }
        }

        private void PumpMessages()
        {
            while (PeekMessageW(out var message, nint.Zero, 0, 0, PmRemove))
            {
                TranslateMessage(ref message);
                DispatchMessageW(ref message);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Point
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeMessage
        {
            public nint Hwnd;
            public uint Message;
            public nint WParam;
            public nint LParam;
            public uint Time;
            public Point Point;
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern nint CreateWindowExW(
            int extendedStyle,
            string className,
            string windowName,
            int style,
            int x,
            int y,
            int width,
            int height,
            nint parent,
            nint menu,
            nint instance,
            nint parameter);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(nint window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PeekMessageW(out NativeMessage message, nint window, uint min, uint max, uint remove);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TranslateMessage(ref NativeMessage message);

        [DllImport("user32.dll")]
        private static extern nint DispatchMessageW(ref NativeMessage message);
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? moduleName);

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint dpiContext);

    [DllImport("user32.dll")]
    private static extern nint SetProcessDpiAwarenessContext(nint dpiContext);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();
}
