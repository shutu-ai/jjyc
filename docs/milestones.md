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

## M2 串流 MVP(QUIC 版)— 🔶 计划已修订待批准(未获实施授权)

- **验收标准(§11)**:LAN 内可流畅操作,测得延迟数据
- **尖刺已完成(2026-11-12)**:Spike 1 MFTEnumEx——本机 3 个 Intel 硬编确认,NV12→H264 硬编过滤命中 2,HEVC 类型过滤=0 而 H265 硬编存在(裁定 MFT-R1:无过滤枚举+激活后协商,类型过滤不可信);Spike 2 System.Net.Quic——Win11 开箱可用,4 路并发流回显校验通过,RTT 73µs(裁定 QUIC-R1 schannel 私钥须 PFX 重导入、QUIC-R2 ALPN 双处设置、QUIC-R3 服务端 TLS 走 ConnectionOptionsCallback)
- **计划**:`docs/superpowers/plans/2026-11-12-m2-streaming-mvp.md`(11 任务),**待用户批准**
- **计划内预记偏差(批准后生效)**:M2 数据路径经服务进程代理、助手直连留 M4 重审;UI=WPF+HwndHost;Noise_XX 用 in-box 原语(Ed25519/X25519 in-box 可用性为 T2 实测门,缺失则裁定换 NSec);D3D/MF 绑定用 Vortice(任务内置能力核查门,缺失面手写 interop)
- **边界**:锁屏/UAC 注入按 §11 归 M3;M2 只保证会话不崩、解锁后恢复

## M3 IPv4 打洞 + 两档邀请码 + 锁屏/UAC 注入 — ⬜ 未开始

## M4 自研 UDP+FEC 视频路径、自适应码率、多显示器 — ⬜ 未开始
