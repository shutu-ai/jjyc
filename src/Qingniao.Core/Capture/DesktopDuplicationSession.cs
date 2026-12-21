using System.Runtime.Versioning;
using Qingniao.Core.Logging;
using SharpGen.Runtime;
using Vortice;
using DxgiResultCode = Vortice.DXGI.ResultCode;
using Vortice.Direct3D;
using Vortice.DXGI;
using Vortice.Direct3D11;

namespace Qingniao.Core.Capture;

/// <summary>
/// 桌面复制会话抽象(测试缝):一份活跃的桌面复制接口 + BGRA→NV12 转换器,能按切片等待并取出一帧。
/// </summary>
internal interface IDuplicationSession : IDisposable
{
    /// <summary>桌面图像像素宽度。</summary>
    int Width { get; }

    /// <summary>桌面图像像素高度。</summary>
    int Height { get; }

    /// <summary>
    /// 在 <paramref name="timeout"/> 内等待并取出一帧:已把图像拷出自有纹理并转换为归调用方所有的 NV12 纹理。
    /// 超时返回 <c>null</c>;会话失效或转换失败抛异常(调用方视为会话丢失并重建)。
    /// 返回 <c>null</c> 前应实际等待 <paramref name="timeout"/>(真实或逻辑时钟)。
    /// </summary>
    CaptureFrame? AcquireFrame(TimeSpan timeout);
}

