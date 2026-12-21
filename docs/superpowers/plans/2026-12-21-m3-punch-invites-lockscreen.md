# M3 打洞 + 两档邀请码 + 锁屏注入 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 公网侧无 IPv6、纯 NAT 对 NAT 的真实拓扑下:A(公网家宽)通过两档邀请码与 B(NAT)建立打洞会话并远控;锁屏/UAC 安全桌面下查看与操作不中断;A→B→C(VPN)全链路可达。

**Architecture:** 打洞走 **R2 桥路线**(M1.5 尖刺裁定:R1 原生拨探针映射协议层证伪;R2 qbridge 端到端已证):LinkManager 新增 STUN 探测/NAT 分类与打洞会话引擎,产品化 qbridge 的"独占公网 socket + QNGPUNCH 互发 + datagram 桥接 yggdrasil 回环 quic 监听"。两档邀请码(信任码=查看/控制信任;入网码=mesh 入网)为打洞的协调信令与信任凭证(载荷 {版本, 长期公钥, 映射地址集, 时间窗, nonce},base64,5 分钟有效,可吊销)。锁屏/UAC 注入按设计 §12 先 spike(服务侧注入 vs UIAccess)再实现。M3 积压(终审三分类)合并入本计划。

**Tech Stack:** 全 in-box 优先(STUN 客户端复用 M1.5 qbridge 的 RFC 5389 实现经验,自研约 200 行;不引 ICE 框架);NSec(已有)/Vortice(已有);UIAccess 方案涉及证书签名与 manifests。

**Spec:** `docs/superpowers/specs/2026-11-11-qingniao-design.md` §10(组网与首连)、§11(M3 行:验收=A→B→C 全链路可达;锁屏下可操作)、§13.9(两档邀请码语义)、§12(锁屏注入列为首个 spike);实测结论:`docs/spikes/2026-11-14-m1.5-nat-feasibility.md`(R1 证伪/R2 已证/EIM/UDP 阻断事实)。

## Global Constraints

- 屏幕内容与键鼠永不过明文网络;端到端加密强制(M2 Noise 层沿用);中继只见密文(硬约束 1,M3 不变)
- 无鉴权接入不存在:邀请码即凭证(§13.9),**信任码授予查看/控制,入网码授予 mesh 对等**;两码独立、带过期(5 分钟)与吊销;无码拒绝(硬约束 2)
- 无遥测/厂商云/在线激活;**公共 STUN 服务仅作映射探测不作信任锚**(§10;M0 已确立口径)
- **打洞诚实原则(§10,硬性)**:对称 NAT 检出必须明确警告"此链路可能打不通"并给出补救选项;打洞失败给诚实出路文案;禁止虚假成功
- 无公网服务器/中继:预约式打洞纯 P2P;入口出现时自动升级 peering 枢纽(§10 诚实出路)
- Windows-only,`net10.0`(全仓 TFM 对齐为独立用户裁定项,不在本计划内);`TreatWarningsAsErrors=true`
- in-box 优先;新依赖须记录选型理由
- 提交格式 `<type>: <描述>`,无署名行;提交门 `dotnet test --filter Category!=Live` 全绿零警告
- shell 一律 Bash 工具;会话加密沿 M2(打洞承载的串流 = M2 QUIC+Noise 全链路不变)

## Review Focus

1. **过期/吊销后的邀请码仍可建立会话** → 明确拒绝且不影响既有信任(安全边界)。测试钉在 T5:过期码/吊销码导入 → 拒绝;既有 trusted 不受影响。
2. **对称 NAT 检出后仍静默尝试打洞** → 必须先发明确警告(诚实原则),打洞失败给补救文案不虚假报成功。测试钉在 T3(分类)+ T6(警告事件)。
3. **锁屏注入通道被未授权调用方滥用**(如非服务进程拉起注入器)→ 通道必须绑定服务身份校验(沿 M2-H 管道 ACL 先例)。钉在 T8。
4. **打洞 socket 与既有监听端口冲突**(13371/13381/随机源端口被其他应用占用)→ 独占 socket 绑定失败须清晰报错并让出。钉在 T4。
5. **双机时钟偏差导致邀请码时间窗错开**(B 时钟慢 30s,5min 窗实质只剩 4.5min)→ 窗口校验带余量或以 nonce 单次性为主、时间窗为辅。钉在 T5。

