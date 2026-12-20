using Qingniao.Core.Input;

namespace Qingniao.ViewerCore.Input;

/// <summary>
/// 主控端输入桥的坐标归一化(M2-T10):鼠标在渲染区里的位置 ÷ 渲染区尺寸 = 相对被采集屏幕的归一化坐标
/// (左上 (0,0),右下 (1,1)),交给 <see cref="MouseAbsolute"/> 发给被控端。
/// <para>位置与尺寸只要用<b>同一种单位</b>(物理像素或 WPF 的设备无关单位)即可——比值与单位、像素密度无关。
/// 呈现器把画面拉伸到整个渲染区(不保持宽高比),所以渲染区上的相对位置就是远端屏幕上的相对位置
/// (与 T8 助手「相对被采集的主显示器归一化」的映射一致)。落在渲染区之外的点(捕获拖动期间)夹到边界。</para>
/// </summary>
public static class PointerNormalizer
{
    /// <summary>
    /// 归一化:返回 ([0,1], [0,1])。渲染区尺寸不是正的有限数(尚未排版 / 最小化)时没有可除的尺寸,返回 (0,0);
    /// NaN 按 0,越界夹到边界。
    /// </summary>
    /// <param name="x">鼠标横坐标(渲染区客户区坐标)。</param>
    /// <param name="y">鼠标纵坐标。</param>
    /// <param name="width">渲染区宽度。</param>
    /// <param name="height">渲染区高度。</param>
    public static (double Nx, double Ny) Normalize(double x, double y, double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
        {
            return (0, 0);
        }

        return (Clamp(x / width), Clamp(y / height));
    }

    private static double Clamp(double value) => double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);
}
