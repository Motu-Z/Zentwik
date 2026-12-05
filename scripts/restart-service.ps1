# 重启 Zentwik 服务（可选：连同桌面客户端一起重启）。
#
#   powershell -ExecutionPolicy Bypass -File scripts\restart-service.ps1
#   powershell -ExecutionPolicy Bypass -File scripts\restart-service.ps1 -SkipPublish -RestartUi
#   powershell -ExecutionPolicy Bypass -File scripts\restart-service.ps1 -Package .tmp\pkg-20261129-1704
#
# 按顺序执行，任一步失败即中止：
#   1. 校验管理员、目标目录白名单、服务确实装在该目录
#   2. 发布 Service + CLI（-Package / -SkipPublish 可跳过）
#   3. 校验发布包必需文件齐全
#   4. 备份当前安装目录（备份不完整就中止，绝不盲覆盖）
#   5. 停服务（等真正 Stopped，超时中止）
#   6. robocopy 覆盖（退出码 >= 8 视为失败）
#   7. 起服务 + 健康检查（Running 且 zentwik status 退出码 0）
#   8. 第 6/7 步失败自动回滚到备份并重启服务，然后抛错
#   9. 可选重启桌面客户端（-RestartUi）
#
# 明确不碰：
#   - D:\Program Files\Zentwik（旧版，日常在用）
#   - 服务注册配置（ImagePath / 账号 / 启动类型只读，不改）
#   - 数据目录 C:\ProgramData\Zentwik（只读不删）

param(
    [string]$Configuration = "Release",
    [string]$Package,
    [switch]$SkipPublish,
    [string]$Target = "C:\Program Files\Zentwik",
    [string]$ServiceName = "ZentwikService",
    [switch]$RestartUi,
    [string]$UiExe,
    [switch]$SkipHealthCheck
)

$ErrorActionPreference = "Stop"

$root  = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$log   = Join-Path $root ".tmp\restart-service-$stamp.log"

if (-not (Test-Path (Join-Path $root ".tmp"))) {
    New-Item -ItemType Directory -Path (Join-Path $root ".tmp") | Out-Null
}

function Write-Step([string]$text) {
    $line = "[{0:HH:mm:ss}] {1}" -f (Get-Date), $text
    Write-Host $text
    Add-Content -Path $log -Value $line -Encoding utf8
}

function Fail([string]$text) {
    Write-Step "失败：$text"
    throw $text
}

# 只允许覆盖新版安装目录。旧版在 D:\Program Files\Zentwik，绝不能碰。
$allowedTargets = @("C:\Program Files\Zentwik")
$targetFull = [System.IO.Path]::GetFullPath($Target).TrimEnd("\")

$isAllowed = $false
foreach ($allowed in $allowedTargets) {
    if ($targetFull -ieq $allowed.TrimEnd("\")) { $isAllowed = $true; break }
}
if (-not $isAllowed) {
    Fail "目标目录不在白名单内：$targetFull（允许：$($allowedTargets -join ', ')）"
}

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Fail "需要管理员权限。请在提权的 PowerShell 中运行。"
}

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $service) {
    Fail "服务 $ServiceName 不存在。首次安装请用安装包，不要用本脚本。"
}

$wmi = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'"
$imagePath = [string]$wmi.PathName
if ($imagePath -notlike "*$targetFull*") {
    Fail "服务 $ServiceName 的 ImagePath 不在 $targetFull 下，拒绝覆盖。实际：$imagePath"
}

Write-Step "服务 $ServiceName：状态 $($service.Status)，ImagePath $imagePath"
Write-Step "目标目录 $targetFull"

# 1. 准备发布目录
if ($Package) {
    $pkg = [System.IO.Path]::GetFullPath($Package)
    Write-Step "使用指定发布目录 $pkg"
}
elseif ($SkipPublish) {
    $pkg = Join-Path $root "pkg"
    Write-Step "复用已有发布目录 $pkg"
}
else {
    $pkg = Join-Path $root ".tmp\pkg-$stamp"
    if (Test-Path $pkg) { Remove-Item $pkg -Recurse -Force }
    New-Item -ItemType Directory -Path $pkg | Out-Null

    Write-Step "发布 Service（$Configuration）…"
    dotnet publish (Join-Path $root "src\Zentwik.Service") -c $Configuration -o $pkg | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail "发布 Service 失败（exit $LASTEXITCODE）。" }

    Write-Step "发布 CLI（$Configuration）…"
    dotnet publish (Join-Path $root "src\Zentwik.Cli") -c $Configuration -o $pkg | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail "发布 CLI 失败（exit $LASTEXITCODE）。" }
}

# 2. 发布包完整性：缺一个都不覆盖，避免装出一个起不来的服务
$required = @(
    "Zentwik.Service.exe",
    "Zentwik.Service.dll",
    "Zentwik.Service.runtimeconfig.json",
    "Zentwik.Contracts.dll",
    "Zentwik.Core.dll",
    "Zentwik.Domain.dll",
    "Zentwik.Platform.dll",
    "Zentwik.Localization.dll",
    "PawnIO\RyzenSMU.bin",
    "zentwik.exe"
)
foreach ($item in $required) {
    if (-not (Test-Path (Join-Path $pkg $item))) {
        Fail "发布目录缺少 $item：$pkg"
    }
}
Write-Step "发布包校验通过（$($required.Count) 项必需文件）"

