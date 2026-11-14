# M2 计划评审与修订记录(2026-11-14,T4)

> 任务书 §4:对 `docs/superpowers/plans/2026-11-12-m2-streaming-mvp.md` 逐项核查 12 个候选问题,
> 输出 `Confirmed Bug / Design Risk / Needs Spike / Acceptable` 判级;修订后的计划随本文件同批提交。
> **修订不等于实施授权:M2 计划修订后仍处"待用户批准"状态。**

## 判级总表

| # | 候选问题 | 判级 | 处置 |
|---|---|---|---|
| M2-A | FrameHeader 宣称 16 字节,字段实为 ≥17 字节 | **Confirmed Bug** | 布局定为 24 字节定长(含 7 字节保留域),LE,测试钉死字节数;协议版本入 SessionHello |
| M2-B | T7/T8 的 IPC 帧与输入方向互相矛盾 | **Confirmed Bug** | 数据流图钉死:帧 = Helper→Service→Viewer,输入 = Viewer→Service→Helper;T7 Active 句改正,管道消息名与方向绑定 |
| M2-C | Desktop Duplication 产 BGRA8,计划却约定 CaptureFrame=NV12 | **Confirmed Gap(事实错误)** | T5 增加 GPU BGRA→NV12 转换组件(ID3D11VideoProcessor 优先);零拷贝边界重定义为"采集→转换→编码全程 GPU 常驻";转换延迟/拷贝次数列为 Needs Spike |
| M2-D | Noise_XX 的 X25519 静态身份与 Ed25519 长期身份无绑定定义 | **Confirmed Gap(协议洞)** | 规范定死:握手 payload 携带 {Ed25519 公钥 + 对 transcript hash 的 Ed25519 签名},双方于 XX 完成前验证签名+信任列表指纹;X25519 静态密钥为身份文件伴生密钥,归属由签名锁定;拒绝 TLS1.3-mTLS 替代(schannel 无 Ed25519 证书,设计 §9 钉死 Ed25519);签名字节序与验证时机列为 Needs Spike(实现任务内先对测试向量) |
| M2-E | QUIC 自带 TLS1.3,再叠 Noise 的层间关系不清 | **Acceptable(需规范)** | 威胁模型入计划:QUIC TLS=管道加密(自签证书,不作信任锚);Noise=唯一身份认证与端到端机密层,中继不可解密的依据;yggdrasil 中继只见 QUIC 密文,内层 Noise 密文双保险为有意冗余 |
| M2-F | 单 NoiseSession 承多并发流的 nonce/乱序矛盾 | **Confirmed Gap(协议洞)** | 重构为 SessionCrypto:XX split 后按 HKDF(master, direction‖streamKind‖senderStreamSeq) 派生每流密钥,nonce=每流独立计数器;跨流乱序天然安全,流内 QUIC 有序;每流 2^31 帧上限;T3/T4 接口随之改为 OpenStream(kind) 每流加密通道 |
| M2-G | 发送端 Stopwatch tick 跨机直接求差算单向延迟 | **Confirmed Bug** | CaptureTimestampTicks 用途收窄为发送端域内指标(帧间隔/抖动/采集→编码耗时);端到端口径改为:输入注入回执 RTT(精确)、控制 ping RTT(网络)、RTT/2(标注估算)、glass-to-glass(手工验收);LatencyMeter 拆 RttMeter+JitterMeter |
| M2-H | DPAPI(CurrentUser)与服务账户(SYSTEM)/助手账户边界冲突 | **Confirmed Gap** | 移除 DPAPI 依赖:身份私钥放 `%ProgramData%\Qingniao\identity`(与 T1 yggdrasil 密钥同目录先例),ACL=SYSTEM+Administrators+服务账户,禁继承;持有边界:私钥仅 Qingniao.Service 持有,SessionHelper 永不接触;管道 ACL+客户端身份校验入 T7 规格;DPAPI 降级为可选强化(LocalMachine 域) |
| M2-I | "全 GPU 零拷贝"与 base64 JSON 管道转发冲突 | **Acceptable(澄清后)** | 零拷贝边界=采集→转换→编码(GPU 内);编码后字节本在 CPU,8-20Mbps 下 base64 开销(约 1.33×,几 MB/s)可接受;帧数据管道消息改为长度前缀二进制(小改),控制消息保持 JSON 行 |
| M2-J | "静止桌面 2 秒 ≥10 帧"的 Live 测试设计 | **Confirmed Bug(测试设计)** | 拆三场景:变化场景(测试自造画面变化)≥10 帧/2s;静止场景断言超时路径返回 null 不抛;锁屏场景断言优雅暂停(Warn)不崩溃 |
| M2-K | Session 0/安全桌面/UAC 能力被提前假定 | **Acceptable(补强措辞)** | 计划本已归 M3;加严:M2 明确不承诺安全桌面注入,SendInput 仅交互桌面有效,M3 锁屏 spike 为硬门禁 |
| M2-L | 延迟验收口径不完整 | **Confirmed Gap(口径)** | 指标分类学入计划:网络 RTT / 输入响应 RTT / 发送端管线段 / 查看端呈现段 / glass-to-glass(手工);场景分 LAN 回环、双机 LAN、公网(M4);M2 只"测得并记录" P50/P95/P99,不设未经验证的绝对阈值 |

## 交叉影响与依据

1. **M2-H 与本日 T1 的关系**:T1(P0-1)已确立 `%ProgramData%\Qingniao\identity` + NTFS ACL(禁继承、SYSTEM/Admins/当前用户)+ fail-closed 的密钥存放先例(yggdrasil 私钥,PrivateKeyPath/PEM 方案,见 docs/reviews/2026-11-14-p0-baseline.md §4 与 docs/reviews/2026-11-14-identity-persistence.md)。M2 应用身份(Noise/Ed25519)沿用同目录、同 ACL 模式但**文件独立**(yggdrasil 身份 ≠ 应用会话身份,轮换与生命周期不同)。
2. **M2-D 拒绝 mTLS 的依据**:设计 §9 允许 "Noise_XX 或 TLS 1.3 mutual",但身份钉死 Ed25519;Windows schannel 不支持 Ed25519 证书 → TLS mutual 只能配 ECDSA/RSA 证书,与身份要求冲突。故选 Noise_XX + 签名绑定 payload。
3. **M2-F 的每流密钥是对 Noise 规范的扩展用法**(HKDF 自 split 密钥派生),非 Noise 标准内容:实现时须对测试向量验证 HKDF 链,并在协议文档标注"扩展点"。若实现期发现不可收敛,回退方案 = 视频改单流(放弃每帧一流,牺牲 §8.3 M2 策略)——此回退**须回报用户**再动。
4. M2-A/M2-B/M2-G/M2-J 为文本级错误,直接改计划文本;M2-C/D/F/H 涉及接口签名变化,已在修订版计划中同步(见计划修订标记 `[T4 修订 2026-11-14]`)。

## 修订后状态

`docs/superpowers/plans/2026-11-12-m2-streaming-mvp.md` 已按上表修订;Self-Review 节同步更新。
**G3 判级:PASS(评审完成、矛盾澄清、计划内部一致);这不构成 M2 实施授权,计划仍待用户批准。**
