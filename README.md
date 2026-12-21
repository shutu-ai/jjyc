# 青鸟 (qingniao)

去中心化 Windows 远控:每台机器运行一个守护进程,通过 yggdrasil(VPN overlay)与 mDNS(局域网发现)
自动组网,互相发现并注入 peer,形成全互联 mesh。Phase 1(M0/M1)目标是**网状连通**:
两台机器在 60 秒内自动互认,overlay 全链路可 ping。M2 在这张网上加了**串流 MVP**:
单屏查看 + 键鼠控制(端到端加密,QUIC 承载),见下方「M2 串流 MVP」章节。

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

## M2 串流 MVP(单屏查看 + 控制)

M2 在 M1 的 mesh 之上实现远程查看与控制。三个进程,各司其职:

| 进程 | 位置 | 职责 |
|------|------|------|
| `Qingniao.Service` | 被控端 | 组网守护(M1)+ 会话调度:QUIC 会话监听、信任决策、在助手与查看端之间中继帧与输入 |
| `Qingniao.SessionHelper` | 被控端(交互桌面会话内) | 桌面采集(DXGI)→ NV12 → H.264 编码,输入注入(SendInput) |
| `Qingniao.Viewer` | 主控端 | 窗口(或 `--headless` 无窗):连接、解码呈现、键鼠捕获转发、延迟计量 |

**启动顺序**:先起被控端 Service(它托管 yggdrasil、在 UDP 13381 上监听会话、就绪后打印启动横幅);
助手**不需要**手工启动——首次会话开始时由服务自动拉起、会话结束即回收,部署时把
`Qingniao.SessionHelper.exe`(+ `.dll` / `.deps.json` / `.runtimeconfig.json`)与
`Qingniao.Service.exe` 放**同一目录**即可(`dotnet build` / `dotnet run` 已自动如此——服务工程对
助手工程的引用仅用于打包;`--helper <exe>` 可改路径)。主控端再起 Viewer。

数据路径(方向规范):助手采集编码 → 服务中继(QUIC,每帧一个流)→ 查看端解码呈现;
键鼠反向:查看端 → 服务 → 助手注入。屏幕内容与键鼠事件全程端到端加密(Noise_XX mutual,
应用层,不信任 yggdrasil 的逐跳加密);M2 数据全走服务代理(自适应码率与 P2P 直连属 M4/M3)。

### 单机快速上手

```powershell
dotnet build Qingniao.sln
# 被控端(仓库根;TUN 模式需管理员。yggdrasilHeadless=true 可免管理员,但本机没有 TUN 网卡、
# overlay 地址不可路由——诊断时查看端目标改填 127.0.0.1 或本机 LAN 地址)
dotnet run --project src/Qingniao.Service -- --config configs/sample.json
# 横幅记下两行:[qng] 本机地址: <overlay IPv6> 与 [qng] 本机指纹: <16 位十六进制>
dotnet run --project src/Qingniao.Viewer      # 主控端窗口
```

窗口用法:目标输入填被控端的 **overlay 地址**(横幅 `[qng] 本机地址:`;也接受节点名或 IPv4,
可带 `:端口`,省略 = 13381),指纹框填它的 **本机指纹**,点「连接」。首次连接被控端控制台会询问
是否信任(见下节)。连上后**点一下渲染区**取得键鼠;状态条显示指纹对(本机 ⇄ 对端)、输入响应
RTT 的 P50 / P95 与呈现帧率;「断开」按钮或关窗结束会话,被控端日志回到 `[session] 状态:Active → Idle`。
`dotnet run` 启动窗口时会伴随一个控制台窗口(`OutputType=Exe`,`--headless` 的结果要进标准输出,MVP 形态)。

服务命令行参数(M2 新增部分;`--config` / `--scan-interval` 沿用 M1):

| 参数 | 默认 | 说明 |
|------|------|------|
| `--trust-list <path>` | `<身份目录>\trust-list.json` | 信任设备列表文件路径 |
| `--helper <exe>` | 服务 exe 同目录的 `Qingniao.SessionHelper.exe` | 会话助手程序路径 |
| `--listen <ip>` | `[::]`(yggdrasil overlay 是 IPv6) | 会话(QUIC)监听地址 |
| `--service` | — | M3 的 Windows 服务形态,M2 传入即报错退出 |

服务退出码:0 正常停止;1 启动失败(节点身份不可用、yggdrasil 未就绪、会话调度故障等);
2 参数或配置非法(配置文件非法、信任列表文件损坏等,均 fail-closed 拒绝启动)。