/// <summary>
/// 真实的桌面复制会话(仅 Windows):D3D11 设备 → 选择主显示器所在输出 → <see cref="IDXGIOutput5.DuplicateOutput1"/>
/// (只申报 BGRA8,桌面为 HDR 等格式时由系统转换)→ 自有 BGRA 中间纹理 + <see cref="BgraToNv12Converter"/>。
/// </summary>
/// <remarks>
/// <para><b>线程</b>:本类的全部原生调用(创建、Acquire/Release/Copy/转换、释放)都在采集线程上串行执行。</para>
/// <para><b>COM 所有权</b>(每个包装器恰好释放一次;绑定层不经终结器释放,漏释放即永久泄漏):
/// <list type="bullet">
/// <item>创建期临时对象——工厂、适配器、输出、<see cref="IDXGIOutput5"/>、创建时返回的立即上下文、
/// <see cref="ID3D11Multithread"/>——在 <see cref="Create"/> 内用毕或失败时立即释放。</item>
/// <item>会话长期持有——设备、复制接口、中间纹理、转换器(其内部再持有视频设备/视频上下文/枚举器/处理器/输入视图),
/// 由 <see cref="Dispose"/> 逆序释放;构造中途失败时就地释放,不外漏。</item>
/// <item>立即上下文为设备包装器缓存的借用引用,不单独释放(随设备释放)。</item>
/// <item>每帧:复制接口返回的资源与其纹理视图在 Acquire→Release 窗口内用毕即释放;NV12 输出视图转换提交完即释放;
/// NV12 帧纹理随 <see cref="CaptureFrame"/> 移交调用方。</item>
/// </list></para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class DesktopDuplicationSession : IDuplicationSession
{
    /// <summary>D3D11 设备创建标志:BgraSupport 供 BGRA 纹理,VideoSupport 供视频处理器与硬件编码器。</summary>
    internal const DeviceCreationFlags DeviceFlags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
    private const int RawRectSize = 16;
    private const int MaxDirtyRectEntries = 1 << 16;

    private readonly ILog _log;
    private readonly TimeProvider _timeProvider;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDXGIOutputDuplication _duplication;
    private readonly ID3D11Texture2D _intermediate;
    private readonly BgraToNv12Converter _converter;
    private RawRect[] _dirtyRects;
    private bool _hasDeliveredFrame;
    private bool _disposed;

    public int Width { get; }

    public int Height { get; }

    private DesktopDuplicationSession(
        ILog log,
        TimeProvider timeProvider,
        ID3D11Device device,
        IDXGIOutputDuplication duplication)
    {
        _log = log;
        _timeProvider = timeProvider;
        try
        {
            var description = duplication.Description;
            var format = description.ModeDescription.Format;
            Width = (int)description.ModeDescription.Width;
            Height = (int)description.ModeDescription.Height;
            if (format != BgraToNv12Converter.SourceFormat)
            {
                throw new DesktopCaptureException(
                    $"桌面复制图像格式为 {format},而非预期的 {BgraToNv12Converter.SourceFormat},无法接入 BGRA→NV12 管线。", 0);
            }

            _device = device;
            _duplication = duplication;
            var context = device.ImmediateContext;
            var intermediate = device.CreateTexture2D(new Texture2DDescription(
                format,
                (uint)Width,
                (uint)Height,
                1,
                1,
                BgraToNv12Converter.SourceTextureBindFlags,
                ResourceUsage.Default,
                CpuAccessFlags.None,
                1,
                0,
                ResourceOptionFlags.None));
            BgraToNv12Converter converter;
            try
            {
                converter = new BgraToNv12Converter(device, intermediate, Width, Height);
            }
            catch
            {
                intermediate.Dispose();
                throw;
            }

            _context = context;
            _intermediate = intermediate;
            _converter = converter;
            _dirtyRects = new RawRect[64];
            log.Debug($"桌面复制会话就绪:{Width}x{Height} {format},旋转 {description.Rotation}");
        }
        catch
        {
            // 所有权尚未移交完毕:设备与复制接口就地释放
            duplication.Dispose();
            device.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 建立一份完整的桌面复制会话。失败抛 <see cref="DesktopCaptureException"/>(携带原生结果码与处置提示),
    /// 失败路径上已取得的全部原生对象均已释放。
    /// </summary>
    /// <remarks>
    /// 2026-12-21 验收实测:进程启动后首次 <c>DuplicateOutput1</c> 可能瞬态报 DXGI_ERROR_UNSUPPORTED
    /// (DPI 上下文/驱动暖机切换所致,数秒内自发恢复;带活动画面的重试即成功)。对该结果码限量重试
    /// (500ms / 1000ms 退避),其他结果码(E_ACCESSDENIED 等)语义不同,不重试。
    /// </remarks>
    public static DesktopDuplicationSession Create(ILog log, TimeProvider timeProvider)
    {
        const int unsupported = unchecked((int)0x887A0004); // DXGI_ERROR_UNSUPPORTED
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return CreateOnce(log, timeProvider);
            }
            catch (DesktopCaptureException ex)
                when (ex.ResultCode == unsupported && attempt < maxAttempts)
            {
                var delay = TimeSpan.FromMilliseconds(500 * attempt); // 500ms / 1000ms
                log.Warn($"桌面复制会话建立瞬态失败(DXGI_ERROR_UNSUPPORTED,{delay.TotalMilliseconds:F0}ms 后第 {attempt + 1}/{maxAttempts} 次尝试):{ex.Message}");
                Thread.Sleep(delay);
            }
        }
    }

    private static DesktopDuplicationSession CreateOnce(ILog log, TimeProvider timeProvider)
    {
        IDXGIFactory1? factory = null;
        IDXGIAdapter1? adapter = null;
        IDXGIOutput? output = null;
        ID3D11Device? device = null;
        IDXGIOutputDuplication? duplication = null;
        try
        {
            factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            (adapter, output) = SelectAdapterAndPrimaryOutput(factory);
            device = CreateDevice(adapter, log);
            using var output5 = output.QueryInterface<IDXGIOutput5>();
            duplication = output5.DuplicateOutput1(device, [BgraToNv12Converter.SourceFormat]);
            var session = new DesktopDuplicationSession(log, timeProvider, device, duplication);
            device = null; // 所有权已移交会话
            duplication = null;
            return session;
        }
        catch (Exception ex) when (ex is not DesktopCaptureException and not OutOfMemoryException)
        {
            var code = ex is SharpGenException sharpGen ? sharpGen.ResultCode.Code : ex.HResult;
            var hint = Hint(code);
            throw new DesktopCaptureException(
                $"创建桌面复制会话失败:{ex.Message}{(hint.Length > 0 ? ";" + hint : string.Empty)}", code, ex);
        }
        finally
        {
            duplication?.Dispose();
            device?.Dispose();
            output?.Dispose();
            adapter?.Dispose();
            factory?.Dispose();
        }
    }

    /// <inheritdoc />
    public CaptureFrame? AcquireFrame(TimeSpan timeout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var result = _duplication.AcquireNextFrame(ToMilliseconds(timeout), out var frameInfo, out IDXGIResource? resource);
        if (result == DxgiResultCode.WaitTimeout)
        {
            return null;
        }

        if (result.Failure || resource is null)
        {
            throw new DesktopCaptureException($"AcquireNextFrame 失败:{Describe(result)}", result.Code);
        }

        // AcquireNextFrame 返回即取时间戳(M2-G:仅发送端域内使用)
        var captureTicks = _timeProvider.GetTimestamp();
        using (resource)
        {
            return CopyAndConvert(resource, frameInfo, captureTicks);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        // 先释放视图/转换器,最后释放设备(立即上下文为借用引用,随设备释放)
        CaptureDisposal.DisposeInReverse(_device, _duplication, _intermediate, _converter);
    }

    /// <summary>拷出自有副本并转换;无论成败都释放对复制接口的帧占用(ReleaseFrame)。</summary>
    private CaptureFrame CopyAndConvert(IDXGIResource resource, in OutduplFrameInfo frameInfo, long captureTicks)
    {
        CaptureFrame? frame = null;
        var completed = false;
        try
        {
            using var surface = resource.QueryInterface<ID3D11Texture2D>();
            _context.CopyResource(_intermediate, surface); // 拷出自有副本:此后不再依赖复制接口的内部缓冲
            var keyframe = !_hasDeliveredFrame || CoversFullScreen(frameInfo);
            var nv12 = _converter.CreateFrameTexture();
            try
            {
                _converter.Convert(nv12);
            }
            catch
            {
                nv12.Dispose();
                throw;
            }

            frame = new CaptureFrame(nv12, Width, Height, captureTicks, keyframe);
            _hasDeliveredFrame = true;
            completed = true;
            return frame;
        }
        finally
        {
            var release = _duplication.ReleaseFrame();
            if (release.Failure)
            {
                _log.Error($"ReleaseFrame 失败,复制接口状态异常:{Describe(release)}", null);
                if (completed)
                {
                    frame!.Dispose(); // 调用方不得拿到帧占用未释放的结果
                    throw new DesktopCaptureException($"ReleaseFrame 失败:{Describe(release)}", release.Code);
                }
            }
        }
    }

    /// <summary>本次更新的脏区是否覆盖整屏(关键帧候选启发式);取不到元数据时保守按整屏处理。</summary>
    private bool CoversFullScreen(in OutduplFrameInfo frameInfo)
    {
        if (frameInfo.AccumulatedFrames == 0)
        {
            return false; // 仅指针位置变化,桌面图像未更新
        }

        EnsureDirtyRectCapacity(frameInfo.TotalMetadataBufferSize);
        var result = _duplication.GetFrameDirtyRects((uint)(_dirtyRects.Length * RawRectSize), _dirtyRects, out var requiredBytes);
        if (result.Failure)
        {
            return true;
        }

        var count = Math.Min((int)(requiredBytes / RawRectSize), _dirtyRects.Length);
        ulong covered = 0;
        for (var index = 0; index < count; index++)
        {
            var rect = _dirtyRects[index];
            var left = Math.Max(rect.Left, 0);
            var top = Math.Max(rect.Top, 0);
            var right = Math.Min(rect.Right, Width);
            var bottom = Math.Min(rect.Bottom, Height);
            if (right > left && bottom > top)
            {
                covered += (ulong)(right - left) * (ulong)(bottom - top);
            }
        }

        return covered >= (ulong)Width * (ulong)Height;
    }

    private void EnsureDirtyRectCapacity(uint metadataBytes)
    {
        var entries = Math.Min((int)((metadataBytes + (uint)RawRectSize - 1) / RawRectSize), MaxDirtyRectEntries);
        if (_dirtyRects.Length < entries)
        {
            _dirtyRects = new RawRect[entries];
        }
    }

    private static (IDXGIAdapter1 Adapter, IDXGIOutput Output) SelectAdapterAndPrimaryOutput(IDXGIFactory1 factory)
    {
        for (uint index = 0; ; index++)
        {
            var result = factory.EnumAdapters1(index, out IDXGIAdapter1? adapter);
            if (result == DxgiResultCode.NotFound)
            {
                break;
            }

            result.CheckError();
            try
            {
                var isSoftware = adapter!.Description1.Flags.HasFlag(AdapterFlags.Software);
                if (!isSoftware && TrySelectPrimaryOutput(adapter, out var output))
                {
                    return (adapter, output!); // TrySelectPrimaryOutput 返回 true 时 output 非空
                }
            }
            catch
            {
                adapter!.Dispose();
                throw;
            }

            adapter!.Dispose();
        }

        throw new DesktopCaptureException("未找到连接了显示输出的硬件显示适配器。", 0);
    }

    /// <summary>选主显示器:桌面坐标原点 (0,0) 所在的已连接输出;没有则回退到第一个已连接输出。</summary>
    private static bool TrySelectPrimaryOutput(IDXGIAdapter1 adapter, out IDXGIOutput? output)
    {
        output = null;
        try
        {
            for (uint index = 0; ; index++)
            {
                var result = adapter.EnumOutputs(index, out IDXGIOutput? candidate);
                if (result == DxgiResultCode.NotFound)
                {
                    break;
                }

                result.CheckError();
                if (!candidate!.Description.AttachedToDesktop)
                {
                    candidate.Dispose();
                    continue;
                }

                var coordinates = candidate.Description.DesktopCoordinates;
                var containsOrigin = coordinates.Left <= 0 && coordinates.Top <= 0 && coordinates.Right > 0 && coordinates.Bottom > 0;
                if (containsOrigin)
                {
                    output?.Dispose();
                    output = candidate;
                    break;
                }

                if (output is null)
                {
                    output = candidate;
                }
                else
                {
                    candidate.Dispose();
                }
            }

            return output is not null;
        }
        catch
        {
            output?.Dispose();
            throw;
        }
    }

    private static ID3D11Device CreateDevice(IDXGIAdapter1 adapter, ILog log)
    {
        var result = D3D11.D3D11CreateDevice(
            adapter,
            DriverType.Unknown,
            DeviceFlags,
            [FeatureLevel.Level_11_0],
            out ID3D11Device? device,
            out ID3D11DeviceContext? immediateContext);
        immediateContext?.Dispose(); // 创建时返回的上下文引用立即归还;会话内统一借用 device.ImmediateContext
        if (result.Failure || device is null)
        {
            device?.Dispose();
            throw new DesktopCaptureException($"创建 D3D11 设备失败:{Describe(result)}", result.Code);
        }

        try
        {
            EnableMultithreadProtection(device, log);
            return device;
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    /// <summary>开启设备的多线程保护:编码器(经 Media Foundation)与采集线程并发使用同一设备时立即上下文才安全。</summary>
    private static void EnableMultithreadProtection(ID3D11Device device, ILog log)
    {
        using var multithread = device.QueryInterfaceOrNull<ID3D11Multithread>();
        if (multithread is null)
        {
            log.Warn("D3D11 设备不提供 ID3D11Multithread,无法开启多线程保护;与编码器共享设备时存在并发风险");
            return;
        }

        multithread.SetMultithreadProtected(true);
    }

    private static uint ToMilliseconds(TimeSpan timeout) => timeout == Timeout.InfiniteTimeSpan
        ? uint.MaxValue
        : (uint)Math.Clamp(Math.Ceiling(timeout.TotalMilliseconds), 0, uint.MaxValue - 1);

    private static string Describe(Result result) => $"{result.ApiCode}(0x{result.Code:X8})";

    private static string Hint(int resultCode) => resultCode switch
    {
        unchecked((int)0x887A0004) => "显示适配器或驱动不支持桌面复制(需 WDDM 1.2+,且不能在远程会话内)",
        unchecked((int)0x80070005) => "无权访问桌面:须在交互式用户会话内运行(服务会话 0 不可用)",
        unchecked((int)0x887A0022) => "桌面复制达到并发上限:每个显示输出同一时刻只允许一个活动的复制接口",
        unchecked((int)0x887A0028) => "会话已断开(如远程桌面会话结束或用户切换)",
        unchecked((int)0x80004002) => "系统缺少 IDXGIOutput5:DuplicateOutput1 需 Windows 10 1703 及以上",
        _ => string.Empty,
    };
}
