using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Qingniao.Core.Input;
using Qingniao.Core.Logging;
using Qingniao.ViewerCore;
using Qingniao.ViewerCore.Input;
using Qingniao.ViewerCore.Present;
using InputMouseButton = Qingniao.Core.Input.MouseButton; // 与 WPF 的 System.Windows.Input.MouseButton 同名:按键码同值(左 0 / 右 1 / 中 2 / 侧键 3、4)

namespace Qingniao.Viewer;

/// <summary>
/// 视频渲染区(M2-T10):<see cref="HwndHost"/> 承载一个子窗口,交换链建在它的 HWND 上(T9 的 <see cref="SwapchainPresenter"/> 只认像素)。
/// <para><b>为什么输入不走 WPF 的路由事件</b>:HwndHost 承载的子窗口在 WPF 的空域之外——鼠标与键盘消息直接送到这个子窗口的窗口过程,
/// MainWindow 上的 PreviewKeyDown 等收不到。所以键鼠捕获就在这里的窗口过程里完成:键盘取消息自带的扫描码与扩展键标志(与布局无关),
/// 鼠标按客户区像素归一化(位置 ÷ 渲染区尺寸),交出去给 <see cref="Input"/>(界面线程上引发)。</para>
/// <para><b>尺寸</b>:宿主把子窗口摆好之后(布局 / DPI 变化时)把像素尺寸转给呈现器的 <see cref="IFramePresenter.EnsureSize"/>;
/// 只在尺寸真的变了或呈现器刚挂上时调用——EnsureSize 与泵线程上的 Present 共用呈现器的闸,不该每帧去抢。</para>
/// </summary>
public sealed class RenderHost : HwndHost
{
    private const string WindowClassName = "QingniaoViewerRender";

    private const uint WsChild = 0x40000000;

    private const uint WsVisible = 0x10000000;

    private const uint WmPaint = 0x000F;

    private const uint WmEraseBackground = 0x0014;

    private const uint WmKeyDown = 0x0100;

    private const uint WmKeyUp = 0x0101;

    private const uint WmChar = 0x0102;

    private const uint WmDeadChar = 0x0103;

    private const uint WmSysKeyDown = 0x0104;

    private const uint WmSysKeyUp = 0x0105;

    private const uint WmSysChar = 0x0106;

    private const uint WmSysDeadChar = 0x0107;

    private const uint WmMouseMove = 0x0200;

    private const uint WmLeftButtonDown = 0x0201;

    private const uint WmLeftButtonUp = 0x0202;

    private const uint WmRightButtonDown = 0x0203;

    private const uint WmRightButtonUp = 0x0204;

    private const uint WmMiddleButtonDown = 0x0205;

    private const uint WmMiddleButtonUp = 0x0206;

    private const uint WmMouseWheel = 0x020A;

    private const uint WmXButtonDown = 0x020B;

    private const uint WmXButtonUp = 0x020C;

    private const int StockBlackBrush = 4;

    private const nint IdcArrow = 32512;

    /// <summary>类窗口过程的委托:静态字段常驻,窗口存在期间不被 GC。</summary>
    private static readonly WindowProcDelegate ClassProcedure = Dispatch;

    /// <summary>子窗口句柄 → 宿主(只在界面线程上读写)。</summary>
    private static readonly HostRegistry Hosts = new();

    private static readonly ILog ClassLog = Log.ForComponent("viewer.render-host");

    private IFramePresenter? _presenter;

    private int _appliedWidth = -1;

    private int _appliedHeight = -1;

    /// <summary>捕获到的一条输入事件(界面线程上引发);处理器抛出的异常只记日志。</summary>
    public event Action<InputEvent>? Input;

    /// <summary>子窗口句柄(尚未建好为 0)。</summary>
    public IntPtr WindowHandle { get; private set; }

    /// <summary>挂上会话的呈现器(连接成功后);换上的那一刻按当前像素尺寸补一次 EnsureSize。</summary>
    public void Attach(IFramePresenter? presenter)
    {
        _presenter = presenter;
        _appliedWidth = -1;
        _appliedHeight = -1;
        ApplySize();
    }

    /// <summary>摘掉呈现器(会话结束 / 断开):此后不再碰它——它随 ViewClient 释放。</summary>
    public void Detach() => _presenter = null;

