using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace Qingniao.ViewerCore.Decode;

/// <summary>
/// 解码画面的几何(M2-T9):纹理的帧尺寸(宏块对齐的 coded 尺寸)与画面尺寸(显示光圈,裁掉补边)。
/// 画面落在纹理左上角:H.264 的帧裁剪(frame_crop_left/top_offset)对整帧恒为 0,只裁右 / 下边。
/// </summary>
/// <param name="FrameWidth">纹理帧宽度(像素)。</param>
/// <param name="FrameHeight">纹理帧高度(像素,可比画面高)。</param>
/// <param name="Width">画面宽度(像素)。</param>
/// <param name="Height">画面高度(像素)。</param>
internal readonly record struct PictureGeometry(int FrameWidth, int FrameHeight, int Width, int Height);

/// <summary>
/// 解码器输出的形态(M2-T9):<b>以 MFT 自己声明的输出流信息为准</b>(<c>OutputStreamInfoFlags</c>),不以"是否送出了设备管理器"为准。
/// </summary>
internal enum DecoderOutputPath
{
    /// <summary>MFT 自备输出样本:<c>OutputStreamProvidesSamples</c>;样本是解码器表面上的 DXGI 纹理(硬解路径,零拷贝)。</summary>
    DecoderSurfaces,

    /// <summary>输出样本由调用方提供,内容是系统内存 NV12;由解码器类上传为独立纹理(软件路径)。</summary>
    UploadedTexture,
}

