using System.Diagnostics;
using System.Runtime.Versioning;
using Qingniao.Core.Encode;
using Xunit.Abstractions;

namespace Qingniao.Tests;

/// <summary>
/// MF H264 编码的 Live 验收(M2-T6 Step 4)。<c>Category=Live</c>:不在自动提交门(<c>dotnet test --filter Category!=Live</c>)内,
/// 由操作者在验收时手工执行。只使用<b>合成</b> NV12 纹理,不采集桌面内容,普通用户权限即可:
/// <code>
/// dotnet test tests/Qingniao.Tests --filter "Category=Live&amp;FullyQualifiedName~EncoderLiveTests" --logger "console;verbosity=detailed"
/// </code>
/// 前置条件:本机有硬件显示适配器且 <see cref="EncoderCapabilities.H264EncoderProbe"/> 给出硬件候选(尖刺已实证本机有 Intel 硬编);
/// 没有硬件时相应测试以可见原因跳过而不是失败。诊断信息(入选编码器、逐帧字节数与关键帧标记、单帧编码耗时)随测试输出打印。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class EncoderLiveTests : IDisposable
{
    private const int Width = 320;
    private const int Height = 240;
    private const int FrameCount = 30;
    private const long FrameDuration100ns = 10_000_000 / 30;
    private const long FirstCaptureTicks = 50_000_000L;

    private readonly ITestOutputHelper _output;
    private readonly RecordingLog _log = new();

    public EncoderLiveTests(ITestOutputHelper output) => _output = output;

    public void Dispose()
    {
        foreach (var warning in _log.Warnings)
        {
            _output.WriteLine($"[WARN] {warning}");
        }

        foreach (var error in _log.Errors)
        {
            _output.WriteLine($"[ERROR] {error}");
        }
    }

    // ---------------------------------------------------------------- (1) 合成纹理硬编

    /// <summary>
    /// 合成 320x240 NV12 纹理喂 30 帧:首个输出为关键帧(SPS/PPS + IDR)、其后有差分帧、总字节 &gt;1KB、
    /// <see cref="EncodedFrame.CaptureTimestampTicks"/> 与对应输入帧逐一相等(原样透传,M2-G)。随后以软编兜底
    /// 在同一台硬件设备上再编 3 帧(验证 GPU 回读输入路径)。本机有硬编时断言绑定的是硬件候选(MFT-R1)。
    /// </summary>
    [Trait("Category", "Live")]
    [HardwareEncoderFact]
    public async Task Synthetic320x240_ProducedKeyframeThenDeltaFrames_Over1KB_TimestampsPassThrough()
    {
        var device = EncoderTestGpu.HardwareDevice;
        await using var encoder = new MediaFoundationH264Encoder(_log);
        await encoder.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        _output.WriteLine($"候选(硬件优先):{string.Join(" | ", encoder.Candidates.Select(Describe))}");

        var outputs = await EncodeFramesAsync(encoder, device, FrameCount, hardware: true);

        Assert.True(encoder.IsHardwareEncoder, "本机有硬编候选时应绑定硬件编码器(MFT-R1:无过滤枚举 + 激活后协商)");
        _output.WriteLine(
            $"绑定:{Describe(encoder.ActiveCandidate!)};{encoder.Settings};输入 {encoder.InputFrameCount} 输出 {encoder.OutputFrameCount}" +
            $" 关键帧 {encoder.KeyFrameCount} 重绑 {encoder.RebindCount}");
        foreach (var failure in encoder.CandidateFailures)
        {
            _output.WriteLine($"被否决候选:{Describe(failure.Candidate)} —— {failure.Error}");
        }

        Assert.NotEmpty(outputs);
        Assert.True(outputs[0].KeyFrame, "首个输出须为关键帧");
        Assert.Contains(outputs.Skip(1), output => !output.KeyFrame); // 关键帧之后是差分帧
        Assert.True(outputs.Sum(output => output.Data.Length) > 1024, "30 帧总字节须 >1KB");
        Assert.All(outputs, output => Assert.Equal((Width, Height), (output.Width, output.Height)));
        Assert.Equal(
            Enumerable.Range(0, outputs.Count).Select(index => FirstCaptureTicks + (index * FrameDuration100ns)),
            outputs.Select(output => output.CaptureTimestampTicks)); // 时间戳透传一致
        Assert.Equal(0, _log.ErrorCount);

        // 软编兜底在硬件设备上的输入路径:GPU 纹理 → 回读 → 系统内存
        using var software = EncoderCapabilities.FindSoftwareFallback();
        if (software is null)
        {
            _output.WriteLine("本机无内置软编,跳过软编兜底段");
            return;
        }

        await using var fallback = new MediaFoundationH264Encoder(_log, () => [software]);
        await fallback.ConfigureAsync(new EncodeConfig(Width, Height), CancellationToken.None);
        var fallbackOutputs = await EncodeFramesAsync(fallback, device, 3, hardware: false);
        Assert.False(fallback.IsHardwareEncoder);
        Assert.NotEmpty(fallbackOutputs);
        Assert.True(fallbackOutputs[0].KeyFrame);
    }

    // ---------------------------------------------------------------- (2) 能力探针

    /// <summary>简报:<see cref="EncoderCapabilities.H264EncoderProbe"/> 至少返回 1 个候选(本机已实证有硬编)。</summary>
    [Fact]
    [Trait("Category", "Live")]
    public void H264EncoderProbe_ReturnsAtLeastOneCandidate()
    {
        var probe = EncoderCapabilities.H264EncoderProbe();

        _output.WriteLine($"探针候选 {probe.Count} 个:{string.Join(" | ", probe.Select(candidate => Describe(candidate)))}");
        Assert.NotEmpty(probe);
    }

    private async Task<List<EncodedFrame>> EncodeFramesAsync(MediaFoundationH264Encoder encoder, Vortice.Direct3D11.ID3D11Device device, int count, bool hardware)
    {
        var outputs = new List<EncodedFrame>();
        var latencies = new List<double>(count);
        for (var index = 0; index < count; index++)
        {
            var ticks = FirstCaptureTicks + (index * FrameDuration100ns);
            var frame = EncoderTestGpu.CreateFrame(device, Width, Height, index, ticks, isKeyframeCandidate: index == 15);
            var stopwatch = Stopwatch.StartNew();
            var output = await encoder.EncodeAsync(frame, CancellationToken.None);
            stopwatch.Stop();
            if (output is null)
            {
                _output.WriteLine($"帧 #{index}:无输出(编码器管线深度 >1)");
                continue;
            }

            latencies.Add(stopwatch.Elapsed.TotalMilliseconds);
            outputs.Add(output);
            _output.WriteLine($"帧 #{index}:{output.Data.Length,6} B {(output.KeyFrame ? "关键帧" : "差分帧")} 耗时 {stopwatch.Elapsed.TotalMilliseconds,6:F2} ms");
        }

        var latencyText = latencies.Count > 0 ? $"{latencies.Average():F2}/{latencies.Max():F2}" : "n/a";
        _output.WriteLine(
            $"{(hardware ? "硬编" : "软编")}输出 {outputs.Count}/{count} 帧,共 {outputs.Sum(output => (long)output.Data.Length)} B;" +
            $"单帧编码耗时(avg/max)={latencyText} ms");
        return outputs;
    }

    private static string Describe(EncoderCandidate candidate) =>
        $"{candidate.Name} [{(candidate.IsHardware ? "硬编" : "软编")}] {candidate.Clsid}";
}
