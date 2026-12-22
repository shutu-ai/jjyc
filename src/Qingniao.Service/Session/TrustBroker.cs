using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Qingniao.Core.Ipc;
using Qingniao.Core.Logging;
using Qingniao.Service.Ipc;

namespace Qingniao.Service.Session;

/// <summary>
/// 信任询问的生产实现(M3A-T6):把询问路由到交互用户 GUI(托盘),控制台退居兜底。
/// <see cref="TrustPromptDelegate"/> 兼容——<see cref="SessionCoordinator"/> 的「询问缝」签名零改动,协调器无感。
/// <para><b>流程</b>:询问发出(审计)→ 取用常驻监听(<see cref="TrustIpcServer"/>)已收下的托盘客户端,
/// 或等新客户端在 attach 窗口内连上(默认 <see cref="DefaultAttachWindow"/>,可注入)→ 连上则经管道送询问等应答:
/// requestId 相符的应答裁决本询问,requestId 不符的迟到 / 串线应答忽略,形状非法按协议违例处置;协调器超时照旧
/// (取消令牌到点即按无应答了结)。</para>
/// <para><b>兜底</b>(Review Focus 4):attach 窗口内无托盘客户端,或通道中途失效(托盘崩溃 / EOF / 协议违例 /
/// 模拟复核失败):控制台形态(<see cref="DetectHasConsole"/>)回落 <see cref="ConsoleTrustPrompt"/>;
/// 服务形态(HasConsole=false)<b>立即返回 false 并记日志</b>——不得挂起占住单会话闸,fail-closed。</para>
/// <para><b>授权主体</b>(审批修订):信任审批的合法授权主体 = 本机交互登录用户(管道连接经
/// <see cref="TrustIpcServer"/> 的连接时 SID 核验 + 首条消息后模拟复核);服务自身(SYSTEM)不代答审批——
/// 托盘与控制台都不在,询问即拒绝,绝不自答;同机其他用户会话的连接在核验层已被拒。</para>
/// <para><b>审计口径</b>:每次询问与每条结局(批准 / 拒绝 / 超时 / 通道不可用)全落日志,记录设备指纹与应答方 SID
/// (公开标识),不含任何屏幕内容;授权争议据此追溯。</para>
/// <para><b>串行</b>:单会话闸保证同一时刻只有一个询问在途;连接用毕即断(询问结束即释放),下一询问重新 attach——
/// 托盘按协议约定在连接被服务端关闭 / 管道忙时重试即可。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TrustBroker
{
    /// <summary>等托盘客户端连上的默认 attach 窗口。</summary>
    public static readonly TimeSpan DefaultAttachWindow = TimeSpan.FromSeconds(2);

    private readonly TrustIpcServer _server;

    private readonly ConsoleTrustPrompt _consoleFallback;

    private readonly bool _hasConsole;

    private readonly TimeSpan _attachWindow;

    private readonly ILog _log;

    /// <summary>生产构造:attach 窗口取默认值。</summary>
    public TrustBroker(TrustIpcServer server, ConsoleTrustPrompt consoleFallback, bool hasConsole, ILog log)
        : this(server, consoleFallback, hasConsole, DefaultAttachWindow, log)
    {
    }

    /// <summary>完整构造(attach 窗口可注入,测试用)。</summary>
    internal TrustBroker(TrustIpcServer server, ConsoleTrustPrompt consoleFallback, bool hasConsole, TimeSpan attachWindow, ILog log)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(consoleFallback);
        ArgumentNullException.ThrowIfNull(log);
        if (attachWindow <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(attachWindow), attachWindow, "attach 窗口必须为正。");
        _server = server;
        _consoleFallback = consoleFallback;
        _hasConsole = hasConsole;
        _attachWindow = attachWindow;
        _log = log;
    }

    /// <summary>询问委托:路由到托盘 GUI,兜底控制台;无兜底可用(服务形态)立即拒绝。</summary>
    public async Task<bool> AskAsync(TrustPromptRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestId = Guid.NewGuid().ToString();
        // 询问审计(发出):指纹 / 显示名 / 时限,不含任何屏幕内容
        _log.Warn(
            $"[trust] 信任询问:未知设备请求连接,指纹 {request.Fingerprint}(批准后记为 {request.ProposedDisplayName})," +
            $"等待托盘应答,{request.Timeout.TotalSeconds:0} 秒无应答按拒绝。");

        HelperConnection? client = null;
        try
        {
            try
            {
                client = await _server.WaitForClientAsync(_attachWindow, cancellationToken);
            }
            catch (TimeoutException)
            {
                return await FallbackAsync(request, cancellationToken, $"attach 窗口({_attachWindow.TotalSeconds:0.###} 秒)内无托盘客户端连上");
            }

            var timeoutSeconds = Math.Max(1, (int)Math.Round(request.Timeout.TotalSeconds)); // 亚秒时限按 1 秒下发,不落入协议违例
            await client.WriteControlAsync(
                TrustIpcServer.CreateRequestMessage(request.Fingerprint, request.ProposedDisplayName, timeoutSeconds, requestId),
                cancellationToken);
            while (true)
            {
                var message = await client.ReadAsync(cancellationToken); // 首条消息触发模拟复核(HelperConnection 既有逻辑)
                switch (TrustIpcServer.TryMatchAnswer(message, requestId, out var approved))
                {
                    case TrustAnswerMatch.Answer:
                        // 应答审计:指纹 / 裁决 / 应答方 SID(公开标识)——授权争议据此追溯
                        _log.Warn(
                            $"[trust] 信任应答:{(approved ? "批准" : "拒绝")},指纹 {request.Fingerprint}," +
                            $"应答方 {client.ClientUserSid.Value}(pid={client.ClientProcessId})。");
                        return approved;
                    case TrustAnswerMatch.WrongRequestId:
                        continue; // 迟到 / 串线的应答:不属于本询问,忽略,继续等正确的
                    case TrustAnswerMatch.Invalid:
                        throw new HelperPipeProtocolException(
                            $"托盘应答形状非法(type={Describe(message)}),连接终止。");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 协调器超时 / 查看端已断开:询问被放弃,按无应答拒绝(结局由协调器记录与告知)
            if (client is not null)
                _log.Warn(
                    $"[trust] 信任询问超时:托盘已连上但无应答(或查看端已断开),按拒绝了结:指纹 {request.Fingerprint}," +
                    $"应答方 {client.ClientUserSid.Value}(pid={client.ClientProcessId})。");
            else
                _log.Warn($"[trust] 信任询问超时:attach 未完成即被放弃,无托盘连上,按拒绝了结:指纹 {request.Fingerprint}。");
            return false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 通道不可用:EOF(托盘崩溃)、IO、协议违例、模拟复核失败、服务端已释放……一律先断连接再兜底
            var candidate = client is null ? string.Empty : $"(候选应答方 {client.ClientUserSid.Value})";
            _log.Warn($"[trust] 信任询问通道不可用:{exception.GetType().Name}:{exception.Message}{candidate}。");
            if (client is not null)
            {
                await client.DisposeAsync();
                client = null; // 兜底期间不再持有失效的连接
            }

            return await FallbackAsync(request, cancellationToken, "信任询问通道不可用");
        }
        finally
        {
            if (client is not null)
                await client.DisposeAsync(); // 连接用毕即断:下一询问重新 attach(托盘重连即可)
        }
    }

    /// <summary>兜底:服务形态立即拒绝(fail-closed,Review Focus 4);控制台形态回落控制台询问。</summary>
    private async Task<bool> FallbackAsync(TrustPromptRequest request, CancellationToken cancellationToken, string reason)
    {
        if (!_hasConsole)
        {
            _log.Warn($"[trust] {reason};服务形态无控制台,无人可应答,按拒绝立即了结:指纹 {request.Fingerprint}。");
            return false;
        }

        _log.Warn($"[trust] {reason},回落控制台询问:指纹 {request.Fingerprint}。");
        var answer = await _consoleFallback.AskAsync(request, cancellationToken);
        string consoleUser; // 控制台应答方 = 本进程所代表的本机用户(审计落 SID,与管道应答同口径)
        using (var self = WindowsIdentity.GetCurrent())
            consoleUser = self.User?.Value ?? "<未知>";
        if (answer)
            _log.Warn($"[trust] 控制台应答:批准,指纹 {request.Fingerprint},应答方 {consoleUser}(控制台兜底)。");
        else if (cancellationToken.IsCancellationRequested)
            _log.Warn($"[trust] 控制台无应答(超时,或查看端已断开),按拒绝了结:指纹 {request.Fingerprint}。");
        else
            _log.Warn($"[trust] 控制台应答:拒绝,指纹 {request.Fingerprint},应答方 {consoleUser}(控制台兜底)。");
        return answer;
    }

    /// <summary>描述收到的消息用于诊断(仅类型 / 公开标识,不含消息体内容)。</summary>
    private static string Describe(HelperPipeMessage message) => message switch
    {
        HelperControlLine line => line.Message.Type,
        HelperVideoFrame => "视频帧",
        _ => message.GetType().Name,
    };

    /// <summary>本进程是否持有控制台窗口:dev 控制台形态 true;SCM 服务形态(GUI 子系统 / 无控制台)false。</summary>
    public static bool DetectHasConsole() => GetConsoleWindow() != IntPtr.Zero;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();
}
