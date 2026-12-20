using System.Runtime.Versioning;
using Qingniao.Core.Logging;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.DXGI;
using Vortice.Direct3D11;
using DxgiResultCode = Vortice.DXGI.ResultCode;

namespace Qingniao.ViewerCore;

/// <summary>
/// 查看端图形错误:建不出 D3D11 设备(没有任何可用的显示适配器,连 WARP 也失败)。携带原生结果码便于诊断。
/// </summary>
public sealed class ViewerGraphicsException : Exception
{
    /// <summary>原生结果码(HRESULT),无法取得时为 0。</summary>
    public int ResultCode { get; }

    /// <summary>创建图形错误。</summary>
    /// <param name="message">诊断信息。</param>
    /// <param name="resultCode">原生结果码。</param>
    /// <param name="innerException">底层异常。</param>
    public ViewerGraphicsException(string message, int resultCode = 0, Exception? innerException = null)
        : base(message, innerException)
    {
        ResultCode = resultCode;
    }
}

/// <summary>
/// 查看端的 D3D11 设备(M2-T9):解码器与呈现器<b>共用一台设备</b>——硬解输出的 NV12 纹理要在这台设备的视频处理器上转成 RGB,
/// 跨设备就得额外拷贝。创建方式与桌面采集(T5)同款:第一块非软件适配器 + <c>BgraSupport | VideoSupport</c>,
/// 并开启多线程保护(帧泵线程、MF 解码线程、测试线程都会用立即上下文)。
/// <para>没有硬件显示适配器(仅软件渲染)时退到 WARP(只带 BgraSupport——WARP 不支持 VideoSupport):此时解码器走软件路径,
/// 呈现器因没有视频处理器而不可用(见 <see cref="Present.SwapchainPresenter"/>)。</para>
/// <para>多显示器 / 多显卡:固定用默认硬件适配器;窗口落在另一块适配器上时由 DWM 跨适配器合成(MVP 取舍)。</para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ViewerGraphicsDevice
{
    /// <summary>硬件设备的创建标志:BgraSupport 供 BGRA 交换链,VideoSupport 供视频处理器与硬解。</summary>
    public const DeviceCreationFlags HardwareDeviceFlags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;

    private const DeviceCreationFlags WarpDeviceFlags = DeviceCreationFlags.BgraSupport;

    private static readonly FeatureLevel[] FeatureLevels = [FeatureLevel.Level_11_0];

    /// <summary>
    /// 创建查看端设备(调用方负责释放):有硬件适配器用硬件,否则用 WARP。
    /// </summary>
    /// <param name="log">日志(软件渲染回退时记 Warn)。</param>
    /// <exception cref="ViewerGraphicsException">硬件与 WARP 设备都建不出来。</exception>
    public static ID3D11Device Create(ILog? log = null)
    {
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint index = 0; ; index++)
            {
                var result = factory.EnumAdapters1(index, out IDXGIAdapter1? adapter);
                if (result == DxgiResultCode.NotFound)
                {
                    break;
                }

                result.CheckError();
                using (adapter)
                {
                    if (adapter!.Description1.Flags.HasFlag(AdapterFlags.Software))
                    {
                        continue;
                    }

                    return Create(adapter, DriverType.Unknown, HardwareDeviceFlags, isHardware: true);
                }
            }
        }
        catch (SharpGenException exception) when (exception.ResultCode != DxgiResultCode.NotFound)
        {
            // 枚举适配器失败:照常尝试 WARP
            log?.Warn($"枚举显示适配器失败({Describe(exception.ResultCode.Code)}),回退到软件渲染设备");
        }

        log?.Warn("本机没有硬件显示适配器:查看端使用软件渲染设备(WARP),解码走软件路径、视频处理器不可用");
        return Create(null, DriverType.Warp, WarpDeviceFlags, isHardware: false);
    }

    /// <summary>设备是否具备视频能力(<see cref="ID3D11VideoDevice"/>):硬解的设备管理器与视频处理器都以它为前提。</summary>
    public static bool HasVideoSupport(ID3D11Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        using var videoDevice = device.QueryInterfaceOrNull<ID3D11VideoDevice>();
        return videoDevice is not null;
    }

    private static ID3D11Device Create(IDXGIAdapter? adapter, DriverType driverType, DeviceCreationFlags flags, bool isHardware)
    {
        var result = D3D11.D3D11CreateDevice(adapter, driverType, flags, FeatureLevels, out ID3D11Device? device, out ID3D11DeviceContext? context);
        context?.Dispose(); // 创建时返回的上下文引用立即归还(后续只借用 device.ImmediateContext)
        if (result.Failure || device is null)
        {
            device?.Dispose();
            throw new ViewerGraphicsException(
                $"创建查看端 {(isHardware ? "硬件" : "软件渲染")} D3D11 设备失败:{Describe(result.Code)}",
                result.Code);
        }

        try
        {
            // 多线程保护:立即上下文会被帧泵线程、MF 解码线程(经设备管理器)与调用方线程并发使用
            using var multithread = device.QueryInterface<ID3D11Multithread>();
            multithread.SetMultithreadProtected(true);
            return device;
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    private static string Describe(int resultCode)
    {
        var apiCode = new Result(resultCode).ApiCode;
        return apiCode.Length > 0 ? $"0x{resultCode:X8}({apiCode})" : $"0x{resultCode:X8}";
    }
}