---

### Task 1: 服务层稳固包(M3 积压居首项)

**Files:**
- Modify: `src/Qingniao.Service/Session/QuicSessionAcceptor.cs`、`src/Qingniao.Service/Session/SessionCoordinator.cs`(退避)
- Modify: `src/Qingniao.Core/Transport/QuicSessionServer.cs`(accept 握手超时)
- Modify: `src/Qingniao.Service/Ipc/HelperLaunch.cs`(Job object)
- Modify: `src/Qingniao.Service/Program.cs`(助手日志文件 sink 接线)
- Test: `tests/Qingniao.Tests/SessionCoordinatorTests.cs`、`tests/Qingniao.Tests/HelperLaunchTests.cs`

**Interfaces:**
- Produces: `QuicSessionServer` 构造新增可选 `TimeSpan handshakeTimeout = TimeSpan.FromSeconds(10)`——AcceptAsync 内单连接握手超过该时长即关闭该连接(不影响监听)
- Produces: `SessionCoordinatorOptions` 新增 `TimeSpan DeniedReconnectBackoff = TimeSpan.FromSeconds(5)`——Denied/拒绝后同指纹重连须间隔该时长(期内静默丢弃,超时不询问直接按既有拒绝语义)
- Produces: `HelperLaunch.LaunchAsync` 新增可选 `IJobObjectSupport`——把助手进程加入 Job object(KILL_ON_JOB_CLOSE),服务死亡时 OS 兜底回收(现 `LiveServiceProcess` 仅测试侧有)
- Produces: 服务组合根把助手 stdout/stderr 重定向到 `%ProgramData%\Qingniao\logs\helper-<date>.log`(M2 已知边界"助手日志丢失"的修复;日志仅本地)

- [ ] **Step 1: 写失败测试**——(a) 握手超时:fake 传输对端不回握手消息 → `AcceptAsync` 在超时后关闭该连接且监听继续可 Accept(既有测试加慢对端形态);(b) Denied 退避:拒绝后立即重连 → 期内不触发 TrustPrompt/不建立会话,超时后恢复正常流程;(c) Job object:fake 注入断言 AssignProcessToJobObject 被调用(真实现 P/Invoke 单独测试或标注 Live);(d) 助手日志 sink:服务拉起助手的参数/重定向断言(离线)
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(握手超时经 `WaitAsync` 竞速;Job object 用 `CreateJobObject`+`SetInformationJobObject(JobObjectExtendedLimit, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE)`+`AssignProcessToJobObject` P/Invoke,kernel32;助手重定向沿 T7 的 `ProcessStartInfo` 已有管道形态加文件落点)
- [ ] **Step 4: 全门绿零警告** `dotnet test --filter Category!=Live`
- [ ] **Step 5: Commit** `feat: 服务层稳固包——握手超时/Denied 退避/Job object/助手日志落盘`

### Task 2: 共享基础设施提取(M3 积压组)

