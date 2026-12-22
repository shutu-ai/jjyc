# M3A 三机验收 Runbook(验收矩阵 M1–M16 操作化)

> 本文档把 M3A 计划的「验收矩阵」逐场景操作化:三台真机、逐场景步骤、记录表格与通过标准,
> 外加 24h 挂机表、回滚与排障。所有端口 / 路径 / 命令已与代码实装值逐一核对(值 → 证据的
> 速查表见下);**交互步骤一律标注「验收时执行」**,离线可验的项已注明离线证据出处。
> 配套文档:安装 / 升级 / 卸载细节见 `docs/runbooks/m3a-install.md`;M2 双机 runbook(回归用)
> 见 `README.md`「双机 runbook(LAN,验收时执行)」节。

值溯源速查(本 runbook 引用的实装值 → 代码证据;路径均相对仓库根):

| 值 | 证据 |
|----|------|
| 会话 UDP 13381 / mesh TCP 13371 / admin 13372 默认 | `src/Qingniao.Core/MeshConfig.cs:15,10,12` |
| 13371 监听者 = yggdrasil 子进程(`Listen: [tcp://0.0.0.0:13371]`) | `src/Qingniao.Mesh/YggdrasilConfigWriter.cs:20-21` |
| mDNS 绑 5353;SRV = meshPort;TXT 键 node/fp/sp/ov/pv=1 | `src/Qingniao.LinkManager/MdnsAdvertiser.cs:104,230,51-66` |
| 服务名 `jjyc`;binPath `"<exe>" --service`;start= auto(默认)/`-DelayedAutoStart` | `src/Qingniao.Service/JjycServiceHost.cs:23`;`scripts/service-install.ps1:89-96` |
| failure `reset= 86400 actions= restart/10000`(≈10s 拉回) | `scripts/service-install.ps1:103` |
| 安装目录 `{autopf}\jjyc`;查看端 `{app}\viewer`;Run 键 `jjyc`=`"exe" --tray` | `installer/jjyc-setup.iss:61,91,103` |
| 三条规则名 / 参数 / profile=private;mesh 规则 FileExists 门(缺 ygg 不装、删除无条件) | `installer/jjyc-setup.iss:122-124,303-334` |
| 产物 `jjyc-setup-<Version>.exe`;-Version semver-ish 闸 | `scripts/build-installer.ps1:40-41,123` |
| 托盘四态 Active/Ready/Degraded/Offline;优先级 Offline>Active>Degraded>Ready;会话中=双向 OR | `src/Qingniao.Viewer/Tray/TrayHost.cs:10-38` |
| 状态轮询 5s | `src/Qingniao.Viewer/Tray/GuiHost.cs:48` |
| Degraded 横幅 `[qng] mesh: Degraded(<原因>),LAN 直连与发现不受影响`;稳定 5 分钟归零 | `src/Qingniao.Service/ServiceComposition.cs:158-172`;`src/Qingniao.Service/MeshRuntime.cs:55` |
| 信任询问 60s 超时 fail-closed;托盘 attach 窗 2s;管道 `qingniao-tray-control` | `src/Qingniao.Service/Session/SessionCoordinator.cs:51`;`TrustBroker.cs:32`;`TrustIpcServer.cs:73` |
| trust-list.json(服务身份目录)/ known-hosts.json / devices.json(`%LocalAppData%\Qingniao`) | `src/Qingniao.Service/ServiceCommandLine.cs:18-19`;`src/Qingniao.ViewerCore/KnownHostsStore.cs:35`;`Directory/DeviceStore.cs:33` |
| 在线 90s 过期 + 30s 清扫步长 | `src/Qingniao.ViewerCore/Directory/DeviceEntry.cs:8-13` |
| 自动重连退避 2/5/10s ×3,后手动「重连」;Busy/安全类不重试 | `src/Qingniao.ViewerCore/ReconnectSupervisor.cs:54-60` |
| 查看端身份 `%LocalAppData%\Qingniao\identity`(关于窗);信任管理窗本机指纹 = 服务身份 | `src/Qingniao.ViewerCore/ViewerTarget.cs:10-13`;`src/Qingniao.Viewer/Tray/GuiHost.cs:292,340` |
| `--headless` 须首参、显式指纹必填;WinExe 后 `AttachParentConsole` | `src/Qingniao.ViewerCore/HeadlessCommandLine.cs:59,96-99`;`src/Qingniao.Viewer/HeadlessMode.cs:14-27` |
| 非 Live 基线 1256(4/114/109/65/964) | 提交时全门实跑;只增不减,以当次输出为准 |

## 0. 机器与角色

