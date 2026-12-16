<#
.SYNOPSIS
  升级 KDS Master 服务 + 作业屏壳（架构方案 §3.9）。

.DESCRIPTION
  步骤：预检新包必需文件 → 停服务（≤30s，失败中止不动文件）→ 备份 DB 到 backup\pre-upgrade-<时间>
  → 结束运行中的壳 → 备份并替换 service\ / client\ 二进制（不覆盖 kds.json）
  → 启动服务 + 探活（≤60s）→ 重启原壳 profile → 失败自动回滚（DB 备份 + service.prev/client.prev）。
  需以管理员身份运行；建议非营业时段执行。

.PARAMETER Package
  新包目录（含 service\ 与 client\，可含 VERSION.txt）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Package,
    [string]$InstallRoot = 'C:\Program Files\Kds',
    [int]$Port = 5000,
    [string]$ServiceName = 'KdsMaster',
    [string]$DataRoot = (Join-Path $env:ProgramData 'Kds'),
    [string]$ShellProcessName = 'Kds.App'
)

$ErrorActionPreference = 'Stop'

function Assert-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw '请以管理员身份运行 upgrade.ps1'
    }
}

function Wait-ServiceState {
    param([string]$Name, [string]$Expected, [int]$TimeoutSeconds)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
        if ($null -ne $service -and $service.Status.ToString() -eq $Expected) {
            return $true
        }
        Start-Sleep -Milliseconds 500
    }
    return $false
}

function Wait-HttpAlive {
    param([int]$PortToCheck, [int]$TimeoutSeconds)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $response = Invoke-WebRequest -Uri "http://127.0.0.1:$PortToCheck/app.html" -UseBasicParsing -TimeoutSec 3
            if ($response.StatusCode -eq 200) {
                return $true
            }
        }
        catch {
        }
        Start-Sleep -Milliseconds 1000
    }
    return $false
}

function Stop-ShellProcesses {
    param([string]$ProcessName)
    Get-Process -Name $ProcessName -ErrorAction SilentlyContinue | ForEach-Object {
        try {
            Stop-Process -Id $_.Id -Force -ErrorAction Stop
        }
        catch {
            Write-Warning "停止壳进程失败（PID=$($_.Id)）：$($_.Exception.Message)"
        }
    }
}

Assert-Administrator

$timestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$packageRoot = (Resolve-Path -LiteralPath $Package).Path

# 1. 预检：新包必需文件（E30：漏 prototype / schema 不进替换步骤）
$requiredFiles = @(
    'service\Kds.Api.exe',
    'service\appsettings.json',
    'service\prototype\app.html',
    'service\schema\inbound.schema.json',
    'service\schema\common.schema.json',
    'client\Kds.App.exe'
)
foreach ($relative in $requiredFiles) {
    $full = Join-Path $packageRoot $relative
    if (-not (Test-Path -LiteralPath $full)) {
        throw "升级包预检失败：缺少必需文件 $relative（$full）"
    }
}
Write-Host "预检通过：$packageRoot"

# 记录当前版本清单
$versionFile = Join-Path $InstallRoot 'VERSION.txt'
$previousVersion = if (Test-Path -LiteralPath $versionFile) { (Get-Content -LiteralPath $versionFile -Raw).Trim() } else { '(none)' }
Write-Host "当前版本清单：$previousVersion"

# 2. 停服务（失败则中止升级，不动文件）
$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -eq $service) {
    throw "服务 $ServiceName 不存在；请先运行 install-service.ps1"
}
if ($service.Status -ne 'Stopped') {
    & sc.exe stop $ServiceName | Out-Null
    if (-not (Wait-ServiceState -Name $ServiceName -Expected 'Stopped' -TimeoutSeconds 30)) {
        throw "服务 $ServiceName 未在 30s 内 STOPPED；已中止升级（不动任何文件）。"
    }
}
Write-Host "服务已停止：$ServiceName"

# 3. 停写状态下备份 DB（含 -wal/-shm），保留最近 5 份
$dataDirectory = Join-Path $DataRoot 'data'
$backupRoot = Join-Path $DataRoot 'backup'
$dbBackup = Join-Path $backupRoot "pre-upgrade-$timestamp"
New-Item -ItemType Directory -Force -Path $dbBackup | Out-Null
if (Test-Path -LiteralPath $dataDirectory) {
    Copy-Item -Path (Join-Path $dataDirectory '*') -Destination $dbBackup -Recurse -Force -ErrorAction SilentlyContinue
}
$oldBackups = Get-ChildItem -LiteralPath $backupRoot -Directory -Filter 'pre-upgrade-*' -ErrorAction SilentlyContinue |
    Sort-Object Name -Descending |
    Select-Object -Skip 5
