#Requires -Version 5.1
param([switch]$RemoveData)
$ErrorActionPreference = 'Stop'
$target = Join-Path $env:LOCALAPPDATA 'SmartDisplay'
$exeTarget = Join-Path $target 'SmartDisplay.exe'
if (Test-Path $exeTarget) { try { & $exeTarget --quit | Out-Null } catch { } }
Start-Sleep -Milliseconds 1000

$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
try { Remove-ItemProperty -Path $runKey -Name 'SmartDisplay' -ErrorAction SilentlyContinue } catch { }

if (Test-Path $target) {
    Get-ChildItem -Path $target -File | Where-Object { $_.Name -match '^SmartDisplay\.(exe|dll|deps\.json|runtimeconfig\.json|pdb)$' } |
        ForEach-Object { Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue }
    if ($RemoveData) {
        Remove-Item -Path (Join-Path $target 'config.json') -Force -ErrorAction SilentlyContinue
        Remove-Item -Path (Join-Path $target 'status.json') -Force -ErrorAction SilentlyContinue
        Remove-Item -Path (Join-Path $target 'last-window-snapshot.json') -Force -ErrorAction SilentlyContinue
        Remove-Item -Path (Join-Path $target 'logs') -Recurse -Force -ErrorAction SilentlyContinue
        if (-not (Get-ChildItem -Path $target -Force -ErrorAction SilentlyContinue)) {
            Remove-Item -Path $target -Force -ErrorAction SilentlyContinue
        }
    }
}
Write-Host "Uninstalled SmartDisplay (autostart entry removed)."
if (-not $RemoveData) { Write-Host "Config/logs were kept under $target" }