### 防火墙预置(SessionPort UDP 13381)

被控端的会话监听是 **UDP 13381**(QUIC)。Windows 防火墙默认(Public 档)对未放行程序的
**入站 UDP 静默丢弃**(2026-12-17 M1.5 实验实证)——不预置时主控端只会一直连接超时,没有任何报错。
在**被控机**上以管理员执行一次(程序路径 = 服务 exe 实际运行路径;`dotnet run` 时就是
`src\Qingniao.Service\bin\Debug\net10.0\Qingniao.Service.exe`,本机 netstat 实证 UDP 13381 的归属进程是该 exe):

```powershell
netsh advfirewall firewall add rule name="qingniao-session" dir=in action=allow program="<服务exe的绝对路径>" protocol=udp localport=13381 profile=any
```

回滚(按名删除):

```powershell
netsh advfirewall firewall delete rule name="qingniao-session"
```

> 注:改过配置里的 `sessionPort` 则 `localport` 跟着改。mesh 监听 **TCP 13371**(yggdrasil)与
> mDNS **UDP 5353** 的防火墙前置沿用前文 M1 runbook 的「防火墙前置一步」(两台机器都要);
> admin **13372** 只监听 127.0.0.1,无需放行。主控端只发起连接(出站),不需要入站规则。

### 指纹显示与首次信任流程

每台机器有一个应用层节点身份(Ed25519 + X25519,文件为身份目录内的 `app-identity.keys`,
严格 ACL;损坏 fail-closed 拒绝启动,绝不自动重生成)。指纹 = 公钥哈希前 16 位十六进制(小写),
是公开标识,可放心互换;**互换走带外**(口头 / 截图),这是信任的锚点。

- **被控端指纹**在服务启动横幅:`[qng] 本机指纹: <16 位十六进制>(查看端须核对此指纹…)`。
- **主控端(查看端)指纹**:`--headless` 首行输出「本机指纹 …」;窗口在状态条「本机」一侧显示
  (连接前就会显示)。查看端身份默认落 `%LocalAppData%\Qingniao\identity`(`--identity-dir` 可改);
  换目录 = 换新身份,被控端会当作新设备重新询问。
- **查看端 → 被控端**:把被控端指纹填进窗口指纹框或 `--fingerprint`(16 位十六进制,大小写均可)。
  这是握手层固定核对的**对端期望指纹**——不匹配立即失败,没有查看端侧的「首次信任」。

**被控端 → 查看端**(是否允许对方查看 / 控制本机)由信任列表决定,三种情况:

| 查看端指纹状态 | 行为 |
|------|------|
| 不在列表(未知) | 被控端**控制台**弹「信任询问」(设备指纹 + 拟记名称),输入 `Y` 允许、`N` 拒绝,**60 秒**无应答视为拒绝;批准即写进 `trust-list.json`(显示名默认 `设备-<指纹前 8 位>`),下次不再询问;`N` / 超时只断开这一次,**不落盘**(拒绝 ≠ 拉黑) |
| `trusted`(受信) | 直接进会话 |
| `denied`(拉黑) | 握手层立即断开,不询问 |

无人值守场景请首连前**预置信任**——手写 `%ProgramData%\Qingniao\identity\trust-list.json`
(`--trust-list` 可改路径;文件损坏时服务拒绝启动,不会当作全部未知继续运行):

```json
{
  "version": 1,
  "trusted": [
    { "fingerprint": "<主控端的 16 位指纹>", "displayName": "主控机" }
  ]
}
```

> 注:`version` 必须为 1;要拉黑某设备,把它移进 `"denied"` 数组(同一指纹不得同时出现在两表)。
> 手改文件在服务重启后生效(不做热重载)。yggdrasil 身份(决定 overlay 地址)与这个应用层身份
> 同在 `%ProgramData%\Qingniao\identity`,备份方式见前文「身份与备份」。

### 无窗延迟复测(--headless)

窗口之外,查看端提供无窗复测入口,把 M2 验收的各列测得值打到标准输出(不建窗口、不呈现):

```powershell
dotnet run --project src/Qingniao.Viewer -- --headless --address <overlay 地址或节点名> --fingerprint <被控端指纹> --seconds 30
```

