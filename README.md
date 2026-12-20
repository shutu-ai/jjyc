# 青鸟 (qingniao)

去中心化 Windows 远控:每台机器运行一个守护进程,通过 yggdrasil(VPN overlay)与 mDNS(局域网发现)
自动组网,互相发现并注入 peer,形成全互联 mesh。Phase 1(M0/M1)目标是**网状连通**:
两台机器在 60 秒内自动互认,overlay 全链路可 ping。

## 快速开始

前置条件:

- Windows 10/11(x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- `tools/yggdrasil/` 已就位:`yggdrasil.exe`、`yggdrasilctl.exe`、`wintun.dll`
  (`tools/` 被 .gitignore 排除,新克隆的仓库**不含**这三个文件,按下节自备。
  yggdrasil 需要管理员权限安装 wintun 虚拟网卡)
- **以管理员身份运行**终端(daemon 会拉起 yggdrasil 并监听本机 admin socket)

### 自备 yggdrasil 二进制(I2)

`tools/` 被 .gitignore 排除,新克隆的仓库没有 yggdrasil,需一次性自备(以下以官方
yggdrasil-network GitHub Releases 的 **v0.5.15 x64 MSI** 验证,其他版本未测):

```powershell
winget install 7zip.7zip            # 仅用于解包 MSI
# 从官方 Releases 下载 yggdrasil-0.5.15-x64.msi,然后:
7z x yggdrasil-0.5.15-x64.msi -o<解包目录>
# 把解包结果中的三个文件复制到仓库根的 tools/yggdrasil/(目录不存在则先创建):
copy <解包目录>\yggdrasil.exe   tools\yggdrasil\
copy <解包目录>\yggdrasilctl.exe tools\yggdrasil\
copy <解包目录>\wintun.dll      tools\yggdrasil\
```

运行守护进程(仓库根目录):

```powershell
dotnet run --project src/Qingniao.Service -- --config configs/sample.json
```

启动后它会:

1. 托管 yggdrasil 子进程(意外退出按指数退避自动重启);
2. 通过 mDNS(`_qingniao._udp.local`)向局域网通告自己,并发现其他节点;
3. 按 `--scan-interval`(默认 30 秒,立即先跑一轮)对 `vpnCidrs` 网段做 TCP 存活扫描;
4. 发现的节点(来源 `mdns` 或 `vpn`)经编排器幂等注入 yggdrasil(`addPeer`),
   成功时打印 `[qng] 已添加 tcp://<ip>:13371 (来源)`。

`Ctrl+C` 优雅停止:停 mDNS(发 goodbye)→ 杀 yggdrasil → 退出。

退出码(M3):0 正常停止;1 启动失败(yggdrasil/admin 未就绪等);2 参数或配置非法
(与 SelfCheck 的文档口径一致)。

参数:

| 参数 | 默认 | 说明 |
|------|------|------|
| `--config <path>` | `configs/sample.json` | 配置文件路径(缺文件回落默认值) |
| `--scan-interval <sec>` | `30` | VPN 网段扫描间隔(秒,≥1) |

配置(`configs/sample.json`,与 `MeshConfig` 一一对应):

```json
{
  "meshPort": 13371,          // 本机 mesh 监听端口
  "adminPort": 13372,         // 本机 yggdrasil admin socket 端口
  "vpnCidrs": [],             // 要扫描的 VPN 网段,如 ["10.66.0.0/24"] 或对端 "/32"
  "yggdrasilExePath": "tools/yggdrasil/yggdrasil.exe",
  "bandwidthEndpoint": null,  // 自检测速端点(可选,未配置则自检用网卡链路速率)
  "identityDir": null,        // 节点身份目录(可选;null = %ProgramData%\\Qingniao\\identity)
  "yggdrasilHeadless": false  // true = IfName: none(headless 路由,免 TUN 免管理员,仅测试/特殊部署)
}
```

Phase 1 为 IPv4-only:mDNS 候选中的 IPv6 地址会在接线处直接丢弃。

## 环境自检

```powershell
dotnet run --project src/Qingniao.SelfCheck                       # 人读报告(默认读 configs/sample.json)
dotnet run --project src/Qingniao.SelfCheck -- --json             # JSON 输出
dotnet run --project src/Qingniao.SelfCheck -- --only nat         # 只跑一项
dotnet run --project src/Qingniao.SelfCheck -- --config <path>    # 指定配置
```

五项检查:ipv6、nat、gpu-encoder、vpn-reachability、bandwidth。退出码:全 Pass=0;有 Warn/Unknown=1;有 Fail=2。

> 注:未配置 `vpnCidrs` 时 `vpn-reachability` 显示 **UNKNOWN(未配置 VPN 网段)属预期**,
> 不是故障 —— 填入网段后该项才会真实探测。

## 测试

```powershell
dotnet test --filter Category!=Live    # 全部单元/集成测试(Live 用例需真机环境,单跑)
```

## 真机验收 runbook(M1 验收,Live)

需要:**两台同网段的 Windows 真机(A 与 B)+ 一台 VPN 内机器**(VPN 内机器用于断言 1 的
`(vpn)` 变体与下方 `VpnCidrs` 配置说明),两台都装好 .NET 10 SDK 与 `tools/yggdrasil/`,
且以**管理员身份**运行终端。以下每台机器各执行一遍:

```powershell
# 机器 A 与机器 B(同一 LAN,或 B 在 VPN 内时用 VpnCidrs 指向)
dotnet run --project src/Qingniao.Service -- --config configs/sample.json   # 管理员权限运行
# 机器 A 的 sample.json 若走 VPN 发现:VpnCidrs = ["<B 的 VPN IPv4>/32"]
dotnet run --project src/Qingniao.SelfCheck
```

防火墙前置一步(I3):两台机器都放行 **UDP 5353**(mDNS,入站);daemon 首次启动时
Windows 防火墙会弹窗询问放行 **13371**(mesh 监听),选择允许。不放行 5353 时,
A 会**静默地**永远看不到 B(无任何报错)。

验收断言:

1. **mDNS 发现**:60 秒内 A 的日志出现 `[qng] 已添加 tcp://<B 的 IPv4>:13371 (mdns)`
   (VPN 扫描场景为 `(vpn)`)。
2. **admin 通路**:A 上执行
   `tools\yggdrasil\yggdrasilctl.exe -endpoint=tcp://127.0.0.1:13372 getPeers`
   列出 B 的公钥与端点;B 上反向同理(应看到 A)。
3. **自检报告**:A 的 SelfCheck 一页报告五项检查全部非 UNKNOWN,且结论与真机实情一致
   (若刻意未配 `vpnCidrs`,该项 UNKNOWN 属预期,见上文说明)。
4. **overlay 全链路**:B 侧 `ping <A 的 SelfAddress>`(SelfAddress 见 A 启动日志的
   `[qng] 本机地址:` 一行,也可用
   `tools\yggdrasil\yggdrasilctl.exe -endpoint=tcp://127.0.0.1:13372 getSelf` 查看)可通。

## Phase 1 安全态势(I6)

Phase 1 的 mesh 是"先通后严"的裸网:yggdrasil 的 mesh 监听是 `0.0.0.0:13371` 且
`AllowedPublicKeys` 为空——**任何能路由到本机 13371 的主机都可以与本节点对等**;
yggdrasil 原生的组播对等(multicast peering)也处于启用状态;mDNS 会在局域网内通告
本机的主机名、IP 与端口。即:**mesh 可达 ≠ 会话可访问**——远控会话属后续阶段,届时
引入端到端加密与邀请码凭证;若节点将暴露在公网入口,必须重新审视本节(收紧
`AllowedPublicKeys` 或改为按接口监听)。

## 身份与备份(P0-1)

每台机器有一个长期 Yggdrasil 身份(决定本机 overlay 地址,对端凭它认识你)。**身份随仓库或
`tools/` 清理而丢失会破坏互信,务必按下述方式备份。**

- **密钥位置**:`%ProgramData%\Qingniao\identity\yggdrasil.key`(可用配置 `identityDir` 改指他处)。
  内容为 PKCS#8 PEM(与 `yggdrasil -exportkey` 输出同格式);守护进程生成的 yggdrasil 配置
  (`tools/yggdrasil/qingniao-ygg.conf`)**不含密钥**,只写 `PrivateKeyPath` 指向该文件。
- **首启自动生成**:`-genconf` → `-exportkey` 两步全离线(免管理员);之后进程重启、看门狗重启、
  Windows 重启全部复用同一身份。启动日志会打印 `[qng] 身份密钥: <路径>(公钥 <前16位>…)`。
- **备份 = 复制密钥文件**(就这么简单):

  ```powershell
  Copy-Item "$env:ProgramData\Qingniao\identity\yggdrasil.key" D:\backup\yggdrasil.key
  ```

- **恢复 = 首启前放回原路径**:

  ```powershell
  New-Item -ItemType Directory -Force "$env:ProgramData\Qingniao\identity" | Out-Null
  Copy-Item D:\backup\yggdrasil.key "$env:ProgramData\Qingniao\identity\yggdrasil.key"
  ```

- **PEM 互导**(`-exportkey`/`-address` 均离线可用,免管理员):

  ```powershell
  # 导出(备份互导格式;注意用 cmd 重定向避免 PowerShell 的 UTF-16 输出)
  cmd /c "tools\yggdrasil\yggdrasil.exe -useconffile tools\yggdrasil\qingniao-ygg.conf -exportkey > backup.pem"
  # 导入:把 backup.pem 存为 %ProgramData%\Qingniao\identity\yggdrasil.key(UTF-8 无 BOM)
  # 验证某备份对应的节点地址(只读,不碰身份):
  cmd /c "tools\yggdrasil\yggdrasil.exe -useconffile tools\yggdrasil\qingniao-ygg.conf -address"
  ```

- **损坏时的行为(fail-closed)**:密钥文件损坏、路径被占用或权限不可读时,守护进程**拒绝启动**
  (退出码 1)并给出含路径与原因的错误,**绝不自动删除/重生成已有身份**——自动换新身份会造成
  信任断裂(对端看到的节点地址突变)。人工恢复:从备份还原;确有把握接受新身份时,人工删除
  密钥文件后下次首启重新生成(对端需重新认识你)。
- **迁移既有身份**:机器上如有旧安装留下的 Yggdrasil 身份,先按上节 `-exportkey` 导出成 PEM,
  放到密钥位置后再首启,不要覆盖已有身份文件。

**Windows 重启身份保持验证 runbook**(单次,代理无法执行重启,标 `BLOCKED_ENV`;无法以进程重启替代):

1. 启动守护进程,记录日志中 `[qng] 身份密钥:` 行(公钥前 16 位)与 `[qng] 本机地址:` 行;
2. 正常重启 Windows;
3. 再次启动守护进程,对照两行与第 1 步逐字一致 → 身份跨重启存活(验证通过);
4. 若不一致:停止并保留现场,检查密钥文件是否仍存在/内容未变,按上文恢复流程处理。

## 项目结构

```
src/
  Qingniao.Core/        MeshConfig 与配置持久化
  Qingniao.Mesh/        yggdrasil 子进程托管、身份密钥存储、admin socket 客户端
  Qingniao.LinkManager/ mDNS 通告/发现、CIDR 扫描、peer 注入编排
  Qingniao.Service/     被控端服务:组网守护(MeshRuntime)+ 会话调度 / 信任决策 / 助手管道(Session、Ipc)
  Qingniao.SelfCheck/   环境自检 CLI(五项检查)
tests/                  对应单元/集成测试(Category=Live 为真机用例)
configs/sample.json     示例配置
tools/yggdrasil/        yggdrasil 运行时(外部依赖,勿改动)
```