    /// <inheritdoc />
    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureClassRegistered();
        var window = CreateWindowExW(
            0,
            WindowClassName,
            string.Empty,
            WsChild | WsVisible,
            0,
            0,
            0,
            0,
            hwndParent.Handle,
            0,
            GetModuleHandle(null),
            0);
        if (window == 0)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "创建渲染区子窗口失败。");
        }

        WindowHandle = window;
        Hosts[window] = this;
        return new HandleRef(this, window);
    }

    /// <inheritdoc />
    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        Hosts.Remove(hwnd.Handle);
        WindowHandle = 0;
        _presenter = null;
        DestroyWindow(hwnd.Handle);
    }

    /// <summary>宿主把子窗口摆好之后:把像素尺寸转给呈现器(只在变了的时候)。</summary>
    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        ApplySize();
    }

    /// <summary>Tab 进来就是把焦点交给子窗口(键盘输入从此送到渲染区)。</summary>
    protected override bool TabIntoCore(TraversalRequest request)
    {
        if (WindowHandle == 0)
        {
            return false;
        }

        SetFocus(WindowHandle);
        return true;
    }

    private void ApplySize()
    {
        if (WindowHandle == 0 || _presenter is null)
        {
            return;
        }

        var presenter = _presenter;

        if (!GetClientRect(WindowHandle, out var client))
        {
            return;
        }

        var width = client.Right - client.Left;
        var height = client.Bottom - client.Top;
        if (width == _appliedWidth && height == _appliedHeight)
        {
            return; // 尺寸没变:不碰呈现器的闸(泵线程正在用它)
        }

        try
        {
            presenter.EnsureSize(width, height);
            _appliedWidth = width;
            _appliedHeight = height;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ClassLog.Error($"调整渲染区尺寸({width}x{height})失败。", exception);
        }
    }

    private void Raise(InputEvent inputEvent)
    {
        if (Input is not { } handlers)
        {
            return;
        }

        foreach (Action<InputEvent> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(inputEvent);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ClassLog.Error("输入事件处理器抛出异常。", exception);
            }
        }
    }

    private nint Button(nint hwnd, byte button, bool down)
    {
        if (down)
        {
            SetFocus(hwnd); // 点进渲染区即取得键盘焦点
            SetCapture(hwnd); // 按住拖出渲染区继续跟踪
            Raise(new InputMouseButton(button, down: true));
        }
        else
        {
            ReleaseCapture();
            Raise(new InputMouseButton(button, down: false));
        }

        return 0;
    }

    private nint HandleMessage(nint hwnd, uint message, nint wParam, nint lParam)
    {
        try
        {
            switch (message)
            {
                case WmKeyDown:
                case WmSysKeyDown:
                    Raise(Win32MessageDecoder.DecodeKeyMessage(lParam, keyUp: false));
                    return 0;
                case WmKeyUp:
                case WmSysKeyUp:
                    Raise(Win32MessageDecoder.DecodeKeyMessage(lParam, keyUp: true));
                    return 0;
                case WmChar:
                case WmSysChar:
                case WmDeadChar:
                case WmSysDeadChar:
                    return 0; // 字符由被控端按扫描码自己产生;这里不再交给系统(免得本地菜单 / 响铃)
                case WmMouseMove:
                    var (x, y) = Win32MessageDecoder.DecodeClientPoint(lParam);
                    if (GetClientRect(hwnd, out var client))
                    {
                        var (nx, ny) = PointerNormalizer.Normalize(x, y, client.Right - client.Left, client.Bottom - client.Top);
                        Raise(new MouseAbsolute(nx, ny));
                    }

                    return 0;
                case WmLeftButtonDown:
                    return Button(hwnd, 0, down: true);
                case WmLeftButtonUp:
                    return Button(hwnd, 0, down: false);
                case WmRightButtonDown:
                    return Button(hwnd, 1, down: true);
                case WmRightButtonUp:
                    return Button(hwnd, 1, down: false);
                case WmMiddleButtonDown:
                    return Button(hwnd, 2, down: true);
                case WmMiddleButtonUp:
                    return Button(hwnd, 2, down: false);
                case WmXButtonDown:
                    return Button(hwnd, Win32MessageDecoder.DecodeExtendedButton(lParam), down: true);
                case WmXButtonUp:
                    return Button(hwnd, Win32MessageDecoder.DecodeExtendedButton(lParam), down: false);
                case WmMouseWheel:
                    Raise(new Wheel(Win32MessageDecoder.DecodeWheelDelta(wParam)));
                    return 0;
                case WmEraseBackground:
                    return 1; // 不擦背景:画面由交换链给出
                case WmPaint:
                    PaintBlack(hwnd); // 尚无交换链时给一块黑底;有交换链后由 DWM 合成,这里画什么看不见
                    return 0;
                default:
                    return DefWindowProcW(hwnd, message, wParam, lParam);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ClassLog.Error($"处理渲染区窗口消息失败(消息 0x{message:X4})。", exception);
            return DefWindowProcW(hwnd, message, wParam, lParam);
        }
    }

    private static void PaintBlack(nint hwnd)
    {
        var paint = new PaintStruct { Reserved = new byte[32] };
        BeginPaint(hwnd, ref paint);
        FillRect(paint.DeviceContext, ref paint.Paint, GetStockObject(StockBlackBrush));
        EndPaint(hwnd, ref paint);
    }

    private static nint Dispatch(nint hwnd, uint message, nint wParam, nint lParam) =>
        Hosts.TryGetValue(hwnd, out var host)
            ? host.HandleMessage(hwnd, message, wParam, lParam)
            : DefWindowProcW(hwnd, message, wParam, lParam);

    private static void EnsureClassRegistered()
    {
        lock (Hosts)
        {
            if (Hosts.Registered)
            {
                return;
            }

            var instance = GetModuleHandle(null);
            var windowClass = new WindowClassEx
            {
                Size = (uint)Marshal.SizeOf<WindowClassEx>(),
                Procedure = Marshal.GetFunctionPointerForDelegate(ClassProcedure),
                Instance = instance,
                Cursor = LoadCursorW(0, IdcArrow),
                ClassName = WindowClassName,
            };
            if (RegisterClassExW(ref windowClass) == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "注册渲染区窗口类失败。");
            }

            Hosts.Registered = true;
        }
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

    /// <summary>子窗口登记簿:句柄 → 宿主,外加「窗口类已注册」标记(全在界面线程上)。</summary>
    private sealed class HostRegistry : Dictionary<nint, RenderHost>
    {
        public bool Registered { get; set; }
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern ushort RegisterClassExW(ref WindowClassEx windowClass);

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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint window);

    [DllImport("user32.dll")]
    private static extern nint SetCapture(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint BeginPaint(nint window, ref PaintStruct paint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndPaint(nint window, ref PaintStruct paint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FillRect(nint deviceContext, ref NativeRect rect, nint brush);

    [DllImport("gdi32.dll")]
    private static extern nint GetStockObject(int stockObject);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint LoadCursorW(nint instance, nint cursorName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? moduleName);
}
