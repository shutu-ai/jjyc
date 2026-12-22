# build-installer.ps1 —— jjyc 安装包构建(M3A-T14)
#
# 用法(PowerShell,无需管理员):
#   scripts\build-installer.ps1 [-Version <v>] [-Configuration Release] [-IsccPath <ISCC.exe>]
#
# 流程(版本号单源:-Version 同时喂 dotnet publish 的程序集版本与 iss 的 AppVersion):
#   1. dotnet publish Qingniao.Service  → artifacts\installer\publish\service
#      (助手 Qingniao.SessionHelper.exe 经项目引用落同目录 = T7 组装根默认 HelperExePath 位置;
#       查看端不在此列:viewer 独立 publish)
#   2. dotnet publish Qingniao.Viewer   → artifacts\installer\publish\viewer
#   3. 断言三件套落地(服务/助手/查看端 exe;缺失即失败,不产出残包)
#   4. ISCC 编译 installer\jjyc-setup.iss(/D 传入版本与目录,iss 无内嵌路径常量)
#   5. 打印产物大小与 SHA256(供 runbook / 台账留证)
#
# 产物:artifacts\installer\jjyc-setup-<Version>.exe
#   (该目录为构建产物,不入库;.gitignore 已含 artifacts/)
#
# 前提:.NET 10 SDK;Inno Setup 6(ISCC.exe,按 -IsccPath → PATH → 常见安装位置自动发现;
#       缺失时报错退出,不自动安装)。仓库 tools\yggdrasil\ 不入库(二进制自备原则):
#       构建机没有它时安装包仍成立(ygg 缺失 → 服务 Degraded,LAN 语义不受影响),脚本会如实提示。

param(
    [string]$Version = '1.0.0',
    [string]$Configuration = 'Release',
    [string]$IsccPath = ''
)

$ErrorActionPreference = 'Stop'

# 失败收口(审查修复 #5):Write-Error 在 ErrorActionPreference=Stop 下接 exit 属死代码(异常先抛出,
# exit 永不执行,既定退出码传不出去);这里 Write-Host + exit,让退出码真正传出(调用方/CI 可判)
function Stop-Build {
    param([string]$Message, [int]$Code = 1)
    Write-Host "错误: $Message"
    exit $Code
}

# 版本形态闸(审查修复 #6):版本号既进程序集版本也进 OutputBaseFilename / 产物文件名,
# 禁 / : 空格等会破坏路径或命令行的字符(允许 semver-ish:1.2.3 / 1.2.3-beta.1 / 1.2.3+meta)
if ($Version -notmatch '^[0-9]+(\.[0-9]+){0,3}([-+][A-Za-z0-9.\-]+)?$') {
    Stop-Build "-Version '$Version' 不是可入文件名的版本形态(期望 1.2.3 / 1.2.3-beta / 1.2.3+meta)。"
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$OutRoot = Join-Path $RepoRoot 'artifacts\installer'
$PublishService = Join-Path $OutRoot 'publish\service'
$PublishViewer = Join-Path $OutRoot 'publish\viewer'
$IssPath = Join-Path $RepoRoot 'installer\jjyc-setup.iss'

function Invoke-Checked {
    param([string]$FilePath, [string[]]$Arguments, [string]$Step)
    Write-Host "==> $Step"
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) {
        Stop-Build "$Step 失败(exit=$LASTEXITCODE)。" $LASTEXITCODE
    }
}

