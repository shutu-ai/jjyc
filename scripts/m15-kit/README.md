# M1.5 双机实验工具包(B 侧免依赖)

两台不同 NAT 后的 Windows 机器验证跨 NAT 首连(任务书 P0-2/G2)。配套文档:
`docs/runbooks/m1.5-two-site-connectivity.md`(总流程)、
`docs/spikes/2026-11-14-m1.5-nat-feasibility.md`(结果回填表)。

B 侧需要的东西(仅此三样,免 .NET 免管理员):
1. 本目录(`stun-probe.ps1` + `make-conf.ps1`)
2. `tools/yggdrasil/yggdrasil.exe`(0.5.15)
3. Windows 自带 PowerShell

## B 侧操作序列(每步输出贴回 A 侧判读)

```powershell
# ① STUN 映射观测(把全部输出发回 A 侧)
powershell -ExecutionPolicy Bypass -File stun-probe.ps1

# ② 生成实验配置(<A映射> = A 侧第①步给出的 公网IP:端口,maxbackoff=5s 加密重拨节奏)
powershell -ExecutionPolicy Bypass -File make-conf.ps1 -Listen "quic://0.0.0.0:14001" `
    -Peers "quic://<A映射IP:端口>?maxbackoff=5s" -AdminPort 14102 -Out b.conf

# ③ 启动(时间窗:A 侧同时启动,±1 分钟内即可;yggdrasil 会持续重拨)
.\yggdrasil.exe -useconffile b.conf -logto b.log

# ④ 3 分钟后观察(把输出发回 A 侧)
.\yggdrasilctl.exe -endpoint=tcp://127.0.0.1:14102 getPeers
```

清理:`taskkill /F /IM yggdrasil.exe`;删除 b.conf/b.log(含临时随机身份,可直接删)。

A 侧(架构位所在机器)对称操作:make-conf.ps1 的 `-Listen "quic://0.0.0.0:14001" -Peers "quic://<B映射>?maxbackoff=5s" -AdminPort 14101 -Out a.conf`,getPeers 用 14101。

## 注意事项

- **映射必须现测现用**:NAT 映射会随时间/会话变化(已观测到不同时段出口 IP 漂移)——第①步探针必须在生成配置**前几分钟内**跑,不许用旧结果
- **两个 .ps1 必须保持 UTF-8 with BOM**:Windows PowerShell 5.1 读无 BOM 的 UTF-8 会按 GBK 误读中文注释,特定字节对齐会吞掉换行把下一行代码并进注释(2026-11-14 实测踩坑:listenBlock 静默为空)
- `maxbackoff=5s` 让 yggdrasil 高频重拨,弥补"时间窗"对不齐——双方进程只要重叠运行几分钟即可,不必秒级同步
- 出现 `node cannot connect to self` = 两侧用了同一身份(各自 `-genconf` 生成的随机身份天然不同,手工拷配置才会撞)

## 判读

- 任一侧 `getPeers` 出现对方映射端点且 State=Up → **跨 NAT Yggdrasil Peering 成立**(G2=PASS)
- 5 分钟仍 Down → 双方 log 末 20 行发回,换时间窗重试一次;再失败按证据记 NO_GO/BLOCKED_ENV,不自作主张换方案
