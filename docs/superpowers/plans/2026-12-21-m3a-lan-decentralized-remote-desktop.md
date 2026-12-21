# M3A LAN 去中心化远控 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** jjyc 成为 LAN 内日常可用、完全去中心化的 Windows 远程控制软件:每台电脑同时是主控与被控,自动发现、统一 GUI 一键连接、安全授权与信任管理、服务/托盘/自启/安装包齐备,TUN 不可用时 LAN 远控不失效。

**Architecture:** 会话层不动(QUIC+Noise 端点无关,M2 双机验收已证直连 LAN 拨号等效)。核心变化:①mDNS 通告从"只喂 mesh"扩展为"同时喂设备目录"(TXT 增指纹/会话端口/overlay 地址);②服务组合根解耦——yggdrasil 失效降级为 Degraded(会话+发现照常,后台重试),不再整体退出;③信任询问从服务控制台迁到交互用户 GUI(服务↔托盘命名管道,M2-H 管道 ACL 先例的交互用户变体);④查看端免指纹连接 = mDNS TXT 指纹一致性校验 + 已知设备名称钉扎(变更即拒);⑤Qingniao.Viewer 扩展为统一 GUI(设备列表 + 会话视图 + 托盘),`--service` 实装 SCM,Inno Setup 出安装包。