# 3. 备份
$backup = Join-Path $root ".tmp\pf-backup-$stamp"
robocopy $targetFull $backup /E /NFL /NDL /NJH /NJS /R:1 /W:1 | Out-Null
if ($LASTEXITCODE -ge 8) { Fail "备份失败（robocopy exit $LASTEXITCODE）。" }
if (-not (Test-Path (Join-Path $backup "Zentwik.Service.exe"))) {
    Fail "备份不完整（缺少 Zentwik.Service.exe），中止。备份目录：$backup"
}
Write-Step "已备份到 $backup"

# 4. 停服务
Write-Step "停止服务 $ServiceName…"
Stop-Service -Name $ServiceName -Force
$deadline = (Get-Date).AddSeconds(20)
$current = Get-Service -Name $ServiceName
while ($current.Status -ne "Stopped" -and (Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 500
    $current.Refresh()
}
if ($current.Status -ne "Stopped") {
    Fail "服务 20 秒内未停止（当前 $($current.Status)），未做任何覆盖。"
}
Write-Step "服务已停止"

# 回滚：只在备份完整时才执行 /MIR，避免备份异常导致清空安装目录
function Invoke-Rollback {
    Write-Step "开始回滚到 $backup"
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
    if (-not (Test-Path (Join-Path $backup "Zentwik.Service.exe"))) {
        Write-Step "回滚中止：备份不完整，请手工处理。"
        return
    }
    robocopy $backup $targetFull /MIR /NFL /NDL /NJH /NJS /R:2 /W:1 | Out-Null
    Write-Step "文件已回滚（robocopy exit $LASTEXITCODE）"
    Start-Service -Name $ServiceName
    Write-Step "服务已按备份重启：$((Get-Service -Name $ServiceName).Status)"
}

# 5. 覆盖
Write-Step "复制 $pkg -> $targetFull …"
Start-Sleep -Seconds 1
robocopy $pkg $targetFull /E /NFL /NDL /NJH /NJS /R:3 /W:1 | Out-Null
$copyExit = $LASTEXITCODE
if ($copyExit -ge 8) {
    Invoke-Rollback
    Fail "覆盖失败（robocopy exit $copyExit），已回滚。"
}
Write-Step "文件已覆盖（robocopy exit $copyExit）"

# 6. 起服务 + 健康检查
try {
    Start-Service -Name $ServiceName
    $deadline = (Get-Date).AddSeconds(25)
    $current = Get-Service -Name $ServiceName
    while ($current.Status -ne "Running" -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
        $current.Refresh()
    }
    if ($current.Status -ne "Running") {
        throw "服务未进入 Running（当前 $($current.Status)）"
    }

    if (-not $SkipHealthCheck) {
        $cli = Join-Path $targetFull "zentwik.exe"
        & $cli status | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "zentwik status 退出码 $LASTEXITCODE"
        }
        Write-Step "健康检查通过（zentwik status exit 0）"
    }
}
catch {
    Invoke-Rollback
    Fail "启动/健康检查失败：$($_.Exception.Message)，已回滚。"
}

Write-Step "服务已运行：$((Get-Service -Name $ServiceName).Status)"

# 7. 可选：重启桌面客户端
if ($RestartUi) {
    if (-not $UiExe) {
        $UiExe = Join-Path $root "src\Zentwik.UI\bin\Debug\net10.0-windows\Zentwik.UI.exe"
    }
    if (-not (Test-Path $UiExe)) {
        Fail "客户端不存在：$UiExe（先 dotnet build src\Zentwik.UI）"
    }

    $running = @(Get-Process -Name "Zentwik.UI" -ErrorAction SilentlyContinue)
    if ($running.Count -gt 0) {
        Write-Step "关闭客户端（$($running.Count) 个进程）…"
        foreach ($proc in $running) { $null = $proc.CloseMainWindow() }

        $deadline = (Get-Date).AddSeconds(8)
        while (@(Get-Process -Name "Zentwik.UI" -ErrorAction SilentlyContinue).Count -gt 0 -and (Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 300
        }

        $left = @(Get-Process -Name "Zentwik.UI" -ErrorAction SilentlyContinue)
        if ($left.Count -gt 0) {
            Write-Step "仍有 $($left.Count) 个未退出，强制结束"
            foreach ($proc in $left) { $proc.Kill() }
            Start-Sleep -Seconds 1
        }
    }

    Start-Process -FilePath $UiExe | Out-Null
    Start-Sleep -Seconds 2
    $ui = @(Get-Process -Name "Zentwik.UI" -ErrorAction SilentlyContinue)
    if ($ui.Count -eq 0) {
        Fail "客户端启动后立即退出，请前台运行 $UiExe 查看异常。"
    }
    Write-Step "客户端已启动（pid $($ui[0].Id)）"
}

Write-Step "完成。日志：$log"
Write-Host ""
Write-Host "服务状态 $((Get-Service -Name $ServiceName).Status)，备份 $backup" -ForegroundColor Green
