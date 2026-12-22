# M3A 安装包 Runbook(操作者步骤:安装 / 升级 / 卸载)

> 适用:M3A LAN 一体安装包 `jjyc-setup-<版本>.exe`(服务 + 会话助手 + 查看端一体安装)。
> 一次安装 = SCM 服务注册 + 三条防火墙程序级放行 + 开机自启 + 目录落位;卸载可完整回退,**不删除本机身份与信任关系**。
> 前置知识:被控端服务名 `jjyc`;默认安装目录 `C:\Program Files\jjyc\`;身份目录 `%ProgramData%\Qingniao`。

## 0. 前提与授权边界

1. **Windows 10/11 x64**(安装器按 x64 落 `Program Files`)。
2. **管理员权限**:安装/卸载都会经 UAC 正规提升(不绕过 UAC,不触碰系统安全机制)。
3. **.NET 10 Desktop Runtime(x64)**:本安装包为框架依赖发布。未装时安装器会提示(不阻断),
   服务与查看端启动需要它;下载:https://dotnet.microsoft.com/download/dotnet/10.0(选 Desktop Runtime x64)。
4. **组织授权边界确认**:本包会安装 Windows 服务并写防火墙规则——仅可在组织授权允许的机器上执行
   (与 `scripts/service-install.ps1` 同一边界口径)。
5. 构建机如需自行产包,见 §6;直接拿别人给的 `jjyc-setup-<版本>.exe` 可跳过。

## 1. 安装

### 1.1 SmartScreen 提示(未签名,属预期)

安装包**当前未做代码签名**(无证书;签名是后续发布项)。首次运行时:

- Windows Defender SmartScreen 会弹「Windows 已保护你的电脑」;
- 点 **更多信息** → **仍要运行**(仅当你信任该安装包来源;核对分发方提供的 SHA256 一致);
- 随后 UAC 弹管理员授权 → 确认。

企业环境如需消除该提示,用组织证书对 `jjyc-setup-<版本>.exe` 签名后再分发。

### 1.2 图形安装

双击 `jjyc-setup-<版本>.exe` → 按 UAC → 下一步 → 安装 → 完成。安装过程自动:

1. 落文件(见 §2 布局表);
2. 把配置里相对的 `yggdrasilExePath` 改写为安装目录绝对路径;
3. 幂等重建服务 `jjyc`(`sc create` + 失败自动重启 + 描述/显示名);
4. 按名重建三条防火墙规则(§4 规则表);
5. 写当前(提权)用户的开机自启键(§5);
6. 启动服务 `sc start jjyc`。

### 1.3 静默安装(无人值守/脚本化)

```
jjyc-setup-1.0.0.exe /VERYSILENT /SUPPRESSMSGBOXES /LOG="%TEMP%\jjyc-setup.log"
```

- 静默模式下所有提示框(含身份保留提示、运行时缺失提示)自动跳过,日志是唯一的核对通道;
- 静默安装**仍需管理员**(UAC;脚本宿主须在管理员上下文运行)。

### 1.4 安装后核对(管理员 PowerShell)

```
sc qc jjyc                 :: BINARY_PATH_NAME = "C:\Program Files\jjyc\Qingniao.Service.exe" --service(引号+--service 形状)
                           :: START_TYPE = 2 AUTO_START;失败恢复:sc qfailure jjyc(RESET_PERIOD 86400,restart/10000)
