using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SharpGen.Runtime;
using Vortice.DXGI;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace Qingniao.Core.Encode;

/// <summary>
/// 编码器媒体类型构造与常量(M2-T6):NV12 输入类型(采集管线的色彩契约:BT.709 有限范围)与 H.264 输出类型。
/// 属性值取自 mfobjects.h / mfapi.h / codecapi.h(Windows SDK 10.0.26100 核对)。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class H264MediaTypes
{
    /// <summary>MFT_SET_TYPE_TEST_ONLY = 0x1(mftransform.h):只测试类型是否被接受,不真正设置。</summary>
    public const int SetTypeTestOnly = 0x1;

    /// <summary>MFVideoInterlace_Progressive = 2:逐行。</summary>
    private const uint InterlaceProgressive = (uint)VideoInterlaceMode.Progressive;

    /// <summary>MFNominalRange_16_235 = 2:有限范围(采集转换器的输出契约)。</summary>
    private const uint NominalRange16To235 = (uint)NominalRange.Range16_235;

    /// <summary>MFVideoTransferMatrix_BT709 = 1。</summary>
    private const uint TransferMatrixBt709 = (uint)VideoTransferMatrix.Bt709;

    /// <summary>MFVideoPrimaries_BT709 = 2。</summary>
    private const uint PrimariesBt709 = (uint)VideoPrimaries.Bt709;

    /// <summary>MFVideoTransFunc_709 = 5。</summary>
    private const uint TransferFunction709 = (uint)VideoTransferFunction.Func709;

    /// <summary>MFVideoChromaSubsampling_MPEG2 = 水平同位 | 垂直对齐 = 5(4:2:0 的标准色度位置,NV12 同此)。</summary>
    private const uint ChromaSitingMpeg2 = (uint)VideoChromaSubsampling.Mpeg2;

    /// <summary>编码输出类型。调用方负责释放。</summary>
    public static IMFMediaType CreateOutputType(EncodeConfig config, uint profile, uint maxKeyframeSpacing)
    {
        var type = MediaFactory.MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
        type.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264).CheckError();
        type.Set(MediaTypeAttributeKeys.InterlaceMode, InterlaceProgressive).CheckError();
        type.Set(MediaTypeAttributeKeys.FrameSize, Pack(config.CodedWidth, config.CodedHeight)).CheckError();
        type.Set(MediaTypeAttributeKeys.FrameRate, Pack(config.Fps, 1)).CheckError();
        type.Set(MediaTypeAttributeKeys.PixelAspectRatio, Pack(1, 1)).CheckError();
        type.Set(MediaTypeAttributeKeys.Mpeg2Profile, profile).CheckError();
        type.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)config.BitrateBps).CheckError();
        if (maxKeyframeSpacing > 0)
        {
            type.Set(MediaTypeAttributeKeys.MaxKeyframeSpacing, maxKeyframeSpacing).CheckError();
        }

        return type;
    }

    /// <summary>
    /// 编码输入类型:NV12、逐行。带色彩元数据时声明 BT.709 / 有限范围(码流 VUI 照此标注;呈现端须用互逆假设还原)。
    /// 调用方负责释放。
    /// </summary>
    public static IMFMediaType CreateInputType(EncodeConfig config, bool withColorMetadata)
    {
        var type = MediaFactory.MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
        type.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12).CheckError();
        type.Set(MediaTypeAttributeKeys.InterlaceMode, InterlaceProgressive).CheckError();
        type.Set(MediaTypeAttributeKeys.FrameSize, Pack(config.CodedWidth, config.CodedHeight)).CheckError();
        type.Set(MediaTypeAttributeKeys.FrameRate, Pack(config.Fps, 1)).CheckError();
        type.Set(MediaTypeAttributeKeys.PixelAspectRatio, Pack(1, 1)).CheckError();
        if (withColorMetadata)
        {
            type.Set(MediaTypeAttributeKeys.VideoNominalRange, NominalRange16To235).CheckError();
            type.Set(MediaTypeAttributeKeys.YuvMatrix, TransferMatrixBt709).CheckError();
            type.Set(MediaTypeAttributeKeys.VideoPrimaries, PrimariesBt709).CheckError();
            type.Set(MediaTypeAttributeKeys.TransferFunction, TransferFunction709).CheckError();
            type.Set(MediaTypeAttributeKeys.VideoChromaSiting, ChromaSitingMpeg2).CheckError();
        }

        return type;
    }

    /// <summary>从媒体类型读出帧尺寸(MF_MT_FRAME_SIZE:高 32 位为宽、低 32 位为高)。</summary>
    public static bool TryReadFrameSize(IMFMediaType type, out int width, out int height)
    {
        if (type.GetUInt64(MediaTypeAttributeKeys.FrameSize, out var packed).Success)
        {
            width = (int)(packed >> 32);
            height = (int)(packed & 0xFFFF_FFFF);
            return width > 0 && height > 0;
        }

        width = 0;
        height = 0;
        return false;
    }

    /// <summary>MFPack2UINT32AsUINT64:高 32 位在前。</summary>
    private static ulong Pack(int high, int low) => ((ulong)(uint)high << 32) | (uint)low;
}

