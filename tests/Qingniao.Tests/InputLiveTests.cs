using System.Runtime.Versioning;
using Qingniao.Core.Input;

namespace Qingniao.Tests;

/// <summary>
/// 真实 SendInput 的 Live 验收(M2-T8 Step 4)。<c>Category=Live</c>:会把按键真实注入操作者的交互会话,不在自动提交门
/// (<c>dotnet test --filter Category!=Live</c>)内,由操作者在验收时手工运行。
/// <para><b>手工运行</b>(仓库根目录、交互式桌面会话;先在桌面上打开一个接收键盘输入的窗口,如记事本,并把焦点放进去):
/// <c>dotnet test tests/Qingniao.Tests --filter "Category=Live&amp;FullyQualifiedName~InputLiveTests" --logger "console;verbosity=detailed"</c>
/// </para>
/// <para><b>预期</b>:前台窗口收到 5 个字母 A(测试向系统键盘流注入扫描码 0x1E 的按下 / 抬起,不做任何 UI 断言);
/// 5 次按下与 5 次抬起各是一次 SendInput 调用,每次返回 1(共 10/10),<see cref="IInputInjector.Inject"/> 不抛。</para>
/// <para><b>注意</b>:注入进入的是运行那一刻的前台窗口,运行前请确认光标不在有破坏性的输入框里。若被 UIPI 拦截(前台是提权窗口
/// 而测试进程未提权)或当前不是交互会话,SendInput 返回 0、本用例失败——这是真实的注入能力结论,请如实记录,不要为了让它变绿而放宽。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public class InputLiveTests
{
    /// <summary>字母 A 的 PS/2 扫描码(set 1)。</summary>
    private const ushort ScanCodeA = 0x1E;

    [Fact]
    [Trait("Category", "Live")]
    public async Task Live_InjectsScanCodeA_FiveTimes_EachSendInputCallReturnsOne()
    {
        var api = new RecordingSendInputApi(new WindowsSendInputApi()); // 真实的 SendInput,只在外层记录每次调用的返回值
        var injector = new SendInputInjector(api);

        for (var press = 0; press < 5; press++)
        {
            injector.Inject([new KeyScan(ScanCodeA, up: false)]); // 按下:1 个 INPUT,SendInput 应返回 1
            injector.Inject([new KeyScan(ScanCodeA, up: true)]);  // 抬起:同上
            await Task.Delay(50);                                 // 给目标窗口一点处理时间(不影响断言)
        }

        Assert.Equal(10, api.Results.Count);
        Assert.Equal(5, api.Results.Where((_, index) => index % 2 == 0).Count(injected => injected == 1)); // 按下:5/5 次返回 1
        Assert.Equal(5, api.Results.Where((_, index) => index % 2 == 1).Count(injected => injected == 1)); // 抬起:5/5 次返回 1
    }

    /// <summary>包住真实 API:记录每次 SendInput 的返回值(成功注入的 INPUT 个数),供断言。</summary>
    private sealed class RecordingSendInputApi(ISendInputApi inner) : ISendInputApi
    {
        public List<uint> Results { get; } = [];

        public SendInputResult Send(ReadOnlySpan<NativeInput> inputs, int sizeInBytes)
        {
            var result = inner.Send(inputs, sizeInBytes);
            Results.Add(result.Injected);
            return result;
        }
    }
}
