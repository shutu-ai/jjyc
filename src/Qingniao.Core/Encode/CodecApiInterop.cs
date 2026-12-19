using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SharpGen.Runtime;

namespace Qingniao.Core.Encode;

/// <summary>
/// <see cref="CodecApi"/> 里的属性 GUID 与取值:逐字取自 Windows SDK 10.0.26100 的 codecapi.h(DEFINE_CODECAPI_GUID)。
/// 每个常量注明 SDK 含义;取值一律经 <see cref="CodecApi"/> 写入并回读校验。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class CodecApiProperties
{
    /// <summary>CODECAPI_AVLowLatencyMode(VT_BOOL):低延迟模式——驱动据此关闭 B 帧与前瞻缓冲。</summary>
    public static readonly Guid AVLowLatencyMode = new("9C27891A-ED7A-40e1-88E8-B22727A024EE");

    /// <summary>CODECAPI_AVEncCommonRateControlMode(VT_UI4):码率控制模式,取值见 eAVEncCommonRateControlMode。</summary>
    public static readonly Guid AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");

    /// <summary>CODECAPI_AVEncCommonMeanBitRate(VT_UI4):平均码率,单位 bit/s。</summary>
    public static readonly Guid AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");

    /// <summary>CODECAPI_AVEncVideoForceKeyFrame(VT_UI4):置 1 则下一帧编为关键帧(按需强制关键帧,动态属性)。</summary>
    public static readonly Guid AVEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");

    /// <summary>CODECAPI_AVEncMPVGOPSize(VT_UI4):两个 GOP 头之间的最大图像数。</summary>
    public static readonly Guid AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");

    /// <summary>CODECAPI_AVEncMPVDefaultBPictureCount(VT_UI4):P 帧之间连续 B 帧的默认个数,置 0 即无 B 帧。</summary>
    public static readonly Guid AVEncMPVDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
}

/// <summary>
/// Win32 VARIANT(24 字节:vt + 3 个保留字 + 8 字节联合体 + 8 字节扩展),按值传给 ICodecAPI::SetValue。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeVariant
{
    public const ushort VtEmpty = 0;
    public const ushort VtBool = 11;
    public const ushort VtI4 = 3;
    public const ushort VtUi4 = 19;
    public const ushort VtUi8 = 21;

    public ushort Type;

    private readonly ushort _reserved1;

    private readonly ushort _reserved2;

    private readonly ushort _reserved3;

    public ulong Value1;

    public ulong Value2;

    public static NativeVariant OfBool(bool value) => new() { Type = VtBool, Value1 = value ? 0xFFFFul : 0ul };

    public static NativeVariant OfInt32(int value) => new() { Type = VtI4, Value1 = unchecked((uint)value) };

    public static NativeVariant OfUInt32(uint value) => new() { Type = VtUi4, Value1 = value };

    public static NativeVariant OfUInt64(ulong value) => new() { Type = VtUi8, Value1 = value };

    /// <summary>按属性当前值的 VARIANT 类型选择匹配的写入类型(未知类型按 VT_UI4)。</summary>
    public static NativeVariant OfNumber(ushort type, ulong value) => type switch
    {
        VtBool => OfBool(value != 0),
        VtI4 => OfInt32(unchecked((int)value)),
        VtUi8 => OfUInt64(value),
        _ => OfUInt32(unchecked((uint)value)),
    };

    /// <summary>取数值:VT_BOOL 规范为 0/1,VT_UI4 / VT_I4 / VT_UI8 取数值;其它类型返回 false。</summary>
    public readonly bool TryToNumber(out long number)
    {
        switch (Type)
        {
            case VtBool:
                number = Value1 != 0 ? 1 : 0;
                return true;
            case VtUi4:
                number = (uint)Value1;
                return true;
            case VtI4:
                number = unchecked((int)(uint)Value1);
                return true;
            case VtUi8:
                number = unchecked((long)Value1);
                return true;
            default:
                number = 0;
                return false;
        }
    }
}

