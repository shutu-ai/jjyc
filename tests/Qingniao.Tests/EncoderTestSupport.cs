// 编码测试的共用夹具(M2-T6):与采集管线同款的合成 NV12 GPU 纹理(NV12、Default 用法、RenderTarget|VideoEncoder)、
// WARP 软件渲染设备(设备变化测试用两台)、本机硬件显示适配器设备(仅 Live),以及按需跳过的测试特性。
// 不触碰桌面;被 EncoderFakeTests 与 EncoderLiveTests 共用。
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Qingniao.Core.Capture;
using Qingniao.Core.Encode;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.DXGI;
using DxgiResultCode = Vortice.DXGI.ResultCode;
using Vortice.Direct3D11;

namespace Qingniao.Tests;

/// <summary>
/// 编码测试用的 GPU 设备与合成 NV12 纹理。WARP(Microsoft Basic Render Driver,纯软件渲染)不依赖硬件 GPU;
/// 本机有硬件显示适配器时另提供一台与桌面采集同款创建标志的设备(供 Live 测试验证硬编绑定)。
/// 设备按进程惰性创建一次,随测试进程退出回收;每张纹理由使用方(帧)负责释放。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class EncoderTestGpu
{
    /// <summary>采集创建 D3D11 设备所用的标志(BgraSupport 供 BGRA 纹理,VideoSupport 供视频处理器与硬件编码器)。</summary>
    public const DeviceCreationFlags HardwareDeviceFlags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;

    private static readonly Lazy<ID3D11Device> LazyWarp = new(
        () => CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport), LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<ID3D11Device> LazySecondWarp = new(
        () => CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport), LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<string?> LazyHardwareUnavailableReason = new(ProbeHardware, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<ID3D11Device?> LazyHardwareDevice = new(
        () => LazyHardwareUnavailableReason.Value is null ? CreateHardwareDevice() : null,
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>WARP 软件渲染设备(任何 Windows 都可用;WARP 不支持 VideoSupport,创建带该标志的设备报 DXGI_ERROR_UNSUPPORTED)。</summary>
    public static ID3D11Device WarpDevice => LazyWarp.Value;

    /// <summary>第二台 WARP 设备:与 <see cref="WarpDevice"/> 是不同的 ID3D11Device,模拟采集会话重建后换了设备。</summary>
    public static ID3D11Device SecondWarpDevice => LazySecondWarp.Value;

    /// <summary>null 表示本机有硬件显示适配器;否则为不可用的原因文本(同时用作 Live 测试的跳过原因)。</summary>
    public static string? HardwareUnavailableReason => LazyHardwareUnavailableReason.Value;

    /// <summary>本机硬件显示适配器上的 D3D11 设备(与桌面采集同款标志);没有硬件时抛 <see cref="InvalidOperationException"/>。</summary>
    public static ID3D11Device HardwareDevice => LazyHardwareDevice.Value
        ?? throw new InvalidOperationException(HardwareUnavailableReason ?? "本机没有硬件显示适配器。");

    /// <summary>合成一帧 NV12 像素(与帧序号相关,逐帧变化):亮度为缓变纹理加一个随帧移动的明暗方块,色度缓变。</summary>
    public static byte[] SyntheticNv12(int width, int height, int frameIndex)
    {
        var data = new byte[checked(width * height * 3 / 2)];
        var blockX = (frameIndex * 17) % Math.Max(1, width - 48);
        var blockY = (frameIndex * 11) % Math.Max(1, height - 32);
        var blockValue = (byte)(frameIndex % 2 == 0 ? 235 : 16);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var noise = (x * 7 + y * 13 + frameIndex * 29) & 0xFF;
                var insideBlock = x >= blockX && x < blockX + 48 && y >= blockY && y < blockY + 32;
                data[(y * width) + x] = insideBlock ? blockValue : (byte)(16 + (noise * 219 / 255));
            }
        }

        var chromaOffset = width * height;
        for (var y = 0; y < height / 2; y++)
        {
            for (var x = 0; x < width; x += 2)
            {
                data[chromaOffset + (y * width) + x] = (byte)(64 + ((x + (frameIndex * 5)) & 0x7F));
                data[chromaOffset + (y * width) + x + 1] = (byte)(128 + ((y + (frameIndex * 3)) & 0x3F));
            }
        }

        return data;
    }

    /// <summary>
    /// 新建一张与采集输出同款的 NV12 GPU 纹理(画面尺寸取偶数对齐的纹理尺寸),内容为第 <paramref name="frameIndex"/> 帧的合成画面。
    /// 调用方负责释放。
    /// </summary>
    public static ID3D11Texture2D CreateNv12Texture(ID3D11Device device, int pictureWidth, int pictureHeight, int frameIndex)
    {
        var width = (pictureWidth + 1) & ~1;
        var height = (pictureHeight + 1) & ~1;
        var texture = device.CreateTexture2D(new Texture2DDescription(
            Format.NV12,
            (uint)width,
            (uint)height,
            1,
            1,
            BindFlags.RenderTarget | BindFlags.VideoEncoder,
            ResourceUsage.Default,
            CpuAccessFlags.None,
            1,
            0,
            ResourceOptionFlags.None));
        var data = SyntheticNv12(width, height, frameIndex);
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            // NV12 的系统内存布局:Y 平面在前,UV 平面紧随其后,两平面同一行距
            device.ImmediateContext.UpdateSubresource(texture, 0, null, handle.AddrOfPinnedObject(), (uint)width, 0);
        }
        finally
        {
            handle.Free();
        }

        return texture;
    }

    /// <summary>新建携带合成 NV12 纹理的采集帧(纹理归帧所有)。</summary>
    public static CaptureFrame CreateFrame(
        ID3D11Device device, int pictureWidth, int pictureHeight, int frameIndex, long captureTimestampTicks, bool isKeyframeCandidate = false) =>
        new(CreateNv12Texture(device, pictureWidth, pictureHeight, frameIndex), pictureWidth, pictureHeight, captureTimestampTicks, isKeyframeCandidate);

    private static ID3D11Device CreateDevice(IDXGIAdapter1? adapter, DriverType type, DeviceCreationFlags flags)
    {
        var result = D3D11.D3D11CreateDevice(adapter, type, flags, [FeatureLevel.Level_11_0], out ID3D11Device? device, out ID3D11DeviceContext? context);
        result.CheckError();
        context?.Dispose(); // 立即归还创建时返回的上下文引用(后续只借用 device.ImmediateContext)
        using var multithread = device!.QueryInterface<ID3D11Multithread>();
        multithread.SetMultithreadProtected(true);
        return device;
    }

    private static string? ProbeHardware()
    {
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint index = 0; ; index++)
            {
                var result = factory.EnumAdapters1(index, out IDXGIAdapter1? adapter);
                if (result == DxgiResultCode.NotFound)
                {
                    return "本机没有硬件显示适配器(仅软件渲染),硬件编码器不可用";
                }

                if (result.Failure)
                {
                    return $"枚举显示适配器失败:{result.ApiCode}";
                }

                using (adapter)
                {
                    if (adapter!.Description1.Flags.HasFlag(AdapterFlags.Software))
                    {
                        continue;
                    }

                    using var probe = CreateDevice(adapter, DriverType.Unknown, HardwareDeviceFlags);
                    return null;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "创建硬件 D3D11 设备失败:" + ex.Message;
        }
    }

    /// <summary>在第一块非软件适配器(即桌面采集所选的适配器类型)上创建设备。</summary>
    private static ID3D11Device CreateHardwareDevice()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint index = 0; ; index++)
        {
            var result = factory.EnumAdapters1(index, out IDXGIAdapter1? adapter);
            if (result == DxgiResultCode.NotFound)
            {
                throw new InvalidOperationException("本机没有硬件显示适配器。");
            }

            result.CheckError();
            using (adapter)
            {
                if (adapter!.Description1.Flags.HasFlag(AdapterFlags.Software))
                {
                    continue;
                }

                return CreateDevice(adapter, DriverType.Unknown, HardwareDeviceFlags);
            }
        }
    }
}