| 参数 | 默认 | 说明 |
|------|------|------|
| `--headless` | (必填,须是第一个参数) | 无窗复测开关 |
| `--address <addr[:端口]>` | 必填 | overlay 地址 / 节点名 / IPv4(节点名经系统 DNS 解析) |
| `--fingerprint <16 位十六进制>` | 必填 | 被控端指纹(握手契约;见被控端横幅「本机指纹」) |
| `--port <端口>` | `13381` | 会话端口 |
| `--seconds <秒>` | `30` | 会话时长(上限 86400) |
| `--probe-ms <毫秒>` | `250` | 输入探测间隔(上限 60000) |
| `--identity-dir <目录>` | `%LocalAppData%\Qingniao\identity` | 查看端身份目录 |

退出码:**0** = 跑满时长;**1** = 提前结束、连接失败,或 Ctrl+C 取消(取消不出测量结果);
**2** = 参数错误。输出各列的口径(只有测量,没有阈值):

- **输入响应 RTT**(查看端时钟,P50 / P95 / P99):每 `--probe-ms` 发一个**空输入批次**、计应答回环——
  覆盖网络 + 服务 / 助手中继全程,**不含**按键注入与视觉响应,数值天然小于 glass-to-glass;
- **查看端呈现段**:无窗模式 = 解码段(解出即释放);
- **帧间隔**:发送端域(相邻帧 captureTicks 之差);
- **网络 RTT(ping)**:M2 控制协议没有 ping / pong 载体,**不测得**(输出明确标注);
- **帧率**:无窗输出的是**解码**帧率;真实呈现帧率以窗口状态条为准。

### 双机 runbook(LAN,验收时执行)

前置条件(两侧一致,别混搭):

- 两台同网段 Windows 真机;`.NET 10 SDK` + `tools/yggdrasil/` 就位(自备方式见前文 I2 节)。
  被控机若不想装 SDK:`dotnet publish -c Release` 出框架依赖发布、把输出目录拷过去,目标机只需
  .NET 10 **运行时**(已实测方式:`dotnet publish src/Qingniao.Service -c Release -r win-x64 --self-contained true`,
  输出含 Service 与 SessionHelper 双自包含 exe 及内置运行时,目标机免 .NET;2026-12-21 双机验收即用此方式,冒烟通过)。
- **两侧都用默认配置(TUN 模式,管理员终端)**:mDNS 组网沿用 M1,查看端以 overlay 地址连接。
  `yggdrasilHeadless: true`(IfName:none)免管理员,但本机没有 TUN 网卡、overlay 地址不可路由
  (单机诊断用,目标改填 127.0.0.1 / 本机 LAN 地址)——双机验收别一侧 TUN 一侧 headless。
- 被控机已做「防火墙预置」(UDP 13381)+ 两机都过了 M1 的防火墙一步(TCP 13371 / UDP 5353)。

步骤:

1. **被控机**(管理员):`dotnet run --project src/Qingniao.Service -- --config configs/sample.json`;
   记横幅的 `[qng] 本机地址:`(给主控机当目标)与 `[qng] 本机指纹:`(给主控机核对)。
2. **主控机**(管理员):同样起一个 Service 实例(它需要自己的 yggdrasil 才有 overlay 路由);
   60 秒内两机日志各出现 `[qng] 已添加 tcp://<对方 IPv4>:13371 (mdns)`(M1 验收断言 1)。
   注意 mesh 对等(yggdrasil 层)与会话访问(信任列表)是两层——能 peer 不等于能看屏幕。
3. **指纹互换(带外)**:主控机把被控机横幅指纹抄进查看端指纹框;被控机把主控机查看端指纹
   (窗口状态条「本机」一侧,或 `--headless` 首行)预置进 `trust-list.json`,或留着走下一步的首次弹窗。
4. **连接**:**主控机** `dotnet run --project src/Qingniao.Viewer`,目标填被控机 overlay 地址、
   指纹框填被控机指纹,点「连接」。首次连接被控机**控制台**会弹信任询问——核对弹窗里的指纹与
   你手里的主控机指纹一致后 `Y`;60 秒无应答视为拒绝。连上后点渲染区取得键鼠。
5. **无窗复测**(主控机):`dotnet run --project src/Qingniao.Viewer -- --headless --address <被控机 overlay 地址> --fingerprint <被控机指纹> --seconds 30`,按上文口径记录各列。
6. **收尾**:窗口点「断开」或关窗;被控机日志出现 `[session] 状态:Active → Idle`,助手进程随之退出,可再连。

**glass-to-glass 手工测量**(输入响应 RTT 不含视觉响应,端到端延迟只能这么量):

