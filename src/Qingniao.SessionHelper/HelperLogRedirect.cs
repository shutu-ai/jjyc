using System.Runtime.Versioning;
using System.Text;

namespace Qingniao.SessionHelper;

/// <summary>
/// 助手进程自身的 stdout/stderr 重定向(M3A-T1):服务经 <c>--log &lt;path&gt;</c> 给定落点,这里把
/// <see cref="Console.Out"/> / <see cref="Console.Error"/> 换成对该文件的<b>同步追加</b>写入(每行即开即关,
/// 与服务端 FileConsoleLoggerProvider 同款落盘纪律:日志故障不得打断业务)。按日期轮替由服务在拉起时构造路径完成
/// (<c>helper-&lt;date&gt;.log</c>);写入失败静默丢弃该行,绝不抛出到业务路径。
/// <para>为何由助手自行重定向(2026-12 尖刺实测,记录于 M3A-T1 任务报告;实测范围 = dev 控制台进程经
/// CreateProcessW 以当前进程身份创建,CreateProcessAsUser 需服务特权未实测):STARTF_USESTDHANDLES
/// ——文件/管道句柄、含/不含 HANDLE_LIST 属性表、CREATE_NO_WINDOW 或 DETACHED_PROCESS、hStdInput NULL/NUL
/// 各形态遍历——与 lpDesktop=winsta0\default 并用时新进程一律以 0xC0000142 初始化失败且输出零落盘,
/// 去掉 lpDesktop 即正常。lpDesktop 是把助手放进交互桌面所必需,故落点经命令行传递、由助手自行重定向。
/// 被 .NET 运行时在无控制台环境直接写 OS 级句柄的极早期输出(如进程初始化崩溃)不在此覆盖范围。</para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class HelperLogRedirect
{
    /// <summary>把 Console.Out / Console.Error 换成 <paramref name="logPath"/> 的追加写入端;返回是否生效(打不开 = false)。</summary>
    public static bool TryApply(string logPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logPath);
        try
        {
            var directory = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory); // 已存在时为幂等空操作

            var writer = TextWriter.Synchronized(new AppendLineWriter(logPath));
            Console.SetOut(writer);
            Console.SetError(writer);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false; // 落点不可用:保持原落点(尽力而为),不影响会话
        }
    }

    /// <summary>按行追加写入的 TextWriter:每行即开即关文件句柄,无常驻资源。仅支持按行写入(逐字符调用被丢弃)。</summary>
    private sealed class AppendLineWriter(string logPath) : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            // 助手与日志全走按行写入(Console.WriteLine / logger);逐字符写入无消费方,忽略以免半行落盘
        }

        public override void Write(string? value)
        {
            if (value is not null)
                AppendLine(value);
        }

        public override void WriteLine(string? value) => AppendLine(value ?? string.Empty);

        public override void WriteLine() => AppendLine(string.Empty);

        private void AppendLine(string line)
        {
            try
            {
                File.AppendAllText(logPath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 落盘失败(文件被占 / 磁盘满等):静默丢弃,不打断业务
            }
        }
    }
}