**Files:**
- Create: `src/Qingniao.Core/Security/NodeFingerprint.cs`(静态:`string Compute(ReadOnlySpan<byte> ed25519PublicKey)` = SHA-256 前 16 hex 小写)
- Create: `src/Qingniao.Core/Security/AclFile.cs`(静态:`WriteWithAcl(path, bytes)` / `EnsureDirectoryAcl(directory)`——SYSTEM+Administrators+当前用户 FullControl、禁继承、temp+Move 原子写)
- Modify: `src/Qingniao.Mesh/YggdrasilIdentity.cs`、`src/Qingniao.Core/Identity/IdentityStore.cs`(改用 AclFile;指纹公式三处归一)
- Modify: `src/Qingniao.Core/Identity/NodeIdentity.cs`(Ed25519PublicKey/X25519StaticPrivate getter 返回副本)
- Modify: `src/Qingniao.Core/Identity/IdentityStore.cs`(`GetOrCreate` 读路径校验文件 ACL,不符 Warn 并纠正)
- Modify: `src/Qingniao.Mesh/NoiseFingerprintHelper`(或 T3 所在处)同步归一
- Test: `tests/Qingniao.Tests/InfrastructureExtractionTests.cs`(等价性:提取前后行为逐项不变)

**Interfaces:**
- Consumes: T2 前的既有行为(所有现有测试不得改动断言)
- Produces: `NodeFingerprint.Compute(byte[])` 与 `NodeIdentity.Fingerprint` 恒等;`AclFile.WriteWithAcl` 与 `IdentityStore` 旧私有路径行为恒等;`NodeIdentity` 返回的数组为副本(改它不影响内部)

- [ ] **Step 1: 写等价性失败测试**——指纹三来源一致(NodeIdentity.Fingerprint == NodeFingerprint.Compute(pub) == TrustList 所存);ACL 文件落盘后 ACL 断言沿 IdentityTests 既有形态;getter 副本:改返回数组元素 → 内部状态不变
- [ ] **Step 2: 跑确认失败**(NodeFingerprint/AclFile 不存在;getter 副本断言失败)
- [ ] **Step 3: 实现**(提取,`YggdrasilIdentity`/`IdentityStore`/指纹公式三处改调用共享件;行为逐字不变)
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `refactor: 指纹公式与 ACL 原子写提取共享助手(终审积压)`

### Task 3: STUN 客户端与 NAT 分类(LinkManager)

**Files:**
- Create: `src/Qingniao.LinkManager/Nat/StunClient.cs`(RFC 5389 Binding Request/Response,XOR-MAPPED-ADDRESS;复用 M1.5 qbridge 已验证的报文构造)
- Create: `src/Qingniao.LinkManager/Nat/NatBehavior.cs`(record:`IPEndPoint MappedAddress`、`bool ConsistentAcrossServers`、`bool ConsistentAcrossAttempts`、分类 `NatClass { Eim, SuspectedSymmetric, Unknown }`)
- Create: `src/Qingniao.LinkManager/Nat/NatProber.cs`(编排:同 socket 对多 STUN 服务器各查 2 次 → 分类;服务器列表参数化,默认 Google/Cloudflare)
- Test: `tests/Qingniao.Tests/NatProberTests.cs`(离线:本机起 fake UDP "STUN" 服务器应答可编程)

**Interfaces:**
- Produces: `NatProber.ProbeAsync(IPEndPoint[] stunServers, CancellationToken) → NatBehavior`;`NatBehavior.NatClass` + `string HonestWarning`(对称/未知时为人读的诚实警告文案,含补救选项文案——硬性诚实原则)
- Consumes: UdpClient(in-box);STUN 报文构造沿 qbridge 经验(20B 请求、magic cookie 0x2112A442、XOR-MAPPED-ADDRESS 0x0020 解析)
- 测试 fake:可编程应答器——同 socket 两问同答 = EIM;两问不同映射 = 疑似对称;服务器间不一致 = 疑似对称;超时 = Unknown

- [ ] **Step 1: 写失败测试**(四形态:EIM/对称跨服务器/对称跨尝试/Unknown,全离线 fake socket)
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(报文构造/解析参照 qbridge `StunQuery` 已验证实现;超时 4s/问,整体 ≤15s)
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `feat: STUN 客户端与 NAT 行为分类(RFC 5780 风格交叉探测)`

### Task 4: 打洞会话引擎(PunchSession,qbridge 产品化)