sc query jjyc              :: STATE = 4 RUNNING(安装完成即启动)
netsh advfirewall firewall show rule name="jjyc-session-quic"
netsh advfirewall firewall show rule name="jjyc-mdns"
netsh advfirewall firewall show rule name="jjyc-mesh-peer"
reg query "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v jjyc
dir "%ProgramData%\Qingniao"   :: 首次启动后出现(身份/日志;全新机器为首次铸造,已有机器沿用原身份)
```

服务启动失败的排障:`%ProgramData%\Qingniao\logs\service.log` 与 Windows 事件日志(Application,来源 jjyc)。

## 2. 安装目录布局(单点事实表)

| 落位 | 内容 | 说明 |
|---|---|---|
| `C:\Program Files\jjyc\` | `Qingniao.Service.exe` + `Qingniao.SessionHelper.exe` + 运行库 | 服务与助手**同目录**(T7 组装根默认助手位置) |
| `C:\Program Files\jjyc\configs\sample.json` | 默认配置 | 安装期把 `yggdrasilExePath` 改写为绝对路径(SCM 把服务 CWD 置为 system32,相对路径会落空) |
| `C:\Program Files\jjyc\tools\yggdrasil\` | `yggdrasil.exe` / `yggdrasilctl.exe` / `wintun.dll` | mesh 底座;**构建机没有该目录时安装包不含它**(服务以 Degraded 运行,§3) |
| `C:\Program Files\jjyc\viewer\` | `Qingniao.Viewer.exe` + 运行库 | 查看端(托盘/GUI/无窗复测) |
| `%ProgramData%\Qingniao\` | 身份、信任列表、`logs\service.log`、`logs\helper\helper-*.log` | 服务身份(per 机);**卸载/升级不删除** |
| `%LocalAppData%\Qingniao\` | 查看端设备目录 `devices.json` | 查看端用户身份(per 用户);**卸载/升级不删除** |

## 3. 服务状态语义:Degraded 是「可用降级」

被控端服务的 mesh 子系统是**可失败子系统**(M3A-T5):yggdrasil 起不来(缺失、wintun 适配器失败、
配置非法等)时服务**不失败**,转 **Degraded** 并继续工作:

- **不受影响**:LAN 直连、mDNS 发现与通告、端到端加密会话、信任审批、托盘询问通道;
- **不可用**:Yggdrasil overlay 地址(如 `200:…` 形态)互连;仅 LAN 内直连可达;
- 原因与尾迹:`%ProgramData%\Qingniao\logs\service.log`,或托盘菜单的状态项(M3A-T12 status 命令)。

所以:安装包缺 `tools\yggdrasil`(§2)≠ 安装失败——是明确的 Degraded 形态。需要 overlay 时把
`tools/yggdrasil/`(yggdrasil.exe、yggdrasilctl.exe、wintun.dll,v0.5.15)补进安装目录再重启服务即可。

## 4. 防火墙(三条程序级最小权限规则)

安装/卸载按**规则名幂等**(先 delete 同名再 add;不存在同样收场)。规则一律 `dir=in action=allow`,
限「程序 + 协议 + 本地端口」,`profile=private`,**不设 remoteip**(不放开任何网段):

| 规则名 | 程序 | 协议:本地端口 | 用途 |
|---|---|---|---|
| `jjyc-session-quic` | `C:\Program Files\jjyc\Qingniao.Service.exe` | UDP 13381 | QUIC 会话监听(服务进程内) |
| `jjyc-mdns` | `C:\Program Files\jjyc\Qingniao.Service.exe` | UDP 5353 | mDNS 通告/发现(服务进程内) |
| `jjyc-mesh-peer` | `C:\Program Files\jjyc\tools\yggdrasil\yggdrasil.exe` | TCP 13371 | yggdrasil 入站对等(监听者是 ygg 子进程,非服务 exe) |

**Profile 选择(务实默认,记录在案)**:目标场景是受信家庭/办公 LAN(网络配置文件 = **专用/Private**)。
若目标机的网卡被标为**公用/Public**或域配置文件,这三条规则不会生效——按操作系统正规途径二选一:

- 把该网络改为「专用」(设置 → 网络和 Internet → 所连网络属性),或
- 用组织流程为对应 profile 另行放行(同规则参数,改 `profile=` 值)。

**手动机器注记**:不跑安装包的手动机器(开发机等)可用上表参数逐条 `netsh advfirewall firewall add rule …`
手工放行;这是唯一被认可的绕过安装器的防火墙配置方式,仍按 OS 正规途径执行。

## 5. 开机自启(HKCU Run)与 hive 注记

- 值:`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`,值名 `jjyc`,
  数据 = `"C:\Program Files\jjyc\viewer\Qingniao.Viewer.exe" --tray`(与 T10 `StartupLauncher.BuildCommand` 同形)。
- **提权 hive 注记**:安装器以管理员运行;该值写在「UAC 提权所用的那个账户」的 hive。同一账户提权(最常见)
  即本意;若用**另一个管理员账户**提权安装,该值落在他账户 hive,目标用户暂无自启键——T10 的
  `StartupLauncher` API 已备,但查看端 GUI 的自动兜底接线截至本 runbook 对应代码尚未落地
  (T17 验收项);接线落地前,跨账户提权安装后目标用户需手动处理自启。
- **卸载残留边界**:卸载器同样只删「运行卸载所提权账户」hive 的该值。多用户机器上如怀疑其他用户 hive
  有残留,该用户登录后查 §1.4 的 `reg query`(应用行为不受影响,仅启动项多余)。

## 6. 构建安装包(构建机)

```
scripts\build-installer.ps1 [-Version <v>]
```

- 依赖:.NET 10 SDK;Inno Setup 6(`ISCC.exe`,自动发现 PATH / `%LOCALAPPDATA%\Programs\Inno Setup 6` /
  `Program Files (x86)\Inno Setup 6`;winget 安装:`winget install --id JRSoftware.InnoSetup -e`);
- 版本号**单源**:`-Version` 同时注入 publish 程序集版本与安装包 `AppVersion`(iss 不内嵌版本常量);
- 产物:`artifacts\installer\jjyc-setup-<Version>.exe`,脚本末尾打印大小与 SHA256(分发时随包提供);
- 构建机无 `tools\yggdrasil\` 时照常产包(§3 Degraded 语义),脚本会打警告。

## 7. 升级(覆盖安装,身份保留)

升级 = 用新版本安装包**再跑一遍安装**(同 AppId 自动覆盖):

1. 安装器自动:关闭查看端 GUI → `sc stop jjyc` 等待停止(≤30s)→ 覆盖文件 → 重建服务与防火墙规则 →
   `sc start jjyc`;
2. **身份与信任关系全程不动**(`%ProgramData%\Qingniao`、`%LocalAppData%\Qingniao`):升级后与升级前是
   同一台"设备",既有信任互批不失效;
3. 服务停止超时(如活动会话收尾慢)会如实中止安装并提示,机器无半装态(文件未动)。

注意:`configs\sample.json` 每次升级会被安装包重置(含 ygg 路径改写)。改过配置的机器,升级前备份,
升级后把自有改动合回。

## 8. 卸载

「设置 → 应用」或「控制面板 → 程序」选 **jjyc** 卸载;静默:`"C:\Program Files\jjyc\unins000.exe" /VERYSILENT`。

卸载器按序自动执行(管理员语境):

1. 三条防火墙规则**按名删除**;
2. 关闭查看端 GUI;`sc stop jjyc` → `sc delete jjyc`(等待 SCM 落账,≤30s);
3. 兜底收掉残留的 `yggdrasil.exe` / `Qingniao.SessionHelper.exe`(服务停止超时的已知残留形态);
4. 删除自启 Run 值(`uninsdeletevalue`;hive 边界见 §5);
5. 清空安装目录 `C:\Program Files\jjyc\`(含运行期残留的 ygg 运行配置);
6. 弹出独立提示:**本机身份与信任关系未删除**——
   `%ProgramData%\Qingniao`(服务身份、信任列表、日志)与 `%LocalAppData%\Qingniao`(查看端设备目录)
   原样保留,重装后沿用同一身份;**彻底清除需手动删除上述目录**(这是刻意设计:防误删信任)。

卸载失败的典型形态:服务删除未落账(SCM 句柄残留)→ 卸载器会提示;重启机器后重试卸载或手动删目录。

## 9. 查看端无窗形态注记(headless / 控制台)

`Qingniao.Viewer.exe` 是 **WinExe**(无控制台窗口)——`dotnet run` 或资源管理器启动时看不到控制台输出
**属预期**(T10 裁定)。无窗复测/headless 开关与 `--help` 经 `HeadlessMode.AttachParentConsole` 重新挂回
父控制台:从**已有控制台窗口**里以命令行启动即可看到输出。

## 10. 开发机脚本通道(T13)

开发机不跑安装包时,仍可用 `scripts\service-install.ps1` / `service-uninstall.ps1` 手工装/卸服务
(语义与安装器内联一致:binPath 形状、failure、幂等重建、身份保留)。脚本通道**不写防火墙与自启**——
那两件是安装器职责。