/// <summary>
/// 解码侧的 Media Foundation 原语(M2-T9,解码唯一的互操作落点;与 T3 的 NoisePrimitives / T6 的 CodecApiInterop 同一思路):
/// 常量取自 Windows SDK 10.0.26100 头文件,逐个注明出处;绑定层(Vortice.MediaFoundation 3.9.0)的原始调用集中在这里,
/// <see cref="MediaFoundationH264Decoder"/> 只做编排。没有任何 DllImport:Step 0 核查 MFTEnumEx / IMFActivate / IMFTransform /
/// IMFDXGIDeviceManager / IMFDXGIBuffer 全部有绑定(无 R-M2-4 手写项)。
/// <para><b>实测(2026-12-20 尖刺)</b>:内置 <c>Microsoft H264 Video Decoder MFT</c> 是同步 MFT,输出样本由调用方提供
/// (<c>OutputStreamInfoFlags</c> 无 ProvidesSamples;绑了 D3D 设备管理器后改为自备样本的 DXGI 表面缓冲),首帧后报
/// <c>MF_E_TRANSFORM_STREAM_CHANGE</c> 须重新协商输出类型,之后一进一出。</para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class H264DecodePrimitives
{
    /// <summary>内置 Microsoft H264 Video Decoder MFT 的 CLSID(wmcodecdsp.h:DECLSPEC_UUID("62CE7E72-4C71-4d20-B15D-452831A87D9D"))。
    /// 该 CLSID 未作 COM 类注册(CoCreateInstance 报 REGDB_E_CLASSNOTREG,T6 尖刺),须经 MFTEnumEx 激活。</summary>
    public static readonly Guid InBoxDecoderClsid = new("62ce7e72-4c71-4d20-b15d-452831a87d9d");

    /// <summary>MF_LOW_LATENCY(mfapi.h;与 CODECAPI_AVLowLatencyMode 同 GUID):MFT 属性存储上的低延迟开关,解码器同样接受。</summary>
    public static readonly Guid MfLowLatency = new("9C27891A-ED7A-40e1-88E8-B22727A024EE");

    /// <summary>MFT_ENUM_FLAG_SORTANDFILTER = 0x40(mfapi.h):让系统的本地 / 勿用 / 首选排序与过滤生效(被策略禁用的 MFT 不出现)。</summary>
    public const uint EnumFlagSortAndFilter = 0x40;

    /// <summary>MF_E_BUFFERTOOSMALL(mferror.h):自备输出缓冲不够大。</summary>
    public const int MfEBufferTooSmall = unchecked((int)0xC00D36B1);

    /// <summary>MF_E_NO_MORE_TYPES(mferror.h):可用类型已枚举完。</summary>
    public const int MfENoMoreTypes = unchecked((int)0xC00D36B9);

    /// <summary>MF_E_TRANSFORM_STREAM_CHANGE(mferror.h):须重新协商输出类型(解码器首帧后定型输出类型)。</summary>
    public const int MfETransformStreamChange = unchecked((int)0xC00D6D61);

    /// <summary>MF_E_TRANSFORM_NEED_MORE_INPUT(mferror.h):暂无输出。</summary>
    public const int MfETransformNeedMoreInput = unchecked((int)0xC00D6D72);

    /// <summary>FACILITY_MF = 0x00D:Media Foundation 自己的结果码(MF_E_*)。</summary>
    private const int MediaFoundationFacilityMask = unchecked((int)0xFFFF_0000);

    private const int MediaFoundationFacility = unchecked((int)0xC00D_0000);

    private const int MinimumOutputBuffer = 256 * 1024;

    private static readonly object Gate = new();

    private static bool _started;

    /// <summary>
    /// 确保 Media Foundation 平台已启动(MF 要求先 MFStartup)。每进程启动一次、常驻,不调用 MFShutdown——与 T6 同一纪律:
    /// 进程存活期间会反复建会话,逐次关闭平台没有收益,还会让跨关闭窗口存活的 MF 对象暴露在已关闭的平台上。
    /// 本程序集不引用 Core 的同名内部助手(编码器 / 解码器各有自己的进程生命周期),MFStartup 自身引用计数,两边各启动一次是安全的。
    /// </summary>
    public static void EnsurePlatformStarted()
    {
        if (Volatile.Read(ref _started))
        {
            return;
        }

        lock (Gate)
        {
            if (_started)
            {
                return;
            }

            try
            {
                MediaFactory.MFStartup();
            }
            catch (SharpGenException exception)
            {
                throw new DecoderException($"Media Foundation 平台启动失败(MFStartup):{Describe(exception.ResultCode.Code)}", exception.ResultCode.Code, exception);
            }

            _started = true;
        }
    }

    /// <summary>
    /// 找到内置解码器的枚举句柄(独占引用,调用方负责释放);本机没有返回 null。
    /// 枚举方式:<b>无类型过滤</b>的解码器枚举(SORTANDFILTER)+ <b>按 CLSID 认领</b>——与 T6 认领内置软编同一思路(裁定 MFT-R1 的精神:
    /// 类型过滤枚举不可信,身份以 CLSID 为准);解码器是否真能解 H.264 → NV12 由随后的实际类型协商决定(fail-closed)。
    /// 尖刺实测:本机无过滤枚举列出 16 个解码器(含不带 CLSID 的商店扩展),内置解码器在列;类型过滤 H264 → NV12 恰好只给出它一个。
    /// </summary>
    public static IMFActivate? FindInBoxDecoder()
    {
        EnsurePlatformStarted();
        IntPtr arrayPointer;
        uint count;
        try
        {
            MediaFactory.MFTEnumEx(
                TransformCategoryGuids.VideoDecoder,
                EnumFlagSortAndFilter,
                inputType: null,
                outputType: null,
                out arrayPointer,
                out count);
        }
        catch (SharpGenException exception)
        {
            throw new DecoderException($"MFTEnumEx 枚举解码器失败:{Describe(exception.ResultCode.Code)}", exception.ResultCode.Code, exception);
        }

        try
        {
            for (var index = 0; index < count; index++)
            {
                var nativePointer = Marshal.ReadIntPtr(arrayPointer, (int)(index * (uint)IntPtr.Size));
                if (nativePointer == IntPtr.Zero)
                {
                    continue;
                }

                var activate = new IMFActivate(nativePointer);
                try
                {
                    if (activate.GetGUID(TransformAttributeKeys.MftTransformClsidAttribute, out var clsid).Success && clsid == InBoxDecoderClsid)
                    {
                        return activate; // 归调用方
                    }
                }
                catch
                {
                    activate.Dispose();
                    throw;
                }

                activate.Dispose();
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(arrayPointer); // MFTEnumEx 用 CoTaskMemAlloc 分配数组,须由调用方释放
        }

        return null;
    }

    /// <summary>是否为 Media Foundation 自己的结果码(FACILITY_MF 下的 MF_E_*)。</summary>
    public static bool IsMediaFoundationError(int resultCode) =>
        (resultCode & MediaFoundationFacilityMask) == MediaFoundationFacility;

    /// <summary>HRESULT 的可读文本:0x 十六进制,外加绑定层登记的结果码名(如 MF_E_TRANSFORM_NEED_MORE_INPUT)。</summary>
    public static string Describe(int resultCode)
    {
        var apiCode = new Result(resultCode).ApiCode;
        return apiCode.Length > 0 ? $"0x{resultCode:X8}({apiCode})" : $"0x{resultCode:X8}";
    }

    /// <summary>
    /// 由输出流标志判定输出形态(审查修复波 I-1):只看 MFT 是否声明自备样本。送出了设备管理器而 MFT 没有接受时,输出流信息
    /// 仍是"调用方提供样本"——此时必须走系统内存路径,不能去 QI 表面缓冲(那会以不相干的 E_NOINTERFACE 死在首帧),
    /// 诊断也不能宣称硬解。实测两种形态的标志:<c>WholeSamples | SingleSamplePerBuffer | FixedSampleSize</c>(软解)与
    /// 再加 <c>ProvidesSamples</c>(硬解)。
    /// </summary>
    public static DecoderOutputPath ResolveOutputPath(OutputStreamInfoFlags outputFlags) =>
        outputFlags.HasFlag(OutputStreamInfoFlags.OutputStreamProvidesSamples) ? DecoderOutputPath.DecoderSurfaces : DecoderOutputPath.UploadedTexture;

    /// <summary>H.264 输入媒体类型(Annex B;不带帧尺寸——解码器从码流的 SPS 得到尺寸)。调用方负责释放。</summary>
    public static IMFMediaType CreateH264InputType()
    {
        var type = MediaFactory.MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
        type.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264).CheckError();
        return type;
    }

    /// <summary>
    /// 读输出媒体类型的画面几何:帧尺寸取 <c>MF_MT_FRAME_SIZE</c>(coded 尺寸,宏块对齐,如 640x360 的码流为 640x368);
    /// 画面尺寸取 <c>MF_MT_MINIMUM_DISPLAY_APERTURE</c>(MFVideoArea{offset(8 字节), size(8 字节)},mfapi.h;实测硬解与软解
    /// 路径都带 = 640x360,偏移 0),没有、长度不符或越界时退为整帧。
    /// </summary>
    public static PictureGeometry ReadPictureGeometry(IMFMediaType type)
    {
        var hasFrameSize = type.GetUInt64(MediaTypeAttributeKeys.FrameSize, out var packed).Success;
        var frameWidth = hasFrameSize ? (int)(packed >> 32) : 0;
        var frameHeight = hasFrameSize ? (int)(packed & 0xFFFF_FFFF) : 0;

        var width = frameWidth;
        var height = frameHeight;
        if (type.GetBlobSize(MediaTypeAttributeKeys.MinimumDisplayAperture, out var areaLength).Success && areaLength == 16)
        {
            var area = type.GetBlob(MediaTypeAttributeKeys.MinimumDisplayAperture);
            width = Math.Clamp((int)BinaryPrimitives.ReadUInt32LittleEndian(area.AsSpan(8)), 0, Math.Max(0, frameWidth));
            height = Math.Clamp((int)BinaryPrimitives.ReadUInt32LittleEndian(area.AsSpan(12)), 0, Math.Max(0, frameHeight));
        }

        return new PictureGeometry(frameWidth, frameHeight, width, height);
    }

    /// <summary>读输出媒体类型的默认行距(<c>MF_MT_DEFAULT_STRIDE</c>,字节);没有时按帧宽度(NV12 的最小行距)。</summary>
    public static int ReadDefaultStride(IMFMediaType type) =>
        type.GetUInt32(MediaTypeAttributeKeys.DefaultStride, out var stride).Success ? unchecked((int)stride) : 0;

    /// <summary>把一帧码流拷进系统内存缓冲,包成输入样本(带内时间为单调递增的序列,供输出按样本时间找回采集时间戳)。调用方负责释放样本。</summary>
    /// <param name="data">一帧的 Annex B 字节。</param>
    /// <param name="sampleTime">带内样本时间。</param>
    /// <param name="sampleDuration">带内样本时长。</param>
    public static IMFSample CreateInputSample(byte[] data, long sampleTime, long sampleDuration)
    {
        var buffer = MediaFactory.MFCreateMemoryBuffer(data.Length);
        try
        {
            buffer.Lock(out var pointer, out var maximumLength, out _);
            try
            {
                if (maximumLength < data.Length)
                {
                    throw new DecoderException($"输入缓冲偏小:{maximumLength} < {data.Length}。");
                }

                Marshal.Copy(data, 0, pointer, data.Length); // 码流 → 系统内存缓冲
            }
            finally
            {
                buffer.Unlock();
            }

            buffer.CurrentLength = data.Length;
            var sample = MediaFactory.MFCreateSample();
            sample.AddBuffer(buffer);
            sample.SampleTime = sampleTime;
            sample.SampleDuration = sampleDuration;
            return sample;
        }
        finally
        {
            buffer.Dispose(); // 样本自己持有一份缓冲引用,本地的这份随即归还
        }
    }

    /// <summary>为自备样本的解码器建输出样本(带 <paramref name="capacity"/> 字节的缓冲);调用方负责释放。</summary>
    public static IMFSample CreateOutputSample(int capacity)
    {
        var buffer = MediaFactory.MFCreateMemoryBuffer(Math.Clamp(capacity, 1, 1 << 30));
        try
        {
            var sample = MediaFactory.MFCreateSample();
            sample.AddBuffer(buffer);
            return sample;
        }
        finally
        {
            buffer.Dispose();
        }
    }

    /// <summary>释放 ProcessOutput 附带的事件集合:逐元素释放后释放集合本身。</summary>
    public static void ReleaseEventCollection(IMFCollection? events)
    {
        if (events is null)
        {
            return;
        }

        try
        {
            var count = events.ElementCount;
            for (var index = 0; index < count; index++)
            {
                events.GetElement(index)?.Dispose();
            }
        }
        finally
        {
            events.Dispose();
        }
    }

    /// <summary>异常的可读描述:绑定层异常带结果码,其它带类型名(只含首行)。</summary>
    public static string DescribeFailure(Exception exception) => exception switch
    {
        DecoderException decoder => decoder.Message,
        SharpGenException sharpGen => $"绑定层调用失败:{Describe(sharpGen.ResultCode.Code)} {FirstLine(sharpGen.Message)}",
        _ => $"{exception.GetType().Name}:{exception.Message}",
    };

    private static string FirstLine(string message)
    {
        var lineBreak = message.IndexOf('\n');
        return lineBreak < 0 ? message : message[..lineBreak];
    }
}
