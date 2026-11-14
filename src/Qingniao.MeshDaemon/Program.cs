using System.Text;
using Qingniao.Core;
using Qingniao.LinkManager;
using Qingniao.Mesh;
using Qingniao.MeshDaemon;

try
{
    Console.OutputEncoding = Encoding.UTF8;
}
catch
{
    // 控制台编码设置失败(如重定向环境不支持)时忽略,继续运行。
}

var configPath = "configs/sample.json";
var scanIntervalSeconds = 30;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--config":
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine("错误: --config 需要一个路径参数");
                return 2;
            }

            configPath = args[++i];
            break;
        case "--scan-interval":
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine("错误: --scan-interval 需要一个秒数参数");
                return 2;
            }

            if (!int.TryParse(args[++i], out scanIntervalSeconds) || scanIntervalSeconds < 1)
            {
                Console.Error.WriteLine("错误: --scan-interval 需要 ≥1 的整数(秒)");
                return 2;
            }

            break;
        default:
            Console.Error.WriteLine(
                $"错误: 无法识别的参数 \"{args[i]}\"(支持 --config <path> 与 --scan-interval <sec>)");
            return 2;
    }
}

// 缺文件回落默认配置;文件存在但非法时报错退出(与 SelfCheck 同口径)
MeshConfig config;
try
{
    config = ConfigStore.LoadOrDefault(configPath);
}
catch (ConfigException ex)
{
    Console.Error.WriteLine($"错误: {ex.Message}");
    return 2;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // 接管 Ctrl+C,走优雅停止
    cts.Cancel();
};

// ------------------------------------------------ 组装真实实现(R15 接口 + 生产实现)
// P0-1:节点长期身份持久化——密钥 PEM 落 identityDir(默认 %ProgramData%\Qingniao\identity),
// 损坏时 fail-closed 拒绝启动(绝不自动重生成);conf 仅引用 PrivateKeyPath,不含密钥材料。
// 身份组件构造含参数校验(identityDir/exePath 空白):非法配置走干净退出口径,不得裸崩。
YggdrasilKeyFile identity;
try
{
    identity = new YggdrasilKeyFile(
        config.IdentityDir,
        new YggdrasilExportKeyFactory(config.YggdrasilExePath, tempDirectory: config.IdentityDir).GenerateAsync);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"[qng] 启动失败: {ex.Message}");
    return 2; // 参数或配置非法(与配置加载同一口径)
}
await using var host = new YggdrasilHost(config, identity: identity);
using var admin = new AdminSocketClient(port: config.AdminPort);
var orchestrator = new LinkOrchestrator(admin);
await using var advertiser = new MdnsAdvertiser(Environment.MachineName, config.MeshPort); // R2: nodeName = MachineName
await using var discovery = new MdnsDiscovery();
var scanner = new VpnCidrScanner();
var runtime = new MeshRuntime(config, Environment.MachineName, host, advertiser, discovery, scanner, orchestrator); // I1: 自身名过滤

orchestrator.PeerAdded += (_, link) =>
    Console.WriteLine($"[qng] 已添加 {link.Endpoint} ({link.Source})");
host.Exited += (_, e) =>
{
    // I5:意外退出时把子进程自身的错误文本(配置解析、wintun 加载等)带到操作者面前
    var line = $"[qng] yggdrasil 进程意外退出 (pid={e.ProcessId}),看门狗将按退避自动重启";
    if (!string.IsNullOrEmpty(e.StdoutTail))
        line += $";输出尾迹: {e.StdoutTail}";
    if (host.LastRestartError is { } restartError) // P0-1:重启轮连续失败(身份/探针等)对操作者可见
        line += $";最近一次重启失败: {restartError}";
    Console.Error.WriteLine(line);
};

Console.WriteLine(
    $"[qng] 启动:mesh={config.MeshPort} admin={config.AdminPort} " +
    $"配置={configPath} 扫描间隔={scanIntervalSeconds}s 节点名={Environment.MachineName}");
if (config.AllowedPublicKeys.Count == 0) // T3 安全审计 S1:裸网模式必须对操作者显式可见
{
    Console.Error.WriteLine(
        "[qng] WARN: AllowedPublicKeys 为空——任何可路由到本机 mesh 端口的主机都可与本节点对等(裸网模式)。"
        + "生产部署请在配置中设置 allowedPublicKeys 白名单。");
}

try
{
    await runtime.StartAsync(cts.Token);
}
catch (IdentityKeyException ex)
{
    // P0-1:身份不可用必须 fail-closed——非零退出、清晰指引,绝不自动重生成已有身份
    Console.Error.WriteLine($"[qng] 身份密钥不可用,拒绝启动(绝不自动重生成): {ex.Message}");
    return 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[qng] 启动失败: {ex.Message}");
    if (host.LastStdoutTail is { } startupTail) // I5:启动失败时附子进程输出尾迹
        Console.Error.WriteLine($"[qng] yggdrasil 输出尾迹: {startupTail}");
    return 1;
}

if (host.SelfAddress is { } selfAddress) // M4:就绪即报本机 overlay 地址;缺失(理论上不发生)则跳过,不致命
    Console.WriteLine($"[qng] 本机地址: {selfAddress}");
if (host.SelfKey is { } selfKey) // P0-1:身份就绪提示(只显示公钥前 16 位,密钥材料不进日志)
{
    var keyPrefix = selfKey[..Math.Min(16, selfKey.Length)];
    Console.WriteLine($"[qng] 身份密钥: {identity.FilePath}(公钥 {keyPrefix}…)");
}

// ------------------------------------------------ 周期扫描循环:立即一轮,再按间隔循环(Ctrl+C 优雅停止)
try
{
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(scanIntervalSeconds));
    do
    {
        try
        {
            await runtime.RunVpnScanCycleAsync(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            break;
        }
        catch (Exception ex)
        {
            // 单轮扫描失败(如网段配置非法)不杀守护进程,下一轮再试
            Console.Error.WriteLine($"[qng] VPN 扫描轮失败: {ex.Message}");
        }
    }
    while (await timer.WaitForNextTickAsync(cts.Token));
}
catch (OperationCanceledException) when (cts.IsCancellationRequested)
{
    // 等待下一个周期时收到 Ctrl+C
}

Console.WriteLine("[qng] 正在停止…");
await runtime.StopAsync();
Console.WriteLine("[qng] 已退出");
return 0;
