using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace Qingniao.Core.Encode;

/// <summary>
/// 一个 H.264 编码器候选(M2-T6)。候选 ≠ 可用:可用性以激活后的 NV12→H264 协商为准(裁定 MFT-R1)。
/// </summary>
/// <param name="name">MFTEnumEx 给出的友好名(MFT friendly name);缺失时为占位文本。</param>
/// <param name="isHardware">是否硬件编码器(经 <c>MFT_ENUM_FLAG_HARDWARE</c> 无过滤枚举得到);<c>false</c> 即内置软编兜底。</param>
/// <param name="clsid">MFT 的 CLSID(MFT_TRANSFORM_CLSID_Attribute);枚举项未给出时为 <see cref="Guid.Empty"/>。</param>
public sealed record EncoderCandidate(string Name, bool IsHardware, Guid Clsid);

/// <summary>绑定失败被否决的候选及原因(进入日志,候选全部失败时随 <see cref="EncoderException"/> 抛出)。</summary>
public sealed record EncoderCandidateFailure(EncoderCandidate Candidate, string Error);

/// <summary>
/// 编码错误:没有可用编码器、候选协商失败、编码器报错或超时;携带原生结果码(HRESULT)便于诊断。
/// 消息只含结果码、候选名与尺寸类信息,不含任何屏幕内容。
/// </summary>
public sealed class EncoderException : Exception
{
    /// <summary>原生结果码(HRESULT),无法取得时为 0。</summary>
    public int ResultCode { get; }

    /// <summary>本次绑定中被否决的候选及原因;与候选无关的错误为空列表。</summary>
    public IReadOnlyList<EncoderCandidateFailure> CandidateFailures { get; }

    /// <summary>创建编码错误。</summary>
    /// <param name="message">诊断信息。</param>
    /// <param name="resultCode">原生结果码。</param>
    /// <param name="innerException">底层异常(如绑定层异常)。</param>
    /// <param name="candidateFailures">被否决的候选明细。</param>
    public EncoderException(
        string message,
        int resultCode = 0,
        Exception? innerException = null,
        IReadOnlyList<EncoderCandidateFailure>? candidateFailures = null)
        : base(message, innerException)
    {
        ResultCode = resultCode;
        CandidateFailures = candidateFailures ?? [];
    }
}

/// <summary>
/// 编码器枚举缝(裁定 R-P5):一枚"尚未激活"的候选句柄,包装 MFTEnumEx 给出的 IMFActivate(独占引用)。
/// 生产代码包装真实枚举,单元测试以假实现给出可编排的候选列表。
/// </summary>
internal interface IEncoderActivation : IDisposable
{
    /// <summary>候选描述。</summary>
    EncoderCandidate Candidate { get; }

    /// <summary>激活 MFT(取得归调用方所有的 <see cref="IMFTransform"/>);失败抛异常,该候选即被否决。</summary>
    IMFTransform Activate();

    /// <summary>关闭已激活的对象(IMFActivate::ShutdownObject);返回原生结果供调用方记录。</summary>
    Result Shutdown();

    // Dispose():释放枚举句柄;幂等
}

/// <summary>
/// 真实的枚举句柄:包装 MFTEnumEx 交出的 IMFActivate(接管其引用,释放时 Release),
/// 在构造时读出友好名与 CLSID 作为候选描述;逐个属性容错(实测部分同步 MFT 的枚举项不带 CLSID 属性)。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class MftActivation : IEncoderActivation
{
    private IMFActivate? _activate;

    private MftActivation(IMFActivate activate, EncoderCandidate candidate)
    {
        _activate = activate;
        Candidate = candidate;
    }

    public EncoderCandidate Candidate { get; }

    /// <summary>接管 <paramref name="nativePointer"/> 处的 IMFActivate 引用(MFTEnumEx 数组的一项)。</summary>
    public static MftActivation FromPointer(IntPtr nativePointer, bool isHardware)
    {
        var activate = new IMFActivate(nativePointer);
        try
        {
            var hasClsid = activate.GetGUID(TransformAttributeKeys.MftTransformClsidAttribute, out var clsid).Success;
            var name = TryReadFriendlyName(activate);
            return new MftActivation(activate, new EncoderCandidate(name, isHardware, hasClsid ? clsid : Guid.Empty));
        }
        catch
        {
            activate.Dispose();
            throw;
        }
    }

    public IMFTransform Activate()
    {
        var activate = _activate ?? throw new ObjectDisposedException(nameof(MftActivation), "枚举句柄已释放。");
        return activate.ActivateObject<IMFTransform>();
    }

    public Result Shutdown() => _activate is { } activate ? activate.ShutdownObject() : Result.Ok;

    public void Dispose() => Interlocked.Exchange(ref _activate, null)?.Dispose();

    private static string TryReadFriendlyName(IMFActivate activate)
    {
        try
        {
            return activate.GetString(TransformAttributeKeys.MftFriendlyNameAttribute);
        }
        catch (SharpGenException)
        {
            return "(未命名编码器)";
        }
    }
}