**Tech Stack:** 现有栈不变(C#/.NET 10、Yggdrasil v0.5.15、System.Net.Quic、Noise_XX、Makaretu.Dns.Multicast 0.27.0、Vortice、MEL.Abstractions)。新增三个小依赖(A7 各记选型理由):System.ServiceProcess.ServiceBase(SCM 宿主)、Hardcodet.NotifyIcon.Wpf(托盘)、Inno Setup 6(安装器,构建期工具)。Noise 发起方握手增免预置指纹模式(NSec 已有,零新依赖)。

**Spec:** 用户指令(2026-12-21):"M3A LAN Decentralized Remote Desktop"十条产品要求 + 九条验收目标(全文见本计划「产品要求对照」);`docs/superpowers/specs/2026-11-11-qingniao-design.md` §10(发现优先级、诚实出路)、§11(M2 行已验收,LAN 口径)、§12(UI 形态裁定:主控 WPF、被控端服务+托盘)、§13(无人值守边界)。暂停计划:`2026-12-21-m3-punch-invites-lockscreen.md`(其 T1/T2/T9 折叠为本计划 T1/T2;打洞、两档邀请码、锁屏注入继续暂停)。

## 审批记录(2026-12-21)

APPROVAL=CONDITIONAL_PASS(BASELINE=a2a741d,EXECUTION_MODE=SUBAGENT_SDD)。

六项裁定:①单进程统一 GUI=APPROVED;②Hardcodet.NotifyIcon.Wpf=APPROVED;③System.ServiceProcess.ServiceBase=APPROVED;④Inno Setup 6=APPROVED;⑤指纹校验+名称钉扎=APPROVED_WITH_REMEDIATION(首信与设备身份绑定按下述修订补强);⑥无人值守边界=分阶段批准(本期 17 任务允许暂不支持锁屏画面;完整 LAN 正式版本须解决授权锁屏远控后方可进入 M3B)。

九条修订要求已逐条补入对应任务文本(标注「审批修订」):T4(身份模型口径)、T6(授权主体)、T7(撤销语义完整化)、T8(TOFU 显式确认)、T9(会话直接交付+超时不互扰)、T11(基础操作体验)、T12(文案同步)、T13(安全边界)、T14(防火墙最小权限+身份保留)、T17 与验收矩阵 M2/M14(六方向+资源指标)。主目标:LAN 内日常可用的去中心化远控;禁止为局部指标钻牛角尖、禁止为公网功能过度设计;及时清理被替代实现与无效代码。单元测试通过不得替代真实业务验收;交付后停止,不自动启动跨 NAT 开发。

## 基线调查结论(2026-12-21,计划依据)

已核实的事实(全部有代码/验收记录出处):

1. **会话层端点无关**:`QuicSessionClient.ConnectAsync(IPEndPoint, …)` 可拨任意端点;`QuicSessionServer` 监听 `[::]:13381`(默认,`--listen` 可改)。M2 双机验收实际走 **A→B 直接 LAN 拨号(192.168.1.1:13381)**,B 侧 TUN 建立失败(公司策略阻 wintun)而会话全程可用——**"LAN 直连不经 TUN"已被真机证明**;mesh overlay 只是 IP 连通性来源之一。
2. **mDNS 已存在但只喂 mesh**:`MdnsAdvertiser` 通告 `_qingniao._udp.local`(实例名=MachineName,SRV=meshPort 13371,TXT 仅 `node=`);`MdnsDiscovery` → `PeerFound(NodeName, IPv4, Port)` → `LinkOrchestrator.TryAddPeerAsync` → yggdrasil `tcp:// addPeer`。**TXT 无指纹、无会话端口;发现结果与信任列表、会话层零关联**。已知库限制:同一实例 Stop→Start 静默失效(须重建实例);网卡变更重建列为 M1 债(未做)。
3. **信任模型**:被控端三态(unknown=控制台 Y/N 60s 默认拒、trusted 直通、denied=握手层拒),`TrustList` 落盘身份目录(严格 ACL、损坏 fail-closed);**主控端必须手工预填对端指纹**(无发起方首信);无人值守靠手写 trust-list.json 预置。控制台询问是 M2 已知边界("M3 换托盘")。
4. **身份模型**:服务身份 per 机(`%ProgramData%\Qingniao\identity`,ygg 密钥 + Ed25519/X25519 应用身份 + trust-list.json);查看端身份 per 用户(`%LocalAppData%\Qingniao\identity`)。指纹 = 公钥哈希前 16 hex,信任列表与握手的核对锚点。
5. **服务/托盘/安装包均缺**:`--service` 是预留开关(传入即报错退出);无托盘;无安装包(M2 双机用 `dotnet publish --self-contained` 手工拷贝);防火墙三条端口(mesh TCP 13371、session UDP 13381、mDNS UDP 5353)靠手工 netsh,安装器级放行是 M1.5 spike 记录的产品债。
6. **可复用的基建**:`HelperPipeSecurity`(管道 DACL 构造 + 连接时客户端进程身份核验 + 首条消息后模拟复核,M2-H 尖刺实证)、`FileConsoleLoggerProvider`(文件+控制台双落点,轮替截断)、`ViewConnection`(有界重试:总 15s/次 5s/隔 250ms,身份拒/协议错不重试)、`YggdrasilHost` 看门狗(指数退避自动重启)、`RestartBackoff`、`RestartBackoff` 语义的协调器握手失败退避。
7. **测试基线**:930/930 非 Live 全绿零警告(668 Fact/Theory);Live 套件(采集/编码/解码/输入/E2E)与双机 runbook 就绪。M2 终审积压(M3 类)9 项,其中握手超时居首(静默对端阻塞准入)。
8. **M2 已知边界中与本计划相关的**:锁屏画面不可见(M3 暂停范围,不属 M3A)、首次信任弹窗在服务控制台(本计划 T6)、助手日志丢失(本计划 T1)、网络 RTT 无载体(不属 M3A)。

## 关键架构裁定:LAN 直连与 Mesh 共存

- **会话层零分叉**:同一个 `QuicSessionServer`/`QuicSessionClient`/Noise 栈,不同点只在拨号目标——直连候选(mDNS A 记录 + TXT 会话端口)与 overlay 候选(yggdrasil)。
- **连接策略 = 直连优先、mesh 兜底、如实报告**(T9):候选有序试连,总预算内先 LAN 后 overlay;成功路径(Lan/Overlay)在 UI 显示;全部失败给诚实分类。理由:直连零 TUN 依赖(M2 双机实证),mesh 保留跨网段/VPN 多跳能力(设计 §10 多链路并存)。
- **mesh 是可降级子系统**(T5):yggdrasil 起不来(公司策略、无 wintun、无管理员)→ 服务进入 Degraded:会话监听、mDNS 通告、信任、GUI 全部照常,后台退避重试;绝不再让 mesh 失败杀死服务。
- **发现与组网分层不合并**:服务侧 mDNS 继续喂 mesh(等 ygg 恢复后自动 peer);查看端(托盘/GUI 进程)自持一份发现喂设备目录。同一服务类型,两处消费,互不阻塞——任意节点离线只影响指向它的连接。

## 产品要求对照(十条 → 任务)

| # | 要求 | 任务 |
|---|------|------|
| 1 | 节点平等,同时主控被控 | T13(服务)+T10/T11(同一 GUI 双能力);每机安装同一套 |
| 2 | 自动发现、在线状态、设备列表 | T3(通告扩展)+T4(目录/在线态)+T11(列表 UI) |
| 3 | 统一 GUI 选择设备发起连接,免手工 IP/端口/指纹 | T9(策略引擎)+T11(设备列表)+T8(免指纹) |
| 4 | 首次授权、持久信任、撤销管理 | T6(询问路由到 GUI)+T7(信任管理命令)+T12(管理界面) |
| 5 | Windows 服务、托盘、自启、授权无人值守 | T13(服务)+T10(托盘/自启)+T14(安装包);无人值守 = 预授权信任+自启(T6 的 GUI 审批只在首连) |
| 6 | 网络变化/重启/断线自动恢复 | T4(网卡变更)+T5(ygg 降级重试)+T15(会话重连)+T13(SCM 恢复) |
| 7 | 任意节点离线不影响其他节点 | 架构分层(直连独立)+验收矩阵 M7 |
| 8 | 断互联网 LAN 正常 | 架构(无云依赖、直连不经公网)+验收矩阵 M8 |
| 9 | 面向普通用户的安装包 | T14(Inno Setup) |
| 10 | 端到端加密不降级 | Noise 层零改动语义(仅发起方校验模式扩展,校验强度不降)+T8 测试钉+安全审计 |

## Global Constraints(沿 AGENTS.md 硬约束,逐条适用)

- 屏幕内容与键鼠永不过明文网络;端到端加密强制(Noise_XX,不信任 yggdrasil 逐跳加密);中继只见密文——**直连与 overlay 两条路径同样适用**(会话层同栈)
- 无鉴权接入不存在:未信任设备必须显式批准;**无人值守 ≠ 无凭据**(预授权 = 信任列表持久化,不是跳过审批);询问通道无人应答时 fail-closed 拒绝
- 无遥测、无厂商云、无在线激活;日志仅本地且不含屏幕内容/密钥
- clean-room:不复制网易 UU 任何代码/资产
- Windows-only;`TreatWarningsAsErrors=true`;TFM 维持现状(net10.0,Viewer 为 net10.0-windows)——全仓 TFM 对齐仍属独立用户裁定,不在本计划
- 依赖 in-box 优先;新依赖(System.ServiceProcess.ServiceBase、Hardcodet.NotifyIcon.Wpf、Inno Setup)选型理由见各任务,用户可在审批时否决
- 新代码/新文档一律用 jjyc;历史标识符(Qingniao 命名空间、`qingniao-helper-*`、`_qingniao._udp`、`%ProgramData%\Qingniao`)沿用不重命名
- 提交格式 `<type>: <描述>`,无署名行;提交门 `dotnet test --filter Category!=Live` 全绿零警告(基线 930 只增不减)
- shell 一律 Bash 工具;外部行为先实证(尖刺或最小验证)再实现,裁定记入台账
- 新增文件落盘的目录/文件一律走 T2 的 `AclFile`(受限 ACL、禁继承、原子写),与身份/信任列表同级保护

## Review Focus(规格沉默但最可能咬人的五类输入)

1. **mDNS 冒名与身份漂移**:同名不同指纹(设备重装、网卡更换、或 LAN 内攻击者仿冒实例名)→ 设备目录不得静默换绑;查看端对"名字对应指纹变化"必须拒绝连接并要求显式重新信任;TXT 声称指纹与握手实测指纹不一致必须拒绝。测试钉在 T4(目录换绑拒绝)+T8(声称/实测不一致)。
2. **信任询问通道被冒答**:同机其他低权进程或其他会话用户抢答信任询问 → 管道 ACL(SYSTEM+Admins+交互用户)+连接时用户 SID 核验+首条消息后模拟复核;每次询问与应答记审计日志(指纹/应答/SID)。测试钉在 T6。
3. **降级态被误报为正常**:mesh 不可用时 UI/日志/通告不得暗示 mesh 可用(overlay 地址缺失就从 TXT 省略,不放假地址);托盘图标与横幅如实显示 Degraded。测试钉在 T5(状态事件)+T10(图标状态)。
4. **无人值守询问悬挂**:服务形态下无控制台、托盘未连接(用户未登录/托盘崩溃)时,询问必须立即按拒绝了结并记日志,不得挂起占住单会话闸 60 秒。测试钉在 T6(无询问方路径)+T13(服务形态组合)。
5. **升级/卸载残留**:重复安装/升级后旧服务实例并存、防火墙规则重复堆积、自启键残留 → 安装脚本幂等(先停删再建、按名去重)、卸载全清。测试钉在 T14(安装脚本幂等断言)+验收 runbook 步骤。

---

## 任务依赖关系

```
Wave 1(并行起步):  T1 服务稳固包    T2 共享基建提取    T3 mDNS TXT 扩展
Wave 2:            T5 服务可降级(依 T3)
                   T4 设备目录(依 T3)          T8 免指纹连接(依 T2)
                   T6 信任询问路由(依 T1)
Wave 3:            T7 信任管理命令(依 T6)
                   T9 连接策略(依 T4,T8)
                   T10 GUI 宿主/托盘(依 T4,T5,T6)
                   T13 Windows 服务(依 T5,T6)
Wave 4:            T11 设备列表/会话视图(依 T8,T9,T10)
                   T12 信任管理界面(依 T7,T10)
                   T14 安装包(依 T13,T10)
                   T15 断线自动重连(依 T9,T11)
Wave 5:            T16 README+runbook(依 T13,T14)
Wave 6:            T17 三机验收+M2 回归+安全审计(依全部)
```

关键路径:T3 → T5 → T6 → T10 → T11 → T14 → T16 → T17。T1/T2/T3 无相互依赖可三路并行。

---

### Task 1: 服务层稳固包(M2 终审积压折叠:握手超时/Denied 退避/Job object/助手日志/载体双向回归)

**Files:**
- Modify: `src/Qingniao.Core/Transport/QuicSessionServer.cs`(握手超时)
- Modify: `src/Qingniao.Service/Session/SessionCoordinator.cs`(Denied 退避)
- Modify: `src/Qingniao.Service/Ipc/HelperLaunch.cs`(Job object)
- Modify: `src/Qingniao.Service/Ipc/LaunchedHelperEndpoint.cs` + `src/Qingniao.Service/Program.cs`(助手 stdout/stderr 文件落点)
- Test: `tests/Qingniao.Tests/QuicCarrierTests.cs`、`SessionCoordinatorTests.cs`、`HelperLaunchTests.cs`、新增 `CarrierReverseDirectionTests.cs`

**Interfaces:**
- Produces: `QuicSessionServer` 构造可选 `TimeSpan handshakeTimeout = TimeSpan.FromSeconds(10)`——单连接握手超过即关该连接,监听继续 Accept
- Produces: `SessionCoordinatorOptions` 新增 `TimeSpan DeniedReconnectBackoff = TimeSpan.FromSeconds(5)`——拒绝后同指纹期内静默丢弃
- Produces: `HelperLaunch.LaunchAsync` 可选把助手进程加入 Job object(KILL_ON_JOB_CLOSE,kernel32 P/Invoke),服务死亡 OS 兜底回收
- Produces: 助手 stdout/stderr 重定向 `%ProgramData%\Qingniao\logs\helper-<date>.log`(复用 `FileConsoleLoggerProvider` 的轮替语义或直接同步追加)
- Produces: 载体级 server→client 帧流回归(M2-B 生产方向:服务端 SendVideoFrameAsync → 客户端按序收齐、字节相等)

- [ ] **Step 1: 写失败测试**——(a) fake 慢对端:握手超时后该连接关闭、监听可继续 Accept;(b) Denied 后立即重连:期内无 TrustPrompt、无会话,超时后恢复;(c) fake `IJobObjectSupport` 断言 Assign 被调;(d) 助手拉起参数断言重定向落点;(e) server→client 3 帧保序字节相等(沿 `QuicCarrierTests.CarrierPair` 形态)
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(握手超时经 `WaitAsync` 竞速;Job object `CreateJobObject`+`SetInformationJobObject`+`AssignProcessToJobObject`;重定向沿 `ProcessStartInfo` 管道形态加文件落点)
- [ ] **Step 4: 全门绿零警告** `dotnet test --filter Category!=Live`
- [ ] **Step 5: Commit** `feat: 服务层稳固包——握手超时/Denied 退避/Job object/助手日志落盘/载体双向回归`

### Task 2: 共享基础设施提取(指纹公式归一 + ACL 原子写 + 身份副本)

**Files:**
- Create: `src/Qingniao.Core/Security/NodeFingerprint.cs`(`static string Compute(ReadOnlySpan<byte> ed25519PublicKey)` = SHA-256 前 16 hex 小写)
- Create: `src/Qingniao.Core/Security/AclFile.cs`(`WriteWithAcl(path, bytes)` / `EnsureDirectoryAcl(dir)`——SYSTEM+Administrators+当前用户 FullControl、禁继承、temp+Move 原子写)
- Modify: `src/Qingniao.Mesh/YggdrasilIdentity.cs`、`src/Qingniao.Core/Identity/IdentityStore.cs`(改用 AclFile;指纹公式归一)、`src/Qingniao.Core/Identity/NodeIdentity.cs`(密钥 getter 返回副本)
- Modify: `src/Qingniao.Core/Identity/IdentityStore.cs`(`GetOrCreate` 读路径校验文件 ACL,不符 Warn 并纠正)
- Test: `tests/Qingniao.Tests/InfrastructureExtractionTests.cs`(等价性)

**Interfaces:**
- Consumes: 既有行为(全部现有测试断言不改)
- Produces: `NodeFingerprint.Compute(pub)` ≡ `NodeIdentity.Fingerprint` ≡ TrustList 所存;`AclFile.WriteWithAcl` ≡ IdentityStore 旧私有路径;`NodeIdentity` 返回数组为副本。T4/T8/T10 的落盘文件(known-hosts、devices)与指纹展示全部消费这两个助手

- [ ] **Step 1: 写等价性失败测试**(指纹三来源一致;ACL 断言沿 IdentityTests 形态;getter 副本:改返回数组不影响内部)
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(纯提取,行为逐字不变)
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `refactor: 指纹公式与 ACL 原子写提取共享助手(M2 终审积压)`

### Task 3: mDNS 通告/发现扩展(TXT 增指纹/会话端口/overlay 地址)

**Files:**
- Modify: `src/Qingniao.LinkManager/MdnsAdvertiser.cs`(TXT 键扩展 + overlay 地址可后置更新)
- Modify: `src/Qingniao.LinkManager/MdnsDiscovery.cs`(`PeerDiscovered` 扩展;解析 TXT)
- Modify: `src/Qingniao.Service/MeshRuntime.cs`(overlay 就绪后更新通告;自身指纹注入)
- Test: `tests/Qingniao.LinkManager.Tests/MdnsAdvertiserTests.cs`、`MdnsDiscoveryTests.cs`、`MdnsIntegrationTests.cs`(扩展)

**Interfaces:**
- Produces: `PeerDiscovered(string NodeName, IPAddress Address, int Port, string? Fingerprint, int SessionPort, string? OverlayAddress)`——TXT 缺键(旧版本对端)时新增字段为 null/0,mesh 注入路径(`HandlePeerFoundAsync`)行为不变
- Produces: `MdnsAdvertiser` 构造增可选 `string? fingerprint`、`int? sessionPort`;新方法 `void SetOverlayAddress(string? address)`——重建 profile 重通告(实证步骤含 Makaretu 0.27 重通告语义验证);null = 省略键
- Produces: TXT 键约定(钉进常量):`node=<MachineName>`(既有)、`fp=<16hex 小写>`、`sp=<会话端口>`、`ov=<overlay IPv6 可选>`、`pv=1`;SRV 端口维持 meshPort(mesh 发现向后兼容)
- Consumes: `NodeIdentity.Fingerprint`(服务组合根传入)

- [ ] **Step 1: 写失败测试**——(a) profile TXT 含全部键、值合法(fp 归一小写);(b) 发现路径解析出 Fingerprint/SessionPort/OverlayAddress;(c) 缺键容错(手工构造旧式通告 → null/0 且 mesh 路径不变);(d) `SetOverlayAddress` 后新通告含 ov(尖刺:先最小程序验证 Makaretu 重通告,裁定记台账)
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(TXT 走 `ServiceProfile.AddProperty`;发现侧在 `OnServiceInstanceDiscovered`/`OnAnswerReceived` 处捕获 TXT 属性)
- [ ] **Step 4: 全门绿零警告**(含 `MdnsIntegrationTests` 真实组播回路)
- [ ] **Step 5: Commit** `feat: mDNS TXT 扩展——指纹/会话端口/overlay 地址(设备目录与免指纹连接的数据源)`

### Task 4: 设备目录与在线状态(查看端)+ 网卡变更监督

**Files:**
- Create: `src/Qingniao.ViewerCore/Directory/DeviceEntry.cs`(record:`string Fingerprint`(主键)、`string Name`、`int SessionPort`、`IReadOnlyList<IPEndPoint> LanEndpoints`、`string? OverlayAddress`、`DateTimeOffset LastSeen`、`DevicePresence State`)
- Create: `src/Qingniao.ViewerCore/Directory/DeviceDirectory.cs`(: `IAsyncDisposable`)
- Create: `src/Qingniao.ViewerCore/Directory/DeviceStore.cs`(`%LocalAppData%\Qingniao\devices.json`,T2 `AclFile` 落盘)
- Create: `src/Qingniao.LinkManager/NetworkChangeSupervisor.cs`(`NetworkChange.NetworkAddressChanged/NetworkInterfaceChanged` 节流事件源)
- Test: `tests/Qingniao.Tests/DeviceDirectoryTests.cs`、`tests/Qingniao.LinkManager.Tests/NetworkChangeSupervisorTests.cs`

**Interfaces:**
- Consumes: T3 `PeerDiscovered`(含指纹);`IMdnsDiscovery`(查看端进程自持一个实例);T2 `AclFile`
- Produces: `DeviceDirectory`:构造注入 `IMdnsDiscovery`、`TimeProvider`、`DeviceStore`、自身指纹(过滤本机);`void StartAsync/StopAsync`——订阅 `PeerFound` 去重合入(同指纹更新地址/LastSeen/名字;同名字不同指纹并存各自成条,显示名碰撞加 `…-<fp 前 4>` 后缀);周期清扫(默认 30s 步长):`LastSeen` 超过 `OfflineAfter`(默认 90s,可注入)→ State=Offline;**同名换绑规则:既有名字绑了别的指纹 → 新指纹自成新条目,不覆盖**(Review Focus 1);`event EventHandler<DeviceEntry>? Changed`;`IReadOnlyList<DeviceEntry> Snapshot()`;落盘:变更节流 1s 批量写 devices.json
- 审批修订(身份模型口径):设备目录条目主键与本机过滤一律以**被控端服务身份指纹**为准(per 机,`%ProgramData%`);查看端用户身份(per 用户,`%LocalAppData%`)不进目录、不参与本机过滤——过滤只比自身服务身份指纹,两套身份不得混用,避免本机过滤失效与身份混淆;显示名取 mDNS 实例名,不承担身份语义(身份=指纹,名字可撞)
- Produces: `NetworkChangeSupervisor`:`event EventHandler? NetworkChanged`(≥2s 节流合并),`StartAsync/StopAsync`——T5(服务侧重通告)与 T10(查看端重建 mDNS 实例)共同消费
- Produces: `DevicePresence { Online, Offline }`

- [ ] **Step 1: 写失败测试**——(a) 首次通告 → Online 条目,字段逐项;(b) 同指纹重复通告合并不重复;(c) 同名不同指纹 → 两条并存不覆盖;(d) 假时钟推进 90s → Offline,再通告 → Online;(e) 自身指纹过滤;(f) 落盘往返逐字段相等 + ACL 断言;(g) Supervisor:连发 5 次地址变更事件 → 节流后 1 次
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(目录纯内存态机 + 节流落盘;不引新依赖)
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `feat: 设备目录与在线状态机 + 网卡变更监督(查看端发现消费层)`

### Task 5: 服务可降级运行(mesh 失效不阻会话)

**Files:**
- Modify: `src/Qingniao.Service/MeshRuntime.cs`(拆分:ygg 托管降级为可失败子系统)
- Modify: `src/Qingniao.Service/Program.cs`(会话/发现启动不再被 ygg 失败阻断;横幅与状态事件)
- Test: `tests/Qingniao.Mesh.Tests/MeshRuntimeTests.cs`(扩展)、`tests/Qingniao.Tests/ServiceDegradedModeTests.cs`(新)

**Interfaces:**
- Produces: `MeshState { Starting, Active, Degraded, Stopped }` 与 `MeshStateChangedEventArgs(MeshState Previous, MeshState Current, string? Reason)`;`MeshRuntime` 新增 `MeshState State`、`event EventHandler<MeshStateChangedEventArgs>? StateChanged`
- 语义:`StartAsync` 内 ygg `StartAsync` 失败 → **不再上抛**:记 Degraded(Reason=ygg 错误尾迹),转入后台重试循环(复用 `RestartBackoff`;稳定 5 分钟归零语义沿 `YggdrasilHost`)→ 成功即 Active 并以 T3 `SetOverlayAddress` 更新通告;`RunVpnScanCycleAsync` 仅 Active 期执行(Degraded 静默跳过);`StopAsync` 幂等收各子系统
- Consumes: T3 `MdnsAdvertiser.SetOverlayAddress`;T1 稳固后的协调器(降级不影响其行为)
- Program 横幅变化:`[qng] mesh: Active(<overlay>)` / `[qng] mesh: Degraded(<原因>),LAN 直连与发现不受影响`,指纹/信任横幅不变

- [ ] **Step 1: 写失败测试**——(a) fake `IYggdrasilHost.StartAsync` 恒抛 → `StartAsync` 正常返回,State=Degraded,重试循环已排程(假 TimeProvider);(b) fake 第 3 次成功 → State→Active,事件序列 Starting→Degraded→Active,通告已更新 ov(fake advertiser 断言);(c) Degraded 期 `RunVpnScanCycleAsync` 跳过;(d) 服务级集成:`CoordinatorHarness` + Degraded runtime,真实 QUIC 会话仍可建立(降级态不阻会话的端到端钉);(e) Stop 幂等
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(MeshRuntime 内拆 stage,不新建文件除非超 800 行上限)
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `feat: 服务可降级运行——yggdrasil 失效转 Degraded 后台重试,会话与发现不受阻`

### Task 6: 信任询问路由到 GUI(服务↔托盘管道,M2-H 交互用户变体)

**Files:**
- Create: `src/Qingniao.Service/Ipc/TrustIpcServer.cs`(管道 `qingniao-tray-control`,常量)
- Create: `src/Qingniao.Service/Session/TrustBroker.cs`(`TrustPromptDelegate` 生产实现)
- Modify: `src/Qingniao.Service/Program.cs`(组合根:ConsoleTrustPrompt 退居兜底)
- Test: `tests/Qingniao.Tests/TrustIpcTests.cs`、`TrustBrokerTests.cs`

**Interfaces:**
- Consumes: `TrustPromptRequest`/`TrustPromptDelegate`(签名零改动,协调器无感);`HelperPipeSecurity.BuildPipeSecurity`(复用);`HelperLaunch` 的活动会话用户令牌 API(可选做"仅当前交互用户"收紧——默认用 `WellKnownSidType.InteractiveSid`)
- Produces: `TrustIpcServer`:管道 DACL = SYSTEM + Administrators + Interactive(禁继承,沿 `BuildPipeSecurity`);连接时核验客户端进程令牌用户 SID ∈ 允许集合(**无 PID 钉扎**——托盘是任意用户进程;首条消息后模拟复核沿 `HelperConnection` 先例);多客户端串行处理(一次一个询问,同时新客户端排队);消息 = JSON 行(沿 `HelperPipeCodec` 行协议):`{"v":1,"type":"trust-request","requestId":"<guid>","fingerprint":"…","proposedName":"…","timeoutSeconds":60}` / 应答 `{"v":1,"type":"trust-answer","requestId":"…","approved":true|false}`
- Produces: `TrustBroker`(: `TrustPromptDelegate` 语义):询问发出 → 等托盘客户端连上(attach 窗口默认 2s,可注入)→ 连上则经管道送询问等应答(协调器超时照旧);**attach 窗口内无客户端:控制台形态回落 `ConsoleTrustPrompt`,服务形态(无控制台)立即返回 false 并记日志**(Review Focus 4);每询问/应答记审计日志(指纹、应答、客户端 SID,无内容)
- Produces: 审计口径:批准/拒绝/超时/通道不可用四类结果全落日志
- 审批修订(授权主体):信任审批与信任管理的合法授权主体 = **本机交互登录用户**(管道连接经 SID 核验);服务自身(SYSTEM)不代答审批;同机其他用户会话的 SID 拒绝;每条审计记录落应答方 SID,授权争议据此追溯

- [ ] **Step 1: 写失败测试**——(a) fake 托盘客户端(同用户真实管道)连上 → 收到询问 JSON → 回 approved=true → `AskAsync` 返回 true 且 TrustList 落盘;(b) 拒绝路径 false 且不落盘(协调器既有语义);(c) attach 窗口无客户端:注入 fake console source → 询问走控制台;(d) 服务形态标志位(`HasConsole=false`)→ 立即 false 且日志含"拒绝";(e) 身份核验:非允许 SID 客户端(测试内构造)被拒并计数;(f) 迟到应答(requestId 不符)被忽略;(g) 协调器集成:`TrustBroker` 替换后 `UnknownFingerprint_GetsTrustPrompt…` 既有测试族全绿
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(管道服务端沿 `ServiceIpcServer` 的取走/重建模式;JSON 行协议直接复用行帧)
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `feat: 信任询问路由到交互用户 GUI(服务↔托盘管道,控制台退居兜底)`

### Task 7: 信任管理命令(服务端 IPC:列表/撤销/解除拉黑/改名)

**Files:**
- Modify: `src/Qingniao.Service/Ipc/TrustIpcServer.cs`(命令面)
- Modify: `src/Qingniao.Service/Session/TrustList.cs`(新增 `Undeny(fingerprint)`——移出 denied 回 unknown)- Modify: `src/Qingniao.Service/Program.cs`(接线)
- Test: `tests/Qingniao.Tests/TrustListTests.cs`(Undeny 族)、`TrustIpcTests.cs`(命令族)

**Interfaces:**
- Consumes: T6 管道与身份核验(同一条 `qingniao-tray-control`,多路复用:询问为服务端主动推,命令为客户端请求-响应)
- Produces: 命令(请求-响应,JSON 行):`{"type":"trust-list"}` → `{"type":"trust-list-result","trusted":[{"fingerprint","displayName"}],"denied":[…]}`;`{"type":"revoke","fingerprint"}` → 等价 `TrustList.Deny`(trusted→denied,既有语义);`{"type":"undeny","fingerprint"}` → `TrustList.Udeny`(denied 移除 → unknown);`{"type":"rename","fingerprint","displayName"}` → 改显示名;每命令一个 `{"type":"ok"|"error","message"?}` 应答;错误含未知指纹/非法指纹格式/写盘失败
- Produces: `TrustList.Undeny(string fingerprint)`——denied 中无该指纹时抛 `ArgumentException`(与 Trust/Deny 同口径),成功即落盘
- 授权口径:管道允许主体(交互用户)即可管理——与控制台 Y/N 同级信任;每命令记审计日志。(安全审计点,记入 T17)
- 审批修订(撤销语义完整化):`revoke` = `TrustList.Deny` **且终止该指纹的活动会话**(协调器新增按指纹断开入口,审计记「撤销+会话终止」);撤销后新连接被拒 + 活动会话被终止,二者同时成立;T12 文案同步修改

- [ ] **Step 1: 写失败测试**——(a) `Undeny`:denied→移除→Classify=Unknown,落盘往返;(b) Undeny 不存在的指纹 → ArgumentException;(c) 四命令经真实管道往返(fake 客户端),错误路径逐条;(d) 并发:命令与 `Classify`(协调器线程)并发无死锁、快照一致
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `feat: 信任管理 IPC——列表/撤销/解除拉黑/改名(TrustList.Udeny)`

### Task 8: 查看端免指纹连接(发起方校验模式 + 已知设备钉扎)

**Files:**
- Modify: `src/Qingniao.Core/Crypto/NoiseHandshake.cs`(发起方校验模式)
- Modify: `src/Qingniao.Core/Transport/QuicSessionClient.cs`(新重载)
- Create: `src/Qingniao.ViewerCore/KnownHostsStore.cs`(`%LocalAppData%\Qingniao\known-hosts.json`,T2 `AclFile`)
- Test: `tests/Qingniao.Tests/NoiseTests.cs`、`QuicCarrierTests.cs`(扩展)、`tests/Qingniao.Tests/KnownHostsStoreTests.cs`

**Interfaces:**
- Produces: `NoiseInitiatorOptions`(新 record):`string? ExpectedFingerprint`(既有路径,精确钉扎)+ `Func<string, bool>? VerifyFingerprint`(免预置模式:握手尾段以对端实测指纹调用,false = 握手失败并断链);二者恰给其一;`NoiseHandshake.InitiatorAsync` 增接收该选项的重载(旧签名保留为 `ExpectedFingerprint` 形态)
- Produces: `NoiseFingerprintMismatchException`(对端实测指纹未通过发起方校验;携带实测指纹;语义同 `IdentityRejectedException`:不重试)
- Produces: `QuicSessionClient.ConnectAsync(EndPoint, NodeIdentity, NoiseInitiatorOptions, CancellationToken)`——会话确立路径与既有完全一致(握手→流建立→Hello),仅校验点替换
- Produces: `KnownHostsStore`:`TryGet(string deviceName, out string fingerprint)`、`Record(string deviceName, string fingerprint)`、`Rename(string oldName, string newName)`;JSON 形状 `{"version":1,"entries":[{"name","fingerprint","firstTrustedAt"}]}`,损坏 fail-closed 抛异常(GUI 捕获后禁连 + 呈现)
- 钉扎规则(安全语义,安全审计重点):①握手实测指纹 ≠ mDNS TXT 声称指纹(声称存在时)→ 拒绝(Review Focus 1);②`KnownHosts` 有该设备名且指纹不同 → 拒绝,GUI 提示"设备身份变化,需显式重新信任"(重新信任 = 用户在 GUI 显式确认后 `Record` 覆盖);③首连(无名下记录)→ **必须经主控端 GUI 显式确认对端身份**(设备名+指纹核对,T11 首连提示框)后方可 `Record`;不得仅依据未经认证的 mDNS 信息自动建立信任(TOFU 双锚点:被控端人工审批 T6 + 主控端显式确认 T11;mDNS TXT 仅为候选与核对信息,不作信任依据);④同指纹换名(设备改名)→ GUI 提示确认后 `Rename` 迁移,不重复询问被控端

- [ ] **Step 1: 写失败测试**——(a) 发起方免预置:真 QUIC 对端握手,verifier 收到实测指纹 true → 会话可用、`Crypto.RemoteFingerprint` 一致;(b) verifier false → 抛 `NoiseFingerprintMismatchException`,对端会话/连接清理,无半成品;(c) ExpectedFingerprint 与 Verify 同给/都不给 → `ArgumentException`;(d) 既有 `ExpectedFingerprint` 全部用例回归不变;(e) Store 往返 + 损坏 fail-closed + ACL 断言;(f) 钉扎规则 ①②④ 纯函数级单测(规则表驱动)
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(Noise_XX 发起方在收到响应、验出对端静态密钥处插入校验点;失败路径清理沿既有失败链)
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `feat: 发起方免预置指纹校验 + 已知设备钉扎(免指纹连接的安全底座)`

### Task 9: 连接策略引擎(直连优先、mesh 兜底、如实报告)

**Files:**
- Create: `src/Qingniao.ViewerCore/ConnectPlanner.cs`(含 `ConnectPathKind`、`DialResult`、`EndpointCandidate`)
- Modify: `src/Qingniao.ViewerCore/ViewConnection.cs`(候选感知的薄封装,既有签名保留)
- Test: `tests/Qingniao.Tests/ConnectPlannerTests.cs`

**Interfaces:**
- Consumes: T4 `DeviceEntry`;T8 `NoiseInitiatorOptions`;`ViewConnection` 既有重试;`ViewerOptions` 的时限常量
- Produces: `enum ConnectPathKind { LanV4, LanV6, Overlay }`;`record EndpointCandidate(IPEndPoint EndPoint, ConnectPathKind Path)`;`record DialResult(IPEndPoint Used, ConnectPathKind Path, string ActualFingerprint, TimeSpan Elapsed)`;`record PlanOutcome` 失败态:`Unreachable`(逐候选结果列表)、`VerifyFailed(NoiseFingerprintMismatchException)`、`IdentityRejected`、`Cancelled`——诚实分类,无虚假成功
- Produces: `ConnectPlanner.DialAsync(DeviceEntry device, NodeIdentity identity, Func<string, bool> verifyFingerprint, TimeSpan totalBudget, CancellationToken ct) → DialResult`——候选顺序:目录 LAN 端点(v4 先于 v6)→ overlay;候选缺失跳过;总预算默认 15s,单候选 ≥3s(预算按候选数均分,下限 3s);每候选内部沿 `ViewConnection` 重试语义(身份拒/校验失败即中断不换下一候选——安全失败不漂移);成功即返回所用路径
- 免指纹语义:`verifyFingerprint` 由调用方(GUI,T11)依 T8 钉扎规则构造;`--headless` 命令行路径维持显式指纹(既有 `ViewerOptions.ExpectedRemoteFingerprint` 不动)
- 审批修订(会话交付与超时口径):①拨号成功确立的会话必须直接交付调用方(DialResult 携带既有会话句柄或 DialAsync 返回已确立会话,ViewerSession 复用之)——禁止「试连成功后丢弃、Viewer 再重拨一次」,重复连接会触发对端重复审批;②预算与人工确认不互扰:首连(无信任记录,预期触发 T6 审批)时 totalBudget 自动抬升为 审批超时 60s+10s 裕量,等待对端人工审批期间不得按网络超时截断;审批拒绝/超时/Denied 退避按诚实分类返回

- [ ] **Step 1: 写失败测试**——(a) 候选顺序与逐候选试连顺序(fake dialer 序列断言);(b) 首候选成功 → 不试后续,Path=LanV4;(c) 首候选超时 → 预算内继续次候选;(d) 全部失败 → `Unreachable` 携带逐候选结果;(e) 校验失败在首候选 → 中断不漂移,`VerifyFailed`;(f) 预算耗尽 → `Unreachable` 且耗时 ≤ 预算+容差;(g) 单候选预算下限 3s 生效
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(纯编排,拨号动作经 `Func` 缝注入可测)
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `feat: 连接策略引擎——LAN 直连优先/mesh 兜底/诚实失败分类`

### Task 10: 统一 GUI 宿主(托盘、自启、单实例、询问客户端)

**Files:**
- Modify: `src/Qingniao.Viewer/App.xaml.cs`(宿主模式:`--tray` 托盘常驻 / `--headless` 既有 / 双击默认托盘)
- Modify: `src/Qingniao.Viewer/Qingniao.Viewer.csproj`(OutputType=WinExe;新包 Hardcodet.NotifyIcon.Wpf 2.x)
- Modify: `src/Qingniao.ViewerCore/HeadlessMode.cs`(`AttachConsole(ATTACH_PARENT_PROCESS)` 恢复控制台输出)
- Create: `src/Qingniao.Viewer/Tray/TrayHost.cs`(图标状态/菜单)
- Create: `src/Qingniao.Viewer/Tray/TrustPromptClient.cs`(T6 管道客户端)+ `ApprovalWindow.xaml`(询问对话框)
- Create: `src/Qingniao.Viewer/Tray/StartupLauncher.cs`(HKCU Run 键 `jjyc` → exe 路径 `--tray`)
- Test: `tests/Qingniao.Tests/TrustPromptClientTests.cs`、`StartupLauncherTests.cs`(逻辑件;UI 手工)

**Interfaces:**
- Consumes: T4 `DeviceDirectory`+`NetworkChangeSupervisor`(宿主装配:网卡变更 → 重建本进程 mDNS 实例——库限制"Stop→Start 失效",一律新建);T5 `MeshState`(服务状态经 T7 管道事件或轮询获知);T6 协议;`ViewerIdentity`(本机指纹显示)
- Produces: 托盘图标状态映射:`Active(会话中)/ Ready(服务正常)/ Degraded(mesh 降级)/ Offline(服务不可达)`;上下文菜单:打开设备列表、信任管理、关于、退出(退出=关 GUI,不停服务)
- Produces: `TrustPromptClient`:`event EventHandler<TrustPromptRequestEventArgs>? PromptReceived`;`Task SendAnswerAsync(string requestId, bool approved, CancellationToken ct)`;断线自动重连(1s 退避);`ApprovalWindow` 显示指纹全串 + 拟记名 + 倒计时(协调器 60s),允许/拒绝
- Produces: `StartupLauncher.Enable()/Disable()/IsEnabled()`(HKCU\Software\Microsoft\Windows\CurrentVersion\Run,值名校验 `jjyc`)
- 单实例:命名 Mutex,二次启动激活既有窗口后退出
- **依赖裁定(用户可否决)**:Hardcodet.NotifyIcon.Wpf——WPF 无 in-box 托盘支持,手写 Shell_NotifyIcon 互操作约 300 行且消息循环/菜单边界多;备选 = 零依赖手写(工作量 +2~3 天)

- [ ] **Step 1: 写失败测试**——(a) `TrustPromptClient` 对 fake 服务端(T6 服务端类直用):收询问事件字段逐项、应答送达、断线重连;(b) `StartupLauncher` 写/读/删注册表键(真实 HKCU,测试后清理);(c) 单实例:二次启动检测到既有 Mutex 返回非零退出码
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(WinExe 切换后 `--headless` 走 `AttachConsole`;`dotnet run` 控制台窗口消失属预期,runbook 说明)
- [ ] **Step 4: 全门绿零警告** + 手工冒烟:托盘出现、菜单可用、询问弹窗端到端(与 T6 服务 fake 对打)
- [ ] **Step 5: Commit** `feat: 统一 GUI 宿主——托盘状态/信任询问弹窗/HKCU 自启/单实例/WinExe`

### Task 11: 设备列表窗口与会话视图(一键连接)

**Files:**
- Modify: `src/Qingniao.Viewer/MainWindow.xaml` + `.cs`(改为宿主导航:设备列表页 ↔ 会话视图)
- Create: `src/Qingniao.Viewer/DeviceListPage.xaml` + `.cs`(列表/连接交互)
- Modify: `src/Qingniao.Viewer/ViewerSession.cs`(接收 `DialResult` 路径显示;免预置校验回调注入)
- Test: `tests/Qingniao.Tests/DeviceListViewModelTests.cs`(视图模型逻辑;XAML 手工)

**Interfaces:**
- Consumes: T4 目录快照/事件、T9 `ConnectPlanner`、T8 `KnownHostsStore`+钉扎规则、既有 `ViewerSession`/`RenderHost`/状态条
- Produces: 设备列表行:名称、指纹前 8 位、在线圆点、信任徽章(trusted via `KnownHosts`)、末次路径;操作:双击/「连接」;连接流程:目录条目 → 钉扎校验(T8 规则表)→ `ConnectPlanner.DialAsync` → 首 连提示框(设备名+指纹核对文案,确认后 `Record`)→ `ViewerSession.ConnectAsync`(既有)→ 会话视图(渲染区/状态条沿用,M2 全部交互不变);失败态按 `PlanOutcome` 分类呈现(诚实文案:不可达/身份校验失败/被拒)
- 会话视图返回按钮 → 断开(既有 `DisconnectAsync` 语义)→ 列表页
- 审批修订(基础操作体验):会话视图必须具备①渲染区宽高比保持(按源分辨率 letterbox,不拉伸变形);②窗口缩放(窗口尺寸变化时视图等比缩放);③键鼠焦点丢失后的状态释放——查看端失焦(切窗/最小化)即释放全部按下态(修饰键/鼠标键)并暂停注入,重新聚焦恢复,杜绝卡键卡标
- 信任询问弹窗期间(对端正在审批本机)状态条沿用 M2「等待对方批准」文案

- [ ] **Step 1: 写失败测试(视图模型)**——(a) 目录事件 → 列表刷新(排序:在线在前,名次之);(b) 连接命令状态机:Idle→Connecting(显示候选路径)→Active/Failed(分类文案);(c) 首连确认流:确认后才 `Record` + 继续;拒绝则中止且不落盘;(d) 指纹变化条目连接 → 阻断 + 显式重新信任入口
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(XAML 页面 + code-behind;不引 MVVM 框架)
- [ ] **Step 4: 全门绿零警告** + 手工冒烟:双机列表互见、一键连接、首连双端弹窗、信任后免提示
- [ ] **Step 5: Commit** `feat: 设备列表与会话视图——选设备即连,免手工地址/指纹`

### Task 12: 信任管理界面(撤销/解除/改名)

**Files:**
- Create: `src/Qingniao.Viewer/TrustManagerWindow.xaml` + `.cs`
- Test: `tests/Qingniao.Tests/TrustManagerViewModelTests.cs`

**Interfaces:**
- Consumes: T7 命令(经 `TrustPromptClient` 同管道扩展客户端方法:`Task<IReadOnlyList<TrustEntryDto>> ListAsync()`、`RevokeAsync(fp)`、`UndenyAsync(fp)`、`RenameAsync(fp, name)`)
- Produces: 窗口两列(受信/拉黑),行操作:撤销(→拉黑,二次确认)、解除拉黑(→未知)、改名;本机指纹 prominently 显示(带外核对锚点);服务不可达时禁用并提示
- 安全呈现:撤销=立即生效(新连接握手即拒,**活动会话同步终止**——T7 审批修订语义),文案「撤销立即生效:新连接被拒,正在进行的会话被终止」

- [ ] **Step 1: 写失败测试(视图模型 + fake IPC)**——列表加载、撤销二次确认后调用、解除拉黑、改名、服务不可达禁用态
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `feat: 信任管理界面——受信/拉黑列表与撤销管理`

### Task 13: Windows 服务形态(`--service` 实装)

**Files:**
- Modify: `src/Qingniao.Service/Program.cs`(组合根提取:`ServiceComposition.Build(launchOptions)` 供控制台/服务两形态共用)
- Create: `src/Qingniao.Service/JjycServiceHost.cs`(`ServiceBase` 子类:OnStart→组合+异步启动,OnStop→取消+优雅收尾,ExitCode 语义)
- Modify: `src/Qingniao.Service/ServiceCommandLine.cs`(`--service` 落地)
- Modify: `src/Qingniao.Service/Qingniao.Service.csproj`(包:System.ServiceProcess.ServiceBase)
- Create: `scripts/service-install.ps1`、`scripts/service-uninstall.ps1`(sc.exe:自启延迟+失败自动重启)
- Test: `tests/Qingniao.Tests/ServiceCompositionTests.cs`、`ServiceHostTests.cs`(可测部分)

**Interfaces:**
- Produces: `ServiceComposition.Build(ServiceLaunchOptions, bool hasConsole) → ServiceApp`(聚合:mesh runtime、session server、coordinator、trust broker、状态聚合)——控制台形态与服务形态唯一差异 = 日志落点(服务:`FileConsoleLoggerProvider` → `%ProgramData%\Qingniao\logs\service.log`,控制台:现状)与询问通道兜底(T6 `HasConsole` 标志)
- 语义:SCM 启动 30s 内必须报告 RUNNING(组合快速返回,ygg 等慢启动放后台——天然满足,T5 降级保证 ygg 慢不阻塞);停止 → cts.Cancel + 既有优雅收尾(活动会话 shutdown);服务形态强制 `SessionPort` 监听 `[::]`(默认)、强制文件日志、横幅全部转日志
- **依赖裁定(用户可否决)**:`System.ServiceProcess.ServiceBase` NuGet——.NET 无 in-box SCM 宿主 API;备选 = 手写 `StartServiceCtrlDispatcher` P/Invoke(约 400 行,边界多)。装包前按实证规则验其 net10.0-windows TFM 兼容,不符则回落手写
- `sc.exe` 安装:`sc create jjyc binPath= "<安装目录>\Qingniao.Service.exe --service" start= auto` + `sc.exe failure jjyc reset= 86400 actions= restart/10000` + `sc.exe description`;卸载 `sc stop` + `sc delete`
- 审批修订(安全边界):服务安装/防火墙变更/自启配置全部遵循操作系统安全要求(管理员提升、SCM 正规途径、不绕过 UAC 或既有安全机制);仅可在组织授权边界允许的机器上安装服务(安装器与 runbook 注明)

- [ ] **Step 1: 写失败测试**——(a) `ServiceComposition.Build` 控制台/服务两形态产物类型逐项一致(日志落点除外);(b) 服务形态 `HasConsole=false` → TrustBroker 兜底即拒(T6 断言复用);(c) 文件日志落点断言(写一行读回);(d) `--service` 参数解析
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(JjycServiceHost 薄壳;`sc` 脚本先本机实跑一轮验证,裁定记台账)
- [ ] **Step 4: 全门绿零警告** + Live:管理员安装/启动/停止/卸载一次,SCM 状态与日志核对
- [ ] **Step 5: Commit** `feat: Windows 服务形态——SCM 宿主/组合根归一/安装卸载脚本`

### Task 14: 安装包(Inno Setup)与防火墙预置

**Files:**
- Create: `installer/jjyc-setup.iss`(Inno Setup 6 脚本)
- Create: `scripts/build-installer.ps1`(publish ×2(服务含助手、查看端)+ `iscc`)
- Create: `docs/runbooks/m3a-install.md`(安装/升级/卸载操作者步骤)
- Test: 无单测;验证 = 脚本可构建 + 干净机冒烟(runbook;属 T17 验收)

**Interfaces:**
- Produces: 安装包 `jjyc-setup-<version>.exe`:①文件:服务+助手(同目录)+查看端 → `Program Files\jjyc\`;②服务:`sc create`(沿 T13 脚本语义,脚本内联);③防火墙:三条**程序级最小权限**放行(服务 exe:UDP 13381、TCP 13371;mDNS UDP 5353 同服务 exe;每条规则限定 程序+协议+LocalPort,Profile 与作用范围按最小需要,不放开 remoteip)——`netsh advfirewall firewall add rule name="jjyc-<用途>" program="…"`(按名幂等:先 delete 同名再 add);升级/卸载**保留既有身份与信任关系**(`%ProgramData%\Qingniao`、`%LocalAppData%\Qingniao` 不删,卸载仅提示);④HKCU Run `jjyc --tray`(每用户首次运行 GUI 时亦由 `StartupLauncher` 兜底);⑤卸载:sc stop/delete、规则按名删除、Run 键删除、目录删除(信任列表/身份**不删**,独立保留提示)
- 升级 = 覆盖安装(先 sc stop + 杀 GUI 进程 → 覆盖 → 重启服务);版本号单源(脚本参数)
- **依赖裁定(用户可否决)**:Inno Setup 6——无 in-box 安装器创作技术;备选 WiX MSI(更重,声明式)或绿色包+PowerShell 安装脚本(不满足"面向普通用户")
- A7 台账三例外汇总:System.ServiceProcess.ServiceBase / Hardcodet.NotifyIcon.Wpf / Inno Setup(均小、无运行时遥测、社区主流)

- [ ] **Step 1: 写 build-installer.ps1 + iss**(publish 输出目录与 iss `Files` 段交叉核对;路径/名字/端口逐条对 T13/T6 实装值)
- [ ] **Step 2: 本机构建安装包 + 静默安装/卸载幂等演练**(Review Focus 5:连装两次、装→卸→装;断言服务/规则/Run 键无残留无重复)
- [ ] **Step 3: runbook 落盘**(含 SmartScreen 无签名提示说明)
- [ ] **Step 4: Commit** `feat: jjyc 安装包——Inno Setup 脚本/防火墙程序级规则/升级卸载幂等`

### Task 15: 断线自动重连(查看端)

**Files:**
- Create: `src/Qingniao.ViewerCore/ReconnectSupervisor.cs`
- Modify: `src/Qingniao.Viewer/ViewerSession.cs` / 会话视图(T11 消费)
- Test: `tests/Qingniao.Tests/ReconnectSupervisorTests.cs`

**Interfaces:**
- Consumes: T9 `ConnectPlanner`(重连=重新拨号,候选重算);`ViewerSession`(单次性——重连新建实例,既有约束)
- Produces: `ReconnectSupervisor`:会话非正常结束(非用户断开、非 `SessionBusy`、非 `IdentityRejectedException`/指纹校验失败)→ 自动重拨:退避 2s/5s/10s 共 3 次,期间状态条「重连中(n/3)」;三败 → 停止 + 诚实失败态 + 「重连」按钮;`SessionBusy`(对端正忙)→ 立即停止并显示(不打扰对方);安全类失败 → 立即停止(不重试,沿 `ViewConnection.IsRetryable` 口径)
- Produces: 用户主动断开 → 不重连;对端正常 shutdown → 不重连(既有结束原因分类可判)

- [ ] **Step 1: 写失败测试**——(a) 传输类掉线 → 3 次重拨序列与退避(假时钟);(b) 第 3 次败 → 停止 + Failed 态;(c) Busy/身份拒 → 立即停;(d) 用户断开 → 零重拨;(e) 重连成功 → Active 且新 `ViewerSession` 生效(输入/事件桥重挂)
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `feat: 查看端断线自动重连——退避重拨/诚实失败/安全类不重试`

### Task 16: README M3A 章节 + 三机验收 runbook

**Files:**
- Modify: `README.md`(M3A 章节)
- Create: `docs/runbooks/m3a-three-pc-acceptance.md`(验收矩阵操作化)

**Interfaces:**
- Produces: README:安装包获取/安装、GUI 用法(设备列表/连接/信任)、服务与托盘说明、降级语义(什么情况 Degraded、此时什么可用)、无人值守(预授权)、headless 兼容形态(WinExe 后的控制台说明)、防火墙(安装器已置,手工机器口径)
- Produces: runbook:三机(A=开发机/B=公司策略机/C=第三台)逐场景操作步骤与记录表格(= 验收矩阵,见下节;含 24h 挂机表)、回滚与排障

- [ ] **Step 1: 写 README M3A 章节 + runbook**(所有路径/端口/命令与 T13/T14 实装值交叉核对)
- [ ] **Step 2: 文档一致性走查**(离线可验的验掉;交互步骤标"验收时执行")
- [ ] **Step 3: 全门绿零警告**
- [ ] **Step 4: Commit** `docs: M3A 运行手册与三机验收 runbook`

### Task 17: 三机验收执行 + M2 全量回归 + 安全审计

**Files:**
- Modify: `docs/milestones.md`(验收记录)

**Interfaces:**
- Consumes: T1–T16 全部;三台真机(A/B 已备,C 需操作者确认)

- [ ] **Step 1: 逐场景验收**(runbook 矩阵;下表「验收矩阵」;操作者+控制器协作,数字/现象回填)
- [ ] **Step 2: M2 全量回归**:非 Live 全门(≥930 只增不减)+ Live 套件(Capture×3/Encoder/Decode/Input/E2E)+ M2 双机 runbook 复跑(headless/窗口延迟复测)
- [ ] **Step 3: 安全审计**(独立审查代理):新攻击面清单 = 托盘管道授权(T6/T7)、mDNS 冒名(T4/T8 钉扎)、TOFU 首连窗口(T8)、known-hosts/devices 文件保护(T2 AclFile)、安装器与规则残留(T14)、服务形态询问悬挂(T6 fail-closed)、组织授权边界符合性(服务安装/防火墙/自启均在 OS 安全要求与组织授权内)——CRITICAL/HIGH 清零后收尾
- [ ] **Step 4: 24h 稳定挂机**(至少一对真机,三机更好):挂机后功能抽查 + 日志无错误累积 + 目录无僵态 + CPU/内存/句柄/进程残留指标对比(M14 口径)
- [ ] **Step 5: milestones 回填**(状态/证据/偏差决定/硬约束再审计逐条/遗留债务),M3A 验收结论

---

## 验收矩阵(三台真机 Windows;A=开发机,B=公司策略机(TUN 受阻现成),C=第三台待确认)

| # | 场景 | 步骤概要 | 通过标准 | 依据任务 |
|---|------|----------|----------|----------|
| M1 | 自动发现与设备列表 | 三机装好后开 GUI | 各机列表互见三台设备,在线点准确;B 关服务后 90s 内转离线 | T3/T4/T11 |
| M2 | 一键连接双向远控 | **六方向各一轮**:A→B、B→A、A→C、C→A、B→C、C→B | 全部免输入地址/指纹连通;鼠标键盘跟手;路径徽章如实(直连/mesh) | T9/T11 |
| M3 | 首次授权与持久信任 | 清空信任后首连 | 对端 GUI 弹询问(指纹+名+倒计时);批准即通,重启后再连免询问 | T6/T8 |
| M4 | 撤销与拉黑 | A 在 B 上撤销 A 的信任 | A 再连被拒(握手层);解除拉黑后可再连;B 列表同步 | T7/T12 |
| M5 | 免指纹安全边界 | 冒名场景:同名单播伪造通告(测试工具) | 指纹声称/实测不符 → 拒绝;名字换绑 → 拒绝并提示重新信任 | T4/T8 |
| M6 | TUN 不可用降级 | B 保持公司策略(TUN 失败);A→B 远控 | B 服务状态 Degraded 如实显示;直连远控全程可用;A→B mesh 徽章不显示 | T5/T10 |
| M7 | 节点离线不影响他人 | B 停服务/关机;A↔C 远控 | A↔C 正常;A 列表 B 转离线;B 回归后自动恢复在线并可连 | T4/架构 |
| M8 | 断互联网 | 三机拔上行(仅 LAN) | 发现/列表/连接/远控全部正常;日志无公网依赖报错 | 架构/验收 |
| M9 | 重启恢复 | 双侧重启(含服务机) | 服务自启(自动)、托盘自启(HKCU)、目录重建、双向可连 | T10/T13/T14 |
| M10 | 网络变化恢复 | A 切 Wi-Fi↔有线/IP 变更 | 目录地址更新;对端可连;服务端通告更新(新地址可见) | T4/T5 |
| M11 | 异常断线恢复 | 会话中拔网线/杀服务进程 | 查看端自动重连成功(≤3 次);服务被杀 SCM 拉回;助手无孤儿 | T1/T15/T13 |
| M12 | 服务/托盘/安装包 | 干净机(C)整包安装 | 一键安装后服务运行、托盘在、自启在、防火墙三条程序规则在;卸载全清、信任/身份保留 | T13/T14 |
| M13 | 无人值守 | B 预授权后无人操作,A 发起并操作 | 无需对端任何确认完成远控;锁屏画面不可见如实提示(属暂停 M3,不判失败) | T6/T8/预授权 |
| M14 | 24h 稳定 | A↔B 挂机 24h(空闲+周期抽查;挂机前后采集各进程 CPU/内存/句柄基线与逐时点对比) | 无错误累积、CPU/内存/句柄增长有界(基线对比)、抽查连接正常、目录无僵态、无进程残留(助手/孤儿清点) | T17 |
| M15 | 端到端加密不变 | Noise 层既有向量/行为测试 + M2 抓包口径 | 全部加密测试不降级;直连与 overlay 会话同过 Noise 契约 | T8/T17 |
| M16 | M2 全量回归 | 非 Live 全门 + Live 套件 + 双机 runbook | ≥930 只增不减全绿零警告;Live 全 PASS;延迟数据同量级 | T1/T17 |

## 与暂停 M3 计划的关系

- **折叠进本计划**:M3-T1(服务层稳固包)→ 本 T1(并增载体双向回归,M3-T9);M3-T2(共享基建)→ 本 T2。
- **继续暂停**:T3/T4(STUN/打洞)、T5(两档邀请码——LAN 首连信任由 GUI 审批承担;`AllowedPublicKeys` 白名单维持现状+裸网 WARN)、T6(打洞编排)、T7/T8(锁屏/UAC 注入)、T10/T11(打洞 runbook/验收)。
- **不废弃**:打洞/邀请码/锁屏的技术裁定(M1.5 R2 桥已证、诚实原则、M2-H 管道先例)全部继续有效;M3A 的信任管道与安装器是它们的直接前基建。

## 范围外(沿用户指令 + 明确边界)

公网 NAT 打洞、跨公网预约连接、VPN 多跳组网验收、自研 UDP+FEC、历史标识符重命名、锁屏/UAC 注入通道(暂停 M3 承接)、自适应码率/多显示器/IME(M4)、全仓 TFM 对齐(独立裁定)。

## 待用户裁定点(审批时逐条可否决)

1. **GUI 进程形态**:推荐单进程统一 GUI(Qingniao.Viewer 含托盘,`--tray` 为自启形态)——被控询问与主控列表同进程,装一份;备选独立托盘进程(多一份安装/自启)。
2. **托盘实现**:推荐 Hardcodet.NotifyIcon.Wpf(小依赖,A7 记录);备选零依赖手写 Win32 互操作(+2~3 天)。
3. **服务宿主**:推荐 System.ServiceProcess.ServiceBase 包;备选手写 SCM P/Invoke(+2~3 天)。
4. **安装器**:推荐 Inno Setup 6;备选 WiX MSI(重)/绿色包+脚本(不满足普通用户)。
5. **发起方信任规则**:TXT 声称指纹与握手实测一致性 + 名称钉扎(变更即拒、显式重信任)——本计划安全语义的核心,请确认。
6. **无人值守口径**:预授权信任 + 服务/托盘自启;锁屏画面可见性属暂停 M3——请确认该边界。

## Self-Review 结论

- **产品要求覆盖**:十条逐项映射(见对照表);九条验收目标 → 矩阵 M1–M16 逐条有场景。
- **积压覆盖**:M2 终审 M3 类积压 9 项中 8 项落位(握手超时/Job/退避/指纹 ACL 提取/IdentityStore 读检查/助手日志 sink/载体双向/会话控制契约随 T6 管道协议自然上提服务层);`_opened` 流键退役仍留 M4(与 M3 计划同裁定);TFM 对齐待用户裁定不在本计划。
- **类型一致性**:`PeerDiscovered`(T3 定义,T4 消费)、`DeviceEntry`(T4 定义,T9/T11 消费)、`NoiseInitiatorOptions`/`KnownHostsStore`(T8 定义,T9/T11 消费)、`DialResult`/`PlanOutcome`(T9 定义,T11/T15 消费)、`TrustIpcServer` 协议(T6 定义,T7/T10/T12 消费)、`MeshState`(T5 定义,T10 消费)、`NetworkChangeSupervisor`(T4 定义,T5/T10 消费)——无漂移。
- **Review Focus**:五类各有钉子(T4/T8、T6、T5/T10、T6/T13、T14)。
- **比例**:17 任务与 M2(11 任务)同量级偏上,新增量集中在 GUI/服务/安装器三个新交付面;测试只钉断言,无实现转录。