1. 两台机器并排,手机以 ≥ 240 fps 拍摄,画面同时拍到被控机与主控机的显示器。
2. 被控机打开记事本并聚焦;主控机窗口连上,点渲染区取得焦点。
3. 开始录像,在主控机键盘敲一个字母,停 2 秒,再敲一个;重复 5 次。
4. 逐帧回放:对每次按键,数「字符出现在被控机屏」到「同一字符出现在主控机屏」之间的帧数,
   除以录制帧率即 glass-to-glass 毫秒。记 5 次的 P50 / 最大值,并注明显示器刷新率与录制帧率。
5. 同一场景再跑一次 `--headless … --seconds 30`,把输入响应 RTT 的 P50 / P95 与手工值并排记录。
   手工值包含两块屏幕的显示延迟与摄像机采样误差,会比输入响应 RTT 大——这是口径差异,不是故障。

### 已知边界(M2 如实清单)

- **锁屏画面不可见(M3)**:锁屏 / UAC 安全桌面时采集超时——M2 只保证会话不崩、解锁后恢复出帧;
  锁屏期间主控端看不到画面。锁屏 / UAC 注入通道是 M3 交付物。
- **IME 输入不可用**:渲染区是 HwndHost 承载的子窗口,在 WPF 空域之外、没有输入法上下文;
  只转发扫描码,中文输入到被控端不可用(协议已有 UnicodeText 事件,输入法桥属后续)。
- **键盘逃逸债**:Tab / 方向键等导航键被渲染区吞掉(主控机窗口内键盘导航不可用);渲染区焦点时
  按住一个键后 Alt+Tab 离开,被控端该键会保持按下,直到下一次同样的按下抬起(MVP 未处理)。
- **助手日志丢失**:助手被服务拉起时没有控制台、标准流被丢弃——采集 / 编码失败只能从服务日志的
  `[session] 会话结束:… (helperReported …)` 原因与查看端的结束原因侧面看。
- **输入响应 RTT 的口径**:量的是空批次应答回环(网络 + 服务 / 助手中继),不含注入与视觉响应;
  端到端延迟请走 runbook 的 glass-to-glass 手工测量。
- **网络 RTT 无载体**:M2 控制协议没有 ping / pong,M2-L 的「网络 RTT」列留空。
- **渲染区拉伸不保宽高比**:窗口比例 ≠ 桌面比例时画面变形(M2 不做缩放 / 裁剪)。
- **首次信任弹窗在服务控制台**:Y / N、60 秒超时默认拒绝;服务以控制台形态运行,M3 换托盘。
  无人值守首连请预置 `trust-list.json`(上文)。
- **拒绝不落盘**:`N` / 超时只断开本次连接;要持久拉黑必须显式写 `denied` 数组。
- **软编兜底路径**:被控端编码器经 MFTEnumEx 无过滤硬件枚举、激活后按 NV12→H264 协商;
  硬件候选全败或本机没有硬编时,**自动**退到内置软编 `H264 Encoder MFT`(CPU 回读路径,
  帧率低于硬编,同分辨率下流畅度下降)。自动进行、无需配置;当前用哪路编码没有直接日志
  (助手 stdout 丢失,见上),可先用 SelfCheck 的 `gpu-encoder` 项了解机器能力。
  编码默认 30 fps / 8 Mbps(采集主显示器原生分辨率)。

## 项目结构

```
src/
  Qingniao.Core/         共用核心:MeshConfig、节点身份、采集(NV12)、MF 编码、日志、会话加密与传输
  Qingniao.Mesh/         yggdrasil 子进程托管、身份密钥存储、admin socket 客户端
  Qingniao.LinkManager/  mDNS 通告/发现、CIDR 扫描、peer 注入编排
  Qingniao.Service/      被控端服务:组网守护(MeshRuntime)+ 会话调度 / 信任决策 / 助手管道(Session、Ipc)
  Qingniao.SessionHelper/ 会话助手(被控端交互会话内:桌面采集 + 编码 + 输入注入)
  Qingniao.Viewer/       主控端 WPF 壳(窗口、HwndHost 渲染区、键鼠捕获、无窗复测入口)
  Qingniao.ViewerCore/   主控端核心(与窗口/无窗共用):连接、解码呈现、延迟计量、输入桥
  Qingniao.SelfCheck/    环境自检 CLI(五项检查)
tests/                   对应单元/集成测试(Category=Live 为真机用例)
configs/sample.json      示例配置
tools/yggdrasil/         yggdrasil 运行时(外部依赖,勿改动)
```