/// <summary>
/// H.264 编码能力权威(M2-T6,裁定 MFT-R1):<see cref="H264EncoderProbe"/> 列出候选,<see cref="MediaFoundationH264Encoder"/>
/// 按候选顺序激活后协商 NV12→H264,首个成功者胜出。
/// </summary>
/// <remarks>
/// <para><b>枚举方式 = MFTEnumEx 无类型过滤</b>:以 <c>MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER</c> 调 MFTEnumEx、
/// 输入/输出类型指针为 NULL,得到本机全部硬件视频编码器(含 H.265 / VP9 等非 H.264 的),随后逐个激活协商。
/// 按类型过滤的枚举不可信:本机实测 NV12→HEVC 类型过滤 = 0,而无过滤枚举列出了 Intel H265 硬编。
/// SORTANDFILTER 让系统"阻止/首选"策略生效(被策略禁用的 MFT 不出现在候选里)。</para>
/// <para><b>软编兜底</b>:候选列表末尾恒附内置 <c>H264 Encoder MFT</c>(同步 MFT,CLSID_CMSH264EncoderMFT)——
/// 经同步 MFT 枚举按 <b>CLSID</b> 认领(身份匹配,不是类型过滤);本机没有该 MFT 时不附。</para>
/// </remarks>
[SupportedOSPlatform("windows")]
public static class EncoderCapabilities
{
    /// <summary>内置软编 H264 Encoder MFT 的 CLSID(wmcodecdsp.h CLSID_CMSH264EncoderMFT)。</summary>
    public static readonly Guid SoftwareEncoderClsid = new("6ca50344-051a-4ded-9779-a43305165e35");

    /// <summary>MF_LOW_LATENCY(mfapi.h;与 CODECAPI_AVLowLatencyMode 同 GUID):MFT 属性存储上的低延迟开关。</summary>
    internal static readonly Guid MfLowLatency = new("9C27891A-ED7A-40e1-88E8-B22727A024EE");

    /// <summary>MFT_ENUM_FLAG_SYNCMFT = 0x1(mfapi.h):枚举同步(V1)MFT。</summary>
    internal const uint EnumFlagSyncMft = 0x0001;

    /// <summary>MFT_ENUM_FLAG_HARDWARE = 0x4(mfapi.h):枚举硬件异步(V2)MFT。</summary>
    internal const uint EnumFlagHardware = 0x0004;

    /// <summary>MFT_ENUM_FLAG_SORTANDFILTER = 0x40(mfapi.h):应用系统的本地/勿用/首选排序与过滤。</summary>
    internal const uint EnumFlagSortAndFilter = 0x0040;

    /// <summary>
    /// 探测本机 H.264 编码候选:无过滤硬件枚举得到的硬件候选在前,内置软编兜底在后。
    /// 只枚举不激活——候选是否真能编 NV12→H264 由编码器激活后协商决定。
    /// </summary>
    /// <returns>候选列表(可为空)。</returns>
    /// <exception cref="EncoderException">MFTEnumEx 失败。</exception>
    public static IReadOnlyList<EncoderCandidate> H264EncoderProbe()
    {
        var activations = EnumerateCandidates();
        try
        {
            return activations.Select(activation => activation.Candidate).ToArray();
        }
        finally
        {
            foreach (var activation in activations)
            {
                activation.Dispose();
            }
        }
    }

    /// <summary>真实枚举缝:硬件候选(无过滤枚举,按枚举序)在前,内置软编兜底在后。调用方负责释放返回的句柄。</summary>
    internal static IReadOnlyList<IEncoderActivation> EnumerateCandidates()
    {
        var candidates = new List<IEncoderActivation>(EnumerateHardwareEncoders());
        if (FindSoftwareFallback() is { } software)
        {
            candidates.Add(software);
        }

        return candidates;
    }