foreach ($old in $oldBackups) {
    Remove-Item -LiteralPath $old.FullName -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host "DB 已备份：$dbBackup"

# 4. 结束运行中的壳，先记下将重启的 profile 列表（不覆盖 %LOCALAPPDATA%\Kds\App\ 与 kds.json）
$profiles = @()
$screenDirectory = Join-Path $env:LOCALAPPDATA 'Kds\App\screens'
if (Test-Path -LiteralPath $screenDirectory) {
    $profiles = @(Get-ChildItem -LiteralPath $screenDirectory -Filter '*.json' -File | ForEach-Object { $_.BaseName })
}
Stop-ShellProcesses -ProcessName $ShellProcessName
Write-Host "已停止壳进程；待重启 profile：$(if ($profiles.Count -gt 0) { $profiles -join ', ' } else { '(none)' })"

# 5. 备份并替换二进制（service.prev / client.prev 留作回滚；不覆盖 kds.json）
$serviceDirectory = Join-Path $InstallRoot 'service'
$clientDirectory = Join-Path $InstallRoot 'client'
$servicePrevious = Join-Path $InstallRoot 'service.prev'
$clientPrevious = Join-Path $InstallRoot 'client.prev'

foreach ($previousDir in @($servicePrevious, $clientPrevious)) {
    if (Test-Path -LiteralPath $previousDir) {
        Remove-Item -LiteralPath $previousDir -Recurse -Force
    }
}
if (Test-Path -LiteralPath $serviceDirectory) {
    Move-Item -LiteralPath $serviceDirectory -Destination $servicePrevious
}
if (Test-Path -LiteralPath $clientDirectory) {
    Move-Item -LiteralPath $clientDirectory -Destination $clientPrevious
}

$started = $false
try {
    Copy-Item -LiteralPath (Join-Path $packageRoot 'service') -Destination $serviceDirectory -Recurse -Force
    Copy-Item -LiteralPath (Join-Path $packageRoot 'client') -Destination $clientDirectory -Recurse -Force

    # 现场旧 appsettings.json 备份留档（现场差异应放 %ProgramData%\Kds\config\kds.json）
    $oldAppSettings = Join-Path $servicePrevious 'appsettings.json'
    if (Test-Path -LiteralPath $oldAppSettings) {
        Copy-Item -LiteralPath $oldAppSettings -Destination (Join-Path $serviceDirectory "appsettings.json.bak-$timestamp") -Force
    }

    # 更新 VERSION.txt
    $packageVersion = if (Test-Path -LiteralPath (Join-Path $packageRoot 'VERSION.txt')) {
        (Get-Content -LiteralPath (Join-Path $packageRoot 'VERSION.txt') -Raw).Trim()
    }
    else {
        "upgraded $timestamp from $packageRoot"
    }
    Set-Content -LiteralPath $versionFile -Value $packageVersion -Encoding UTF8
    Write-Host "已替换二进制并更新 VERSION.txt：$packageVersion"

    # 6. 启服务 + 探活（RUNNING + GET /app.html 200，≤60s）
    & sc.exe start $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "sc.exe start 失败（exit=$LASTEXITCODE）"
    }
    $started = $true
    if (-not (Wait-ServiceState -Name $ServiceName -Expected 'Running' -TimeoutSeconds 60)) {
        throw "新服务未在 60s 内进入 RUNNING"
    }
    if (-not (Wait-HttpAlive -PortToCheck $Port -TimeoutSeconds 60)) {
        throw "新服务 RUNNING 但 http://127.0.0.1:$Port/app.html 未返回 200"
    }

    # 7. 重启原壳 profile（管理端不自动重启）
    $shellExe = Join-Path $clientDirectory 'Kds.App.exe'
    if (Test-Path -LiteralPath $shellExe) {
        foreach ($profile in $profiles) {
            Start-Process -FilePath $shellExe -ArgumentList @('--mode', 'screen', '--profile', $profile) -WorkingDirectory $clientDirectory
            Write-Host "已重启作业屏：$profile"
        }
    }

    Write-Host "升级成功：$packageVersion"
}
catch {
    $failure = $_.Exception.Message
    Write-Warning "升级失败：$failure；开始回滚"

    # 8. 回滚：停服务 → 还原 DB 备份与 service.prev / client.prev → 启旧服务
    try {
        if ($started) {
            & sc.exe stop $ServiceName | Out-Null
            [void](Wait-ServiceState -Name $ServiceName -Expected 'Stopped' -TimeoutSeconds 30)
        }

        if (Test-Path -LiteralPath $dbBackup) {
            New-Item -ItemType Directory -Force -Path $dataDirectory | Out-Null
            Copy-Item -Path (Join-Path $dbBackup '*') -Destination $dataDirectory -Recurse -Force -ErrorAction SilentlyContinue
        }

        if (Test-Path -LiteralPath $serviceDirectory) {
            Remove-Item -LiteralPath $serviceDirectory -Recurse -Force
        }
        if (Test-Path -LiteralPath $servicePrevious) {
            Move-Item -LiteralPath $servicePrevious -Destination $serviceDirectory
        }

        if (Test-Path -LiteralPath $clientPrevious) {
            if (Test-Path -LiteralPath $clientDirectory) {
                Remove-Item -LiteralPath $clientDirectory -Recurse -Force
            }
            Move-Item -LiteralPath $clientPrevious -Destination $clientDirectory
        }

        Set-Content -LiteralPath $versionFile -Value $previousVersion -Encoding UTF8

        & sc.exe start $ServiceName | Out-Null
        if (-not (Wait-ServiceState -Name $ServiceName -Expected 'Running' -TimeoutSeconds 60)) {
            Write-Warning "旧服务回滚后未在 60s 内进入 RUNNING，请人工排查"
        }
        else {
            Write-Host "已回滚到旧版本并重启服务；请人工确认后继续排查。回滚原因：$failure"
        }
    }
    catch {
        Write-Warning "回滚过程出现异常：$($_.Exception.Message)；请人工介入排查"
    }

    throw "升级失败并已回滚：$failure"
}
