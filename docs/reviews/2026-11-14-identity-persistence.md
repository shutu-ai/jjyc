# 节点身份持久化设计与实证(2026-11-14,P0-1 / T1)

> 任务书:`qingniao-P0-review-and-M1.5-task.md` §2;裁定依据:baseline §4 + 架构位两次修订裁定
> (PrivateKeyPath 可用;IfName: none 免管理员)。全程遵守 AGENTS 提交门。

## 0. 结论速览(G1 相关部分)

| 验收项 | 结果 | 证据 |
|---|---|---|
| 身份跨进程重启稳定 | **PASS**(本机实测) | L1 双启动 SelfKey/SelfAddress 逐字一致;L2 杀子进程看门狗重启后 SelfKey 不变(见 §7) |
| 身份跨 Windows 重启稳定 | **BLOCKED_ENV** | 需操作者重启机器;runbook 见 README「身份与备份」(一次执行即可闭环) |
| 损坏 fail-closed(绝不重生成) | PASS(单元 15 例) | 截断 PEM/非法 base64/非 PEM/长度不对/模板不匹配/BOM 前缀 → `IdentityKeyException`,原文件字节不变 |
| 并发首启 / 取消原子性 | PASS(单元) | 两路并发同一落盘身份;factory 前与 Move 前取消均无目标文件、无临时残留 |

## 1. 背景与实证基础

- baseline §4:修复前 `WriteConfFile` 每次写两键最小配置 → yggdrasil 每次启动随机新身份,节点地址随重启漂移(PASS 确认)。
- **修订实证(采信架构位,不再重复)**:v0.5.15 存在 `PrivateKeyPath` 键(baseline §4 的"无该键"结论已被推翻);
  `-exportkey` 输出 PKCS#8 PEM,DER 体恰 48 字节 = 16 字节模板 `30 2E 02 01 00 30 05 06 03 2B 65 70 04 22 04 20` + 32 字节 seed;
  conf 含 `PrivateKeyPath: <PEM 绝对路径>` 时离线 `-address` 输出与内联 hex 方案逐字一致。
- **headless 实证(采信架构位)**:`IfName: none` 免 TUN 免管理员,admin socket/getSelf 可用;HJSON 同键后者覆盖 →
  程序生成场景追加行安全(拼串内无重复键)。

## 2. 设计决定与理由

1. **密钥形态 = PKCS#8 PEM 文件 + `PrivateKeyPath` 引用**(推翻初版"内联 128 位 hex"方案)。
   理由:与 `-exportkey` 逐格式一致,备份/迁移可直接用原生工具链;零自研密码学代码——首启身份由
   真实二进制两步离线生成(`-genconf` → 临时 conf → `-exportkey`),我们只做存储与校验。
2. **身份目录 = `<IdentityDir>`(默认 `%ProgramData%\Qingniao\identity`)**,`MeshConfig.IdentityDir` 可配。
   理由:不随 `tools/` 清理与仓库树消失;ProgramData 对 SYSTEM/管理员/安装该服务的账户可写,权限边界可解释(§4)。
3. **conf 不含密钥材料,维持 exe 旁现行位置**:conf 只增 `PrivateKeyPath` 行。本会话曾有一条"conf 移入 identity 目录"
   的早期表述,按 PrivateKeyPath 修订裁定("位置维持在现行逻辑(exe 旁)")执行——密钥不进仓库树的目标已由
   "密钥文件只在 identityDir"达成,conf 迁址不再必要且破坏既有测试/部署假设。
4. **fail-closed 全链路**(下表):任何异常路径都绝不删除/重生成已有身份文件,恢复必须人工介入(README 指引)。
5. **原子落盘**:工厂输出先校验 → 写同目录临时文件(建文件即挂 ACL,WriteThrough flush)→
   `File.Move(overwrite: false)`;目标已存在(并发首启)→ 删临时、走读路径;取消/写失败 → 删临时、无半截文件。
6. **双重身份校验**:启动前对最终 conf 离线 `-publickey` 锁定期望公钥;getSelf 返回 key 归一(去可选 `0x` 前缀 +
   小写)后与之比较,不一致抛 `InvalidOperationException` 且不设置 SelfAddress/SelfKey。getSelf key 真实格式
   本会话仍按容错归一处理(Live L1/L2 实测通过,格式假设已被行为印证)。
7. **`YggdrasilHeadless` 旋钮**(默认 false,配置可持久化):true 时配置末尾追加 `IfName: none`。
   理由:headless 使 Live 验证免管理员;生产部署仍默认 false(装 wintun,现行行为不变)。
8. **NuGet 依赖(System.IO.FileSystem.AccessControl 4.7.0)**:TFM 全工程固定 `net10.0`(Directory.Build.props),
   FileSecurity/DirectorySecurity/FileSystemAclExtensions 非 in-box。选型理由:仅此包提供"带安全描述符创建目录/文件"
   的跨 TFM API;未改 TFM 为 `net10.0-windows`(会引发三个测试工程 NU1201 连锁,超出本任务范围);所有 Windows-only
   调用点另加 `OperatingSystem.IsWindows()` 运行时卫兵(非 Windows 明确 fail-closed,且满足 CA1416 零告警)。

## 3. 密钥文件规格