/// <summary>
/// ICodecAPI 的手写 COM 互操作(裁定 R-M2-3:Vortice.MediaFoundation 3.9.0 未绑定 ICodecAPI)。
/// 直接按 vtable 槽位调用,槽位与 icodecapi.h 的 ICodecAPIVtbl 一一对应(Windows SDK 10.0.26100 核对):
/// IUnknown 占 0–2,其后 IsSupported=3、IsModifiable=4、GetParameterRange=5、GetParameterValues=6、GetDefaultValue=7、
/// GetValue=8、SetValue=9(本类只用到 IsSupported / GetValue / SetValue)。
/// </summary>
/// <remarks>
/// <para><b>设置必须回读</b>:实测把 VT_UI4 写给 VT_BOOL 属性时 Intel 硬编返回 S_OK 但取值不变(内置软编则返回 E_INVALIDARG)。
/// 因此 <see cref="SetNumber"/> 先按属性当前值的 VARIANT 类型写入,失败或回读不符再换类型重试,始终不符即抛——不静默。</para>
/// <para><b>所有权</b>:<see cref="QueryInterface"/> 取得独占引用,<see cref="Dispose"/> 时 Release;释放后再调用抛
/// <see cref="ObjectDisposedException"/>(绑定层不经终结器释放,漏释放即泄漏)。</para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class CodecApi : IDisposable
{
    /// <summary>IID_ICodecAPI(icodecapi.h)。</summary>
    public static readonly Guid InterfaceId = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");

    private const int IsSupportedSlot = 3;
    private const int GetValueSlot = 8;
    private const int SetValueSlot = 9;

    private IntPtr _native;

    private CodecApi(IntPtr native) => _native = native;

    /// <summary>在编码器 MFT 上查询 ICodecAPI;MFT 不提供时抛 <see cref="EncoderException"/>(无法应用低延迟配置)。</summary>
    public static CodecApi QueryInterface(ComObject transform)
    {
        var result = transform.QueryInterface(InterfaceId, out var pointer);
        if (result.Failure || pointer == IntPtr.Zero)
        {
            throw new EncoderException($"编码器不提供 ICodecAPI,无法应用低延迟配置:{Describe(result.Code)}", result.Code);
        }

        return new CodecApi(pointer);
    }

    /// <summary>属性是否受支持(ICodecAPI::IsSupported)。</summary>
    public bool IsSupported(Guid property)
    {
        EnsureNotDisposed();
        return Call(IsSupportedSlot, &property) >= 0;
    }

    /// <summary>读属性当前值;读不到(VT_EMPTY 或失败)返回 false。</summary>
    public bool TryGetValue(Guid property, out NativeVariant value)
    {
        EnsureNotDisposed();
        NativeVariant raw = default;
        if (Call(GetValueSlot, &property, &raw) < 0 || raw.Type == NativeVariant.VtEmpty)
        {
            value = default;
            return false;
        }

        value = raw;
        return true;
    }

    /// <summary>
    /// 写入数值属性并回读校验:<paramref name="tolerance"/> 为回读值与目标值允许的绝对偏差(码率取 1%,枚举类取 0)。
    /// SetValue 失败或回读不符即抛 <see cref="EncoderException"/>(候选随之被否决)。
    /// </summary>
    public void SetNumber(Guid property, string name, ulong target, ulong tolerance = 0)
    {
        EnsureNotDisposed();
        NativeVariant current;
        var hasCurrent = TryGetValue(property, out current);

        // 写入类型先跟随属性当前值的 VARIANT 类型(实测类型不符时驱动可能返回 S_OK 却不生效),再依次尝试 VT_UI4 / VT_BOOL
        ushort[] attemptTypes = hasCurrent
            ? [current.Type, NativeVariant.VtUi4, NativeVariant.VtBool]
            : [NativeVariant.VtUi4, NativeVariant.VtBool];

        var lastFailure = string.Empty;
        foreach (var type in attemptTypes)
        {
            if (type == NativeVariant.VtBool && target > 1)
            {
                continue; // 布尔类型只表达 0/1
            }

            var value = NativeVariant.OfNumber(type, target);
            var written = Call(SetValueSlot, &property, &value);
            if (written < 0)
            {
                lastFailure = $"SetValue 返回 {Describe(written)}";
                continue;
            }

            NativeVariant raw = default;
            if (Call(GetValueSlot, &property, &raw) >= 0 && raw.TryToNumber(out var number))
            {
                if (Math.Abs(number - (long)target) <= (long)tolerance)
                {
                    return;
                }

                lastFailure = $"回读值为 {number}(期望 {target}),设置未生效";
            }
            else
            {
                lastFailure = "写入后回读失败";
            }
        }

        throw new EncoderException($"{name}:ICodecAPI 设置失败({lastFailure})。", 0);
    }

    /// <summary>写入一次性动作属性(如强制关键帧);失败抛 <see cref="EncoderException"/>。</summary>
    public void SetUInt32(Guid property, uint value, string name)
    {
        EnsureNotDisposed();
        var variant = NativeVariant.OfUInt32(value);
        var written = Call(SetValueSlot, &property, &variant);
        if (written < 0)
        {
            throw new EncoderException($"{name}:ICodecAPI::SetValue 失败:{Describe(written)}", written);
        }
    }

    public void Dispose()
    {
        var native = Interlocked.Exchange(ref _native, IntPtr.Zero);
        if (native != IntPtr.Zero)
        {
            Marshal.Release(native);
        }
    }

    private void EnsureNotDisposed() => ObjectDisposedException.ThrowIf(_native == IntPtr.Zero, this);

    private int Call(int slot, Guid* property) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, int>)VtableFunction(slot))(_native, property);

    private int Call(int slot, Guid* property, NativeVariant* variant) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, NativeVariant*, int>)VtableFunction(slot))(_native, property, variant);

    private void* VtableFunction(int slot) => (*(void***)_native)[slot];

    /// <summary>HRESULT 的可读文本:0x 十六进制,外加绑定层登记的结果码名(如 MF_E_UNSUPPORTED_D3D_TYPE)。</summary>
    internal static string Describe(int resultCode)
    {
        var result = new Result(resultCode);
        var apiCode = result.ApiCode;
        return apiCode.Length > 0 ? $"0x{resultCode:X8}({apiCode})" : $"0x{resultCode:X8}";
    }
}