**Files:**
- Create: `src/Qingniao.LinkManager/Punch/PunchConfig.cs`(`(IPEndPoint BindEndPoint, int PublicPort = 0)` 等)
- Create: `src/Qingniao.LinkManager/Punch/PunchSession.cs`(独占公网 socket;QNGPUNCH 8B 互发 500ms;对端注册经 `SetPeer(IPEndPoint)`;收到打洞包事件 `PunchReceived`;桥接目标 `BridgeTarget(IPEndPoint localYggListener)` 可选挂接)
- Create: `src/Qingniao.LinkManager/Punch/PunchPacket.cs`("QNGPUNCH" 常量与识别)
- Test: `tests/Qingniao.Tests/PunchSessionTests.cs`(离线:loopback 双引擎互打)

**Interfaces:**
- Consumes: T3 `NatProber`(映射发现);M1.5 qbridge 已验证语义(独占 socket/500ms 互发/仅认登记对端/打洞包不出桥)
- Produces: `PunchSession : IAsyncDisposable`——`Task StartAsync(ct)`;`void SetPeer(IPEndPoint)`;`Task<IPEndPoint> WaitForPunchAsync(TimeSpan timeout, ct)`(对端打洞包到达 = 洞开);`IPEndPoint LocalMapping` 属性;`RegisterBridge(IPEndPoint yggLoopbackListener)`(挂接后:公网入流 → ygg 回环监听,ygg 回流 → 公网 socket;沿 qbridge 形态)
- 生命周期纪律(M2 冷却教训内建):对端未注册不发送;对端变更即更新;Dispose 全链释放;无任何忙转路径

- [ ] **Step 1: 写失败测试**——loopback 双 PunchSession:互设对端 → 双方 `WaitForPunchAsync` 均在超时内完成 → `RegisterBridge` 后经 A 桥注入的 UDP 数据报从 B 桥桥接目标原样出(字节相等、方向正确)→ Dispose 后 socket 释放
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(qbridge 语义直译;socket 绑定"出网源 IP"的实测坑注释保留)
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `feat: 打洞会话引擎(qbridge 产品化:互发打洞包+对端注册+桥接挂接)`

### Task 5: 两档邀请码(Core/Invites)

**Files:**
- Create: `src/Qingniao.Core/Invites/InvitePayload.cs`(record:`int Version`、`byte[] Ed25519PublicKey`、`IReadOnlyList<IPEndPoint> MappedAddresses`、`DateTimeOffset NotBefore/NotAfter`、`byte[] Nonce`(16B)、`InviteKind Kind`)
- Create: `src/Qingniao.Core/Invites/InviteCodec.cs`(`static string Encode(InvitePayload, byte[] ed25519Seed)` → base64;`static bool TryDecode(string, out InvitePayload?, out string? error)`——验签(Ed25519,NSec 已有)、版本、过期(允许 `clock skew tolerance 30s`)、地址合法性)
- Create: `src/Qingniao.Core/Invites/InviteKind.cs`(enum:`Trust`(信任码:授予查看/控制)与`Join`(入网码:授予 mesh 对等))
- Modify: `src/Qingniao.Service/Session/TrustList.cs`(新增 `Revoke(fingerprint)`——移入 denied;现有 `Deny` 保留别名)
- Test: `tests/Qingniao.Tests/InviteTests.cs`

**Interfaces:**
- Produces: `InviteCodec.Encode(InvitePayload, seed)` → base64 单行字符串;`TryDecode(text)` → 校验签名(失败=篡改拒绝)、`NotBefore/NotAfter` 窗口(默认 5 分钟,时钟偏差容差 30s 由调用方经参数注入当前时间以测试)、公钥/地址形状;任一失败 = false + error 文案
- Consumes: T2 `NodeIdentity`(seed 签名);NSec(已有)
- 两档差异:`Kind` 字段进载荷并签入签名;消费方(T6/T7)按 Kind 分流——Trust 码 → 信任列表预置(替代控制台弹窗的无人值守通道);Join 码 → mesh 侧 `AllowedPublicKeys` 白名单加入
- 吊销 = TrustList `Revoke`(trust→denied 迁移)+ Join 白名单移除;吊销后同指纹的新码仍被拒(denied 优先)

