// 端到端 Live 用例的「变化画面」夹具(M2-T10):自绘动画窗口,持续制造桌面图像变化,保证被控端帧持续产出(M2-J)。
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Qingniao.Tests;

/// <summary>
/// 自绘动画窗口:置顶工具窗口每 33 ms 换一次纯色并整窗重画,持续制造桌面图像变化。窗口创建、消息泵与销毁都在专用线程上完成
/// (user32 窗口有线程亲和);窗口不激活、不接收键盘焦点(WS_EX_NOACTIVATE),只改变屏幕上的像素。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ScreenAnimation : IDisposable
{
    private const int WindowWidth = 480;

    private const int WindowHeight = 320;

    private const int IntervalMilliseconds = 33;

    private const string WindowClassName = "QingniaoE2EAnimation";

    private const uint WsPopup = 0x80000000;

    private const uint WsVisible = 0x10000000;

    private const uint WsExTopmost = 0x00000008;

    private const uint WsExToolWindow = 0x00000080;

    private const uint WsExNoActivate = 0x08000000;

    private const int SmCxScreen = 0;

    private const int SmCyScreen = 1;

    private const uint WmClose = 0x0010;

    private const uint WmPaint = 0x000F;

    private const uint WmEraseBackground = 0x0014;

    private const uint WmDestroy = 0x0002;

    private const uint WmTimer = 0x0113;

    private const nint IdcArrow = 32512;

    // COLORREF(0x00BBGGRR):明暗与三原色交替——每次换色都是一个明确的脏区
    private static readonly uint[] Colors = [0x000000, 0xFFFFFF, 0x0000FF, 0x00FF00, 0xFF0000, 0x00FFFF, 0xFF00FF, 0xFFFF00];

    private readonly Thread _thread;

    private readonly TaskCompletionSource<nint> _created = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly WindowProcDelegate _procedure; // 实例委托:窗口存在期间由本字段持有,不被 GC

    private nint _hwnd; // 仅动画线程访问

    private long _ticks;

    private ScreenAnimation()
    {
        _procedure = WindowProcedure;
        _thread = new Thread(Run) { IsBackground = true, Name = "qn-e2e-animation" };
    }

    /// <summary>窗口创建以来换色的次数(诊断用:动画确实在跑)。</summary>
    public long TickCount => Interlocked.Read(ref _ticks);

    /// <summary>启动动画线程并等窗口创建完成(有界;创建失败以异常带回)。</summary>
    public static async Task<ScreenAnimation> StartAsync()
    {
        var animation = new ScreenAnimation();
        animation._thread.Start();
        try
        {
            _ = await animation._created.Task.WaitAsync(NoiseTestSupport.TestTimeout);
        }
        catch
        {
            animation.Dispose();
            throw;
        }

        return animation;
    }

    /// <summary>请求关闭窗口并等动画线程退出(有界)。</summary>
    public void Dispose()
    {
        if (_created.Task.IsCompletedSuccessfully && _created.Task.Result != 0)
        {
            PostMessageW(_created.Task.Result, WmClose, 0, 0);
        }

        _thread.Join(TimeSpan.FromSeconds(5));
    }

    private void Run()
    {
        var instance = GetModuleHandle(null);
        try
        {
            var windowClass = new WindowClassEx
            {
                Size = (uint)Marshal.SizeOf<WindowClassEx>(),
                Procedure = Marshal.GetFunctionPointerForDelegate(_procedure),
                Instance = instance,
                Cursor = LoadCursorW(0, IdcArrow),
                ClassName = WindowClassName,
            };
            if (RegisterClassExW(ref windowClass) == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "注册动画窗口类失败。");
            }

            var originX = Math.Max(0, GetSystemMetrics(SmCxScreen) / 4);
            var originY = Math.Max(0, GetSystemMetrics(SmCyScreen) / 4);
            _hwnd = CreateWindowExW(
                WsExTopmost | WsExToolWindow | WsExNoActivate,
                WindowClassName,
                "qingniao e2e animation",
                WsPopup | WsVisible,
                originX,
                originY,
                WindowWidth,
                WindowHeight,
                0,
                0,
                instance,
                0);
            if (_hwnd == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "创建动画窗口失败。");
            }

            if (SetTimer(_hwnd, 1, IntervalMilliseconds, 0) == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "设置动画定时器失败。");
            }

            _created.TrySetResult(_hwnd);
            while (GetMessageW(out var message, 0, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessageW(ref message);
            }
        }
        catch (Exception exception)
        {
            _created.TrySetException(exception);
        }
        finally
        {
            if (_hwnd != 0)
            {
                DestroyWindow(_hwnd);
                _hwnd = 0;
            }

            UnregisterClassW(WindowClassName, instance);
        }
    }

    private nint WindowProcedure(nint hwnd, uint message, nint wParam, nint lParam)
    {
        switch (message)
        {
            case WmEraseBackground:
                return 1; // 不擦背景:换色由 WM_PAINT 一次画成
            case WmTimer:
                Interlocked.Increment(ref _ticks);
                InvalidateRect(hwnd, 0, false);
                return 0;
            case WmPaint:
                Paint(hwnd);
                return 0;
            case WmDestroy:
                _hwnd = 0;
                PostQuitMessage(0);
                return 0;
            default:
                return DefWindowProcW(hwnd, message, wParam, lParam);
        }
    }

    private void Paint(nint hwnd)
    {
        var paint = new PaintStruct { Reserved = new byte[32] };
        BeginPaint(hwnd, ref paint);
        var color = Colors[(int)(Interlocked.Read(ref _ticks) % Colors.Length)];
        var brush = CreateSolidBrush(color);
        FillRect(paint.DeviceContext, ref paint.Paint, brush);
        DeleteObject(brush);
        EndPaint(hwnd, ref paint);
    }

    private delegate nint WindowProcDelegate(nint hwnd, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint Window;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        public nint DeviceContext;

        public int Erase;

        public NativeRect Paint;

        public NativeRect Client;

        public int Restore;

        public int Update;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClassEx
    {
        public uint Size;
        public uint Style;
        public nint Procedure;
        public int ClassExtra;
        public int WindowExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public nint MenuName;
        public string ClassName;
        public nint SmallIcon;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern ushort RegisterClassExW(ref WindowClassEx windowClass);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool UnregisterClassW(string className, nint instance);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(
        uint extendedStyle,
        string className,
        string windowName,
        uint style,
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
    private static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nuint SetTimer(nint window, nuint id, int milliseconds, nint callback);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessageW(out NativeMessage message, nint window, uint min, uint max);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref NativeMessage message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DispatchMessageW(ref NativeMessage message);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InvalidateRect(nint window, nint rect, [MarshalAs(UnmanagedType.Bool)] bool erase);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint PostQuitMessage(int exitCode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadCursorW(nint instance, nint cursorName);

    [DllImport("user32.dll")]
    private static extern nint BeginPaint(nint window, ref PaintStruct paint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndPaint(nint window, ref PaintStruct paint);

    [DllImport("gdi32.dll")]
    private static extern nint CreateSolidBrush(uint color);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint gdiObject);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FillRect(nint deviceContext, ref NativeRect rect, nint brush);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? moduleName);
}
