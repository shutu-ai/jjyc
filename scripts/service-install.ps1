# service-install.ps1 —— jjyc 被控端 Windows 服务安装(M3-T13)
#
# 用法(管理员 PowerShell):
#   scripts\service-install.ps1 [-ExePath <Qingniao.Service.exe>] [-ServiceName jjyc] [-DelayedAutoStart]
#
# 行为(sc.exe,幂等:同名服务先停后删再重建,按名去重):
#   sc create  <name> binPath= "\"<ExePath>\" --service" start= auto(或 -DelayedAutoStart 时 delayed-auto)
#   sc failure <name> reset= 86400 actions= restart/10000   # 失败自动重启(10s 后),失败计数按日重置
#   sc description <name> "..."
#
# 安全边界(审批修订,绑定):
#   - 须以管理员身份运行(正规提升);本脚本不绕过 UAC / 既有安全机制,一切经 SCM 正规途径;
#   - 仅可在组织授权边界允许安装服务的机器上执行——运行前请确认本机在授权范围内;
#   - 本脚本不改防火墙:如部署需要放行端口,请按操作系统正规途径另行配置(组织审批后)。
#
# 部署注意:
#   - 默认配置 = 安装目录下的 configs\sample.json(SCM 把服务 CWD 置为 system32,服务宿主已按
#     安装目录 AppContext.BaseDirectory 解析相对路径);安装目录须含 configs 与 yggdrasil 工具(如需 mesh)。
#   - 服务以 LocalSystem 运行:身份/信任列表落 %ProgramData%\Qingniao(首来者铸造,R19),
#     服务日志落 %ProgramData%\Qingniao\logs\service.log(仅本地,无遥测)。

param(
    [string]$ExePath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\Qingniao.Service\bin\Release\net10.0\Qingniao.Service.exe'),
    [string]$ServiceName = 'jjyc',
    [string]$DisplayName = 'jjyc 被控端服务',
    [string]$Description = 'jjyc 去中心化远程控制被控端:端到端加密会话 + mesh/LAN 自组网(仅本地日志,无遥测)。',
    [switch]$DelayedAutoStart
)

$ErrorActionPreference = 'Stop'

function Assert-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Write-Error '安装 Windows 服务须以管理员身份运行(正规提升;本脚本不绕过 UAC)。并确认本机在组织授权边界允许安装服务。'
        exit 1
    }
}

function Get-ScState([string]$Name) {
    $out = sc.exe query $Name 2>$null
    if ($LASTEXITCODE -eq 1060) { return 'NOT_INSTALLED' }
    if ($LASTEXITCODE -ne 0) { return "QUERY_RC_$($LASTEXITCODE)" }
    if (($out -join "`n") -match 'STATE\s+\:\s+\d+\s+(\S+)') { return $Matches[1] }
    return 'UNKNOWN'
}

function Wait-ScState {
    # 等待服务状态进入期望集合,超时返回实际状态(SCM 落账有延迟,尤其 delete 后立即重建会撞 1072)
    param([string]$Name, [string[]]$Expected, [int]$Seconds = 30)
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        $state = Get-ScState $Name
        if ($Expected -contains $state) { return $state }
        Start-Sleep -Milliseconds 400
    }
    return Get-ScState $Name
}

Assert-Administrator

if (-not (Test-Path -LiteralPath $ExePath)) {
    Write-Error "服务程序不存在: $ExePath(先构建 / 发布 Qingniao.Service,或用 -ExePath 指定)"
    exit 1
}
$ExePath = (Resolve-Path -LiteralPath $ExePath).Path

# ---- 幂等:同名服务已存在 → 先停再删,等 SCM 落账后重建(按名去重) ----
$state = Get-ScState $ServiceName
if ($state -ne 'NOT_INSTALLED') {
    Write-Host "发现既有服务 '$ServiceName'(状态 $state):幂等重建——先停止并删除。"
    if ($state -ne 'STOPPED') {
        sc.exe stop $ServiceName | Out-Null # 已在停止中(rc=1062 等)不碍事
        $state = Wait-ScState $ServiceName -Expected @('STOPPED', 'NOT_INSTALLED')
        if ($state -notin @('STOPPED', 'NOT_INSTALLED')) {
            Write-Error "服务未能在时限内停止(状态 $state);请人工核查后重试。"
            exit 1
        }
    }
    sc.exe delete $ServiceName | Out-Null
    $state = Wait-ScState $ServiceName -Expected @('NOT_INSTALLED')
    if ($state -ne 'NOT_INSTALLED') {
        Write-Error "服务删除未在时限内落账(状态 $state;SCM 标记删除可能有句柄残留);请稍后重试。"
        exit 1
    }
}

# ---- 创建:start 类型默认 auto(绑定口径);-DelayedAutoStart 时 delayed-auto(开机延迟自启) ----
# binPath 值 = "\"<ExePath>\" --service":外层引号把「路径 + 开关」括成一个值,内层 \" 是字面引号——
# 含空格的安装路径不会散架。含引号 / 空格的值全部经环境变量传给 cmd(实测 PS 5.1 与 pwsh 7 下 argv 均正确:
# PS 5.1 的数组传参会拆散该值,pwsh 7 的 --% 会重排引号,cmd %VAR% 文本展开是两版皆准的通道)。
# sc.exe 一律用绝对路径(M3A 终审 F3):cmd 按当前目录优先解析裸名,提权安装时若有同名植入件
# 会被执行——%QNG_SC% = %SystemRoot%\System32\sc.exe,杜绝该面。
$env:QNG_SC = Join-Path $env:SystemRoot 'System32\sc.exe'
$env:QNG_SVC = $ServiceName
$env:QNG_BINP = '"\"{0}\" --service"' -f $ExePath
$env:QNG_START = if ($DelayedAutoStart) { 'delayed-auto' } else { 'auto' }
cmd.exe /s /c '%QNG_SC% create %QNG_SVC% binPath= %QNG_BINP% start= %QNG_START%'
if ($LASTEXITCODE -ne 0) {
    Write-Error "sc create 失败(rc=$LASTEXITCODE)。"
    exit 1
}

# ---- 失败自动重启(裁定口径):10 秒后重启,失败计数按日(86400s)重置 ----
cmd.exe /s /c '%QNG_SC% failure %QNG_SVC% reset= 86400 actions= restart/10000'
if ($LASTEXITCODE -ne 0) {
    Write-Error "sc failure 失败(rc=$LASTEXITCODE)。"
    exit 1
}

# ---- 描述 ----
$env:QNG_DESC = $Description
cmd.exe /s /c '%QNG_SC% description %QNG_SVC% "%QNG_DESC%"'
if ($LASTEXITCODE -ne 0) {
    Write-Error "sc description 失败(rc=$LASTEXITCODE)。"
    exit 1
}

# ---- 显示名 + 落账证据(供操作者 / runbook 核对) ----
$env:QNG_DISP = $DisplayName
cmd.exe /s /c '%QNG_SC% config %QNG_SVC% DisplayName= "%QNG_DISP%"'
if ($LASTEXITCODE -ne 0) {
    Write-Error "sc config DisplayName 失败(rc=$LASTEXITCODE)。"
    exit 1
}

Write-Host "服务 '$ServiceName' 安装完成。当前配置:"
sc.exe qc $ServiceName
sc.exe qfailure $ServiceName
Write-Host '尚未启动;启动请执行: sc start jjyc(或等待开机自启)。'