- [ ] **Step 1: 写失败测试**——(a) 编解码往返逐字段相等;(b) 篡改 payload 单字节 → TryDecode false;(c) 错误 seed 编码 → 对端验签 false;(d) 过期码(NotAfter 过去)→ false 且 error 含"过期";(e) 未生效码(NotBefore 未来 ±30s 容差两侧各一测);(f) Kind 进载荷且被签名覆盖(改 Kind → 验签 false);(g) Revoke:trusted→denied 迁移、 Classify 变 Denied、再 Trust 可恢复
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(签名对象 = 载荷规范化序列化(字段定宽)+ Kind;base64 无换行;错误文案人读)
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `feat: 两档邀请码(信任码/入网码:载荷签名编解码、过期窗口、吊销)`

### Task 6: 邀请驱动的打洞编排(LinkManager/Service 整合)

**Files:**
- Create: `src/Qingniao.LinkManager/Punch/InvitePunchOrchestrator.cs`(邀请码导入 → 本侧 NAT 探测(T3)→ 自打洞会话(T4)→ 对端载荷映射地址注入 `SetPeer` → 互发窗口 → `WaitForPunchAsync` → 桥接挂接 → 注入 yggdrasil)
- Create: `src/Qingniao.LinkManager/Punch/PunchOutcome.cs`(record:成功=桥接就绪信息 / 失败=诚实原因分类(对称 NAT/超时/对端不响应))
- Modify: `src/Qingniao.LinkManager/LinkOrchestrator.cs`(新增邀请码入口;对称 NAT 检出 → 先发诚实警告事件再决定)
- Modify: `src/Qingniao.Service/Program.cs`(服务组合根接线:邀请码命令/事件;对端映射地址集逐个尝试)
- Test: `tests/Qingniao.Tests/InvitePunchOrchestratorTests.cs`(离线:fake PunchSession/NatProber)

**Interfaces:**
- Consumes: T3 `NatProber`、T4 `PunchSession`、T5 `InviteCodec`(对端码解码得映射地址集与公钥);既有 `LinkOrchestrator` 注入路径(admin addPeer)
- Produces: `InvitePunchOrchestrator.RunPunchAsync(InvitePayload peerInvite, InvitePayload selfInvite, ct) → PunchOutcome`;成功时桥接监听端点可被 yggdrasil `addPeer quic://127.0.0.1:<port>` 指向(M1.5 R2 已证此形态 Up)
- 对称 NAT:探测阶段即产出 `HonestWarning` 事件(硬性诚实原则),编排继续尝试但失败分类如实
- 时间窗对不齐的容忍:打洞互发不依赖严格窗口,依赖 QNGPUNCH 持续互发(M1.5 教训:maxbackoff 高频弥补)

- [ ] **Step 1: 写失败测试**——(a) fake 双编排器互导对方码(fake NAT 同映射)→ 双方 PunchReceived → 桥接挂接 → Outcome.Success;(b) fake NAT 报对称 → Outcome 失败分类=对称 NAT 且 HonestWarning 事件先于打洞尝试;(c) 对端映射全部不可达 → 超时分类(诚实原因);(d) 邀请码过期(T5 拒绝)→ 编排不启动
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**(编排纯状态机,全部依赖注入可测;服务组合根接线最小化)
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `feat: 邀请驱动的打洞编排(探测→互发→桥接→注入,对称 NAT 诚实警告)`

### Task 7: 锁屏/UAC 注入 SPIKE(§12 首个 spike,研究任务)

**Files:**
- Create: `docs/spikes/2026-12-xx-lockscreen-injection-spike.md`(实验矩阵/证据/裁定)
- Create: `scripts/m35-kit/`(spike PoC 工具,沿 M1.5 qbridge 先例;不进 src,不进门)

