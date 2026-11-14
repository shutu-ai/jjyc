# M1.5 实验配置生成器(B/A 侧通用,免依赖:仅需 PowerShell 与 yggdrasil.exe)
# 从 -genconf 全量模板做"原位替换"生成实验配置(同键重复后者覆盖,故禁止插行——已实证)。
# 用法示例(B 侧):
#   powershell -ExecutionPolicy Bypass -File make-conf.ps1 -Listen "quic://0.0.0.0:14001" -Peers "quic://<A映射IP:端口>?maxbackoff=5s,quic://<备用地址>?maxbackoff=5s" -AdminPort 14102 -Out b.conf
#   (多值用逗号写在同一个引号里;分开写多个引号参数亦可)
param(
    [Parameter(Mandatory)][string[]]$Listen,
    [string[]]$Peers = @(),
    [int]$AdminPort = 14101,
    [string]$Out = "node.conf",
    [string]$YggdrasilExe = ""
)
$ErrorActionPreference = 'Stop'

# powershell.exe -File 下 `-Peers "a","b"` 会被绑定成一个含逗号的字符串(实测踩坑:
# 生成单行多 URI,yggdrasil 把 query 里的 maxbackoff 值解析成 "5s,quic://..." 而 panic)。
# 统一按逗号拆回真数组,并去空白。
$Listen = @($Listen | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$Peers = @($Peers | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })

if (-not $YggdrasilExe) {
    $candidates = @(
        (Join-Path (Get-Location) "yggdrasil.exe"),
        (Join-Path (Get-Location) "..\yggdrasil\yggdrasil.exe")
    )
    if ($PSScriptRoot) {
        $candidates = @(
            (Join-Path $PSScriptRoot "..\..\tools\yggdrasil\yggdrasil.exe"),
            (Join-Path $PSScriptRoot "..\yggdrasil\yggdrasil.exe")
        ) + $candidates
    }
    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) { $YggdrasilExe = $candidate; break }
    }
}
if (-not $YggdrasilExe -or -not (Test-Path $YggdrasilExe)) {
    throw "找不到 yggdrasil.exe——请把本脚本目录放到仓库 scripts/m15-kit/ 下运行,或用 -YggdrasilExe 指定路径"
}
$resolvedExe = (Resolve-Path $YggdrasilExe).Path
$gen = (& $resolvedExe -genconf) -join "`n"
if ($gen -notmatch 'PrivateKey:') { throw "genconf 输出异常(缺 PrivateKey)" }

# 1) AdminListen:插入到首个 '  Peers:' 行之前(模板中 AdminListen 被注释,无重复键风险)
$gen = $gen -replace '(?m)^  Peers:', "  AdminListen: tcp://127.0.0.1:$AdminPort`n  Peers:"

# 2) Listen:原位替换空数组
$listenBlock = ($Listen | ForEach-Object { "    $_" }) -join "`n"
$gen = $gen -replace '(?m)^  Listen: \[\]$', "  Listen: [`n$listenBlock`n  ]"

# 3) Peers:原位替换空数组(有才替换)
if ($Peers.Count -gt 0) {
    $peersBlock = ($Peers | ForEach-Object { "    $_" }) -join "`n"
    $gen = $gen -replace '(?m)^  Peers: \[\]$', "  Peers: [`n$peersBlock`n  ]"
}

# 4) IfName:none(headless 免 TUN 免管理员;实验只需 admin/peering,不需要 overlay 网卡)
$gen = $gen -replace '(?m)^  IfName: .*$', '  IfName: none'

Set-Content -Path $Out -Value $gen -Encoding ASCII -NoNewline
Write-Output "已生成 $Out(AdminListen=$AdminPort, Listen=$($Listen -join ','), Peers=$($Peers -join ','))"

# 离线自检:该配置必须能被 yggdrasil 解析并推导出地址(失败即脚本/参数错,不开进程)
$addr = & $resolvedExe -useconffile $Out -address
if ($LASTEXITCODE -ne 0 -or -not $addr) { throw "配置自检失败(exit=$LASTEXITCODE)" }
Write-Output "自检通过,本节点 overlay 地址: $addr(该身份随机生成,仅本次实验用;正式身份由守护进程持久化,与此无关)"
