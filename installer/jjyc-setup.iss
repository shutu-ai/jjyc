; jjyc-setup.iss —— jjyc Windows 安装包(Inno Setup 6,M3A-T14)
;
; 不直接用 ISCC 编译本文件:一律经 scripts/build-installer.ps1(版本号单源 + publish 输出目录由脚本传入,
; 保证 [Files] 与 publish 布局逐条交叉一致)。脚本等价的命令行:
;   ISCC /DAppVersion=<v> /DOutputDir=<out> /DServicePublishDir=<svc> /DViewerPublishDir=<viewer>
;        /DToolsDir=<tools> /DRepoRoot=<repo> installer\jjyc-setup.iss
;
; 行为总览(brief Produces ①–⑤):
;   ① 文件:服务+助手(同目录——助手随服务 publish 的项目引用落同目录)→ {app};查看端 → {app}\viewer;
;      configs\sample.json → {app}\configs(安装期把其中相对 yggdrasilExePath 改写为 {app} 绝对路径,
;      理由:SCM 把服务 CWD 置为 system32,服务侧 Path.GetFullPath 按 CWD 归一,相对路径会静默落空);
;      tools\yggdrasil\* → {app}\tools\yggdrasil(可选:仓库 tools/ 不入库[二进制自备原则],构建机缺失时
;      skipifsourcedoesntexist 跳过——yggdrasil 缺失时服务以 Degraded 运行,LAN 直连/mDNS 发现/会话不受影响)
;   ② 服务:sc create binPath= "\"<exe>\" --service" start= auto(T13 语义内联:先停后删同名再重建;
;      failure reset=86400 actions=restart/10000;description + DisplayName)——binPath 为「引号纯绝对路径
;      + --service」,托盘 NormalizeImagePath 归一后即纯绝对路径(R20 形状;无 %VAR%、无 \??\)
;   ③ 防火墙:三条程序级最小权限放行(dir=in + 程序 + 协议 + LocalPort;profile=private,务实默认,见 runbook;
;      不设 remoteip,不放开网段),按名幂等(先 delete 同名再 add):
;      jjyc-session-quic: {app}\Qingniao.Service.exe  UDP 13381(QUIC 会话监听,服务进程内)
;      jjyc-mdns:         {app}\Qingniao.Service.exe  UDP 5353 (mDNS 通告/发现,服务进程内)
;      jjyc-mesh-peer:    {app}\tools\yggdrasil\yggdrasil.exe  TCP 13371 —— 实证:该端口监听者是 yggdrasil
;                         子进程(YggdrasilConfigWriter 写 Listen: tcp://0.0.0.0:13371),非服务 exe;
;                         规则按实际监听者定向,否则放行永不命中、而真正需要的入站被默认拒;
;                         包内无 ygg 时**不装本条**(R26 fail-closed),按名删除则始终执行(降级清旧规则)
;   ④ 自启:HKCU Run 值名 jjyc = "…\viewer\Qingniao.Viewer.exe" --tray(与 T10 StartupLauncher.BuildCommand
;      同形;跨账户提权的 hive 边界与 GUI 侧兜底接线现状见 runbook「自启键」节)
;   ⑤ 卸载:防火墙按存在与否分别按名删(mesh 条仅当包内有 ygg 才会存在,删除始终执行)→ 杀查看端 GUI →
;      sc stop/delete(等待落账)→ 卡死的服务进程兜底杀(助手随 Job 回收;不按名杀 ygg,防误伤无关实例)→
;      Run 值删除([Registry] uninsdeletevalue)→ {app} 目录清空([UninstallDelete]);
;      身份/信任不删:%ProgramData%\Qingniao、%LocalAppData%\Qingniao 原样保留,卸载结束独立提示
;   升级 = 覆盖安装(同 AppId):PrepareToInstall 先杀 GUI + sc stop 等停止 → 文件覆盖 → ssPostInstall
;   重建服务/规则 → sc start;身份与信任全程不动
;
; 安全边界(审批修订,绑定):整个安装/卸载以 privilegesrequired=admin 经 UAC 正规提升;服务经 SCM 正规通道
;   (sc.exe);不绕过 UAC,不触碰既有安全机制;仅可在组织授权边界允许安装服务/防火墙规则的机器上执行。

#ifndef AppVersion
  #error 版本号单源:须由 scripts/build-installer.ps1 以 /DAppVersion=<版本> 传入(同时喂 dotnet publish)
#endif
#ifndef OutputDir
  #error 须由 scripts/build-installer.ps1 以 /DOutputDir=<安装包输出目录> 传入
#endif
#ifndef ServicePublishDir
  #error 须由 scripts/build-installer.ps1 以 /DServicePublishDir=<服务 publish 输出目录> 传入
#endif
#ifndef ViewerPublishDir
  #error 须由 scripts/build-installer.ps1 以 /DViewerPublishDir=<查看端 publish 输出目录> 传入
#endif
#ifndef ToolsDir
  #error 须由 scripts/build-installer.ps1 以 /DToolsDir=<仓库 tools 目录> 传入
#endif
#ifndef RepoRoot
  #error 须由 scripts/build-installer.ps1 以 /DRepoRoot=<仓库根> 传入
#endif

[Setup]
AppId={{6F3A9C1E-6F55-4B38-8E8A-8CB2F44F6C0A}
AppName=jjyc
AppVersion={#AppVersion}
AppVerName=jjyc {#AppVersion}
DefaultDirName={autopf}\jjyc
; 无厂商云/无遥测;安装日志只落本机(SetupLogging 供 runbook 排障)
SetupLogging=yes
; x64 机器装进真 Program Files(不设则 {autopf} 落 Program Files (x86))
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible
; 正规提升(审批修订:UAC;管理员语境下 [Code] 的 sc/netsh/taskkill 才有权限)
PrivilegesRequired=admin
; 知情选择(非疏漏):④ 的 HKCU Run 写在「提权所用的那个账户」hive——同一用户提权(常见形态)即本意;
; 跨账户提权时该值落他人 hive(T10 的 StartupLauncher API 已备,GUI 侧自动兜底接线未落地,T17 验收项)。
; hive 边界与卸载残留注记见 runbook「自启键」节
UsedUserAreasWarning=no
OutputDir={#OutputDir}
OutputBaseFilename=jjyc-setup-{#AppVersion}
; 文件占用由本脚本自管(CloseApplications=no + PrepareToInstall 自杀进程),不走 Restart Manager 弹窗
CloseApplications=no
WizardStyle=modern
DisableProgramGroupPage=yes
UninstallDisplayName=jjyc
UninstallDisplayIcon={app}\viewer\Qingniao.Viewer.exe
Compression=lzma2
SolidCompression=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
; ① 服务 + 会话助手(同目录 = {app};T7 组装根默认 HelperExePath = 服务 exe 同目录 Qingniao.SessionHelper.exe)
Source: "{#ServicePublishDir}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion
; ① 查看端(独立子目录:与服务侧同名程序集各自成套,不互相覆盖)
Source: "{#ViewerPublishDir}\*"; DestDir: "{app}\viewer"; Flags: recursesubdirs ignoreversion
; ① 默认配置(安装期 [Code] RewriteConfigForInstall 把相对 yggdrasilExePath 改写为 {app} 绝对路径)
Source: "{#RepoRoot}\configs\sample.json"; DestDir: "{app}\configs"; Flags: ignoreversion
; ① yggdrasil 工具(可选:构建机 tools/ 缺失即整组跳过;缺失时服务 Degraded 运行,LAN 语义不受影响,
;   且安装器不装 jjyc-mesh-peer 防火墙规则——fail-closed,不装指向不存在路径的放行)。
;   排除 qingniao-ygg.conf:那是 YggdrasilHost 每次启动自行写出的运行期配置,不是源文件
Source: "{#ToolsDir}\yggdrasil\*"; DestDir: "{app}\tools\yggdrasil"; Excludes: "qingniao-ygg.conf"; Flags: recursesubdirs ignoreversion skipifsourcedoesntexist

; ④ 开机自启(HKCU;值形态与 T10 StartupLauncher.BuildCommand 一致:引号路径 + --tray)。
;   提权语境的 hive 注记与卸载残留边界见 runbook「自启键」节
[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; \
    ValueName: "jjyc"; ValueData: """{app}\viewer\Qingniao.Viewer.exe"" --tray"; Flags: uninsdeletevalue

; 开始菜单快捷方式(查看端;卸载随目录自动移除)
[Icons]
Name: "{autoprograms}\jjyc"; Filename: "{app}\viewer\Qingniao.Viewer.exe"; WorkingDir: "{app}\viewer"

; ⑤ 卸载清空 {app}:运行期残留(yggdrasil 运行配置 qingniao-ygg.conf 等)一并清掉。
;   身份/信任在 %ProgramData%\Qingniao 与 %LocalAppData%\Qingniao,不在 {app},不受影响
[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[Code]
const
  ServiceName = 'jjyc';
  ServiceExeName = 'Qingniao.Service.exe';
  HelperExeName = 'Qingniao.SessionHelper.exe';
  ViewerExeName = 'Qingniao.Viewer.exe';

  // ③ 防火墙规则名(按名幂等的唯一键;ASCII 名跨控制台代码页稳健,T17 校验/清理按名操作)
  FwNameSession = 'jjyc-session-quic';
  FwNameMdns = 'jjyc-mdns';
  FwNameMesh = 'jjyc-mesh-peer';

  ServiceDisplayName = 'jjyc 被控端服务';
  ServiceDescription =
    'jjyc 去中心化远程控制被控端:端到端加密会话 + mesh/LAN 自组网(仅本地日志,无遥测)。';

  // configs\sample.json 里待改写的相对 yggdrasilExePath(JSON 字符串整值形态,锚定替换)
  ConfigRelYggJson = '"tools/yggdrasil/yggdrasil.exe"';

  // sc 状态等待预算(与 T13 脚本同口径 30s;SCM 落账有延迟,delete 后立即重建会撞 1072)
  ScWaitRounds = 75; // 每轮 400ms ≈ 30s

procedure SleepMs(Milliseconds: LongInt);
  external 'Sleep@kernel32.dll stdcall';

// ---------------- 通用执行缝 ----------------

// 系统目录内 exe 的绝对路径(审查修复 #2:绝不让 cmd/CreateProcess 按 CWD 解析裸名——
// Setup 的 CWD 继承自启动器(常见为 Downloads),裸名会给「下载目录投放同名 exe」留提权面)
function SysExe(const Name: string): string;
begin
  Result := ExpandConstant('{sys}') + '\' + Name;
end;

// 直发一条命令(CreateProcess 直传参数串,无 shell 层重排——T13 实证的引号断裂只属 PowerShell 传参层);
// Exe 支持 {sys}\… 常量形态(先 ExpandConstant);工作目录钉死 {sys}(不继承 Setup 的 CWD);
// 返回退出码(Exec 本身失败时 -1)。逐条落 /LOG 供排障。
function ExecSimple(const Exe, Params: string): Integer;
var
  ResultCode: Integer;
  FullExe: string;
begin
  FullExe := ExpandConstant(Exe);
  Result := -1;
  if Exec(FullExe, Params, ExpandConstant('{sys}'), SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Result := ResultCode;
  Log(Format('[jjyc] %s %s => rc=%d', [FullExe, Params, Result]));
end;

// 经 cmd 重定向捕获一条命令的 stdout+stderr(仅状态解析需要文本)。
// 审查修复 #2:CommandLine 里的 exe 须是调用方拼好的**绝对路径**(SysExe),cmd 不做任何裸名 CWD 解析;
// /s /c:cmd 剥掉首尾引号后原样执行其余部分;内层引号包住 exe 与临时文件路径
function ExecCapture(const CommandLine: string; var Output: string): Integer;
var
  ResultCode: Integer;
  TmpFile: string;
  Raw: AnsiString;
begin
  Result := -1;
  Output := '';
  TmpFile := ExpandConstant('{tmp}\jjyc-capture.txt');
  if Exec(SysExe('cmd.exe'), '/s /c "' + CommandLine + ' > "' + TmpFile + '" 2>&1"',
      ExpandConstant('{sys}'), SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Result := ResultCode;
  if LoadStringFromFile(TmpFile, Raw) then
    Output := Raw;
  DeleteFile(TmpFile);
  Log(Format('[jjyc] capture: %s => rc=%d', [CommandLine, Result]));
end;

// ---------------- 服务状态(sc 语义,T13 内联) ----------------

// 返回服务状态串;NOT_INSTALLED = sc query rc 1060。状态名(RUNNING/STOPPED)为 sc 非本地化输出
function ScQueryState(var State: string): Boolean;
var
  Output: string;
  Rc: Integer;
begin
  Rc := ExecCapture('"' + SysExe('sc.exe') + '" query ' + ServiceName, Output);
  if Rc = 1060 then
  begin
    State := 'NOT_INSTALLED';
    Result := False;
    Exit;
  end;
  Result := (Rc = 0);
  if Pos('RUNNING', Output) > 0 then
    State := 'RUNNING'
  else if Pos('STOPPED', Output) > 0 then
    State := 'STOPPED'
  else if Pos('PENDING', Output) > 0 then
    State := 'PENDING'
  else
    State := 'UNKNOWN';
end;

// 等待状态进入 STOPPED 或 NOT_INSTALLED;超时返回实际状态(T13 Wait-ScState 同构)
function WaitScStopped: string;
var
  State: string;
  I: Integer;
begin
  Result := 'UNKNOWN';
  for I := 1 to ScWaitRounds do
  begin
    ScQueryState(State);
    Result := State;
    if (State = 'STOPPED') or (State = 'NOT_INSTALLED') then
      Exit;
    SleepMs(400);
  end;
end;

// 等待删除落账(NOT_INSTALLED);超时返回 False(SCM 标记删除可能有句柄残留)
function WaitScDeleted: Boolean;
var
  State: string;
  I: Integer;
begin
  Result := False;
  for I := 1 to ScWaitRounds do
  begin
    ScQueryState(State);
    if State = 'NOT_INSTALLED' then
    begin
      Result := True;
      Exit;
    end;
    SleepMs(400);
  end;
end;

// 先停后删同名服务(幂等);返回 False = 删除未落账(调用方如实呈现,不静默)
function StopAndDeleteService: Boolean;
var
  State: string;
begin
  Result := True;
  ScQueryState(State);
  if State = 'NOT_INSTALLED' then
    Exit; // 本就未装:幂等收场

  if State <> 'STOPPED' then
  begin
    ExecSimple(SysExe('sc.exe'), 'stop ' + ServiceName); // 已停止中(rc=1062 等)不碍事
    State := WaitScStopped;
    if (State <> 'STOPPED') and (State <> 'NOT_INSTALLED') then
      Log('[jjyc] 服务未能在时限内停止(状态 ' + State + '),仍继续删除,SCM 按其预算处置。');
  end;

  ExecSimple(SysExe('sc.exe'), 'delete ' + ServiceName);
  if not WaitScDeleted then
  begin
    Log('[jjyc] 服务删除未在时限内落账(状态 ' + State + ';SCM 标记删除可能有句柄残留)。');
    Result := False;
  end;
end;

// sc create + failure + description + DisplayName;
// binPath 形状 = R20:引号纯绝对路径 + --service(无 %VAR%、无 \??\;CreateProcess 直传无重排)
procedure CreateService;
var
  AppDir: string;
  Rc: Integer;
begin
  AppDir := ExpandConstant('{app}');
  Rc := ExecSimple(SysExe('sc.exe'), 'create ' + ServiceName + ' binPath= "\"' + AppDir + '\' +
    ServiceExeName + '\" --service" start= auto');
  if Rc <> 0 then
    RaiseException('sc create 失败(rc=' + IntToStr(Rc) + ')。安装中止;详见安装日志。');
  Rc := ExecSimple(SysExe('sc.exe'), 'failure ' + ServiceName + ' reset= 86400 actions= restart/10000');
  if Rc <> 0 then
    RaiseException('sc failure 失败(rc=' + IntToStr(Rc) + ')。安装中止;详见安装日志。');
  Rc := ExecSimple(SysExe('sc.exe'), 'description ' + ServiceName + ' "' + ServiceDescription + '"');
  if Rc <> 0 then
    RaiseException('sc description 失败(rc=' + IntToStr(Rc) + ')。安装中止;详见安装日志。');
  Rc := ExecSimple(SysExe('sc.exe'), 'config ' + ServiceName + ' DisplayName= "' + ServiceDisplayName + '"');
  if Rc <> 0 then
    RaiseException('sc config DisplayName 失败(rc=' + IntToStr(Rc) + ')。安装中止;详见安装日志。');
end;

// ---------------- ③ 防火墙(按名幂等) ----------------

// 按名删规则(同名全删;不存在同样收场=幂等,rc 忽略)
procedure DeleteFirewallRule(const Name: string);
begin
  ExecSimple(SysExe('netsh.exe'), 'advfirewall firewall delete rule name="' + Name + '"');
end;

// 加一条程序级最小权限规则(dir=in + 程序 + 协议 + LocalPort + profile=private;不设 remoteip)。
// 失败即中止安装(firewall 是本安装包的语义承诺,静默半装比失败更糟)
procedure AddFirewallRule(const Name, ProgramPath, Protocol, LocalPort: string);
var
  Rc: Integer;
begin
  Rc := ExecSimple(SysExe('netsh.exe'), 'advfirewall firewall add rule name="' + Name +
    '" dir=in action=allow program="' + ProgramPath + '" protocol=' + Protocol +
    ' localport=' + LocalPort + ' profile=private');
  if Rc <> 0 then
    RaiseException('防火墙规则 ' + Name + ' 添加失败(rc=' + IntToStr(Rc) + ')。安装中止;详见安装日志。');
end;

procedure InstallFirewallRules;
var
  AppDir, YggExe: string;
begin
  AppDir := ExpandConstant('{app}');
  // 按名删除一律无条件(含降级为 ygg-less 包时清掉既有 mesh 规则,不留指向旧路径的死规则)
  DeleteFirewallRule(FwNameSession);
  DeleteFirewallRule(FwNameMdns);
  DeleteFirewallRule(FwNameMesh);
  AddFirewallRule(FwNameSession, AppDir + '\' + ServiceExeName, 'UDP', '13381');
  AddFirewallRule(FwNameMdns, AppDir + '\' + ServiceExeName, 'UDP', '5353');
  // TCP 13371 的实际监听者是 yggdrasil 子进程(见文件头注),规则按实证指向其 exe。
  // 审查修复 #1(R26 fail-closed):包内没有 yggdrasil.exe 就绝不装指向不存在路径的入站放行;
  // 补装 ygg 后重跑安装即可按名补上本条
  YggExe := AppDir + '\tools\yggdrasil\yggdrasil.exe';
  if FileExists(YggExe) then
    AddFirewallRule(FwNameMesh, YggExe, 'TCP', '13371')
  else
    Log('[jjyc] 包内无 tools\yggdrasil\yggdrasil.exe:跳过 jjyc-mesh-peer 规则(fail-closed;' +
        'ygg 缺失时服务以 Degraded 运行,LAN 直连/mDNS/会话不受影响)。');
end;

// ---------------- 配置改写 ----------------

// 把 configs\sample.json 里相对 yggdrasilExePath 改写为 {app} 绝对路径:
// 服务形态 SCM 把 CWD 置为 system32,服务侧 Path.GetFullPath 按 CWD 归一,相对路径会静默落空。
// 改写失败不阻断安装(服务退回缺省/Degraded 语义),只落日志
procedure RewriteConfigForInstall;
var
  Path, Content, AbsPath: string;
  Raw: AnsiString;
begin
  Path := ExpandConstant('{app}\configs\sample.json');
  if not LoadStringFromFile(Path, Raw) then
  begin
    Log('[jjyc] 未找到默认配置 ' + Path + '(不阻断安装;服务走缺省配置)。');
    Exit;
  end;
  Content := Raw;
  if Pos(ConfigRelYggJson, Content) = 0 then
  begin
    Log('[jjyc] 配置模板无相对 yggdrasilExePath(疑似操作者自改),不改写。');
    Exit;
  end;
  AbsPath := ExpandConstant('{app}\tools\yggdrasil\yggdrasil.exe');
  StringChangeEx(AbsPath, '\', '\\', True); // JSON 字符串转义:反斜杠双写
  StringChangeEx(Content, ConfigRelYggJson, '"' + AbsPath + '"', True);
  if SaveStringToFile(Path, AnsiString(Content), False) then
    Log('[jjyc] 配置 yggdrasilExePath 已改写为绝对路径(服务形态 CWD=system32,相对路径会落空)。')
  else
    Log('[jjyc] 配置改写落盘失败(不阻断安装):' + Path);
end;

// ---------------- 进程清理 ----------------

procedure KillViewerGui;
begin
  ExecSimple(SysExe('taskkill.exe'), '/F /IM ' + ViewerExeName); // 进程不存在 rc=128,照常忽略
end;

// 残留兜底(审查修复 #4):只杀本安装的服务进程(进程名全局唯一,零误伤面);
// 助手随服务的 Job object(KILL_ON_JOB_CLOSE)被 OS 回收。ygg 不在服务 Job 内(T13 修复 #3 实证),
// 其停止由 sc stop 的优雅路径负责;按名杀 yggdrasil.exe 会波及机器上无关实例,已移除——
// 停止超时残留的 ygg 由 T17 观测(netstat :13371),确有必要再按路径过滤补杀
procedure KillStuckServiceProcess;
begin
  ExecSimple(SysExe('taskkill.exe'), '/F /IM ' + ServiceExeName); // 进程不存在 rc=128,照常忽略
end;

// ---------------- 运行时前提(框架依赖发布) ----------------

// 查看端 = WPF(net10.0-windows)→ 需 .NET 10 Desktop Runtime;服务/助手需 .NET 基础运行时。
// 只提示不阻断(操作者可能稍后安装;runbook 记该前提)
procedure WarnIfRuntimeMissing;
var
  Output, DotNetExe: string;
  Rc: Integer;
begin
  // 审查修复 #2:dotnet 不在 System32,按常见落点解析绝对路径(不走 cmd 裸名 CWD 解析);
  // 解析不到时按「未检测到」处理(只提示不阻断)
  DotNetExe := ExpandConstant('{pf}\dotnet\dotnet.exe');
  if not FileExists(DotNetExe) then
  begin
    Log('[jjyc] 未找到 ' + DotNetExe + ',运行时前提按缺失处理(提示路径,不阻断)。');
    Rc := -1;
  end
  else
    Rc := ExecCapture('"' + DotNetExe + '" --list-runtimes', Output);
  if (Rc <> 0) or (Pos('Microsoft.WindowsDesktop.App 10.', Output) = 0) then
  begin
    Log('[jjyc] 未检测到 .NET 10 Desktop Runtime(检测 rc=' + IntToStr(Rc) + ');继续安装,runbook 记该前提。');
    if not WizardSilent then
      MsgBox('未检测到 .NET 10 Desktop Runtime(Microsoft.WindowsDesktop.App 10.x)。' + #13#10 +
        '本安装包为框架依赖发布:服务与查看端启动需要它(x64)。' + #13#10 +
        '可现在取消安装、装好运行时再来,或继续安装后自行安装运行时。',
        mbConfirmation, MB_OK);
  end;
end;

// ---------------- 安装步骤 ----------------

// 升级/重装前置(brief 审批修订:先杀 GUI + sc stop 等停止 → 覆盖 → ssPostInstall 重建并重启服务)。
// 返回非空 = 中止安装(文件尚未动过,机器无半装态)
function PrepareToInstall(var NeedsRestart: Boolean): string;
var
  State: string;
begin
  Result := '';
  ScQueryState(State);
  if State = 'NOT_INSTALLED' then
    Exit; // 全新安装:无事可做

  Log('[jjyc] 发现既有服务(状态 ' + State + '):升级前置——关闭查看端 GUI 并停止服务。');
  KillViewerGui;
  if State <> 'STOPPED' then
  begin
    ExecSimple(SysExe('sc.exe'), 'stop ' + ServiceName);
    State := WaitScStopped;
  end;
  if (State <> 'STOPPED') and (State <> 'NOT_INSTALLED') then
    Result := 'jjyc 服务未能在时限内停止(状态 ' + State + ')。' +
      '请人工核对(sc query jjyc / %ProgramData%\Qingniao\logs\service.log)后重试安装。'
  else
    KillStuckServiceProcess; // 停止超时残留的服务进程兜底,免得覆盖后新实例撞旧监听
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  StartRc: Integer;
begin
  if CurStep = ssInstall then
    WarnIfRuntimeMissing;
  if CurStep <> ssPostInstall then
    Exit;

  RewriteConfigForInstall;

  // ② 服务(T13 语义内联:先停后删同名再重建——PrepareToInstall 已停,这里删除+重建按名去重)
  if not StopAndDeleteService then
    RaiseException('jjyc 服务删除未在时限内落账(SCM 句柄残留)。请重启机器或稍后重试安装。');
  CreateService;

  // ③ 防火墙(按名幂等:先 delete 同名再 add)
  InstallFirewallRules;

  // 重启服务(全新安装即启动;启动失败不回滚安装,如实提示排障路径)
  StartRc := ExecSimple(SysExe('sc.exe'), 'start ' + ServiceName);
  if StartRc <> 0 then
  begin
    Log('[jjyc] sc start 失败(rc=' + IntToStr(StartRc) + ');排障:sc query jjyc 与 %ProgramData%\Qingniao\logs\service.log。');
    if not WizardSilent then
      MsgBox('jjyc 服务启动失败(sc start rc=' + IntToStr(StartRc) + ')。' + #13#10 +
        '已安装的文件与规则不受影响;' + #13#10 +
        '排障:%ProgramData%\Qingniao\logs\service.log、Windows 事件日志,或 runbook(docs/runbooks/m3a-install.md)。',
        mbError, MB_OK);
  end;
end;

// ---------------- 卸载步骤 ----------------

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Deleted: Boolean;
begin
  if CurUninstallStep = usUninstall then
  begin
    // ⑤ 规则按名删除(幂等:不存在同样收场)
    DeleteFirewallRule(FwNameSession);
    DeleteFirewallRule(FwNameMdns);
    DeleteFirewallRule(FwNameMesh);

    KillViewerGui;
    Deleted := StopAndDeleteService;
    KillStuckServiceProcess;
    if not Deleted then
    begin
      Log('[jjyc] 卸载:服务删除未落账(句柄残留);安装目录的文件可能删不掉,稍后可手动清理。');
      if not UninstallSilent then
        MsgBox('jjyc 服务删除未能在时限内落账(SCM 句柄残留)。' + #13#10 +
          '安装目录的部分文件可能删不掉;重启机器后重试卸载或手动删除安装目录。',
          mbError, MB_OK);
    end;
    // Run 键删除由 [Registry] uninsdeletevalue 收尾;目录清空由 [UninstallDelete] 收尾
  end;

  if CurUninstallStep = usPostUninstall then
  begin
    Log('[jjyc] 卸载完成;身份/信任目录按契约保留(%ProgramData%\Qingniao、%LocalAppData%\Qingniao)。');
    if not UninstallSilent then
      MsgBox('卸载完成。' + #13#10 + #13#10 +
        '本机身份与信任关系未删除,原样保留:' + #13#10 +
        '  %ProgramData%\Qingniao(服务身份、信任列表、日志)' + #13#10 +
        '  %LocalAppData%\Qingniao(查看端设备目录)' + #13#10 + #13#10 +
        '重装后沿用同一身份与信任;如需彻底清除请另行手动删除上述目录。',
        mbInformation, MB_OK);
  end;
end;
