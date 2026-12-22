using System.Runtime.Versioning;
using System.Text.Json;
using Qingniao.Core.Ipc;
using Qingniao.Core.Logging;
using Qingniao.Service.Session;

namespace Qingniao.Service.Ipc;

/// <summary>
/// 信任管理命令会话(M3A-T7):一条已核验连接上的命令请求-响应循环——首条命令帧已由常驻接受循环嗅探辨认
/// (<see cref="TrustIpcServer"/> 的首帧意图嗅探),本类接管该连接直至对端收摊:<b>读一条命令 → 逐命令审计 → 执行
/// → 应答一条</b>(<c>{"type":"ok"|"error","message"?}</c>;<c>trust-list</c> 成功以
/// <c>{"type":"trust-list-result",…}</c> 应答,<c>status</c>(M3A-T12 R17)以
/// <c>{"type":"status-result",…}</c> 应答)。应答整行写出(不受取消打断),执行语义委托
/// <see cref="ITrustCommandExecutor"/>。
/// <para><b>fail-closed 边界</b>:帧形状(未知命令类型、协议版本不符、帧消息、非 JSON 行、行超限)一律协议违例,
/// 连接就地终止——与询问路径「形状非法按协议违例处置」同一口径;<b>字段问题</b>(缺 fingerprint、非字符串、
/// 空白显示名)与<b>语义错误</b>(未知指纹、非法指纹格式、写盘失败)以 error 应答回给客户端,可修复重试。</para>
/// <para><b>审计口径</b>(审批修订):每条收到的命令落一行审计(命令、指纹、结局、操作者 SID 与 pid——公开标识),
/// 撤销记「撤销+会话终止」(R4);授权争议据此追溯。日志不含任何屏幕内容。</para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class TrustCommandSession
{
    private readonly HelperConnection _connection;

    private HelperControlLine _pending;

    private readonly ITrustCommandExecutor? _executor;

    private readonly ILog _log;

    private readonly string _pipeName;

    private readonly CancellationToken _lifetime;

    public TrustCommandSession(
        HelperConnection connection,
        HelperControlLine firstFrame,
        ITrustCommandExecutor? executor,
        ILog log,
        string pipeName,
        CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(firstFrame);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        _connection = connection;
        _pending = firstFrame;
        _executor = executor;
        _log = log;
        _pipeName = pipeName;
        _lifetime = lifetime;
    }

    /// <summary>运行命令会话直到对端收摊 / 协议违例 / 服务释放;连接由本类释放(幂等)。</summary>
    public async Task RunAsync()
    {
        try
        {
            while (true)
            {
                var reply = await EvaluateAsync(_pending);
                if (reply is not null)
                    await _connection.WriteControlAsync(reply, CancellationToken.None); // 应答整行写出,失败由异常路径收口

                var next = await _connection.ReadAsync(_lifetime);
                if (next is not HelperControlLine line)
                    throw new HelperPipeProtocolException("信任命令连接上收到帧消息,连接终止。");
                _pending = line;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // EOF(客户端收摊)/ 通道故障 / 协议违例 / 服务释放:命令连接就地终止;每条命令的审计已逐条落过
            _log.Info($"[trust-ipc] 信任命令会话结束(管道 {_pipeName}):{exception.GetType().Name}:{exception.Message}。");
        }
        finally
        {
            await _connection.DisposeAsync();
        }
    }

    /// <summary>解析并执行一条命令帧,返回应答;语义错误(<see cref="TrustCommandException"/>)以 error 应答,不终止连接。
    /// 帧形状异常(未知类型 / 版本不符)上抛,由会话循环按协议违例就地终止连接。</summary>
    private async Task<HelperControlMessage?> EvaluateAsync(HelperControlLine line)
    {
        var body = line.Message.Body;
        if (body.TryGetProperty("v", out var version)
            && (version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var protocolVersion)
                || protocolVersion != TrustIpcServer.ProtocolVersion))
        {
            throw new HelperPipeProtocolException(
                $"信任命令的协议版本须为 {TrustIpcServer.ProtocolVersion}(可省略),连接终止。");
        }

        try
        {
            return line.Message.Type switch
            {
                TrustIpcServer.ListCommandType => await EvaluateListAsync(),
                TrustIpcServer.RevokeCommandType => await EvaluateFingerprintCommandAsync(line, TrustIpcServer.RevokeCommandType),
                TrustIpcServer.UndenyCommandType => await EvaluateFingerprintCommandAsync(line, TrustIpcServer.UndenyCommandType),
                TrustIpcServer.RenameCommandType => await EvaluateRenameAsync(line),
                TrustIpcServer.StatusCommandType => EvaluateStatusAsync(),
                _ => throw new HelperPipeProtocolException(
                    $"信任命令连接上收到未知消息类型 {line.Message.Type},连接终止。"),
            };
        }
        catch (TrustCommandException exception)
        {
            return Error(exception.Message); // 字段 / 未知指纹 / 非法格式 / 写盘失败:可修复重试的 error 应答
        }
    }

    private async Task<HelperControlMessage> EvaluateListAsync()
    {
        if (_executor is not { } executor)
        {
            _log.Warn($"[trust-ipc] 信任命令 trust-list:失败:{NotConfiguredMessage};{Operator()}");
            return Error(NotConfiguredMessage);
        }

        var (trusted, denied) = await ExecuteAsync("trust-list", string.Empty, async () => executor.List());
        _log.Warn($"[trust-ipc] 信任命令 trust-list:受信 {trusted.Count} 台,拒绝 {denied.Count} 台;{Operator()}");
        var result = new
        {
            trusted = trusted.Select(entry => new { fingerprint = entry.Fingerprint, displayName = entry.DisplayName }).ToArray(),
            denied = denied.Select(entry => new { fingerprint = entry.Fingerprint, displayName = entry.DisplayName }).ToArray(),
        };
        return new HelperControlMessage
        {
            Type = TrustIpcServer.ListResultMessageType,
            Body = JsonSerializer.SerializeToElement(result),
        };
    }

    private async Task<HelperControlMessage> EvaluateFingerprintCommandAsync(HelperControlLine line, string command)
    {
        if (!TryReadString(line.Message.Body, "fingerprint", out var fingerprint))
            return Error($"{command} 缺少字符串 fingerprint 字段。");
        if (_executor is not { } executor)
        {
            _log.Warn($"[trust-ipc] 信任命令 {command}:指纹 {fingerprint},失败:{NotConfiguredMessage};{Operator()}");
            return Error(NotConfiguredMessage);
        }

        if (command == TrustIpcServer.RevokeCommandType)
        {
            var terminated = await ExecuteAsync(command, fingerprint, () => executor.RevokeAsync(fingerprint));
            _log.Warn(
                $"[trust-ipc] 信任命令 revoke:指纹 {fingerprint},撤销(→ 拒绝)," +
                $"会话终止={(terminated ? "是" : "否(无活动会话或终止未完成)")};{Operator()}"); // R14:终止未完成不得记「是」
            return Ok();
        }

        var cleared = await ExecuteAsync(command, fingerprint, () => executor.UndenyAsync(fingerprint));
        _log.Warn(
            $"[trust-ipc] 信任命令 undeny:指纹 {fingerprint},解除拉黑(→ 未知)," +
            $"退避窗={(cleared ? "已清除" : "无在途退避窗")};{Operator()}"); // R12:退避窗口径随解除拉黑落审计
        return Ok();
    }

    private async Task<HelperControlMessage> EvaluateRenameAsync(HelperControlLine line)
    {
        var body = line.Message.Body;
        if (!TryReadString(body, "fingerprint", out var fingerprint))
            return Error($"{TrustIpcServer.RenameCommandType} 缺少字符串 fingerprint 字段。");
        if (!TryReadString(body, "displayName", out var displayName))
            return Error($"{TrustIpcServer.RenameCommandType} 缺少字符串 displayName 字段。");
        if (_executor is not { } executor)
            return Error(NotConfiguredMessage);

        await ExecuteAsync(TrustIpcServer.RenameCommandType, fingerprint, async () => executor.Rename(fingerprint, displayName));
        _log.Warn($"[trust-ipc] 信任命令 rename:指纹 {fingerprint},改显示名为「{displayName}」;{Operator()}");
        return Ok();
    }

    /// <summary>
    /// 执行 <c>status</c> 观察命令(M3A-T12 R17):mesh 子系统状态(T5,Degraded 带降级原因)与「会话进行中」布尔,
    /// 以 <c>{"type":"status-result","state":…,"reason":…,"sessionActive":…}</c> 应答。只读命令,不改任何状态;
    /// 审计记 Info(区别于变更类命令的 Warn——托盘按数秒级节奏轮询本命令,Warn 会把服务日志刷成噪音,
    /// 而状态观察无安全裁决可追溯,授权争议审计只针对变更类命令)。
    /// </summary>
    private HelperControlMessage EvaluateStatusAsync()
    {
        if (_executor is not { } executor)
        {
            _log.Warn($"[trust-ipc] 信任命令 status:失败:{NotConfiguredMessage};{Operator()}");
            return Error(NotConfiguredMessage);
        }

        var report = executor.Status();
        _log.Info(
            $"[trust-ipc] 信任命令 status:mesh {report.MeshState?.ToString() ?? "未接线"}," +
            $"会话中={(report.SessionActive ? "是" : "否")};{Operator()}");
        return new HelperControlMessage
        {
            Type = TrustIpcServer.StatusResultMessageType,
            Body = JsonSerializer.SerializeToElement(new
            {
                state = report.MeshState?.ToString(), // null = mesh 运行时未接线(测试缝),消费方按未知呈现
                reason = report.Reason,
                sessionActive = report.SessionActive,
            }),
        };
    }

    /// <summary>执行带结果的命令并落「失败」审计;语义错误(未知指纹 / 非法格式 / 写盘失败)转成 error 应答,其余异常上抛(fail-closed)。</summary>
    private async Task<T> ExecuteAsync<T>(string command, string fingerprint, Func<Task<T>> action) =>
        (await TryExecuteAsync(command, fingerprint, action))!;

    /// <summary>执行无结果的命令并落「失败」审计;语义错误转成 error 应答(经 TrustCommandException),其余异常上抛。</summary>
    private async Task ExecuteAsync(string command, string fingerprint, Func<Task> action) =>
        await TryExecuteAsync<object?>(command, fingerprint, async () => { await action(); return null; });

    private async Task<T?> TryExecuteAsync<T>(string command, string fingerprint, Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception exception) when (exception is ArgumentException or TrustListException)
        {
            var message = exception.Message;
            _log.Warn($"[trust-ipc] 信任命令 {command}:指纹 {fingerprint},失败:{message};{Operator()}");
            throw new TrustCommandException(message, exception);
        }
    }

    private static string NotConfiguredMessage => "信任管理命令未在服务端配置(未接线执行件)。";

    /// <summary>把 ExecuteAsync 转出的语义错误落成 error 应答。</summary>
    private static HelperControlMessage Error(string message) => new()
    {
        Type = TrustIpcServer.ErrorReplyType,
        Body = JsonSerializer.SerializeToElement(new { message }),
    };

    private static HelperControlMessage Ok() => new()
    {
        Type = TrustIpcServer.OkReplyType,
        Body = JsonSerializer.SerializeToElement(new { }),
    };

    private static bool TryReadString(JsonElement body, string name, out string value)
    {
        if (body.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString()!;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private string Operator() => $"操作者 {_connection.ClientUserSid.Value}(pid={_connection.ClientProcessId},管道 {_pipeName})";
}

/// <summary>信任命令的语义错误(字段 / 未知指纹 / 非法格式 / 写盘失败):命令会话内转为 error 应答,不终止连接。</summary>
internal sealed class TrustCommandException(string message, Exception innerException) : Exception(message, innerException);
