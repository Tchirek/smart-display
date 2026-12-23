#Requires -Version 5.1
param([switch]$NoStart)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root 'dist'
$target = Join-Path $env:LOCALAPPDATA 'SmartDisplay'
$exeTarget = Join-Path $target 'SmartDisplay.exe'
$exeDist = Join-Path $dist 'SmartDisplay.exe'

if (-not (Test-Path $exeDist)) { throw "dist\SmartDisplay.exe not found. Run build.ps1 first." }

# Stop a running instance (either the installed one or one started from the repo).
if (Test-Path $exeTarget) { try { & $exeTarget --quit | Out-Null } catch { } }
if (Test-Path $exeDist) { try { & $exeDist --quit | Out-Null } catch { } }
Start-Sleep -Milliseconds 1200
$mutex = $null
try { $mutex = [System.Threading.Mutex]::OpenExisting('Local\SmartDisplay.SingleInstance.7f3c0d2e') } catch { }
if ($mutex) {
    $mutex.Dispose()
    throw "SmartDisplay is still running. Run 'SmartDisplay.exe --quit' (or quit it from the tray) and retry."
}

New-Item -ItemType Directory -Force -Path $target | Out-Null
Copy-Item -Path (Join-Path $dist '*') -Destination $target -Force

# Keep an existing user config untouched; the app writes the commented default on first run.
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
New-Item -Path $runKey -Force | Out-Null
Set-ItemProperty -Path $runKey -Name 'SmartDisplay' -Value ('"' + $exeTarget + '" --tray')

$cfg = Join-Path $target 'config.json'
Write-Host "Installed to $target"
Write-Host "Autostart (HKCU Run) set: SmartDisplay -> $exeTarget --tray"
Write-Host "Config: $cfg (created with comments on first run)"

if (-not $NoStart) {
    Start-Process -FilePath $exeTarget -ArgumentList '--tray'
    Start-Sleep -Seconds 2
    Write-Host "Started. Check with: `"$exeTarget`" --status"
}
