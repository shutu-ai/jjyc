// 信任管理界面(M3A-T12)视图模型与窗口绑定测试:列表加载(受信 / 拉黑两列拆分)、撤销二次确认后才调用命令、
// 解除拉黑、改名(空白拒绝)、服务不可达禁用态(提示 + 动作禁用)、单飞闸、撤销确认文案含裁定句
// 「撤销立即生效:新连接被拒,正在进行的会话被终止」。全部经注入假命令客户端驱动,不碰 WPF 运行期 / 管道;
// 窗口仅做绑定防回归(专用 STA 线程构造,不显示窗口;与 T11 的 DeviceListPage 绑定测试同法)。
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using Qingniao.Core.Logging;
using Qingniao.Viewer;
using Qingniao.Viewer.Tray;

namespace Qingniao.Tests;

[SupportedOSPlatform("windows")]
public sealed class TrustManagerViewModelTests
{
    private const string FingerprintA = "0123456789abcdef";

    private const string FingerprintB = "fedcba9876543210";

    private const string FingerprintC = "aaaaaaaaaaaaaaaa";

    private const string OwnFingerprint = "aaaa00000000aaaa";

    // ---------------------------------------------------------------- 列表加载(两列拆分)

    [Fact]
    public async Task Load_SplitsTrustedAndDeniedColumns_AndShowsOwnFingerprint()
    {
        var commands = new FakeTrustCommands
        {
            Entries =
            [
                new TrustEntryDto(FingerprintA, "办公室台式机", IsDenied: false),
                new TrustEntryDto(FingerprintB, "家用笔记本", IsDenied: false),
                new TrustEntryDto(FingerprintC, "陌生设备", IsDenied: true),
            ],
        };
        var viewModel = NewViewModel(commands);

        await viewModel.RefreshAsync();

        Assert.Equal(OwnFingerprint, viewModel.OwnFingerprintText);
        Assert.True(viewModel.ServiceAvailable);
        Assert.False(viewModel.IsBusy);
        Assert.Equal(
            ["办公室台式机", "家用笔记本"], // 受信列按名称序等值排序(Ordinal,与 T11 目录快照同口径)
            viewModel.TrustedRows.Select(row => row.DisplayName).ToArray());
        var denied = Assert.Single(viewModel.DeniedRows);
        Assert.Equal((FingerprintC, "陌生设备"), (denied.Fingerprint, denied.DisplayName));
        Assert.Contains("受信 2 台", viewModel.StatusText, StringComparison.Ordinal);
        Assert.Contains("拉黑 1 台", viewModel.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Load_EmptyLists_ShowsZeroCounts_BothColumnsStayEmpty()
    {
        var viewModel = NewViewModel(new FakeTrustCommands());

        await viewModel.RefreshAsync();

        Assert.Empty(viewModel.TrustedRows);
        Assert.Empty(viewModel.DeniedRows);
        Assert.Contains("受信 0 台", viewModel.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void OwnFingerprint_Unavailable_ShownHonestly()
    {
        var viewModel = new TrustManagerViewModel(
            new FakeTrustCommands(),
            () => null, // 身份读取失败:如实显示,不编造
            _ => Task.FromResult(true),
            action => action(),
            new RecordingLog());

        Assert.Equal("不可用", viewModel.OwnFingerprintText);
    }

    // ---------------------------------------------------------------- 服务不可达:禁用 + 提示(brief Step 1)

    [Fact]
    public async Task Load_WhenServiceUnreachable_DisablesActions_AndPrompts()
    {
        var commands = new FakeTrustCommands
        {
            ListHandler = _ => Task.FromException<IReadOnlyList<TrustEntryDto>>(
                new TrustCommandFailedException("管道 qingniao-tray-control 不存在(服务未运行)。")),
        };
        var viewModel = NewViewModel(commands);

        await viewModel.RefreshAsync();

        Assert.False(viewModel.ServiceAvailable); // 禁用态:窗口据此禁用全部管理动作
        Assert.False(viewModel.IsBusy);
        Assert.Contains("无法连接信任服务", viewModel.StatusText, StringComparison.Ordinal);
        Assert.Contains("jjyc", viewModel.StatusText, StringComparison.Ordinal); // 提示含指引
        Assert.Empty(viewModel.TrustedRows); // 无数据可显示:两列保持空,不编造
        Assert.Empty(viewModel.DeniedRows);
    }

    // ---------------------------------------------------------------- 撤销(二次确认后调用)

    [Fact]
    public async Task Revoke_Confirmed_CallsClientThenReloadsLists()
    {
        var commands = new FakeTrustCommands
        {
            Entries = [new TrustEntryDto(FingerprintA, "办公室台式机", IsDenied: false)],
        };
        var confirmations = new List<TrustRow>();
        var viewModel = NewViewModel(commands, row =>
        {
            confirmations.Add(row);
            return Task.FromResult(true);
        });
        await viewModel.RefreshAsync();
        Assert.Single(viewModel.TrustedRows);

        await viewModel.RevokeAsync(viewModel.TrustedRows[0]);

        var confirmation = Assert.Single(confirmations); // 恰一次确认,且先于命令调用(假件已记录调用序)
        Assert.Equal(FingerprintA, confirmation.Fingerprint);
        Assert.Equal([FingerprintA], commands.Revoked);
        Assert.Empty(viewModel.TrustedRows); // 命令后重载:受信列清空
        Assert.Equal(FingerprintA, viewModel.DeniedRows.Single().Fingerprint); // → 拉黑列
        Assert.True(viewModel.ServiceAvailable);
    }

    [Fact]
    public async Task Revoke_Declined_DoesNotCallClient_AndSaysCancelled()
    {
        var commands = new FakeTrustCommands
        {
            Entries = [new TrustEntryDto(FingerprintA, "办公室台式机", IsDenied: false)],
        };
        var viewModel = NewViewModel(commands, _ => Task.FromResult(false));
        await viewModel.RefreshAsync();

        await viewModel.RevokeAsync(viewModel.TrustedRows[0]);

        Assert.Empty(commands.Revoked); // 未确认:绝不调用服务端命令
        Assert.Single(viewModel.TrustedRows); // 列表原样
        Assert.Contains("已取消", viewModel.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void RevokeConfirmText_SaysImmediateEffect_MatchingControllerMandate()
    {
        // 裁定文案(审批修订语义,T7 revoke = 立即生效 + 活动会话终止):确认框必须逐字呈现
        var text = TrustManagerViewModel.RevokeConfirmText(new TrustRow(FingerprintA, "办公室台式机", IsDenied: false));

        Assert.Contains(TrustManagerViewModel.RevokeEffectiveCopy, text, StringComparison.Ordinal);
        Assert.Contains("撤销立即生效:新连接被拒,正在进行的会话被终止", text, StringComparison.Ordinal);
        Assert.Contains("办公室台式机", text, StringComparison.Ordinal);
        Assert.Contains(FingerprintA, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Revoke_ServerRejects_ShowsErrorHonestly_WithoutStateChange()
    {
        var commands = new FakeTrustCommands
        {
            Entries = [new TrustEntryDto(FingerprintA, "pc", IsDenied: false)],
            RevokeHandler = _ => Task.FromException(
                new TrustCommandFailedException("服务端拒绝:信任列表中没有该指纹:zzzzzzzzzzzzzzzz")),
        };
        var viewModel = NewViewModel(commands);
        await viewModel.RefreshAsync();

        await viewModel.RevokeAsync(viewModel.TrustedRows[0]);

        Assert.Contains("服务端拒绝", viewModel.StatusText, StringComparison.Ordinal); // 服务端 error 的 message 原样可见
        Assert.Single(viewModel.TrustedRows); // 失败不静默改列表
        Assert.Empty(commands.Revoked);
        Assert.True(viewModel.ServiceAvailable); // 语义拒绝不是服务不可达:不禁用
    }

    // ---------------------------------------------------------------- 解除拉黑(→ 未知)

    [Fact]
    public async Task Undeny_CallsClientThenReloads_SaysBackoffCleared()
    {
        var commands = new FakeTrustCommands
        {
            Entries = [new TrustEntryDto(FingerprintB, "陌生设备", IsDenied: true)],
        };
        var viewModel = NewViewModel(commands);
        await viewModel.RefreshAsync();
        Assert.Single(viewModel.DeniedRows);

        await viewModel.UndenyAsync(viewModel.DeniedRows[0]);

        Assert.Equal([FingerprintB], commands.Undenied);
        Assert.Empty(viewModel.DeniedRows); // 重载后拉黑列空(→ 未知,不进受信列)
        Assert.Empty(viewModel.TrustedRows);
        Assert.Contains("解除拉黑", viewModel.StatusText, StringComparison.Ordinal);
        Assert.Contains("退避", viewModel.StatusText, StringComparison.Ordinal); // R12 口径可见
    }

    // ---------------------------------------------------------------- 改名(绝不创建受信)

    [Fact]
    public async Task Rename_WithValidName_CallsClientThenReloads()
    {
        var commands = new FakeTrustCommands
        {
            Entries = [new TrustEntryDto(FingerprintA, "旧名", IsDenied: false)],
        };
        var viewModel = NewViewModel(commands);
        await viewModel.RefreshAsync();

        await viewModel.RenameAsync(viewModel.TrustedRows[0], "办公室-PC");

        Assert.Equal([(FingerprintA, "办公室-PC")], commands.Renamed);
        Assert.Equal("办公室-PC", viewModel.TrustedRows.Single().DisplayName); // 重载后新名可见
        Assert.Single(viewModel.TrustedRows); // 改名不迁移、不创建:仍在受信列
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Rename_BlankName_RefusesWithoutCalling(string displayName)
    {
        var commands = new FakeTrustCommands
        {
            Entries = [new TrustEntryDto(FingerprintA, "旧名", IsDenied: false)],
        };
        var viewModel = NewViewModel(commands);
        await viewModel.RefreshAsync();

        await viewModel.RenameAsync(viewModel.TrustedRows[0], displayName);

        Assert.Empty(commands.Renamed); // 空白名:客户端先拒,不劳服务端
        Assert.Equal("旧名", viewModel.TrustedRows.Single().DisplayName);
        Assert.Contains("显示名", viewModel.StatusText, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 单飞闸(同一时刻一次操作)

    [Fact]
    public async Task Operations_AreSingleFlight_SecondCallWhileBusyIsIgnored()
    {
        var commands = new FakeTrustCommands();
        var gate = new TaskCompletionSource<IReadOnlyList<TrustEntryDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        commands.ListHandler = _ => gate.Task;
        var viewModel = NewViewModel(commands);

        var first = viewModel.RefreshAsync(); // 在途:假件的门未开,操作挂起
        Assert.True(viewModel.IsBusy);

        await viewModel.RefreshAsync(); // 第二个调用被闸拒绝,立即返回
        Assert.Equal(1, commands.ListCalls);

        gate.SetResult([]);
        await first;
        Assert.False(viewModel.IsBusy);
        Assert.Equal(1, commands.ListCalls); // 结束后不重入
    }

    // ---------------------------------------------------------------- 窗口绑定防回归(ItemsSource)

    [Fact]
    public void TrustManagerWindow_ListsAreBoundToViewModelRows_BindingCannotSilentlyRegress()
    {
        // 无窗构造信任管理窗口(专用 STA 线程,不显示任何窗口),直接检视两个 ListView 的 ItemsSource 绑定:
        // 两列整列不可用的回归(漏绑 TrustedRows / DeniedRows)在编译期与运行期都不可见,必须显式守住
        var (trustedBinding, deniedBinding) = OnSta(() =>
        {
            var window = new TrustManagerWindow(new TrustManagerContext(
                Commands: new FakeTrustCommands(),
                OwnFingerprint: () => OwnFingerprint,
                Log: new RecordingLog()));
            return (
                System.Windows.Data.BindingOperations.GetBinding(window.TrustedList, ListView.ItemsSourceProperty),
                System.Windows.Data.BindingOperations.GetBinding(window.DeniedList, ListView.ItemsSourceProperty));
        });

        Assert.NotNull(trustedBinding);
        Assert.Equal(nameof(TrustManagerViewModel.TrustedRows), trustedBinding.Path.Path);
        Assert.NotNull(deniedBinding);
        Assert.Equal(nameof(TrustManagerViewModel.DeniedRows), deniedBinding.Path.Path);
    }

    /// <summary>专用 STA 线程上执行(创建 WPF 依赖对象需要);不进消息循环、不显示窗口。</summary>
    private static T OnSta<T>(Func<T> action)
    {
        var result = default(T);
        var thread = new Thread(() => result = action());
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "STA 线程超时(信任管理窗口构造不应挂起)。");
        return result!;
    }

    // ---------------------------------------------------------------- 装配

    private static TrustManagerViewModel NewViewModel(
        FakeTrustCommands commands,
        Func<TrustRow, Task<bool>>? confirm = null) =>
        new(
            commands,
            () => OwnFingerprint,
            confirm ?? (_ => Task.FromResult(true)),
            action => action(), // 测试:同步归队(无 Dispatcher),状态断言确定性成立
            new RecordingLog());
}

/// <summary>信任管理命令的假客户端:记录每次调用并按脚本应答;可注入失败(不可达 / 服务端拒绝)。</summary>
internal sealed class FakeTrustCommands : ITrustCommandClient
{
    private readonly object _gate = new();

    /// <summary>当前信任条目(命令成功后按服务端语义就地迁移,重载即见)。</summary>
    public List<TrustEntryDto> Entries { get; set; } = [];

    /// <summary>列表加载缝:null = 返回 <see cref="Entries"/>;注入失败或挂起用它。</summary>
    public Func<CancellationToken, Task<IReadOnlyList<TrustEntryDto>>>? ListHandler { get; set; }

    /// <summary>撤销缝:先于记账引发;注入失败用它。</summary>
    public Func<string, Task>? RevokeHandler { get; set; }

    public List<string> Revoked { get; } = [];

    public List<string> Undenied { get; } = [];

    public List<(string Fingerprint, string DisplayName)> Renamed { get; } = [];

    public ServiceStatusDto? Status { get; set; } = new ServiceStatusDto(null, null, SessionActive: false);

    public int ListCalls { get; private set; }

    public Task<ServiceStatusDto> QueryStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Status ?? throw new TrustCommandFailedException("状态查询未在此假件配置。"));

    public async Task<IReadOnlyList<TrustEntryDto>> ListAsync(CancellationToken cancellationToken = default)
    {
        ListCalls++;
        if (ListHandler is { } handler)
            return await handler(cancellationToken);

        lock (_gate)
            return [.. Entries];
    }

    public async Task RevokeAsync(string fingerprint, CancellationToken cancellationToken = default)
    {
        if (RevokeHandler is { } handler)
            await handler(fingerprint);

        lock (_gate)
            Revoked.Add(fingerprint);
        Move(fingerprint, denied: true); // 模拟服务端语义:trusted → denied
    }

    public Task UndenyAsync(string fingerprint, CancellationToken cancellationToken = default)
    {
        Undenied.Add(fingerprint);
        Remove(fingerprint); // 模拟服务端语义:denied → 未知(不进受信)
        return Task.CompletedTask;
    }

    public Task RenameAsync(string fingerprint, string displayName, CancellationToken cancellationToken = default)
    {
        Renamed.Add((fingerprint, displayName));
        Rename(fingerprint, displayName); // 模拟服务端语义:仅受信条目改名
        return Task.CompletedTask;
    }

    private void Move(string fingerprint, bool denied)
    {
        lock (_gate)
        {
            var entry = Entries.FirstOrDefault(item => item.Fingerprint == fingerprint);
            if (entry is null)
                return;
            Entries.Remove(entry);
            if (denied)
                Entries.Add(new TrustEntryDto(entry.Fingerprint, entry.DisplayName, IsDenied: true));
        }
    }

    private void Remove(string fingerprint)
    {
        lock (_gate)
            Entries.RemoveAll(item => item.Fingerprint == fingerprint);
    }

    private void Rename(string fingerprint, string displayName)
    {
        lock (_gate)
        {
            var index = Entries.FindIndex(item => item.Fingerprint == fingerprint && !item.IsDenied);
            if (index >= 0)
                Entries[index] = new TrustEntryDto(fingerprint, displayName, IsDenied: false);
        }
    }
}