/// <summary>
/// 需要内置软编 H264 Encoder MFT 的测试:本机经 MFTEnumEx 找不到该 MFT(如未装媒体功能包)或建不出 WARP 设备时,
/// 在发现期即以可见原因跳过而不是失败;找得到则照常运行。仅用 WARP 上的合成纹理,不触碰桌面、不需要硬件 GPU。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SoftwareEncoderFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> LazyUnavailableReason = new(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

    public SoftwareEncoderFactAttribute()
    {
        if (LazyUnavailableReason.Value is { } reason)
        {
            Skip = reason;
        }
    }

    private static string? Probe()
    {
        try
        {
            using var software = EncoderCapabilities.FindSoftwareFallback();
            if (software is null)
            {
                return "本机经 MFTEnumEx 找不到内置软编 H264 Encoder MFT(CLSID_CMSH264EncoderMFT)";
            }

            _ = EncoderTestGpu.WarpDevice;
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "探测内置软编或 WARP 设备失败:" + ex.Message;
        }
    }
}

/// <summary>
/// 需要硬件编码器的 Live 测试:本机没有硬件显示适配器(仅软件渲染),或 <see cref="EncoderCapabilities.H264EncoderProbe"/>
/// 给不出任何硬件候选时,在发现期以可见原因跳过;两者都有时照常运行。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class HardwareEncoderFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> LazyUnavailableReason = new(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

    public HardwareEncoderFactAttribute()
    {
        if (LazyUnavailableReason.Value is { } reason)
        {
            Skip = reason;
        }
    }

    private static string? Probe()
    {
        if (EncoderTestGpu.HardwareUnavailableReason is { } gpuReason)
        {
            return gpuReason;
        }

        try
        {
            return EncoderCapabilities.H264EncoderProbe().Any(candidate => candidate.IsHardware)
                ? null
                : "本机 MFTEnumEx 无过滤硬件枚举给不出硬件编码器候选";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "枚举硬件编码器候选失败:" + ex.Message;
        }
    }
}
