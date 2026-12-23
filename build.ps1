#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $root 'src\SmartDisplay\SmartDisplay.csproj'
$dist = Join-Path $root 'dist'
& dotnet publish $proj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=false -p:DebugType=none -o $dist
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
Write-Host "Published to $dist"
Get-ChildItem $dist | Select-Object Name, Length, LastWriteTime