**Interfaces:**
- Produces: **裁定记录**:选定通道(服务侧注入 vs UIAccess)与理由、约束清单(签名/安装位置/权限/杀软影响)、失败边界
- 本任务无 src 代码、无单元测试;产出为证据与裁定(T8 按裁定实现)

**要回答的问题(实验矩阵):**
1. 锁屏(安全桌面)与 UAC 提示下,现 M2 架构的哪一层失效?(已实测:采集 AccessLost——M3 须回答**注入**侧同问)
2. 方案 S1 服务侧:SessionHelper(交互会话)在锁屏下 SendInput 是否天然失效?服务(SYSTEM)以 `WTSGetActiveConsoleSessionId`+`CreateProcessAsUser` 在安全桌面注入是否可行(证据级别)?
3. 方案 S2 UIAccess:UIAccess=true 清单 + 自签名证书 + Program Files 安装的完整约束清单与最小 PoC(自签 UIAccess 需将证书装入可信根,本机验收可行;分发形态如实记录)
4. 方案 S3 混合:锁屏期间改"注入暂停+恢复"(M2 语义)是否已满足 §11"锁屏下可操作"的最低解释(与设计者/用户确认口径)
5. 公司机器(SWX)策略对 UIAccess/驱动加载的限制实测

- [ ] **Step 1: 文献与既有证据梳理**(§12、UU 类产品公开行为、MSDN UIAccess 文档)
- [ ] **Step 2: PoC 实验**(每方案最小可运行证据;真锁屏由操作者配合按键确认)
- [ ] **Step 3: 裁定文档落盘**(选定通道、约束、风险、M3 通道实现输入)
- [ ] **Step 4: Commit** `docs: 锁屏/UAC 注入 spike 裁定(通道选型与约束清单)`

### Task 8: 锁屏/UAC 注入通道(按 T7 裁定实现)

**Files:**
- 按 T7 裁定(预期:Modify `src/Qingniao.SessionHelper/`(通道挂接)+ 可能新增 `src/Qingniao.SessionHelper/UIAccess/`;Test: `tests/Qingniao.Tests/InputLiveTests.cs` 扩展)

**Interfaces:**
- Consumes: T8 前的 `IInputInjector`(M2);T7 裁定的通道
- Produces: 锁屏/安全桌面下的注入通道,且**通道进程身份绑定服务校验**(Review Focus 3;沿 M2-H 管道 ACL 先例)
- 计划按裁定占位:**本任务的 Files/Interfaces 在 T7 裁定后由控制器补全进计划**(裁定门,见下)

- [ ] **Step 1:(T7 裁定后补全)按裁定写失败测试**——锁屏下注入事件到达安全桌面(操作者按键确认 + 可编程断言)
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 实现**
- [ ] **Step 4: Live 验证**(操作者配合:锁屏 → 主控端操作 → 被控端锁屏界面响应)
- [ ] **Step 5: Commit** `feat: 锁屏/UAC 注入通道(按 spike 裁定)`

**⚠️ 裁定门**:本任务在 T7 完成后、实现前,控制器把裁定摘要呈报用户确认通道选型(涉及 UIAccess 签名/安装形态等产品级决定)。

### Task 9: 助手运行形态与载体回归(积压组)

**Files:**
- Modify: `tests/Qingniao.Tests/`(新增载体级双向回归:服务端(被控)→ 客户端(主控)方向帧流——终审积压"M2-B 生产方向")
- Modify: `README.md`(已知边界更新:锁屏注入通道落地后的边界变化)

**Interfaces:**
- Consumes: T4 载体(既有 QuicCarrierTests 形态)
- Produces: 双向帧流回归测试(角色对称断言)

