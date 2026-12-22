# service-uninstall.ps1 —— jjyc 被控端 Windows 服务卸载(M3-T13)
#
# 用法(管理员 PowerShell):
#   scripts\service-uninstall.ps1 [-ServiceName jjyc]
#
# 行为(sc.exe,幂等:服务不存在时直接成功退出):
#   sc stop <name>(未运行则跳过)→ 等待停止 → sc delete <name> → 等待 SCM 落账
#
# 安全边界(审批修订,绑定):须以管理员身份运行(正规提升,不绕过 UAC);仅操作本组织授权范围内的机器。
# 卸载不动身份 / 日志(%ProgramData%\Qingniao 保留,重装后沿用同一身份)。

param(
    [string]$ServiceName = 'jjyc'
)

$ErrorActionPreference = 'Stop'

function Assert-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Write-Error '卸载 Windows 服务须以管理员身份运行(正规提升;本脚本不绕过 UAC)。'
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

$state = Get-ScState $ServiceName
if ($state -eq 'NOT_INSTALLED') {
    Write-Host "服务 '$ServiceName' 本就未安装;无需操作(幂等)。"
    exit 0
}

if ($state -ne 'STOPPED') {
    Write-Host "停止服务(当前状态 $state)…"
    sc.exe stop $ServiceName | Out-Null # 未运行(rc=1062)不碍事
    $state = Wait-ScState $ServiceName -Expected @('STOPPED', 'NOT_INSTALLED')
    if ($state -notin @('STOPPED', 'NOT_INSTALLED')) {
        Write-Host "警告: 服务未能在时限内停止(状态 $state),仍继续删除(SCM 将按其预算处置)。"
    }
}

sc.exe delete $ServiceName | Out-Null
if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 1060) {
    Write-Error "sc delete 失败(rc=$LASTEXITCODE)。"
    exit 1
}

$state = Wait-ScState $ServiceName -Expected @('NOT_INSTALLED')
if ($state -ne 'NOT_INSTALLED') {
    Write-Error "服务删除未在时限内落账(状态 $state;可能有句柄残留);请稍后核查 sc query $ServiceName。"
    exit 1
}

Write-Host "服务 '$ServiceName' 已卸载。"
Write-Host '身份 / 信任列表 / 日志保留于 %ProgramData%\Qingniao(重装后沿用同一身份);如需彻底清除请另行删除该目录。'
