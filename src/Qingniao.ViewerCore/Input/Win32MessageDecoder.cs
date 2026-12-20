using Qingniao.Core.Input;

namespace Qingniao.ViewerCore.Input;

/// <summary>
/// Win32 键鼠消息 → 输入事件的纯解码(M2-T10):只做位域提取,不调用任何系统 API,可在单元测试里用手工拼的参数逐位核对。
/// 供主控端渲染区的窗口过程使用——HwndHost 承载的子窗口在 WPF 的空域之外,键鼠消息直接送到它的窗口过程,
/// 不经过 WPF 的路由事件(PreviewKeyDown 等)。
/// <para>键盘按<b>扫描码</b>转发(与 T8 的注入端一致:位置语义,与两端的键盘布局无关):扫描码与扩展键标志直接取自消息的
/// lParam,不需要任何映射表。</para>
/// </summary>
public static class Win32MessageDecoder
{
    private const int ScanCodeShift = 16;

    private const long ScanCodeMask = 0xFF;

    private const int ExtendedFlagBit = 24;

    /// <summary>
    /// 解码 WM_KEYDOWN / WM_KEYUP / WM_SYSKEYDOWN / WM_SYSKEYUP:位 16–23 = 扫描码,位 24 = 扩展键标志
    /// (位 30 先前状态、位 31 过渡状态不参与——按下 / 抬起由消息种类决定)。
    /// </summary>
    /// <param name="lParam">消息的 lParam。</param>
    /// <param name="keyUp">true = 抬起消息, false = 按下消息。</param>
    public static KeyScan DecodeKeyMessage(nint lParam, bool keyUp)
    {
        var raw = lParam.ToInt64();
        return new KeyScan((ushort)((raw >> ScanCodeShift) & ScanCodeMask), keyUp, (raw & (1L << ExtendedFlagBit)) != 0);
    }

    /// <summary>解码客户区鼠标坐标(WM_MOUSEMOVE 等):低 16 位 = x,高 16 位 = y,都是有符号数(捕获期间可以为负)。</summary>
    public static (int X, int Y) DecodeClientPoint(nint lParam)
    {
        var raw = lParam.ToInt64();
        return ((short)(raw & 0xFFFF), (short)((raw >> 16) & 0xFFFF));
    }

    /// <summary>解码滚轮增量(WM_MOUSEWHEEL):wParam 高 16 位,有符号,每格 120,向上为正。</summary>
    public static int DecodeWheelDelta(nint wParam)
    {
        var raw = wParam.ToInt64();
        return (short)((raw >> 16) & 0xFFFF);
    }

    /// <summary>解码侧键编号(WM_XBUTTONDOWN / WM_XBUTTONUP):lParam 高 16 位 1 = XBUTTON1、2 = XBUTTON2,映射为 MouseButton 的键码 3 / 4。</summary>
    /// <exception cref="ArgumentOutOfRangeException">不是 1 或 2。</exception>
    public static byte DecodeExtendedButton(nint lParam)
    {
        var raw = lParam.ToInt64();
        var xButton = (raw >> 16) & 0xFFFF;
        return xButton switch
        {
            1 => 3,
            2 => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(lParam), $"未知的侧键编号 {xButton}(只认 XBUTTON1 = 1 / XBUTTON2 = 2)。"),
        };
    }
}