- [ ] **Step 1: 写失败测试**——server→client 方向 3 帧流(client 侧 ReceiveVideoFrameAsync 收到、保序、字节相等)与既有 client→server 并存
- [ ] **Step 2: 跑确认失败**
- [ ] **Step 3: 最小实现/修复**
- [ ] **Step 4: 全门绿零警告**
- [ ] **Step 5: Commit** `test: 载体级 server→client 帧流回归(M2-B 生产方向)`

### Task 10: README M3 章节 + 双机/打洞验收 runbook

**Files:**
- Modify: `README.md`(M3 章节:邀请码流程(两档)、打洞前置(NAT 探测/对称警告)、防火墙口径变化、已知边界)
- Modify: `docs/runbooks/`(新增 `m3-punch-acceptance.md`:A→B→C 验收操作者步骤,沿 M2 双机 runbook 风格)

**Interfaces:**
- Produces: 操作者验收 runbook(A→B→C 全链路;锁屏注入验收步骤;对称 NAT 时的诚实出路文案)

- [ ] **Step 1: 写 README M3 章节 + runbook**(命令/路径/默认值逐条对实构建交叉核对)
- [ ] **Step 2: 文档一致性走查**(能离线验证的验证;交互步骤标"验收时执行")
- [ ] **Step 3: 全门绿零警告**
- [ ] **Step 4: Commit** `docs: M3 打洞与邀请码运行手册`

### Task 11: 验收执行(A→B→C;操作者+控制器协作)

**Files:**
- Modify: `docs/milestones.md`(验收记录)

**Interfaces:**
- Consumes: T1-T10 全部;三台真机(A=HP_TJ 家宽 / B=SWX 公司 NAT / C=VPN 内机器,§11 验收要求;C 机器需操作者确认可用性)

- [ ] **Step 1: 邀请码全流程**(B 生成入网码 → A 导入 → mesh 对等;A 生成信任码 → B 导入 → 远控免弹窗)
- [ ] **Step 2: 打洞会话**(跨 NAT:A/B 分属不同 NAT;打洞成功 → 会话 → 延迟记录;失败 → 诚实分类记录)
- [ ] **Step 3: A→B→C 全链路**(经 B 的 mesh 到 C;C 机器可用性确认)
- [ ] **Step 4: 锁屏下可操作**(锁屏注入通道 Live)
- [ ] **Step 5: 回填 milestones**(数字/现象/偏差),M3 验收结论

## Self-Review 结论

- **Spec 覆盖**:§10 发现优先级(T3 STUN/NAT 分类、T6 打洞编排、IPv6 机会性沿 M0)、诚实出路(T3 警告文案+T6 失败分类)、邀请码语义(T5 两档+过期+吊销+TOFU)、注入方式已知风险(T4 桥接形态,M1.5 已证)、M3 验收(T11:A→B→C+锁屏)——全覆盖;§12 锁屏 spike(T7 裁定门)
- **积压覆盖**:终审 BACKLOG-M3 清单逐项:T1(握手超时/退避/Job/日志 sink)、T2(提取三件+副本+ACL 检查)、T4(_opened 退役语义并入 PunchSession 生命周期)、T9(载体级双向)——`SessionCrypto._opened` 退役未单列(会话级 API 变更,M4 长会话时随自研 UDP 路径一并处理;M3 会话时长短,风险已记录)——如实记录为范围外
- **类型一致性**:InvitePayload 字段/InviteCodec 签名在 T5 定义、T6 消费;PunchSession 在 T4 定义、T6 消费;NatBehavior 在 T3 定义、T6 消费——无漂移
- **Review Focus**:五类输入各有钉子任务(T5 过期吊销/T3+T6 对称诚实/T8 通道滥用/T4 端口冲突/T5 时钟偏差)
- **比例**:与 M2 计划同量级;测试代码只钉断言;T7/T8 带裁定门(spike 性质)
- **验收资源注记**:§11 M3 验收需三台真机(A/B 已备,**C=VPN 内机器需操作者确认**);跨 NAT 打洞的成败受真实 NAT 对约束(诚实原则的最终检验),失败本身即有效成果(记录分类)