| 机器 | 角色 | 预期形态 |
|------|------|----------|
| **A** | 开发机 | 有仓库 / .NET 10 SDK / `tools\yggdrasil\`;可跑构建与测试门;安装形态自选(装包或脚本通道) |
| **B** | 公司策略机 | TUN(wintun)被公司策略阻 → 服务天然走 **Degraded** 形态(M6 的现成素材);LAN 直连远控必须可用 |
| **C** | 第三台(干净机) | 全新 Windows 机器,只走**安装包**整装(M12 的素材) |

三机同一 LAN,网络配置文件**专用(Private)**(安装包防火墙规则 `profile=private`;公用 /
域档位规则不生效,见排障表)。每台机器装同一套 jjyc,同时是主控与被控。

## 1. 一次性前置(全部场景共用)

1. **三机安装就位**:
   - C:安装包整装(§M12 / 安装 runbook §1),含 SmartScreen / UAC 步骤;
   - A、B:安装包或脚本通道均可(A 是开发机可用 `scripts\service-install.ps1`,但**该通道
     不写防火墙与自启**,须手工补,见 `m3a-install.md` §4 手动机器注记);B 机器含
     `tools\yggdrasil\` 与否均可——Degraded 是合法形态,记录实际形态即可;
   - 每机核对基线(管理员 PowerShell,与安装 runbook §1.4 相同):`sc query jjyc` RUNNING、
     三条防火墙规则(A/B 脚本通道机器按手动机器口径核对)、托盘在、`Get-Content
     "$env:ProgramData\Qingniao\logs\service.log" -Tail 30` 可见启动横幅。
2. **提权前置**:涉及服务的安装 / 启动 / 停止 / 演练与 Live 测试一律**管理员 PowerShell**
   (正规提升,不绕 UAC);`dotnet test --filter Category=Live` 亦需管理员(部分用例需 TUN
   或 `QNG_E2E_LOOPBACK=1`,见 M16)。
3. **指纹互换材料**:三机各自的「本机指纹」——服务指纹在 `service.log` 启动横幅
   (`[qng] 本机指纹:`),查看端指纹在托盘「关于」窗(per 用户,`%LocalAppData%\Qingniao`)。
   验收全程要带外互抄(M3 首连、M13 预授权都用到)。
4. **离线门(验收前确认)**:非 Live 全门在 A 机全绿零警告(当前基线 **1256**,
   `dotnet test --filter Category!=Live`;基线只增不减,以当次输出为准)。
5. **记录纪律**:每场景记录「实测值 + 时间戳 + 截图 / 日志摘行」;数字如实填写,禁止按
   通过标准倒推;遇到与本 runbook 预期不符的行为,先记录现象再排障(§4)。

建议顺序:M12(装 C)→ M1 → M2 → M3 → M4 → M5 → M6 → M7 → M8 → M10 → M9 → M11 →
M13 → M15 → M16 → **M14(24h,放最后收尾)**。M14 挂机期间可并行整理其余记录。

---

## M1 自动发现与设备列表

**目的**:三机互见、在线状态准确、离线判定及时。(依据 T3 通告 / T4 目录 / T11 列表)

步骤(验收时执行):

1. 三机确认服务 RUNNING、托盘在(GuiHost 随自启/手动启动),打开「设备列表」。
2. 等 ≤60 秒,逐机记录列表内容:条目数、每条名称 / 指纹前 8 位 / 在线点 / 信任徽章。
   自身不出现在列表(目录按本机服务身份指纹过滤);同名不同指纹设备各自成条(撞名加
   `-<fp4>` 后缀),核对无静默覆盖。
3. **离线判定计时**:在 B 上 `sc stop jjyc`,秒表计时,观察 A / C 列表 B 何时转离线;
   之后 `sc start jjyc`,观察自动回在线。

记录表(三机各一行 × 步骤 2;步骤 3 单独两行):

| 观察机 | 列表条目数 | 见到的设备名 | 在线点正确 | 指纹前 8 位与对端一致 | 备注 |
|--------|-----------|--------------|------------|----------------------|------|
| A |  |  |  |  |  |
| B |  |  |  |  |  |
| C |  |  |  |  |  |

| 事件 | 开始时刻 | 转变时刻 | 耗时 |
|------|----------|----------|------|
| B 停服务 → A/C 列表转离线 |  |  |  |
| B 启服务 → A/C 列表回在线 |  |  |  |

**通过标准**:三机列表互见三台设备(不含自身);在线点准确;B 关服务后 90s 内转离线
(实现口径 = 90s 过期 + 30s 步长清扫,实测 ≤120s 视为达标,如实记录耗时)。

## M2 一键连接双向远控(六方向)

**目的**:任意方向免输入地址 / 指纹一键连通,键鼠跟手,路径徽章如实。(T9 策略 / T11)

步骤(验收时执行;六方向各一轮):

1. 主控端打开设备列表,双击被控端行(或选中点「连接」)。
2. 首连方向会有双端弹窗(M3 口径,已信任方向直接连)——等待会话建立。
3. 点渲染区取得键鼠,操作约 1 分钟(移动 / 点击 / 打字),主观跟手性如实记录。
4. 记录状态条:路径徽章(LAN IPv4 直连 / overlay)、指纹对、RTT / 帧率。
5. 「断开并返回」收尾;在被控端 `service.log` 尾部确认 `[session] 状态:Active → Idle`。

记录表(六行):

| 方向 | 首连弹窗(双端) | 连通 | 路径徽章 | 键鼠跟手 | 断开后对端回 Idle |
|------|------------------|------|----------|----------|--------------------|
| A→B |  |  |  |  |  |
| B→A |  |  |  |  |  |
| A→C |  |  |  |  |  |
| C→A |  |  |  |  |  |
| B→C |  |  |  |  |  |
| C→B |  |  |  |  |  |

**通过标准**:全部免输入地址 / 指纹连通;鼠标键盘跟手;路径徽章与实际拓扑一致
(B 的连接应显示 LAN 直连——它没有 overlay,M6 交叉核对)。

## M3 首次授权与持久信任

**目的**:首连双端确认(TOFU 双锚点),批准持久化,重启后免询问。(T6 / T8)

准备(验收时执行;清空两侧信任记录):

- 被控端(B 例):`sc stop jjyc` → 删除
  `%ProgramData%\Qingniao\identity\trust-list.json`(文件损坏会 fail-closed 拒启,删除 =
  全部回到未知)→ `sc start jjyc`。注意:该机此后对**所有**对端回到未知。
- 主控端(A 例):退出查看端 GUI(托盘退出)→ 删除
  `%LocalAppData%\Qingniao\known-hosts.json` → 重新启动 GUI。同机其他已信任对端一并回未知。

步骤:

1. A 设备列表连接 B:观察 **B 托盘审批窗**(设备指纹全串 + 拟记名 + 60 秒倒计时)与
   **A 端首连确认框**(设备名 + 指纹核对)。
2. 带外核对两侧弹窗指纹与预先互换的指纹一致后,两侧都批准 → 会话建立。
3. 收尾断开;核对落盘:B 的 `trust-list.json` 出现 A 查看端指纹;A 的 `known-hosts.json`
   出现 B 名下指纹。
4. 双侧重启(重启服务 `sc stop/start jjyc` + 重启 GUI)后再连:双方均不再弹询问,直通。
5. (可选)负例:首连弹窗什么都不点,等 60 秒——连接被拒(超时 fail-closed),**不落盘**
   (两侧文件无新条目)。

记录表:

| 项 | 实测 |
|----|------|
| B 弹窗内容(指纹 / 名 / 倒计时) |  |
| A 确认框内容 |  |
| 批准后落盘(两侧文件) |  |
| 重启后再连免询问 |  |
| 超时负例:拒绝且不落盘 |  |

**通过标准**:对端 GUI 弹询问(指纹 + 名 + 倒计时);批准即通;重启后再连免询问。

## M4 撤销与拉黑

**目的**:撤销立即生效(新连接拒 + 活动会话终止);解除拉黑回未知;列表同步。(T7 / T12)

步骤(验收时执行):

1. 在 B 打开「信任管理」,找到 A(按指纹),点「撤销」→ 二次确认。核对:B 的拉黑列出现 A。
2. **撤销立即性 A 面**:若 A↔B 有活动会话,撤销瞬间会话应被终止(A 端收到结束原因,如实
   分类);A 再连 B → 握手层被拒(A 端诚实文案「连接被拒…未信任本机」类,不给审批弹窗)。
3. 在 B「解除拉黑」A → A 移出拉黑列(回到未知,不出现在受信列)。
4. A 再连 B → 重新走首连双端审批(M3 流);批准后恢复互通。
5. (可选)改名:在 B 给 A 改显示名 → 不产生信任变化;A 侧已知设备换名走确认迁移,连接
   依旧可通(以 GUI 实际提示为准,如实记录)。

记录表:

| 项 | 实测 |
|----|------|
| 撤销后 B 列表状态 |  |
| 活动会话是否立即终止(如测) |  |
| A 再连被拒(握手层,无弹窗) |  |
| 解除拉黑后 B 列表状态 |  |
| 再连重新走首连审批 |  |
| 改名行为(如测) |  |

**通过标准**:A 再连被拒(握手层);解除拉黑后可再连(重新审批);B 列表同步。
注:解除拉黑后立即重连若恰逢旧失败退避窗口已被 R12 语义清除,无需等待——如实记录实测。

## M5 免指纹安全边界(冒名)

**目的**:声称 / 实测不符拒绝;名字换绑拒绝并要求显式重新信任。(T4 / T8 钉扎规则)

离线证据(已验,无需现场):钉扎规则表单测入全门(规则 ①声称≠实测硬拒 / ②同名换绑阻断 /
③首连显式确认 / ④换名确认迁移;见 `tests/Qingniao.Tests` 规则表与 ConnectFlow 用例)。

现场(验收时执行,二选一或都做):

- **法 a(真实场景,推荐)**:C 重铸服务身份——C 上 `sc stop jjyc` → 删除
  `%ProgramData%\Qingniao\identity\`(含 ygg 密钥、应用身份与信任列表;**此机对其他机的信任
  一并清空**,重验后需重新互批;ygg overlay 地址随之改变)→ `sc start jjyc`(首启重铸)。
  A 列表中 C 的旧条目过期离线并消失后,新通告以**同名 + 新指纹**成条(若旧条目尚未驱逐、
  新条目带 `-<fp4>` 后缀,等旧条目消失或重启查看端 GUI 重建目录再核,确保条目名与钉扎名
  一致)。A 连接该条目 → **拨号之前被阻断**,弹「设备身份变化,需显式重新信任」;
  选拒绝 → 不落盘、不连接、原钉扎保留;选重新信任(核对新指纹)→ 直通。
- **法 b(伪造通告)**:LAN 内以同名 `_qingniao._udp` 通告假指纹,验证目录同名单独成条
  (不覆盖既有)+ 连接时声称 / 实测不符硬拒绝(「身份校验失败」,不给确认入口)。
  **如实注记:仓库未随附冒名工具**,需临时自制小工具(引用仓库 `Makaretu.Dns.Multicast`
  通告同实例名 + 伪造 `fp` TXT);无工具时只做法 a,并在记录表注明「法 b 未执行:无工具」。

记录表:

| 项 | 法 a(身份重铸) | 法 b(伪造通告,如执行) |
|----|------------------|--------------------------|
| 同名条目呈现方式 |  |  |
| 连接被阻断时机(拨号前 / 握手后) |  |  |
| 拒绝路径:不落盘 / 原钉扎保留 |  |  |
| 重新信任路径:核对后可连 |  | — |

**通过标准**:指纹声称 / 实测不符 → 拒绝;名字换绑 → 拒绝并提示重新信任。

## M6 TUN 不可用降级

**目的**:B(公司策略机)ygg 起不来时服务 Degraded 如实显示,直连远控全程可用。(T5 / T10)

步骤(验收时执行):

1. B 上确认形态:`sc query jjyc` RUNNING;托盘**橙色 Degraded**;
   `Get-Content "$env:ProgramData\Qingniao\logs\service.log" -Tail 50` 应含
   `[qng] mesh: Degraded(<原因>),LAN 直连与发现不受影响`(含 yggdrasil 输出尾迹)。
2. A→B 发起一轮完整远控(M2 口径):连通、键鼠、断开收尾。
3. A 状态条路径徽章应为 **LAN IPv4 直连**;A 列表 B 条目不出现 mesh / overlay 候选
   (Degraded 通告省略 `ov` 键,不放假地址)。
4. (如 B 实际 Active——公司策略变化等)如实记录偏差,改在 C 或人为制造 Degraded 重演
   (临时移走该机的 mesh 底座目录后重启服务、记 Degraded 后再还原。目录位置按安装形态:
   安装机 = `C:\Program Files\jjyc\tools\yggdrasil\`——安装期配置已改写为该绝对路径;
   脚本通道 / 开发机 = 仓库根 `tools\yggdrasil\`,服务按 CWD 相对解析)。

记录表:

| 项 | 实测 |
|----|------|
| B 服务状态 / 托盘状态 |  |
| service.log Degraded 横幅(含原因) |  |
| A→B 远控结果 |  |
| A 路径徽章 |  |
| B 通告无 ov(列表无 mesh 候选) |  |

**通过标准**:B 服务状态 Degraded 如实显示;直连远控全程可用;A→B mesh 徽章不显示。

## M7 节点离线不影响他人

**目的**:任意节点下线只影响指向它的连接。(T4 / 架构分层)

步骤(验收时执行):

1. B `sc stop jjyc`(或直接关机,记录用了哪种)。
2. A↔C 双向各远控一轮:全部正常(发现、连接、键鼠)。
3. A / C 列表 B 转离线;A↔C 会话期间列表行为如实(不因 B 缺席报错)。
4. B 回归(`sc start jjyc` / 开机)→ 自动恢复在线(等待 ≤120s),A→B 可连一轮。

记录表:

| 项 | 实测 |
|----|------|
| B 下线方式 |  |
| A↔C 双向远控 |  |
| A / C 列表 B 离线耗时 |  |
| B 回归到在线耗时 |  |
| B 回归后 A→B 连接 |  |

**通过标准**:A↔C 正常;A 列表 B 转离线;B 回归后自动恢复在线并可连。

## M8 断互联网

**目的**:无任何公网依赖。(架构 / 验收)

背景(离线已核对):yggdrasil 运行配置仅含 `AdminListen` + `Listen`(无公网 bootstrap
peers,`YggdrasilConfigWriter`);对等来自 LAN mDNS 发现注入;发现 = 组播;会话 = LAN 直连
QUIC 或 LAN 内 overlay——全程不出网段。

步骤(验收时执行):

1. 三机断上行(拔网线上行 / 禁用外网路由,保留 LAN 互通;记录方式)。
2. 复测:发现(M1 口径抽查)、列表、A↔B、A↔C 连接远控各一轮。
3. 三机日志核对:`service.log` / `viewer.log` 断网期间**无新增 `[ERROR]`**
   (`(Select-String -Path <log> -Pattern '\[ERROR\]').Count` 前后对比;注意 5MB 截断——
   截断发生后改比「文件尾部无新增错误行」)。

记录表:

| 机器 | 断网前错误计数 | 断网后错误计数 | 发现 / 列表 | 连接远控 |
|------|----------------|----------------|-------------|-----------|
| A |  |  |  |  |
| B |  |  |  |  |
| C |  |  |  |  |

**通过标准**:发现 / 列表 / 连接 / 远控全部正常;日志无公网依赖报错。

## M9 重启恢复

**目的**:服务自启、托盘自启、目录重建、双向可连。(T10 / T13 / T14)

步骤(验收时执行):

1. 双侧重启(A、B 各一次;记录 C 是否同测)。
2. 开机后核对(每机):`sc query jjyc` 自行转 RUNNING(记录开机→RUNNING 大致耗时);
   托盘随登录自现——**hive 注记**:HKCU Run 值写在安装(提权)账户名下,若验收登录账户
   ≠ 安装提权账户,托盘不自现为已知边界,手动启动 GUI 并如实记录(自启接线缺口见
   `m3a-install.md` §5)。
3. 设备目录重建:打开设备列表,其余机器条目重新出现(devices.json 缓存重播种 + mDNS 重发现)。
4. A→B、B→A 各连一轮(既有信任,免询问)。

记录表(每机一行):

| 机器 | 服务自启(开机→RUNNING) | 托盘自启 | 目录重建(时长) | 被对端连接成功 |
|------|--------------------------|----------|------------------|----------------|
| A |  |  |  |  |
| B |  |  |  |  |
| C(如测) |  |  |  |  |

**通过标准**:服务自启(自动)、托盘自启(HKCU)、目录重建、双向可连。

## M10 网络变化恢复

**目的**:网卡 / IP 变化后目录与通告自动更新。(T4 / T5)

步骤(验收时执行):

1. 在 A 切换网络形态(切 Wi-Fi↔有线,或 `ipconfig` 记录旧 IP 后禁用 / 启用适配器换 IP)。
2. 观察:A 自身列表与 B / C 列表中 A 条目的地址更新(mDNS 重通告;实现为 ≥2s 节流 +
   mDNS 实例重建,记条目更新耗时);旧地址条目不应残留为可连假条目。
3. B→A 连接一轮:按新地址可连。
4. B 的 `service.log` 通告更新无错误行。

记录表:

| 项 | 实测 |
|----|------|
| 变更方式(切网络 / 换 IP) |  |
| A 旧 / 新地址 |  |
| 对端列表更新耗时 |  |
| B→A 按新地址连接 |  |

**通过标准**:目录地址更新;对端可连;服务端通告更新(新地址可见)。

## M11 异常断线恢复

**目的**:查看端自动重连、SCM 拉回被杀服务、助手无孤儿。(T1 / T15 / T13)

步骤(验收时执行):

1. **传输类掉线重连**:A→B 会话中拔 A(或 B)网线数秒再插——A 状态条应显示
   「重连中(1/3)→(2/3)→(3/3)」节奏(退避 2s / 5s / 10s),网络恢复后自动回活;
   若三败,出诚实失败态 + 「重连」按钮,点按钮手动回活(记录两种结局实际出现哪种)。
2. **杀服务恢复**:B 上 `taskkill /F /IM Qingniao.Service.exe` → 秒表计时,~10 秒后
   `sc query jjyc` 应回 RUNNING(SCM failure restart/10000);期间 A 端行为如实
   (自动重连尝试;服务缺席期的失败分类诚实文案);服务回来后 A 手动或自动重连成功。
   顺带完成附录 A 步骤 4(连杀第二次观察是否仍重启)。
3. **助手无孤儿**:空闲时 B 上 `Get-Process Qingniao.SessionHelper -ErrorAction SilentlyContinue`
   应为空;会话进行中恰 1 个;断开后消失(重复两轮连接核对)。
4. **对端忙分类(可选)**:B 会话中被 A 连接 → A 端「对端正忙」诚实文案且不自动重拨。

记录表:

| 项 | 实测 |
|----|------|
| 拔线重连:状态条节奏 / 结局 |  |
| 三败失败态与「重连」按钮(如出现) |  |
| 杀服务 → SCM 拉回耗时 |  |
| 服务缺席期 A 端文案 |  |
| 助手进程清点(空闲 / 会话中 / 会话后) |  |
| 对端忙文案(如测) |  |

**通过标准**:查看端自动重连成功(≤3 次);服务被杀 SCM 拉回;助手无孤儿。

## M12 服务 / 托盘 / 安装包(C 干净机整包)

**目的**:面向普通用户的一键安装、卸载全清、身份保留。(T13 / T14)

步骤(验收时执行;断言明细 = 附录 B):

1. C 干净机走完安装 runbook §1(SmartScreen → UAC → 图形安装);装后逐条过附录 B **步骤 A**
   的断言(服务 RUNNING、binPath 形状、failure、三条规则恰三条、Run 键、service.log 横幅)。
2. GUI 冒烟:开始菜单「jjyc」启动查看端,托盘出现(附录 B 步骤 G)。
3. 卸载演练:附录 B **步骤 D**(三条规则删净、服务删净、Run 键删、目录删净、
   身份两目录保留)→ **步骤 E** 重装(全套 A 断言重过 + 身份文件 LastWriteTime 不变,
   同一身份沿用)。
4. (可选)升级覆盖演练:附录 B **步骤 F**。

记录表:直接引用附录 B 的 A / D / E 断言清单页,此处记录总判定与偏差。

**通过标准**:一键安装后服务运行、托盘在、自启在、防火墙三条程序规则在;卸载全清、
信任 / 身份保留。

## M13 无人值守

**目的**:预授权后零对端确认完成远控;锁屏边界如实记录。(T6 / T8 / 预授权;裁定⑥)

准备(B 上,管理员;验收时执行):

```powershell
sc stop jjyc
notepad "$env:ProgramData\Qingniao\identity\trust-list.json"
# 填入 A 的查看端指纹(托盘「关于」窗 / A 机 --headless 首行;带外核对过):
# {"version":1,"trusted":[{"fingerprint":"<A 的查看端指纹>","displayName":"A 主控"}]}
sc start jjyc
```

步骤:

1. B 无人操作(A 的指纹已预授权)。A 设备列表连接 B:**不应出现任何 B 侧确认**
   (无托盘弹窗;A 端首连确认框视 A 侧 known-hosts 状态——已钉扎则免,首次则仍需 A 侧
   人工确认,A 侧确认属正常)。
2. A 完成键鼠操作一轮,断开。
3. **锁屏边界**:B 锁屏(Win+L)后 A 再连——画面不可见属**已知边界**(审批裁定⑥:本期
   M3A 允许暂不支持,M3B 前必须解决),A 端表现如实记录(黑屏 / 无帧 / 结束原因);
   B 解锁后画面恢复出帧。**不判失败,如实记录**。

记录表:

| 项 | 实测 |
|----|------|
| 预授权后连接零对端确认 |  |
| A 侧首连确认(首连时) |  |
| 锁屏期间画面表现(边界,如实) |  |
| 解锁后恢复出帧 |  |

**通过标准**:无需对端任何确认完成远控;锁屏画面不可见如实提示(不判失败)。

## M14 24h 稳定挂机

**目的**:长时运行无错误累积、资源有界、无进程残留、目录无僵态。(T17 / M14 口径)

准备(验收时执行):

1. 挂机对:A↔B(A 主控视角,B 受控;两机互为对端,双向都测抽查)。C 可选加入。
2. **基线采集**(挂机开始前,两端各执行一次并存档输出):

```powershell
Get-Process Qingniao.Service,Qingniao.Viewer,yggdrasil,Qingniao.SessionHelper -ErrorAction SilentlyContinue |
  Select-Object Name,Id,CPU,@{n='WS_MB';e={[math]::Round($_.WorkingSet64/1MB,1)}},Handles |
  Format-Table -AutoSize
