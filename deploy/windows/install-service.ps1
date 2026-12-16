<#
.SYNOPSIS
  安装 KDS Master Windows 服务（架构方案 §3.6）。

.DESCRIPTION
  顺序：端口预检 → 建数据目录 → 预建 EventLog source → 防火墙放行 TCP → sc.exe create
  （虚拟账户 NT SERVICE\KdsMaster，受阻退 LocalSystem 并提示）→ description
  → icacls 数据目录 ACL → sc.exe failure 恢复策略 → start + 探活。
  需以管理员身份运行。

.PARAMETER InstallRoot
  安装根目录，可执行文件为 <InstallRoot>\service\Kds.Api.exe。

.PARAMETER Port
  Kestrel 监听端口（缺省 5000；被占则报占用 PID/进程名并中止，不静默改端口）。
#>
[CmdletBinding()]
param(
    [string]$InstallRoot = 'C:\Program Files\Kds',
    [int]$Port = 5000,
    [string]$ServiceName = 'KdsMaster',
    [string]$DisplayName = 'KDS Master',
    [string]$Description = 'KDS 厨房显示系统 Master 服务',
    [string]$DataRoot = (Join-Path $env:ProgramData 'Kds'),
    [switch]$SkipFirewall,
    [switch]$SkipStart
)

$ErrorActionPreference = 'Stop'

function Assert-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw '请以管理员身份运行 install-service.ps1'
    }
}

function Assert-PortFree {
    param([int]$PortToCheck)
    $existing = @(Get-NetTCPConnection -LocalPort $PortToCheck -State Listen -ErrorAction SilentlyContinue)
    if ($existing.Count -gt 0) {
        $details = foreach ($conn in $existing) {
            $proc = Get-Process -Id $conn.OwningProcess -ErrorAction SilentlyContinue
            $name = if ($proc) { $proc.ProcessName } else { 'unknown' }
            "PID=$($conn.OwningProcess) Process=$name Address=$($conn.LocalAddress)"
        }
        throw "端口 $PortToCheck 已被占用，已中止安装（不静默改端口）：`n$($details -join "`n")`n请先停止占用进程或修改站点配置 Kds:Port。"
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

Assert-Administrator

$exePath = Join-Path $InstallRoot 'service\Kds.Api.exe'
if (-not (Test-Path -LiteralPath $exePath)) {
    throw "未找到服务可执行文件：$exePath（请先把发布产物 service\ 解压到 $InstallRoot）"
}

$existingService = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -ne $existingService) {
    throw "服务 $ServiceName 已存在；如需重装请先运行 uninstall-service.ps1"
}

# 1. 端口预检：:Port 被占则报占用 PID/进程名并中止，不静默改端口
Assert-PortFree -PortToCheck $Port

# 2. 建目录（Service profile 数据根：data / backup / logs / config）
foreach ($child in @('data', 'backup', 'logs', 'config')) {
    New-Item -ItemType Directory -Force -Path (Join-Path $DataRoot $child) | Out-Null
}
Write-Host "数据目录已就绪：$DataRoot"

# 3. 预建 EventLog source（避免服务账户无权限建源；已存在则跳过）
if (-not [System.Diagnostics.EventLog]::SourceExists($ServiceName)) {
    New-EventLog -LogName Application -Source $ServiceName
    Write-Host "已预建事件日志源：$ServiceName（Application）"
}
else {
    Write-Host "事件日志源已存在：$ServiceName"
}

# 4. 防火墙放行入站 TCP 5000（domain,private）
if (-not $SkipFirewall) {
    $ruleName = "KDS Master (TCP $Port)"
    $rule = Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue
    if ($null -eq $rule) {
        New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port -Profile Domain,Private | Out-Null
        Write-Host "已放行入站 TCP $Port（domain,private）：$ruleName"
    }
    else {
        Write-Host "防火墙规则已存在：$ruleName"
    }
}
else {
    Write-Host '跳过防火墙配置（-SkipFirewall）'
}

# 5. sc.exe create：虚拟账户 NT SERVICE\KdsMaster，受阻退 LocalSystem 并在输出/记录中写明
$binaryPath = '"' + $exePath + '"'
$virtualAccount = "NT SERVICE\$ServiceName"
$accountMode = 'virtual'
$createOutput = & sc.exe create $ServiceName binPath= $binaryPath obj= $virtualAccount start= auto DisplayName= $DisplayName 2>&1
$createExit = $LASTEXITCODE
if ($createExit -ne 0) {
    Write-Warning "虚拟账户 $virtualAccount 创建服务失败（exit=$createExit）：$($createOutput -join ' ')"
    Write-Warning '退回 LocalSystem 账户创建服务（请在实测记录写明原因与最小权限等价措施）'
    $accountMode = 'LocalSystem'
    $createOutput = & sc.exe create $ServiceName binPath= $binaryPath start= auto DisplayName= $DisplayName 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "sc.exe create 失败（exit=$LASTEXITCODE）：$($createOutput -join ' ')"
    }
}
Write-Host "已创建服务：$ServiceName（账户模式：$accountMode）"

# 6. sc.exe description
& sc.exe description $ServiceName $Description | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "sc.exe description 失败（exit=$LASTEXITCODE）"
}

# 7. icacls：虚拟账户必须在 sc create 之后授权（服务存在才能解析账户名）
if ($accountMode -eq 'virtual') {
    & icacls $DataRoot /grant "${virtualAccount}:(OI)(CI)F" /T /Q | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "icacls 授权失败（exit=$LASTEXITCODE）：${virtualAccount}:(OI)(CI)F @ $DataRoot"
    }
    Write-Host "已授权 ${virtualAccount}:(OI)(CI)F 于 $DataRoot"
}

# 8. sc.exe failure 恢复策略：非零退出 SCM 5s/15s/30s 重启
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/15000/restart/30000 | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "sc.exe failure 失败（exit=$LASTEXITCODE）"
}
& sc.exe failureflag $ServiceName 1 | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "sc.exe failureflag 失败（exit=$LASTEXITCODE）"
}

# 9. 启动 + 探活（RUNNING + GET /app.html 200，≤60s）
if (-not $SkipStart) {
    & sc.exe start $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "sc.exe start 失败（exit=$LASTEXITCODE）；请查看 $DataRoot\logs\crash 与 Application 事件日志"
    }
    if (-not (Wait-ServiceState -Name $ServiceName -Expected 'Running' -TimeoutSeconds 60)) {
        throw "服务 $ServiceName 未在 60s 内进入 RUNNING"
    }
    if (-not (Wait-HttpAlive -PortToCheck $Port -TimeoutSeconds 60)) {
        throw "服务 RUNNING 但 http://127.0.0.1:$Port/app.html 未返回 200（检查 Kds:ServeStaticFiles 与 prototype 目录）"
    }
    Write-Host "KdsMaster 已启动并探活成功：http://127.0.0.1:$Port/app.html"
}
else {
    Write-Host '已跳过启动（-SkipStart）'
}

$accountLabel = if ($accountMode -eq 'virtual') { $virtualAccount } else { 'LocalSystem' }
Write-Host "完成：服务=$ServiceName 账户=$accountMode（$accountLabel） 数据根=$DataRoot 监听=$Port"
