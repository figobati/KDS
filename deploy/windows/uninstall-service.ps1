<#
.SYNOPSIS
  卸载 KDS Master Windows 服务（架构方案 §3.6）。

.DESCRIPTION
  停服（轮询 STOPPED ≤30s，超时视为失败，不 taskkill）→ sc.exe delete → 删除防火墙规则
  → 可选删除 EventLog source → 可选删除数据目录（默认保留数据）。
  需以管理员身份运行。
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'KdsMaster',
    [int]$Port = 5000,
    [string]$DataRoot = (Join-Path $env:ProgramData 'Kds'),
    [switch]$RemoveEventLogSource,
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'

function Assert-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw '请以管理员身份运行 uninstall-service.ps1'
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

Assert-Administrator

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -ne $service) {
    if ($service.Status -ne 'Stopped') {
        & sc.exe stop $ServiceName | Out-Null
        if (-not (Wait-ServiceState -Name $ServiceName -Expected 'Stopped' -TimeoutSeconds 30)) {
            throw "服务 $ServiceName 未在 30s 内 STOPPED；已中止卸载（不 taskkill）。请查看 $DataRoot\logs 后重试。"
        }
    }

    & sc.exe delete $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "sc.exe delete 失败（exit=$LASTEXITCODE）"
    }
    Write-Host "已删除服务：$ServiceName"
}
else {
    Write-Host "服务不存在：$ServiceName"
}

$ruleName = "KDS Master (TCP $Port)"
$rule = Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue
if ($null -ne $rule) {
    Remove-NetFirewallRule -DisplayName $ruleName
    Write-Host "已删除防火墙规则：$ruleName"
}

if ($RemoveEventLogSource) {
    if ([System.Diagnostics.EventLog]::SourceExists($ServiceName)) {
        Remove-EventLog -Source $ServiceName -ErrorAction SilentlyContinue
        Write-Host "已删除事件日志源：$ServiceName"
    }
}

if ($RemoveData) {
    if (Test-Path -LiteralPath $DataRoot) {
        Remove-Item -LiteralPath $DataRoot -Recurse -Force
        Write-Host "已删除数据目录：$DataRoot"
    }
}
else {
    Write-Host "数据目录保留：$DataRoot（如需删除请加 -RemoveData）"
}

Write-Host '卸载完成。'