| 项 | 值 |
|---|---|
| 路径 | `<IdentityDir>\yggdrasil.key`(`IdentityDir` 默认 `%ProgramData%\Qingniao\identity`,配置键 `identityDir`) |
| 内容 | 恰为 PKCS#8 PEM:`-----BEGIN PRIVATE KEY-----\n` + 48 字节 DER 的 base64(64 字符单行)+ `\n-----END PRIVATE KEY-----\n`,ASCII,无 BOM,LF 换行 |
| 读取宽容度 | 允许两端空白/多余换行;base64 体允许合法分行(剥空白后解码) |
| 校验 | 完整 BEGIN/END 行;base64 解码恰 48 字节;前 16 字节匹配 Ed25519 模板。任一不满足 → `IdentityKeyException`(含路径、原因、"见 README「身份与备份」"指引) |
| 日志纪律 | 密钥材料(PEM 体、genconf stdout)绝不进日志/异常文本/自检输出;守护进程只打印路径与公钥前 16 位 |

## 4. ACL 规格(目录与文件同规则)

- 禁用继承(`SetAccessRuleProtection(true, false)`),仅保留显式 ACE:SYSTEM、Administrators、当前用户 = FullControl。
- 目录 ACE 带 ContainerInherit+ObjectInherit(子项默认继承);文件在创建时即挂安全描述符(`CreateNew` + FileSecurity),
  文件自诞生起不存在"无 ACL 窗口"。
- 边界解释:交互用户运行 → 当前用户持有;SYSTEM 服务运行 → 服务账户(=SYSTEM)持有,管理员可救援;
  均无其他用户读取面。

## 5. 失败模式与行为(fail-closed 一览)

| 失败模式 | 行为 |
|---|---|
| 已有密钥损坏(五种形态实测) | `IdentityKeyException`,文件字节不变,工厂调用 0 次 |
| 密钥文件读取失败(权限/IO) | `IdentityKeyException`(含路径与内因) |
| 身份目录创建失败 | `IdentityKeyException`(含路径) |
| 目标路径被同名目录占用 | `IdentityKeyException`(清晰原因,不吞) |
| 工厂输出非法(非 PEM) | 写盘前拦截,`IdentityKeyException`,磁盘零残留 |
| genconf/exportkey/-publickey 启动失败/超时(10s)/非零退出 | `IdentityKeyException`(参数与路径进消息,输出内容不进) |
| 启动前离线 `-publickey` 失败 | 子进程不拉起,启动失败(fail-closed) |
| getSelf 公钥与期望不一致 | `InvalidOperationException`,不设置 SelfAddress/SelfKey,子进程由启动失败路径清理 |
| 并发首启 | 单一落盘身份,败者改走读路径(实测) |
| 取消(factory 前 / Move 前) | `OperationCanceledException`,无目标文件、无临时残留(实测) |

## 6. 恢复与迁移流程

- **备份** = 复制 `yggdrasil.key` 单文件(见 README)。
- **恢复** = 首启前放回原路径;内容损坏时不要自修 base64,按 README 用 `-exportkey` 互导或从备份还原。
- **迁移既有身份**:若机器上已存在其他持久化 Yggdrasil 身份(如 `%ProgramData%\Yggdrasil` 的旧安装),
  先将其 PEM 化(旧版全量 conf 中 `PrivateKey:` 内联 hex 可用 `-useconffile <旧conf> -exportkey` 直接导出),
  放到 `<IdentityDir>\yggdrasil.key`,再首启。本机核查(baseline §1):不存在残留,迁移在本机无对象。

## 7. 证据表(本日实测,非沿用历史)

命令:`dotnet test --filter "Category!=Live"`(全量)与 `dotnet test --filter "FullyQualifiedName~YggdrasilIdentityLiveTests"`。

| 工程 | 修复前基线 | 修复后 |
|---|---|---|
| Qingniao.Core.Tests | 4 | 4 |
| Qingniao.LinkManager.Tests | 72 | 72 |
| Qingniao.SelfCheck.Tests | 114 | 114 |
| Qingniao.Mesh.Tests | 27 | 51(+24:身份 15、writer 6、host 交叉校验 3) |
| **合计(非 Live)** | **217** | **241,零 warning** |

Live(真实 yggdrasil v0.5.15,headless,本会话非管理员即可执行):

| 用例 | 结果 | 摘要 |
|---|---|---|
| L1 Identity_DoubleStart_Stable | **PASS** | Start→Stop→Start:SelfKey/SelfAddress 逐字一致;密钥文件落盘;conf 含 PrivateKeyPath |
| L2 Identity_WatchdogRestart_Stable | **PASS** | 杀真实子进程→看门狗重启(新 pid)→SelfKey 不变 |
| L3 GenconfFactory_RealExe_OfflineKeyStable | **PASS** | genconf→exportkey 出合法 PEM(模板校验过);conf(PrivateKeyPath)离线 `-publickey` 两次一致 |

仍 BLOCKED_ENV:Windows 重启后身份保持——需操作者重启机器,runbook 见 README(单次步骤);不得以进程重启替代。

## 8. 偏离与遗留

- 偏离 1:初版裁定 D 的"内联 hex + conf 写入 identity 目录"按架构位修订改为 PrivateKeyPath + conf 留在 exe 旁(§2.3)。
- 偏离 2:工厂输出在落盘前额外做一次 PEM 校验(裁定未明说,属 fail-closed 防御:防止坏内容永久化后每次启动失败)。
- 遗留:GenconfFactory 对 `-exportkey` 输出形态的宽容度(若未来版本输出前导文本)依赖 NormalizePem 的严格性,
  版本升级时须复跑 L3;getSelf key 归一容错(0x/大小写)保留,L1/L2 已覆盖 hex 小写形态。