/// <summary>
/// GPU NV12 纹理 → 系统内存的回读(M2-T6 软编输入路径):内置软编 MFT 不支持 D3D 设备管理器,只能消费 CPU 可访问的缓冲,
/// 故经一张同尺寸的 Staging 中转纹理拷贝后 Map 读出。会话内按(设备,纹理尺寸)复用一张中转纹理。
/// </summary>
/// <remarks>
/// <para><b>所有权</b>:借用 <paramref name="device"/>(不释放,仅用其立即上下文);<see cref="Dispose"/> 释放中转纹理,幂等。</para>
/// <para><b>布局</b>:D3D11 的平面格式行距相同,Y 平面在前,UV 平面紧随其后(偏移 = 行距 × 高度);
/// 输出为紧凑的 NV12(Y 平面后接 UV 平面,行距 = 宽度),与 Media Foundation 系统内存 NV12 缓冲布局一致。</para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class Nv12GpuReadback : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11Texture2D _staging;
    private bool _disposed;

    /// <summary>为指定设备与纹理尺寸创建回读器(立即创建中转纹理)。</summary>
    public Nv12GpuReadback(ID3D11Device device, int codedWidth, int codedHeight)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(codedWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(codedHeight);
        _device = device;
        CodedWidth = codedWidth;
        CodedHeight = codedHeight;
        Length = checked(codedWidth * codedHeight * 3 / 2);
        _staging = device.CreateTexture2D(new Texture2DDescription(
            Format.NV12,
            (uint)codedWidth,
            (uint)codedHeight,
            1,
            1,
            BindFlags.None,
            ResourceUsage.Staging,
            CpuAccessFlags.Read,
            1,
            0,
            ResourceOptionFlags.None));
    }

    /// <summary>回读器对应的纹理宽度。</summary>
    public int CodedWidth { get; }

    /// <summary>回读器对应的纹理高度。</summary>
    public int CodedHeight { get; }

    /// <summary>紧凑 NV12 的字节数(Y + UV)。</summary>
    public int Length { get; }

    /// <summary>
    /// 把 <paramref name="texture"/>(须与构造时的尺寸、设备一致)的内容拷入 <paramref name="destination"/> 的前
    /// <see cref="Length"/> 字节。Map 会阻塞到 GPU 拷贝完成。
    /// </summary>
    public void CopyTo(ID3D11Texture2D texture, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(texture);
        var description = texture.Description;
        if (description.Width != (uint)CodedWidth || description.Height != (uint)CodedHeight)
        {
            throw new ArgumentException($"纹理为 {description.Width}x{description.Height},回读器为 {CodedWidth}x{CodedHeight}。", nameof(texture));
        }

        if (destination.Length < Length)
        {
            throw new ArgumentException($"目标缓冲 {destination.Length} 字节,小于 NV12 所需的 {Length} 字节。", nameof(destination));
        }

        var context = _device.ImmediateContext; // 设备包装器缓存的借用引用,不释放
        context.CopyResource(_staging, texture);
        var mapped = context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            fixed (byte* target = destination)
            {
                var source = (byte*)mapped.DataPointer;
                var pitch = (nint)mapped.RowPitch;
                CopyPlane(source, pitch, target, CodedWidth, CodedHeight);
                CopyPlane(source + (pitch * CodedHeight), pitch, target + (CodedWidth * CodedHeight), CodedWidth, CodedHeight / 2);
            }
        }
        finally
        {
            context.Unmap(_staging, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _staging.Dispose();
    }

    private static void CopyPlane(byte* source, nint pitch, byte* target, int width, int rows)
    {
        for (var row = 0; row < rows; row++)
        {
            Buffer.MemoryCopy(source + (pitch * row), target + (row * width), width, width);
        }
    }
}

/// <summary>
/// 编码器的样本与缓冲封送(M2-T6):输入样本(DXGI 表面缓冲或回读后的系统内存缓冲)、输出样本与事件集合的构造与读取。
/// 每个方法返回的包装器都是独占引用,由调用方释放。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class EncoderSamples
{
    /// <summary>硬编:零拷贝——纹理包成 DXGI 表面缓冲(Media Foundation 对纹理有原生引用,样本释放后才归还)。调用方负责释放样本。</summary>
    public static IMFSample CreateSurfaceSample(ID3D11Texture2D texture, long inputTime, long duration)
    {
        using var buffer = MediaFactory.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, texture, 0, false);
        var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer); // 样本自己持有一份缓冲引用,本地的这份随即归还
        sample.SampleTime = inputTime;
        sample.SampleDuration = duration;
        return sample;
    }

    /// <summary>软编:GPU 回读 → 系统内存 NV12 缓冲。调用方负责释放样本。</summary>
    public static unsafe IMFSample CreateMemorySample(Nv12GpuReadback readback, ID3D11Texture2D texture, long inputTime, long duration)
    {
        using var buffer = MediaFactory.MFCreateMemoryBuffer(readback.Length);
        buffer.Lock(out var pointer, out var maximumLength, out _);
        try
        {
            if (maximumLength < readback.Length)
            {
                throw new EncoderException($"输入缓冲偏小:{maximumLength} < {readback.Length}。");
            }

            readback.CopyTo(texture, new Span<byte>(pointer.ToPointer(), readback.Length));
        }
        finally
        {
            buffer.Unlock();
        }

        buffer.CurrentLength = readback.Length;
        var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        sample.SampleTime = inputTime;
        sample.SampleDuration = duration;
        return sample;
    }

    /// <summary>为不自备样本的 MFT 建输出样本(带 <paramref name="capacity"/> 字节的缓冲);调用方负责释放。</summary>
    public static IMFSample CreateOutputSample(int capacity)
    {
        using var buffer = MediaFactory.MFCreateMemoryBuffer(Math.Clamp(capacity, 1, 1 << 30));
        var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        return sample;
    }

    /// <summary>读出样本里的全部字节(多个缓冲先合并)。</summary>
    public static byte[] ReadSampleBytes(IMFSample sample)
    {
        using var buffer = sample.ConvertToContiguousBuffer();
        buffer.Lock(out var pointer, out var maximumLength, out var currentLength);
        try
        {
            var data = new byte[currentLength];
            Marshal.Copy(pointer, data, 0, currentLength);
            return data;
        }
        finally
        {
            buffer.Unlock();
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
}