(Select-String -Path "$env:ProgramData\Qingniao\logs\service.log" -Pattern '\[ERROR\]').Count
(Get-Item "$env:ProgramData\Qingniao\logs\service.log").Length   # 5MB 截断哨兵
(Select-String -Path "$env:LocalAppData\Qingniao\logs\viewer.log" -Pattern '\[ERROR\]').Count
```

   进程残留基线口径:空闲态应 = Service ×1、Viewer ×1(托盘)、yggdrasil ×1(仅 Active 机器;
   B 若 Degraded 则 0)、SessionHelper ×0。

3. **周期抽查**:每 4 小时左右 A→B 连接一轮(连接、键鼠几下、断开),记录成功与否。
4. 挂机 24h 后收尾:重跑基线采集脚本;对比。

挂机记录表(逐时点,每 4h 一行;抽查列填「成功 / 失败 + 现象」):

| 时刻(相对) | Service CPU(s) / WS(MB) / 句柄 | Viewer CPU / WS / 句柄 | yggdrasil CPU / WS | 助手进程数 | 错误计数 | 抽查结果 |
|--------------|--------------------------------|------------------------|--------------------|------------|-----------|----------|
| 0h(基线) |  |  |  |  |  | — |
| 4h |  |  |  |  |  |  |
| 8h |  |  |  |  |  |  |
| 12h |  |  |  |  |  |  |
| 16h |  |  |  |  |  |  |
| 20h |  |  |  |  |  |  |
| 24h |  |  |  |  |  |  |

收尾对比表(基线 vs 24h):

| 项 | 基线 | 24h | 判定(有界?) |
|----|------|-----|----------------|
| Service CPU / WS / 句柄 |  |  |  |
| Viewer CPU / WS / 句柄 |  |  |  |
| yggdrasil CPU / WS |  |  |  |
| 错误行计数(增量) |  |  |  |
| 进程残留清点(孤儿助手 / 多余 ygg) |  |  |  |
| 目录状态(条目数 / 在线点 / 无重复堆积) |  |  |  |

**通过标准**:无错误累积;CPU / 内存 / 句柄增长有界(基线对比);抽查连接正常;目录无僵态;
无进程残留。

## M15 端到端加密不变

**目的**:Noise 层契约不降级;直连与 overlay 会话同过加密契约。(T8 / T17)

- **离线证据(已验)**:全门含 Noise_XX 官方向量逐字节一致 + 身份绑定 + 每流密钥等既有
  测试(随 M16 全门执行,不单独重跑)。
- **现场(验收时执行)**:抓包口径沿 M2——pktmon 或 Wireshark 抓 A→B 直连会话的
  **UDP 13381** 流量,确认载荷为密文(无法读出屏幕内容 / 键鼠);有 overlay 会话时另抓
  **TCP 13371**(mesh 转发路径,中继只见密文)。记录抓包文件名与结论。

记录表:

| 抓包 | 路径 | 文件 | 结论(密文确认) |
|------|------|------|------------------|
| 直连会话 | UDP 13381 |  |  |
| overlay 会话(如有) | TCP 13371 |  |  |

**通过标准**:全部加密测试不降级;直连与 overlay 会话同过 Noise 契约(抓包均为密文)。

## M16 M2 全量回归

**目的**:既有行为零回归。(T1–T15 改动面回归)

步骤(A 机执行;验收时执行):

1. **非 Live 全门**:`dotnet test Qingniao.sln --filter Category!=Live`——全绿零警告;
   基线 ≥930 只增不减(当前 **1256**:Core 4 / SelfCheck 114 / LinkManager 109 / Mesh 65 /
   Qingniao.Tests 964;以当次输出为准,逐工程记录)。
2. **Live 套件**(管理员 PowerShell):`dotnet test --filter Category=Live`——Capture ×3
   (变化 / 静止 / 锁屏)、Encoder、Decode、Input、E2E(需 TUN 或 `QNG_E2E_LOOPBACK=1`
   的用例按其跳过语义如实记录)。全 PASS。
3. **M2 双机 runbook 复跑**:按 `README.md`「双机 runbook(LAN,验收时执行)」走一遍
   (headless 复测 + 窗口模式),延迟数据与 M2 验收记录同量级(输入响应 RTT P50 ≈2ms
   量级跨机;如实记录,不设阈值)。

记录表:

| 项 | 结果 |
|----|------|
| 非 Live 全门(逐工程计数) |  |
| 零警告 |  |
| Live 套件(逐项 PASS / SKIP + 原因) |  |
| 双机 headless 复测(P50 / P95 / fps) |  |
| 双机窗口复测(主观 + 状态条) |  |

**通过标准**:≥930 只增不减全绿零警告;Live 全 PASS;延迟数据同量级。

---

## 回滚与排障

### 回滚(按破坏面从大到小)

| 动作 | 命令 / 步骤 | 说明 |
|------|-------------|------|
| 卸载整包 | 「设置 → 应用」卸 **jjyc**,或 `"C:\Program Files\jjyc\unins000.exe" /VERYSILENT` | 规则 / 服务 / Run 键 / 目录全清;**身份与信任保留**(两目录不删;彻底清除需手动删 `%ProgramData%\Qingniao` 与 `%LocalAppData%\Qingniao`) |
| 只卸服务(脚本通道机器) | `scripts\service-uninstall.ps1` | 幂等;不动 `%ProgramData%\Qingniao` |
| 撤防火墙 | `netsh advfirewall firewall delete rule name="jjyc-session-quic"`(另两条同名) | 手工机器回滚口径同 |
| 撤自启 | `reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v jjyc` | 仅当前账户 hive |
| 身份回滚 | 按 README「身份与备份」从备份还原 `yggdrasil.key` / `app-identity.keys` | 换新身份 = 对端需重新信任(预期代价,如实告知) |

### 排障表

| 症状 | 先查 | 处置 |
|------|------|------|
| 设备列表互相看不到 | 两机网络配置文件是否「专用」;`netsh advfirewall firewall show rule name="jjyc-mdns"`;对端服务 RUNNING | 改专用网络或按组织流程放行;起服务;仍不通看下一条 |
| 一机列表有、另一机没有(单向缺失) | 查看端进程收不到**未经请求的组播通告**(入站默认拒;已知边界,安装包只放行服务 exe 的 5353) | 记录现象;候选处置 = 为查看端 exe 加第 4 条规则(如 `jjyc-mdns-viewer`,viewer exe + UDP 5353)——**须当期裁决记录后再加**,不加则记为偏差 |
| 连接超时 / 不可达 | 被控端 `jjyc-session-quic` 规则;`sc query jjyc`;被控端 Degraded 与否(都可连,直连) | 补规则;起服务;核对端口被改配置的情况 |
| 服务 Degraded,想恢复 Active | `service.log` 的 Degraded 横幅与 ygg 尾迹;mesh 底座三件(yggdrasil.exe / yggdrasilctl.exe / wintun.dll)是否齐——安装机在 `C:\Program Files\jjyc\tools\yggdrasil\`,脚本通道 / 开发机在仓库 `tools\yggdrasil\` | 补齐三件(v0.5.15)后 `sc stop jjyc; sc start jjyc`;B 类策略机属环境受限,Degraded + 直连是**合法形态** |
| 服务起不来 | `service.log` / 事件日志(Application,来源 jjyc);典型 = 信任列表或身份文件损坏(fail-closed,错误含路径) | 从备份还原该文件;信任列表可删(全部对端回未知);身份密钥不可自动重生成——确要换新身份须人工删且对端重新信任 |
| 助手日志累积 / 占盘 | `logs\helper\helper-<日期>.log` 按拉起日轮替但**无大小上限 / 自动清理**(与 service.log/viewer.log 的 5MB 截断不同) | 属预期形态;需要时人工删除旧日期文件(助手日志仅 stdout/stderr,不含屏幕内容) |
| 手改 trust-list.json 不生效 | 服务是否未重启 | 无热重载:`sc stop jjyc; sc start jjyc` |
| 撤销 / 拉黑后还能连 | 对端是否还在用旧 GUI 会话;文件是否真落盘 | 撤销即时生效语义以「新连接拒 + 活动会话终止」为准,复测并留日志 |
| 托盘不自启(重启后) | HKCU Run 键在哪个账户 hive(`reg query`);登录账户是否 = 安装提权账户 | 跨账户提权安装的已知 hive 边界;该用户手动启动 GUI(接线缺口,如实记录) |
| RDP 会话中受控端审批不弹 | 是否经 RDP 使用受控机 | 已知边界(R11):WTS 控制台会话判定在 RDP 下 fail-closed;**以物理控制台为验收口径**,RDP 场景记为边界而非缺陷 |
| `dotnet run` 起查看端没有控制台 | WinExe 形态 | 属预期;`--headless` / `--help` 从已有控制台窗口启动可见输出 |
| 锁屏后画面不动 | 受控端是否锁屏 | 裁定⑥已知边界;解锁恢复出帧,验收如实记录不判失败 |

---

## 附录 A:T13 服务形态 Live 核对清单(8 步,验收时执行)

管理员 PowerShell;来源 T13 报告「T17 必跑清单」,与附录 B 二选一机器执行(建议 A 机):

1. `scripts\service-install.ps1 -ExePath <Qingniao.Service.exe>`;核对 `sc qc jjyc`
   (BIN_PATH = `"<exe>" --service`、START_TYPE 2 AUTO_START;带 `-DelayedAutoStart` 时
   DELAYED)与 `sc qfailure jjyc`(RESET_PERIOD 86400、restart/10000)、
   `sc query jjyc` 显示名与描述。
2. 秒表核对 `sc start jjyc` → STATE RUNNING 在 30s 内(预期亚秒级)。
3. 核对 `service.log`:启动横幅、本机指纹、Degraded / Active 横幅、会话状态跃迁;
   Application 事件日志起停记录。
4. 失败恢复:`taskkill /F /IM Qingniao.Service.exe` → ~10s 后 RUNNING;**连杀第二次观察
   是否仍重启**(单 action 重复语义以实跑为准,记台账)。
5. 优雅停止:活动会话进行中 `sc stop jjyc` → 会话以 shutdown 收尾(查看端收到
   SessionEnded、助手无孤儿)、`sc query` STOPPED;记录停止耗时(校准 25s 停止预算)。
6. 组合失败路径(建议):破坏信任列表文件(写非法 JSON)→ `sc start jjyc` 失败
   (事件日志 + 退出码为分类码如 2,而非 0xE0434352)→ 还原文件后恢复启动。
7. 卸载:`scripts\service-uninstall.ps1` → `sc query jjyc` rc 1060;重跑卸载脚本幂等成功;
   `%ProgramData%\Qingniao` 保留。
8. (装有托盘时)询问通道冒烟:未知设备首连 → 托盘弹窗(SYSTEM 服务形态;见附录 D 核验项)。

## 附录 B:T14 安装器装 / 卸幂等演练清单(验收时执行)

管理员 PowerShell;来源 T14 报告 §6(含修复轮修订;`$pkg` = 当次构建产物,记录 SHA256)。

```powershell
$pkg = 'artifacts\installer\jjyc-setup-1.0.0.exe'   # 换成实际版本
# A. 静默安装 ×1(每步断言)
& $pkg /VERYSILENT /SUPPRESSMSGBOXES /LOG="$env:TEMP\jjyc-a1.log"
sc query jjyc                 # 断言:STATE = 4 RUNNING
sc qc jjyc                    # 断言:BINARY_PATH_NAME 引号+--service 形状;START_TYPE 2 AUTO_START
sc qfailure jjyc              # 断言:RESET_PERIOD 86400;restart/10000
netsh advfirewall firewall show rule name="jjyc-session-quic"   # Enabled Yes / In / UDP / 13381 / Private / 服务 exe
netsh advfirewall firewall show rule name="jjyc-mdns"           # 同上但 5353
netsh advfirewall firewall show rule name="jjyc-mesh-peer"      # TCP 13371 / ...\tools\yggdrasil\yggdrasil.exe
(netsh advfirewall firewall show rule name=all | Select-String 'jjyc').Count   # 断言:= 3
reg query "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v jjyc         # = "...viewer\Qingniao.Viewer.exe" --tray
Get-Content "$env:ProgramData\Qingniao\logs\service.log" -Tail 30              # 启动横幅;Degraded 时原因如实