    /// <summary>候选的可读描述:名称 [硬编/软编] CLSID(用于日志与异常明细)。</summary>
    internal static string Describe(EncoderCandidate candidate) =>
        $"{candidate.Name} [{(candidate.IsHardware ? "硬编" : "软编")}] {candidate.Clsid}";

    /// <summary>候选排序:硬件在前、软编在后,组内保持输入顺序(稳定排序)。</summary>
    internal static IReadOnlyList<IEncoderActivation> OrderHardwareFirst(IEnumerable<IEncoderActivation> activations) =>
        activations.OrderBy(activation => activation.Candidate.IsHardware ? 0 : 1).ToArray();

    /// <summary>MFT-R1:无类型过滤的硬件编码器枚举(本机全部硬件视频编码器,含非 H.264 的)。</summary>
    private static IReadOnlyList<IEncoderActivation> EnumerateHardwareEncoders() =>
        Enumerate(EnumFlagHardware | EnumFlagSortAndFilter, isHardware: true, clsidFilter: null);

    /// <summary>内置软编 H264 Encoder MFT:在同步 MFT 枚举里按 CLSID 认领;本机没有返回 null。</summary>
    internal static IEncoderActivation? FindSoftwareFallback() =>
        Enumerate(EnumFlagSyncMft | EnumFlagSortAndFilter, isHardware: false, SoftwareEncoderClsid).FirstOrDefault();

    /// <summary>MFTEnumEx(类型指针为 NULL)+ 逐项包装;数组内存由本方法释放,各项引用归返回的句柄所有。</summary>
    private static IReadOnlyList<IEncoderActivation> Enumerate(uint flags, bool isHardware, Guid? clsidFilter)
    {
        MediaFoundationPlatform.EnsureStarted();
        IntPtr arrayPointer;
        uint count;
        try
        {
            MediaFactory.MFTEnumEx(
                TransformCategoryGuids.VideoEncoder,
                flags,
                inputType: null,
                outputType: null,
                out arrayPointer,
                out count);
        }
        catch (SharpGenException ex)
        {
            throw new EncoderException($"MFTEnumEx 枚举编码器失败:{CodecApi.Describe(ex.ResultCode.Code)}", ex.ResultCode.Code, ex);
        }

        var result = new List<IEncoderActivation>((int)Math.Min(count, 64));
        try
        {
            for (var index = 0; index < count; index++)
            {
                var nativePointer = Marshal.ReadIntPtr(arrayPointer, (int)(index * (uint)IntPtr.Size));
                if (nativePointer == IntPtr.Zero)
                {
                    continue;
                }

                var activation = MftActivation.FromPointer(nativePointer, isHardware);
                if (clsidFilter is { } filter && activation.Candidate.Clsid != filter)
                {
                    activation.Dispose();
                    continue;
                }

                result.Add(activation);
            }
        }
        catch
        {
            foreach (var activation in result)
            {
                activation.Dispose();
            }

            throw;
        }
        finally
        {
            Marshal.FreeCoTaskMem(arrayPointer); // MFTEnumEx 用 CoTaskMemAlloc 分配数组,须由调用方释放
        }

        return result;
    }
}

/// <summary>
/// Media Foundation 平台启动(MF 要求先 MFStartup 再调用其 API)。<b>每进程启动一次、常驻</b>:不调用 MFShutdown——
/// 进程存活期间会反复建立编码会话(查看端进程的解码器同样使用 Media Foundation),逐次关闭平台只会反复拆装 MF 的
/// 工作队列与调度器,没有收益,还会让任何跨越关闭窗口存活的 MF 对象(尚未释放的会话、别处持有的枚举句柄)
/// 暴露在已关闭的平台上。线程安全;重复调用为空操作。其它 MF 使用方同样只需保证启动,不必关闭。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class MediaFoundationPlatform
{
    private static readonly object Gate = new();

    private static bool _started;

    /// <summary>确保平台已启动(首次调用执行 MFStartup;失败抛 <see cref="EncoderException"/> 且不置位,下次重试)。</summary>
    public static void EnsureStarted()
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
            catch (SharpGenException ex)
            {
                throw new EncoderException($"Media Foundation 平台启动失败(MFStartup):{CodecApi.Describe(ex.ResultCode.Code)}", ex.ResultCode.Code, ex);
            }

            _started = true;
        }
    }
}
