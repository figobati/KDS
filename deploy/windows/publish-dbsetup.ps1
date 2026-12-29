<#
.SYNOPSIS
  发布 Kds.DbSetup.exe（数据库设置向导，架构方案 §11.1 / §11.8）。

.DESCRIPTION
  发布命令（设计 §11.8）：
    dotnet publish src/Kds.DbSetup -c Release -o deploy/windows/tools
  self-contained win-x64 单文件（PublishSingleFile + SelfContained + IncludeNativeLibrariesForSelfExtract），
  不依赖目标机装 .NET、不访问互联网；app.manifest 要求 requireAdministrator（UAC 提权）。
  实施包把 <OutputDir>\Kds.DbSetup.exe 放进 <InstallRoot>\tools\ 或 U 盘根目录即可。

.PARAMETER OutputDir
  输出目录，缺省 deploy\windows\tools（相对仓库根）。

.PARAMETER Configuration
  配置，缺省 Release。

.EXAMPLE
  pwsh deploy\windows\publish-dbsetup.ps1
#>
[CmdletBinding()]
param(
    [string]$OutputDir = (Join-Path $PSScriptRoot 'tools'),
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$project = Join-Path $repoRoot 'src\Kds.DbSetup\Kds.DbSetup.csproj'
if (-not (Test-Path -LiteralPath $project)) {
    throw "找不到工程：$project"
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
& dotnet publish $project -c $Configuration -o $OutputDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 失败（退出码 $LASTEXITCODE）"
}

$exe = Join-Path $OutputDir 'Kds.DbSetup.exe'
if (-not (Test-Path -LiteralPath $exe)) {
    throw "发布失败：缺少 $exe"
}

$size = [math]::Round((Get-Item -LiteralPath $exe).Length / 1MB, 1)
Write-Host "发布完成：$exe（self-contained 单文件，x64，$size MB）"
