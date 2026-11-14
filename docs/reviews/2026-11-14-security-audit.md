# 安全态势审计(2026-11-14,T3)

> 任务书 §3.4:对当前 mesh 暴露面、密钥面、管理面、mDNS/组播、测试资产纪律做审计,并给出最小修订。
> 基线:`1826645` + T1(身份持久化)落地中的变更。

## 发现与处置

| # | 面 | 现状(出处) | 风险 | 处置 |
|---|---|---|---|---|
| S1 | mesh 监听 | `Listen: tcp://0.0.0.0:13371`,`AllowedPublicKeys` 空(src/Qingniao.Mesh/YggdrasilConfigWriter.cs:13-15;README「Phase 1 安全态势」已自述"先通后严") | 任何可路由到 13371 的主机可 unauthenticated peering,进入 overlay 拓扑(逐跳加密下内容不可读,但拓扑/元数据暴露) | **最小修订**:MeshConfig 增 `AllowedPublicKeys`(非空→写入 yggdrasil 配置;空=现行为+启动 WARN 显著提示)、`MulticastEnabled`(默认 true 保持 M1 行为) |
| S2 | 组播发现 | yggdrasil 默认 `MulticastInterfaces` 全接口启用(link-local 自动 peering,config writer 注释明示走默认) | 同网段任何 yggdrasil 节点自动成 peer | 同 S1:`MulticastEnabled=false` → 写 `MulticastInterfaces: []`(禁用语义与键名**实现时先以 `-normaliseconf` 实证**,不得凭记忆) |
| S3 | admin socket | `AdminListen: tcp://127.0.0.1:13372`(仅回环,无鉴权) | 仅本机进程可操控;本机能执行代码即已失守,风险低 | **PASS,保持**;文档化:admin 永不暴露非回环 |
| S4 | 密钥面 | T1 落地前:无持久身份(每启动随机=不稳定);T1 修复后:`%ProgramData%\Qingniao\identity` ACL 化 fail-closed | 已收敛 | 见 docs/reviews/2026-11-14-identity-persistence.md |
| S5 | mDNS 广播 | 节点名=机器名+mesh 端口(src/Qingniao.MeshDaemon/Program.cs:75) | 同链路者可发现主机名 | 设计有意(发现链路之一);记录为已知信息面,可配置关闭列 M6,不进本期 |
| S6 | 防火墙/网络策略 | 无代码改防火墙;README runbook 含操作者放行步骤(UDP 5353 / 13371 弹窗) | — | **PASS**:防火墙改动保持"操作者手动、最小、明确、可回滚";任务红线(不改 VPN/企业策略)已遵守 |
| S7 | 测试资产纪律 | — | 临时端口/进程/凭据/日志残留 | T2 脚手架与 runbook 每步附清理与撤销说明;本任务全部实验在临时目录,零仓库污染 |
| S8 | 远控授权与 mesh 可达解耦 | 设计 §9:信任码/入网码严格分离 | mesh 可达 ≠ 远控授权 | M2 T7 信任决策(TrustList+TOFU prompt)与 M3 信任码体系按此边界设计;本审计确认无提前耦合 |

## 最小代码修订清单(T3 交付,已落地)

1. `MeshConfig`:`IReadOnlyList<string> AllowedPublicKeys`(默认空)、`bool MulticastEnabled`(默认 true)✅
2. `YggdrasilConfigWriter`:AllowedPublicKeys 非空 → `AllowedPublicKeys: ["…"]`;MulticastEnabled=false → `MulticastInterfaces: []`;两者默认时不写键 ✅
3. 守护进程启动:AllowedPublicKeys 空时 Console.Error 打印显著 WARN(裸网模式提示 + 生产建议)✅
4. 测试:writer 发射矩阵 6 用例 + ConfigStore 往返断言 ✅(全量非 Live 249/249 绿零警告)

### `-normaliseconf` 实证附录(2026-11-14,真实 v0.5.15)

对 writer 风格的最小配置(AdminListen + AllowedPublicKeys[1 键] + Listen + MulticastInterfaces: [] + IfName: none)normalize:三键**全部原值保留**(数组含键值、空数组、none)。同时实证:

- `MulticastInterfaces: []` = 禁用组播发现(空数组语义;对照 normalize 默认输出含 regex 块)
- `AllowedPublicKeys` 为解析层真实键,引号 64-hex 字符串被接受
- 陷阱记录:genconf 全量模板同键重复**后者覆盖**——程序生成最小配置无此问题;手工编辑模板时必须原位替换

## 任务红线复核

- 未授权不启动 M2 实施 ✅(T4 仅文档修订)
- 不自动 push ✅(全程本地提交)
- 不绕过 NAT/防火墙/VPN 策略 ✅(T2 实验仅用公共 STUN 查询与用户授权端点)
- 不引入中心化公有中继/网易 UU 服务 ✅
