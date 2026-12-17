#Requires -RunAsAdministrator
<#
.SYNOPSIS
    将 ServiceBootDaemon 注册为 Windows 系统服务并启动。

.PARAMETER ExePath
    发布后的可执行文件路径。默认使用脚本目录下的 ServiceBootDaemon.exe。
    请先执行发布命令，例如：
    dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\publish\win-x64

.EXAMPLE
    .\install-service.ps1 -ExePath "C:\Services\ServiceBootDaemon\ServiceBootDaemon.exe"
#>
param(
    [string]$ServiceName = "ServiceBootDaemon",
    [string]$DisplayName = "ServiceBootDaemon Worker Service",
    [string]$Description = "ServiceBootDaemon background worker service.",
    [string]$ExePath = (Join-Path $PSScriptRoot "ServiceBootDaemon.exe")
)

$ErrorActionPreference = "Stop"

$ExePath = (Resolve-Path $ExePath).Path

if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    Write-Host "服务 $ServiceName 已存在，先停止并删除旧服务..."
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    & sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 2
}

New-Service -Name $ServiceName `
    -BinaryPathName "`"$ExePath`"" `
    -DisplayName $DisplayName `
    -Description $Description `
    -StartupType Automatic

# 失败后自动重启（5 秒后第 1 次，30 秒后第 2 次，60 秒后重置计数）
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null

Start-Service -Name $ServiceName
Get-Service -Name $ServiceName

Write-Host "服务 $ServiceName 已安装并启动。"
Write-Host "日志可在“事件查看器 -> Windows 日志 -> 应用程序”中查看（来源：$ServiceName）。"
