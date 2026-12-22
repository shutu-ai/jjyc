using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Qingniao.Viewer;

/// <summary>
/// 源尺寸在可用区域内的等比适配计算(M3A-T11 审批修订①②的纯函数部分):
/// <paramref name="sourceWidth"/> × <paramref name="sourceHeight"/> 等比缩放到恰好装进可用区域(放大或缩小都允许,
/// 「等比缩放」即随窗口尺寸变化填满其中一维),任一边 ≤ 0(首帧未到 / 窗口最小化)时回退可用尺寸本身。
/// 整像素向下取整,误差 ≤ 1 像素不构成可见变形。
/// </summary>
public static class AspectFit
{
    public static (int Width, int Height) ComputeFit(
        int sourceWidth, int sourceHeight, int availableWidth, int availableHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || availableWidth <= 0 || availableHeight <= 0)
        {
            return (Math.Max(availableWidth, 0), Math.Max(availableHeight, 0));
        }

        var scale = Math.Min(availableWidth / (double)sourceWidth, availableHeight / (double)sourceHeight);
        return (Math.Max(1, (int)(sourceWidth * scale)), Math.Max(1, (int)(sourceHeight * scale)));
    }
}

/// <summary>
/// 等比适配装饰器(M3A-T11 审批修订①②):把唯一子元素(渲染区 <see cref="RenderHost"/>,HwndHost)
/// 按 <see cref="SourceWidth"/> × <see cref="SourceHeight"/> 的<b>源分辨率</b>居中摆到可用区域内最大的等比矩形。
/// 黑色 letterbox 边由外层背景给出;子窗口(原生 HWND)的布局矩形恰等于画面矩形,呈现器的「拉伸填满」
/// 语义不变形,鼠标坐标的全窗口归一化也保持正确。源分辨率未知(0)时铺满可用区(尚无画面可保比)。
/// </summary>
public sealed class AspectFitDecorator : Decorator
{
    /// <summary>源画面宽度(像素;帧头随首帧与分辨率变化更新)。0 = 未知:铺满。</summary>
    public static readonly DependencyProperty SourceWidthProperty = DependencyProperty.Register(
        nameof(SourceWidth), typeof(int), typeof(AspectFitDecorator),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>源画面高度(像素)。0 = 未知:铺满。</summary>
    public static readonly DependencyProperty SourceHeightProperty = DependencyProperty.Register(
        nameof(SourceHeight), typeof(int), typeof(AspectFitDecorator),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public int SourceWidth
    {
        get => (int)GetValue(SourceWidthProperty);
        set => SetValue(SourceWidthProperty, value);
    }

    public int SourceHeight
    {
        get => (int)GetValue(SourceHeightProperty);
        set => SetValue(SourceHeightProperty, value);
    }

    /// <summary>约束子元素的测量尺寸为等比适配矩形(有限可用区时);无限 / 退化时按原语义。</summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is null)
        {
            return base.MeasureOverride(availableSize);
        }

        if (double.IsInfinity(availableSize.Width)
            || double.IsInfinity(availableSize.Height)
            || SourceWidth <= 0
            || SourceHeight <= 0)
        {
            return base.MeasureOverride(availableSize);
        }

        var (width, height) = AspectFit.ComputeFit(
            SourceWidth, SourceHeight, (int)availableSize.Width, (int)availableSize.Height);
        Child.Measure(new Size(width, height));
        return new Size(width, height);
    }

    /// <summary>把子元素居中排在等比适配矩形上(HwndHost 随布局矩形摆动原生子窗口)。</summary>
    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is null || SourceWidth <= 0 || SourceHeight <= 0 || finalSize.Width <= 0 || finalSize.Height <= 0)
        {
            return base.ArrangeOverride(finalSize);
        }

        var (width, height) = AspectFit.ComputeFit(SourceWidth, SourceHeight, (int)finalSize.Width, (int)finalSize.Height);
        Child.Arrange(new Rect((finalSize.Width - width) / 2, (finalSize.Height - height) / 2, width, height));
        return finalSize;
    }
}
