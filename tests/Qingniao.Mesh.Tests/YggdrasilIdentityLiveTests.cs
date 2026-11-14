using System.Diagnostics;
using Qingniao.Core;
using Qingniao.Mesh;

namespace Qingniao.Mesh.Tests;

/// <summary>
/// P0-1 身份持久化 Live 测试(真实 yggdrasil v0.5.15)。
/// 实证裁定:<c>IfName: none</c>(headless 路由模式)免 TUN 免管理员,admin socket/getSelf 可用,
/// 故本组 Live 用例**无需提权**即可运行(与既有 TUN 场景 Live 区分)。每个用例独立端口,防并行撞端口。
/// 唯一仍需操作者的:Windows 重启后身份保持(见 README「身份与备份」runbook,BLOCKED_ENV)。
/// </summary>
public class YggdrasilIdentityLiveTests
{
    /// <summary>定位仓库根下的真实 yggdrasil(测试 cwd 在 bin 目录,需向上回溯)。</summary>
    private static string LocateYggdrasilExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "tools", "yggdrasil", "yggdrasil.exe")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "tools", "yggdrasil", "yggdrasil.exe");
    }

    /// <summary>临时身份目录 + 真实导出工厂 + headless 宿主(独立端口)。</summary>
    private static (YggdrasilHost Host, YggdrasilKeyFile Identity) CreateHeadlessHost(
        string identityDir, string exe, int meshPort, int adminPort)
    {
        // Minor-3:参考 conf 落身份目录(ACL 受限),防崩溃遗留私钥于公共 %TEMP%
        var identity = new YggdrasilKeyFile(
            identityDir, new YggdrasilExportKeyFactory(exe, tempDirectory: identityDir).GenerateAsync);
        var config = new MeshConfig
        {
            YggdrasilExePath = exe,
            YggdrasilHeadless = true, // 免 TUN 免管理员
            MeshPort = meshPort,
            AdminPort = adminPort,
        };
        return (new YggdrasilHost(config, identity: identity), identity);
    }

    private static async Task WaitReadyAsync(YggdrasilHost host, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (host.SelfAddress is null || host.SelfKey is null)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"{what}:15s 内未就绪");
            await Task.Delay(200);
        }
    }

    // L1:Start → 记录 → Stop → Start:SelfKey/SelfAddress 逐字一致(身份持久化)
    [Fact]
    [Trait("Category", "Live")]
    public async Task Identity_DoubleStart_Stable()
    {
        var exe = LocateYggdrasilExe();
        var identityDir = Directory.CreateTempSubdirectory("qingniao-id-live-").FullName;
        var (host, identity) = CreateHeadlessHost(identityDir, exe, meshPort: 13381, adminPort: 13382);
        try
        {
            await host.StartAsync();
            await WaitReadyAsync(host, "首启");
            var firstAddress = host.SelfAddress;
            var firstKey = host.SelfKey;
            Assert.False(string.IsNullOrWhiteSpace(firstKey));
            Assert.True(File.Exists(identity.FilePath), "首启后身份密钥未落盘");
            Assert.Contains("PrivateKeyPath: " + identity.FilePath, File.ReadAllText(Path.Combine(
                Path.GetDirectoryName(exe)!, "qingniao-ygg.conf")));

            await host.StopAsync();
            await host.StartAsync(); // 二次启动:复用密钥文件,身份不得漂移
            await WaitReadyAsync(host, "二启");

            Assert.Equal(firstAddress, host.SelfAddress);
            Assert.Equal(firstKey, host.SelfKey);
            await host.StopAsync();
        }
        finally
        {
            await host.DisposeAsync();
            TryDeleteDir(identityDir);
        }
    }

    // L2:杀真实子进程 → 看门狗重启 → SelfKey 不变
    [Fact]
    [Trait("Category", "Live")]
    public async Task Identity_WatchdogRestart_Stable()
    {
        var exe = LocateYggdrasilExe();
        var identityDir = Directory.CreateTempSubdirectory("qingniao-id-live-").FullName;
        var (host, identity) = CreateHeadlessHost(identityDir, exe, meshPort: 13391, adminPort: 13392);
        try
        {
            await host.StartAsync();
            await WaitReadyAsync(host, "首启");
            var firstKey = host.SelfKey;
            var firstId = host.CurrentProcessId;
            Assert.True(firstId > 0);
            Assert.True(File.Exists(identity.FilePath));

            Process.GetProcessById(firstId!.Value).Kill(entireProcessTree: true);

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (host.CurrentProcessId is null || host.CurrentProcessId == firstId || host.SelfAddress is null)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("看门狗 15s 内未恢复子进程");
                await Task.Delay(200);
            }

            Assert.NotEqual(firstId.Value, host.CurrentProcessId);
            Assert.Equal(firstKey, host.SelfKey); // 重启后身份不变
            await host.StopAsync();
        }
        finally
        {
            await host.DisposeAsync();
            TryDeleteDir(identityDir);
        }
    }

    // L3:genconf/exportkey 工厂 → 合法 PEM → conf(PrivateKeyPath)离线 -publickey 两次一致
    [Fact]
    [Trait("Category", "Live")]
    public async Task GenconfFactory_RealExe_OfflineKeyStable()
    {
        var exe = LocateYggdrasilExe();
        var dir = Directory.CreateTempSubdirectory("qingniao-id-live-").FullName;
        try
        {
            var pem = await new YggdrasilExportKeyFactory(exe).GenerateAsync(CancellationToken.None);

            Assert.StartsWith("-----BEGIN PRIVATE KEY-----", pem.Trim());
            YggdrasilKeyFile.NormalizePem(pem, dir); // fail-closed 校验必须通过(模板/长度)

            var keyPath = Path.Combine(dir, "yggdrasil.key");
            File.WriteAllText(keyPath, pem);
            var confPath = Path.Combine(dir, "probe.conf");
            File.WriteAllText(confPath, YggdrasilConfigWriter.Generate(
                new MeshConfig { YggdrasilHeadless = true }, keyPath));

            var first = await YggdrasilKeyFile.QueryPublicKeyHexAsync(exe, confPath, CancellationToken.None);
            var second = await YggdrasilKeyFile.QueryPublicKeyHexAsync(exe, confPath, CancellationToken.None);
            Assert.Equal(64, first.Length);
            Assert.Equal(first, second); // 同一身份 → 离线公钥稳定
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
            // 句柄释放竞态:临时目录留给系统回收,不打断测试本体异常
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
