namespace Qingniao.Core.Encode;

/// <summary>
/// 已编码的一帧视频(M2-T6):属于同一幅画面的全部 H.264 NAL 单元聚合为一个字节数组,外加元数据。
/// </summary>
/// <remarks>
/// <para><b>码流形态</b>:Annex B 字节流,四字节起始码(00 00 00 01)分隔。关键帧含 SPS / PPS / SEI / IDR 片段
/// (实测 Intel 硬编与内置软编都在关键帧处带 SPS / PPS),差分帧为非 IDR 片段;可直接逐帧喂给 Media Foundation 解码器。</para>
/// <para><b>时间戳</b>:<see cref="CaptureTimestampTicks"/> 是对应采集帧的刻度<b>原样透传</b>,仅在发送端域内使用
/// (帧间隔 / 抖动 / 采集→编码耗时),禁止跨机求差(M2-G)。</para>
/// </remarks>
/// <param name="Data">单帧聚合后的 H.264 NAL 字节(Annex B 起始码分隔)。</param>
/// <param name="KeyFrame">是否关键帧:输出样本带 MFSampleExtension_CleanPoint,或是编码会话的首个输出。</param>
/// <param name="CaptureTimestampTicks">对应 <see cref="Capture.CaptureFrame.CaptureTimestampTicks"/>(原样透传,发送端域)。</param>
/// <param name="Width">码流宽度(像素):偶数对齐的纹理尺寸——桌面为奇数尺寸时比画面宽 1 像素。</param>
/// <param name="Height">码流高度(像素):偶数对齐的纹理尺寸。</param>
public sealed record EncodedFrame(byte[] Data, bool KeyFrame, long CaptureTimestampTicks, int Width, int Height);
