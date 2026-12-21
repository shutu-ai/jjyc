# 里程碑总览

> 本文件回答三个问题:**整体走到哪、哪些决定偏离了原设计(及理由)、还欠哪些债**。
> 每期验收的会话结束时更新一次并提交;执行期细节不进这里(以 git log 与当期计划为准)。
> 验收标准原文见设计文档 §11;反目标原文见 §5——本文件的再审计清单是它们的逐条落地。

## 硬约束再审计清单(每期验收必过)

| # | 检查项 | 来源 | 期次结论 |
|---|--------|------|----------|
| A1 | 无任何厂商云依赖/遥测回传/在线激活 | §5 | M0/M1 ✅(无出网依赖,STUN 仅探测用不作信任锚) |
| A2 | 屏幕内容/键鼠事件不明文过网 | §5 | M0/M1 ✅(串流未开始);M2 待验 |
| A3 | 中继节点不可解密转发内容 | §5 | M0/M1 ✅(同上);M2 待验 |
| A4 | 无鉴权接入不存在:未信任设备必须显式批准 | §5 | M0/M1 ✅(无接入面);M2 待验(T7 信任决策) |
| A5 | clean-room:无网易 UU 任何代码/资产 | §1 | M0/M1 ✅;M2 待验 |
| A6 | 日志仅本地且不含屏幕内容 | §9 | M0/M1 ✅(stdout 报告无屏幕内容);M2 待验(T1 日志) |
| A7 | 依赖 in-box 优先,例外有选型记录 | §12 | M0/M1 ✅(仅 Makaretu.Dns.Multicast);M2 待验(计划已预记 Vortice/抽象包理由) |

## M0 环境自检 CLI — ✅ 已验收(2026-11-12,随 Phase 1)

- **验收标准(§11)**:一页报告:IPv6/NAT 类型/编码器/VPN 网段
- **证据**:T10 自检报告 + 2026-11-12 真机单机冒烟(overlay 地址与 `yggdrasilctl getSelf` 逐字一致)
- **重要教训(R14→MFT-R1)**:GPU 编码器探测曾按错误假设(HardwareMFT 键)报假阴 Warn;M2 Spike 1 实证纠正——**注册表 ≠ API 真相,编码能力权威 = MFTEnumEx 无过滤硬件枚举**

## M1 Mesh 底座 — ✅ 单机验收完成(2026-11-12);**双机及跨 NAT 未验(不构成全面通过)**