# B. 连装第二次(幂等)
& $pkg /VERYSILENT /SUPPRESSMSGBOXES /LOG="$env:TEMP\jjyc-a2.log"
# 断言:仍 RUNNING;规则仍恰 3 条;Run 键单值;sc qc 形状不变;日志无 RaiseException

# C. 监听者实证(防火墙定向依据)
netstat -ab | findstr "13381 5353"   # 期望:Qingniao.Service.exe 绑定(UDP)
netstat -ab | findstr ":13371"       # 期望:yggdrasil.exe 绑定(TCP);空 = 本机 Degraded,记台账
Get-NetConnectionProfile             # 断言:NetworkCategory = Private

# C2. CWD 向量取证(可选):看 %TEMP%\jjyc-a1.log 首部 Current directory 行
#     (修复后执行面已全绝对路径 + 工作目录钉 {sys},该向量无害)

# D. 卸载 + 残留断言
"C:\Program Files\jjyc\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES /LOG="$env:TEMP\jjyc-u1.log"
sc query jjyc | Out-Null; $LASTEXITCODE          # 断言:1060
foreach ($n in 'jjyc-session-quic','jjyc-mdns','jjyc-mesh-peer') {
  netsh advfirewall firewall show rule name=$n | Select-String 'No rules|找不到|匹配' }  # 三条均不存在
