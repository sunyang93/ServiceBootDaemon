#Requires -RunAsAdministrator
<#
.SYNOPSIS
    停止并卸载 ServiceBootDaemon Windows 服务。
#>
param(
    [string]$ServiceName = "ServiceBootDaemon"
)

$ErrorActionPreference = "Stop"

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $svc) {
    Write-Host "服务 $ServiceName 不存在。"
    exit 0
}

if ($svc.Status -ne "Stopped") {
    Stop-Service -Name $ServiceName -Force
    $svc.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
}

& sc.exe delete $ServiceName | Out-Null

Write-Host "服务 $ServiceName 已卸载。"
