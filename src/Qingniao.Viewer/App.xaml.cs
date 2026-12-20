using System.IO;
using System.Text;
using System.Windows;
using Qingniao.ViewerCore;

namespace Qingniao.Viewer;

/// <summary>
/// 主控端入口(M2-T10):不带参数启动主控端窗口;带参数走无窗复测(<c>--headless …</c>,验收复测入口)或用法说明
/// (<c>--help</c>)。无窗复测的退出码:0 = 跑满时长,1 = 会话提前结束 / 连接失败 / 被取消,2 = 参数错误。
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch (Exception exception) when (exception is IOException)
        {
            // 控制台编码设置失败(如重定向环境不支持)时忽略,继续运行
        }

        if (e.Args.Length == 0)
        {
            new MainWindow().Show();
            return;
        }

        if (HeadlessCommandLineParser.IsHelpRequest(e.Args))
        {
            Console.Out.WriteLine(HeadlessCommandLineParser.Usage);
            Shutdown(0);
            return;
        }

        RunHeadlessAsync(e.Args);
    }

    /// <summary>无窗复测:HeadlessMode 自己兜住一切异常并以退出码交出,这里只负责收尾。窗口消息循环在此期间空转。</summary>
    private async void RunHeadlessAsync(string[] args)
    {
        Shutdown(await HeadlessMode.RunAsync(args));
    }
}