netsh advfirewall firewall show rule name=all | Select-String 'jjyc'  # 断言:空
reg query "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v jjyc 2>&1  # 断言:找不到
Test-Path 'C:\Program Files\jjyc'        # 断言:False
Test-Path "$env:ProgramData\Qingniao"    # 断言:True(身份/信任保留)
Test-Path "$env:LOCALAPPDATA\Qingniao"   # 断言:True

# E. 装→卸→装(重装沿用身份)
& $pkg /VERYSILENT /SUPPRESSMSGBOXES /LOG="$env:TEMP\jjyc-a3.log"
# 断言:全套 A 重过;identity\yggdrasil.key 与信任列表 LastWriteTime 不变(同一身份)

# F. 升级覆盖(可选):build-installer.ps1 -Version 1.0.1 → 新包覆盖装(B 断言重过 + 身份不变)
# G. GUI 冒烟:开始菜单 jjyc 启动查看端(托盘出现)
# H. 双机发现:服务机通告、查看端设备目录见条目(查看端收不到组播通告 → 排障表第 2 行裁决输入)
# I. ygg-less 包 fail-closed(R26;注意顺序语义,见末尾口径注记)
Rename-Item tools\yggdrasil tools\yggdrasil.bak
scripts\build-installer.ps1 -Version 1.0.0-yggless   # 脚本打「ygg 缺失」警告 = 预期
artifacts\installer\jjyc-setup-1.0.0-yggless.exe /VERYSILENT /SUPPRESSMSGBOXES /LOG="$env:TEMP\jjyc-yggless.log"
# 此时是**覆盖装**(E 已装正常包,旧 ygg 二进制仍在):规则复加,应期望 **3 条**(含 mesh-peer);
# 若先卸载再装 ygg-less 包(全新安装变体),则 mesh-peer 不存在(fail-closed)、另两条存在:
netsh advfirewall firewall show rule name="jjyc-mesh-peer"
netsh advfirewall firewall show rule name="jjyc-session-quic" # 断言:存在
netsh advfirewall firewall show rule name="jjyc-mdns"         # 断言:存在
Get-Content "$env:ProgramData\Qingniao\logs\service.log" -Tail 30   # 服务 RUNNING 且 Degraded(原因如实)
"C:\Program Files\jjyc\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES   # 卸载
netsh advfirewall firewall show rule name=all | Select-String 'jjyc' # 断言:空(零残留)
#   口径注记(修复轮裁定):正常包 → ygg-less **覆盖装**仍期望 **3 条**(旧 ygg 二进制
#   仍在,FileExists 通过 → mesh-peer 规则复加;mesh-peer 的删除是无条件的,但添加按
#   FileExists 门控,见 installer/jjyc-setup.iss 安装段);只有**先卸载再装** ygg-less 包
#   (目录清空、无 ygg 二进制)才余 **2 条**。
Rename-Item tools\yggdrasil.bak tools\yggdrasil               # 还原
# J. 卸载后 ygg 残留观测:活动会话中卸载 → netstat -ab | findstr ":13371"
#    若 yggdrasil.exe 仍持 13371/TUN → 记台账(ygg 不在服务 Job 内;确需再按路径过滤补杀)
```

## 附录 C:T10 / T11 / T15 手工冒烟清单(验收时执行)

**T10 托盘 / 视觉**:

- 托盘图标通知区可见;四态着色与提示文字(蓝 Active / 绿 Ready / 橙 Degraded / 灰 Offline)、
  悬停提示、双击开设备列表;
- 右键菜单四项(打开设备列表 / 信任管理 / 关于 / 退出);「关于」窗显示查看端指纹全串;
- 审批窗视觉:指纹全串、拟记名、倒计时跳动、允许 / 拒绝;
- **出向连接托盘翻转**:本机作为主控连接成功 → 托盘翻 Active(R23 双向 OR 的出向半边);
  会话结束回 Ready;**入向**(对端连本机)同样翻 Active;
- 二次启动 `--tray` → 激活既有窗口后退出(退出码 1);
- 退出托盘 = 关 GUI,服务仍在 RUNNING。

**T11 设备列表 / 会话视图**:

- 双机列表互见与在线点;双击一键连接端到端;首连双端弹窗;信任后免提示直连;
- 画面 letterbox 等比不变形;窗口缩放等比;失焦(切窗 / 最小化)后远端**无卡键卡标**,
  复焦恢复注入;
- 「断开并返回」远端回 Idle;托盘 Active 状态随会话切换;
- 失败分类文案如实:不可达 / 超时 / 被拒 / 身份校验失败。

**T15 重连**(与 M11 合并执行亦可):

- 杀被控端进程 → 状态条「重连中(n/3)」→ 三败诚实失败态 + 「重连」按钮 → 点按钮回活;
- **重连在途导航竞态(修复轮 Important#1 场景)**:重连在途点「断开并返回」或关窗——
  无残留拨号、不会被拽回会话视图(取消后抵达的成功连接就地释放);
- 对端忙时落在「对端正忙」诚实文案,不自动重拨;
- 重连成功后键盘鼠标即时可用(桥重挂手感)。

## 附录 D:安全审计 Live 核对项(验收时执行)

安全审计(T17 步骤 3)以下各项需真机环境,离线单测不可覆盖,逐项核对留证:

| # | 项 | 内容 | 来源 |
|---|----|------|------|
| D1 | `IsLocalSystemProcess` 真值分支 | 默认服务端核验策略的 SYSTEM 令牌分支无单测;非提升托盘对 SYSTEM 进程 `OpenProcessToken` 受 DACL 影响——真托盘↔真服务(SCM)场景核对核验通过 | R21① |
| D2 | 真托盘↔真服务端模拟复核互操作 | 服务端首条消息后模拟复核 + 客户端 PID 核验在真两端(SYSTEM 服务 × 交互用户托盘)互操作 | R21② |
| D3 | `DetectHasConsole` Live 核对 | 控制台形态探测的真实行为(含无控制台语境) | R11 / T13 |
| D4 | RDP 会话应答边界 | RDP 下 WTS 控制台会话判定 fail-closed——受控端经 RDP 登录时审批弹窗不出现;物理控制台为主口径,实测记录边界 | R11 |
| D5 | `AttachParentConsole` 重定向 stdout 存活 | 「重定向 stdout 场景输出存活」属声称未证——以已有控制台窗口启动为已验口径;重定向场景实测或如实记为未验 | R21④ |
| D6 | 二次启动退出码 1 实测口径 | 单实例二次启动的非零退出码实测确认 | R21③ |
| D7 | 组织授权边界符合性 | 服务安装 / 防火墙变更 / 自启配置均在 OS 正规途径与管理员授权内执行,无绕过 UAC / 安全机制的步骤 | 审批修订(T13) |
| D8 | mDNS 冒名与首连窗口 | M5 现场(法 a 必做,法 b 有工具则做);TOFU 首连窗口内两侧都人工核对指纹 | T4 / T8 |
