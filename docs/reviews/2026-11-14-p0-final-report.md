# Qingniao P0 + M1.5 执行报告(2026-11-14)

- Baseline HEAD: `182664544a1c77e3c610430b32851ec93c808b49`(=任务书参考基线)
- Final local HEAD: `fdc2b68`(见下方提交链)
- Worktree status: 干净(全部已本地提交,**未 push**——按任务书禁止自动 push)
- Yggdrasil actual version: 0.5.15(`tools/yggdrasil/yggdrasil.exe -version` 实测)
- .NET SDK version: 10.0.404

## 提交链(本地,无署名行)

| 提交 | 内容 |
|---|---|
| `a442803` | feat: yggdrasil 节点身份持久化(PrivateKeyPath + fail-closed 密钥存储) |
| `3acf59f` | docs: 身份持久化评审文档与 README「身份与备份」节 |
| `c309867` | docs: P0 基线核查、M1.5 跨 NAT 可行性尖刺、安全审计与 M2 计划修订 |
| `dc56a5c` | fix: 看门狗无子进程续链与身份失败可见性(审查修复波) |
| `fdc2b68` | feat: mesh 暴露面最小配置化(AllowedPublicKeys/组播开关)与裸网 WARN |

## Gate Summary

| Gate | 结论 | Evidence |
|------|------|----------|
| G1 身份稳定 | **PASS(进程级)+ BLOCKED_ENV(Windows 重启单项)** | 双启动/看门狗杀进程重启身份逐字一致(Live 3/3 真二进制 headless 实测,免管理员);运行时预演与离线 `-address` 预测精确吻合;审查独立复验 + 修复波(看门狗死路已修)。Windows 重启保持待操作者按 README「身份与备份」runbook 单次执行,未以进程重启冒充 |
| G2 NAT 首连 | **BLOCKED_ENV** | 本机侧证据链完整:UDP 出站 + 双 STUN 服务器同映射(EIM,非对称,打洞友好);v0.5.15 quic:// peering 双实例对照组 PASS(Up/RTT 0.52ms/双向数据);路线裁定 R1 预约同时外拨。跨 NAT 终判缺第二台真机——runbook(headless 免管理员,~10 分钟/侧)就绪待操作者,结果回填表在 spike 文档 |
| G3 M2 计划修订 | **PASS** | 12 项候选问题逐项判级(4 Confirmed Bug:帧头 17≠16 字节、IPC 方向矛盾、跨机 Stopwatch 求差、静止桌面测试;3 Confirmed Gap:Noise 单会话多流 nonce 矛盾、Ed25519 绑定缺失、DPAPI 服务账户冲突)——计划全文修订(带 [T4 修订] 标记)。**修订不等于实施授权:M2 仍待用户批准** |

## Completed Changes

- **身份持久化**(src/Qingniao.Mesh/YggdrasilIdentity.cs 等,12 文件 +1161/-18):PEM/PKCS#8 fail-closed 密钥存储(损坏绝不重生成)、受限 ACL、原子写、并发首启、取消原子性;YggdrasilExportKeyFactory(genconf→exportkey 两步离线,零自研密码学);Host 启动前离线锁定期望公钥 + getSelf 归一交叉校验;看门狗重启链修死路 + LastRestartError 可见性。测试 +26 非 Live +3 Live
- **安全配置化**(fdc2b68):MeshConfig +allowedPublicKeys/+multicastEnabled,writer 发射矩阵 6 用例,裸网 WARN,ConfigStore DTO 补字段;键语义经真机 `-normaliseconf` 实证
- **文档**:baseline(六级矩阵/勘误/裁定)、spike(实验矩阵/对照组实证/回填表)、runbook(双机单次步骤)、security-audit(8 项)、m2-plan-review(12 项判级)、M2 计划修订、milestones 更新(M1 不标全面通过)、README「身份与备份」

## Real Tests

- 非 Live:**249/249 通过、0 失败、0 跳过,零 warning**(基线 217 → +32;独立复验两次:架构位与审查者各一次)
- 单机 Live(身份,headless 免管理员):**3/3 PASS**(双启动一致/看门狗重启一致/genconf 工厂)
- 双机同 LAN:**NOT_RUN**(待第二台机器)
- A/B 跨 NAT:**NOT_RUN**(G2=BLOCKED_ENV,runbook 就绪)
- A→B→C:**NOT_RUN**(依赖上项,且须确认 B 侧网络策略)
- 仓库既有 TUN 类 Live 测试(Phase 1 T5/T12):**NOT_RUN 本会话**(非管理员;与本次改动无关,2026-11-12 曾 5/5)

## Known Blockers

1. G1 Windows 重启身份保持——操作者单次 runbook(README「身份与备份」)
2. G2 跨 NAT 终判——操作者双机执行 docs/runbooks/m1.5-two-site-connectivity.md(§结果回填表)
3. 双机同 LAN 发现/Peering(M1 等级 ③④)——可并入同一双机会话执行
4. 本会话非管理员:既有 TUN 类 Live 测试未跑(身份类 Live 已用 headless 绕开)

## Security Review

- **密钥**:私钥文件 ACL 禁继承(SYSTEM/Admins/用户);密钥材料零日志(git grep 验证仅格式常量与合成夹具);genconf 临时 conf 移入受 ACL 保护的 identityDir;超龄 tmp 清扫
- **暴露面**:mesh 监听 0.0.0.0:13371 + 空白名单 = 裸网(现为显式 WARN + 配置化白名单);组播默认开(现为配置开关);admin 仅回环(保持);防火墙动作仅存在于操作者 runbook,零自动改动
- **策略红线**:未引入公网中继/厂商云/网易 UU 资产;未绕过任何 NAT/VPN 策略;测试均在临时目录与授权端点(STUN 公共服务)内;个人公网 IP 已按任务书脱敏
- **授权边界**:未启动 M2 实施;未 push;未动远端

## Next Decision(仅供用户决策,代理不自行行动)

1. **push 授权**:5 个本地提交是否推送 origin/main
2. **双机会话**:何时执行 runbook(G2 终判 + M1 等级 ③④ 一次跑完;代理可实时解读回填)
3. **M2 计划**:修订版是否批准进入实施(批准即按 Phase 1 同款子代理 SDD 开工)