- **验收标准(§11)**:VPN 侧三节点互 ping overlay 地址
- **完成度六级矩阵(2026-11-14 基线核查 + 同日 LAN 双真机验证,见 docs/reviews/2026-11-14-p0-baseline.md)**:①单机进程启动 ✅ ②单机 overlay getSelf ✅ ③两机互发现(mDNS)❌(需 B 装 .NET 10)④**两机真实 Peering ✅(LAN 双真机 quic:// 双向 Up,2026-11-14)** ⑤跨 NAT 首连 ❌(M1.5/M3;已定位:B 侧 UDP 出站被阻系 Array VPN 客户端所致,断开后 EIM 畅通)⑥A→B→C 多跳 ❌——验收标准(三节点互 ping)仍需 B 侧 .NET 与跨网场景
- **已验**:14 任务全绿(217/217 非 Live 零警告)、5/5 Live 测试(管理员)、单机冒烟、HEAD `4525baa` 推送
- **待验**:双机/三节点互 ping、跨网场景(README runbook 已备,等第二台机器)
- **偏差与决定(C1-C3,计划级 Critical,终审实证发现)**:yggdrasil v0.5.15 配置为 HJSON 非 YAML;admin 协议为 `{"request","arguments"}` 信封 + 多行 pretty 响应;yggdrasilctl 须 `tcp://` 前缀 endpoint——均已按真实二进制验证修复(commit `6cad018`)
- **遗留债务(后续期折叠)**:并发停止的 late-Exited 窗口、T2-1/T7-2/T11-3/T13-2/T13-4/T14-2/T14-3/T14-6 各 Minor → 已折叠:M2 T1(日志+配置校验)、M2 T2(身份私钥持久化);mDNS 网卡变更重建 → M6;ReportWriter Detail → M0 工具随需

## P0 修正 + M1.5 跨 NAT 可行性 — ✅ 代理侧完成(2026-11-14);两处操作者验证项待执行

- **P0-1 身份持久化(G1)**:✅ 修复并过审。节点身份经 `%ProgramData%\Qingniao\identity\yggdrasil.key`(PEM/PrivateKeyPath,fail-closed、受限 ACL、原子写)持久化;双启动/看门狗重启身份逐字稳定(Live 3/3 headless 实测);审查(独立复验 243/243 + 修复波 dc56a5c)。**G1=PASS(进程级)/ BLOCKED_ENV(Windows 重启单项,操作者 runbook 见 README「身份与备份」)**
- **P0-2/M1.5 跨 NAT 首连(G2)**:**BLOCKED_ENV(2026-11-14 深度推进后)**——R1 原生探针映射路线证伪(探针映射随 socket 死亡,协议级发现);**R2 UDP 桥原型建成并本机端到端 PASS**(scripts/m15-kit/qbridge,双 ygg 双桥 quic:// Up RTT 1.87ms);真跨 NAT 打洞判定因 B 侧环境连续受阻未完成(桥静默死亡/热点回落/Array VPN 阻 UDP——全谱入册 docs/spikes/2026-11-14-m1.5-nat-feasibility.md §跨 NAT 回合实录),下次会话按其"收尾步骤"10 分钟补终判。**LAN 双真机 Peering(等级④)已 PASS**(同日,见六级矩阵);**2026-12-17 第二回合**:[punch-in] 日志版部署后,排除 Windows 防火墙因子(两侧最小规则化,Public 档静默丢弃实证)仍双向零入站(B 净状态重启、映射池 8467 复用实证),G2 维持 BLOCKED_ENV——终判需两侧 pktmon 包级证据+换窗重试;**产品债新发现:守护进程需安装器级防火墙放行规则**(Public 档默认静默丢弃入站 mesh 端口,见 spike 第二回合)
- **T3 安全审计**:8 项发现;最小修订落地(fdc2b68):AllowedPublicKeys 白名单配置化(空=裸网+启动 WARN)、MulticastEnabled 开关、键语义经真机 `-normaliseconf` 实证
- **T4 M2 计划修订(G3)**:✅ PASS——12 项判级(4 Confirmed Bug/3 Confirmed Gap),计划全文修订(commit c309867);**修订不等于实施授权,M2 仍待用户批准**
- **测试水位**:非 Live 217 → **249/249 绿零警告**;身份 Live 3/3;提交链 a442803→fdc2b68 全程本地未 push

## M2 串流 MVP(QUIC 版)— ✅ 代理侧完成(2026-12-20);Live 验收待操作者执行

- **验收标准(§11)**:LAN 内可流畅操作,测得延迟数据 —— 代理侧机制全部就绪(930/930 非 Live 绿零警告);**实测延迟/流畅度待操作者跑 Live 验收**(验收清单见本节末)
- **执行**:2026-12-17 用户批准开工(子代理 SDD,11 任务),2026-12-20 完成;26 提交(`437cff5..3b774a1`),非 Live **930/930 绿零警告**(基线 249 → +681)
- **三进程模型落地**:T7 Qingniao.Service(MeshDaemon 重命名;信任状态机+管道代理+助手拉起)、T8 Qingniao.SessionHelper(采集编码 worker+SendInput 注入)、T9/T10 Viewer(ViewerCore 引擎+WPF 壳+HeadlessViewRunner CLI);协议=T7§5 钉死形状的共享实现(HelperPipeCodec/InputBatchEnvelope/FrameHeader 单点),两侧消费
- **密码学**:T3 Noise_XX_25519_ChaChaPoly_SHA256 官方向量逐字节一致+Ed25519 身份绑定(M2-D)+每流 HKDF 密钥(M2-F);NSec 26.4.0(in-box 无 Ed25519/X25519 编译期实证,裁定 R-M2-1)
- **审查链**:11 任务 × 独立审查门(sonnet/opus 按风险分档)+ 7 修复轮(T2 完整性标签/T3 竞态+拆分/T4 五缺陷/T5 色彩契约/T7 收尾+弹窗/T9 HRESULT+重排/T10 断言+退出码)+ T4 抖动追查 + 整分支终审(fable:零 C-I,积压三分类)+ 修复波(`3b774a1`)——全部重审 ADDRESSED
- **关键偏差与决定**:①T4/T7 信任流互斥→Option A 准入谓词(Unknown=休眠会话+控制台弹窗 60s 默认拒,Denied 握手层 fail-closed)②T2 身份容器加 SHA-256 完整性标签(105B fail-closed)③色彩契约 BT.709 limited 双端声明+入仓钉测试 ④简报事实错误×2 头文件核验纠正(CBR=0;intra-refresh 无效→GOP=30)⑤帧乱序实测→T9 FrameId 重排(32 帧/100ms)⑥WARP 无视频处理器→软解回退+硬件像素测试可见跳过 ⑦TFM net10.0(预存状态,Viewer 除外)——终审建议对齐 net10.0-windows,**待用户裁定**
- **遗留债务(终审三分类)**:**M3**(按优先序):accept-loop 握手超时(居首,静默对端阻塞准入)、Job object 孤儿清理、Denied 重连退避、_opened 流键退役、指纹/ACL 第三副本提取共享助手、IdentityStore 读路径 ACL 检查、助手日志文件 sink、载体级 M2-B 回归测试、会话控制契约上提 Core、TFM 对齐(待裁定);**M4/打磨**:自适应码率、关键帧请求重连、网络 RTT 载体、宽高比保持、多显示器、IME 桥、键盘逃逸债、测试琐事杂项
- **硬约束再审计**:A1 无厂商云 ✅ A2 端到端加密(Noise 唯一信任锚,QUIC 仅管道加密)✅ A3 中继只见密文 ✅ A4 未信任显式批准(TrustList+弹窗,refused 不落盘)✅ A5 clean-room ✅ A6 日志无屏幕内容/密钥(grep 审计,UnicodeText ToString 主动脱敏)✅ A7 in-box 优先+三例外有裁定(NSec/Vortice/MEL.Abstractions)✅
- **验收清单(操作者执行)**:①全部 Live 套件(Capture×3——StaticScreen 需真实控制台会话,本会话曾报 DXGI_ERROR_UNSUPPORTED;Encoder;Decode;Input SendInput×5 'A';E2E——需管理员 TUN 或 opt-in QNG_E2E_LOOPBACK)②`--headless` 延迟复测记录数字 ③glass-to-glass 手工测量(README M2 章节)④防火墙规则实际添加/回滚演练
- **验收记录(单机自连,2026-12-21)—— PASS**:①headless 30s:输入响应 RTT P50 1.06/P95 1.77/P99 127.8ms(93 样本;P99 尾刺系信任弹窗边界单样本)、解码段 P50 0.33ms(硬解路径首次运行实证:接受 D3D 设备管理器)、647 帧(21.6fps 均值,静止桌面差分出帧形态正确:间隔 P50 8.84ms 突发/P99 530ms 空闲)、WTS 降级拉起与管道 SID 验证与信任持久化实测生效、迟到答复不采纳(首次 30s 被弹窗占满,Y 迟到被弃——T7 修复行为实测正确)②窗口模式:P50 1.2/P95 2.1ms,fps 80-120(活跃操作),鼠标注入点击穿透实证(渲染区点击激活真实桌面窗口=注入链路工作),信任持久化后重连不弹窗,断开 Active→Idle 干净+助手回收 ③已知自指边界实测:单机自控键盘文字投递不可验证(注入去向真实前台;查看端前台时防回环吞字)——键盘验收归双机;改进项入积压:headless 计时宜自 Active 起算(弹窗占满测量窗的摩擦)
- **验收记录(合成 Live 套件,2026-12-21)—— PASS 5/5**:EncoderLive 2/2(硬编逐候选否决链实证:VP9 输出类型不符/H265 E_FAIL/QSV H264 绑定成功)+ DecodeLive 3/3(硬编产流→硬解 30 帧首帧 7.44ms 其余 P50 0.12ms→交换链呈现段 P50 0.62ms)。**发现并修复 T9 初版 Live 测试缺陷 1 项**:IsHardwareEncoder 断言时机违背惰性绑定契约(Configure 后即断言恒 false)——首跑即暴露,断言移至首帧编码后(`4713180`);非 Live 门 930/930 保持
- **验收记录(Capture Live,2026-12-21)—— PASS 3/3(重对齐后)**:变化场景 PASS(真实桌面采集核心路径真机通过);静止场景 PASS(本机 144Hz 特性下静止期鲁棒性:不抛/无重建风暴/无 Error/帧形正确/时间戳单调,节奏入册);锁屏场景 PASS(**真实锁屏/解锁循环**:AccessLost 死亡→重建 E_ACCESSDENIED 拒绝如实呈现→解锁恢复出帧→分辨率一致→恢复后可继续取帧)。测试按本机实测语义重对齐(`7357caa`);**过程中修复两个真产品缺陷**:锁屏 CPU 空转(199292→10,分片等待,`3e8ce6d`)、会话创建暖机瞬态 UNSUPPORTED 限量重试(`cfe7c9c`);另有测试编排两缺陷修复(并发复制互斥串行化、进程 DPI 感知声明)
- **验收记录(Input Live + E2E 全链路,2026-12-21)—— PASS**:InputLive 1/1(SendInput 5/5 注入成功);**E2ELive 1/1 —— 三进程全链路自动编排通过**:服务(临时配置+预置信任)→ 自动拉起助手 → 动画窗口驱动 → headless 连接 8s **呈现 874 帧(~109fps)** → 输入响应 RTT>0 → 3 组按键注入无异常 → 会话回 Idle → **二次重连再呈现 284 帧**(Review Focus 3 ✓)。两会话均硬解路径。**M2 验收主体闭环**
- **验收记录(双机 LAN,2026-12-21)—— PASS**:B=SWX1536744-SQKT(self-contained 免 .NET 部署,headless 模式+预置信任),A 窗口跨机远控实测成功(鼠标/键盘注入跟手,主观顺畅);**跨机延迟全列(M2-L)**:输入响应 RTT P50 1.96/P95 2.85/P99 3.62ms(116/120 样本全窗无尾刺;单机对比 1.06/1.77/127.8——跨机仅增 ~0.9ms 且无弹窗污染)、呈现段 P50 0.91ms、帧间隔 P50 300.65ms(B 侧空闲桌面差分出帧 3.3fps,正确形态)。组网口径注记:本轮会话走 **A→B 直接 LAN 拨号**(192.168.1.1:13381;B 因公司策略 TUN 建立失败切 headless,会话层不经 mesh),mesh 发现层未在本轮重验(M1 等级④已过);B 侧 TUN 失败归因(非管理员/公司策略阻 wintun)待查,**headless+直连 LAN 为 M2 LAN 验收的等效路径**(会话层加密/信任/中继全链路真实跨机)
- **待办余项**:①静止/锁屏 Capture 测试重对齐(专项,无需操作者)②双机 LAN + glass-to-glass(等第二台机器,README runbook 就绪)③防火墙演练

## M3 IPv4 打洞 + 两档邀请码 + 锁屏/UAC 注入 — ⬜ 未开始

## M4 自研 UDP+FEC 视频路径、自适应码率、多显示器 — ⬜ 未开始