function Get-Iscc {
    param([string]$Explicit)
    $candidates = @(
        @(
            $Explicit,
            (Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
            (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
            'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
            'C:\Program Files\Inno Setup 6\ISCC.exe'
        ) | Where-Object { $_ -and (Test-Path -LiteralPath $_) }
    )
    if (-not $candidates) {
        Stop-Build '找不到 ISCC.exe(Inno Setup 6)。请先安装(如 winget install --id JRSoftware.InnoSetup -e)或用 -IsccPath 指定。'
    }
    return (Resolve-Path -LiteralPath $candidates[0]).Path
}

Write-Host "jjyc 安装包构建:version=$Version configuration=$Configuration"
Write-Host "仓库根: $RepoRoot"

# ---- 1/2:publish ×2(版本号单源注入;先清旧输出,防陈文件混包) ----
foreach ($dir in @($PublishService, $PublishViewer)) {
    if (Test-Path -LiteralPath $dir) {
        Remove-Item -LiteralPath $dir -Recurse -Force -Confirm:$false
    }
}

Invoke-Checked 'dotnet' @(
    'publish', (Join-Path $RepoRoot 'src\Qingniao.Service\Qingniao.Service.csproj'),
    '-c', $Configuration, '-o', $PublishService, "-p:Version=$Version", '--nologo'
) 'publish Qingniao.Service(服务 + 同目录助手)'

Invoke-Checked 'dotnet' @(
    'publish', (Join-Path $RepoRoot 'src\Qingniao.Viewer\Qingniao.Viewer.csproj'),
    '-c', $Configuration, '-o', $PublishViewer, "-p:Version=$Version", '--nologo'
) 'publish Qingniao.Viewer(查看端)'

# ---- 3:三件套断言(iss [Files] 依赖的最小文件集;缺一不产出残包) ----
$required = @(
    (Join-Path $PublishService 'Qingniao.Service.exe'),
    (Join-Path $PublishService 'Qingniao.SessionHelper.exe'),
    (Join-Path $PublishViewer 'Qingniao.Viewer.exe')
)
foreach ($file in $required) {
    if (-not (Test-Path -LiteralPath $file)) {
        Stop-Build "publish 输出缺少 $file —— 拒绝打包(残包)。"
    }
}
Write-Host 'publish 三件套齐全:Qingniao.Service.exe / Qingniao.SessionHelper.exe(同目录)/ Qingniao.Viewer.exe'

# ---- 4:ISCC 编译(版本与目录全部 /D 传入,iss 无内嵌常量 → 与 publish 布局单点对齐) ----
$iscc = Get-Iscc $IsccPath
Write-Host "ISCC: $iscc"
Invoke-Checked $iscc @(
    "/DAppVersion=$Version",
    "/DOutputDir=$OutRoot",
    "/DServicePublishDir=$PublishService",
    "/DViewerPublishDir=$PublishViewer",
    "/DToolsDir=$(Join-Path $RepoRoot 'tools')",
    "/DRepoRoot=$RepoRoot",
    $IssPath
) 'ISCC 编译安装包'

# ---- 5:产物留证 ----
$setupExe = Join-Path $OutRoot ("jjyc-setup-{0}.exe" -f $Version)
if (-not (Test-Path -LiteralPath $setupExe)) {
    Stop-Build "未找到产物 $setupExe(ISCC 输出名与预期不符)。"
}
# SHA256 走 .NET API(不依赖 Get-FileHash——部分宿主的 Windows PowerShell 版本较老)
$sha256 = [System.Security.Cryptography.SHA256]::Create()
try {
    $bytes = [System.IO.File]::ReadAllBytes($setupExe)
    $hash = ([System.BitConverter]::ToString($sha256.ComputeHash($bytes))).Replace('-', '')
} finally {
    $sha256.Dispose()
}
$size = (Get-Item -LiteralPath $setupExe).Length
$yggShipped = Test-Path (Join-Path $RepoRoot 'tools\yggdrasil\yggdrasil.exe')
if (-not $yggShipped) {
    Write-Warning '构建机无 tools\yggdrasil\yggdrasil.exe:安装包不含 ygg 工具(服务将 Degraded 运行;LAN 直连/mDNS/会话不受影响)。'
}
Write-Host ''
Write-Host "产物: $setupExe"
Write-Host "大小: $size 字节"
Write-Host "SHA256: $hash"
Write-Host '完成。安装/卸载实机步骤见 docs/runbooks/m3a-install.md。'
