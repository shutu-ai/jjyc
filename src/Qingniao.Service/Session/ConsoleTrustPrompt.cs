using System.Runtime.Versioning;
using Qingniao.Core.Logging;

namespace Qingniao.Service.Session;

/// <summary>
/// 信任询问的生产实现(M2-T7):控制台 Y/N。M2 的服务以控制台形态运行(dev / Live),询问打到标准输出、
/// 应答读自标准输入;输入流结束(无控制台,如将来的 session 0 服务)、读失败或任何无法识别的应答一律视为拒绝
/// (fail-closed)。超时由协调器施加,这里不自行计时——被放弃的询问(读仍挂着)不产生任何副作用。
/// M3 换托盘,本类届时退居兜底。
/// </summary>
[SupportedOSPlatform("windows")]
public static class ConsoleTrustPrompt
{
    /// <summary>询问委托:打印询问并读取一行应答。</summary>
    public static async Task<bool> AskAsync(TrustPromptRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Write($"""

            ┌─ 信任询问 ─────────────────────────────────────────────────────
            │ 一台未知设备请求连接到本机。
            │   设备指纹:{request.Fingerprint}
            │   批准后记为:{request.ProposedDisplayName}
            │ 是否信任它并允许其查看 / 控制本机?
            │   输入 Y 允许、N 拒绝({request.Timeout.TotalSeconds:0} 秒内无应答视为拒绝)
            │ >

            """);
        try
        {
            var answer = await Console.In.ReadLineAsync(cancellationToken);
            Write($"  已应答:{(answer is null ? "<输入结束>" : answer)}");
            return ParseAnswer(answer);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // 没有可读的标准输入(如 session 0):无人应答 = 拒绝
            return false;
        }
        finally
        {
            Write(string.Empty);
        }
    }

    /// <summary>应答解析:Y / y / yes / 是 = 信任;其余(含空行、EOF 的 null、含糊回答)= 拒绝。</summary>
    public static bool ParseAnswer(string? line)
    {
        var trimmed = line?.Trim().ToLowerInvariant();
        return trimmed is "y" or "yes" or "是";
    }

    private static void Write(string line)
    {
        try
        {
            Console.Out.WriteLine(line);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // 标准输出不可用(重定向到已关闭的句柄等):询问无法呈现,结果只会是拒绝
        }
    }
}
