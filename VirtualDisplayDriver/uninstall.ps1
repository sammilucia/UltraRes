#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Completely remove the UltraRes Virtual Display Driver.
.DESCRIPTION
    Removes the device node via devcon, deletes the driver package via pnputil,
    and cleans up the staging directory.
#>

$ErrorActionPreference = "Stop"

Write-Host "=== UltraRes Virtual Display Driver Uninstaller ===" -ForegroundColor Cyan
Write-Host ""

$devcon = "${env:ProgramFiles(x86)}\Windows Kits\10\Tools\10.0.26100.0\x64\devcon.exe"

# Step 1: Remove device node
Write-Host "[1/3] Removing device node..." -ForegroundColor Yellow
if (Test-Path $devcon) {
    & $devcon remove "Root\UltraResVDD" 2>&1 | ForEach-Object { Write-Host "  $_" }
    if ($LASTEXITCODE -eq 0) {
        Write-Host "  Device node removed." -ForegroundColor Green
    } else {
        Write-Host "  No device node found or removal failed (may already be removed)." -ForegroundColor Yellow
    }
} else {
    Write-Host "  devcon.exe not found — skipping device removal." -ForegroundColor Yellow
    Write-Host "  If the device still shows in Device Manager, remove it manually." -ForegroundColor Yellow
}
Write-Host ""

# Step 2: Remove driver package from the driver store
Write-Host "[2/3] Removing driver package from driver store..." -ForegroundColor Yellow
$removed = $false
$driverList = pnputil /enum-drivers 2>&1
$currentOem = $null
foreach ($line in $driverList) {
    if ($line -match "^Published Name\s*:\s*(oem\d+\.inf)") {
        $currentOem = $Matches[1]
    }
    if ($line -match "UltraResVDD" -or $line -match "UltraRes Virtual Display") {
        if ($currentOem) {
            Write-Host "  Found driver package: $currentOem" -ForegroundColor White
            pnputil /delete-driver $currentOem /uninstall /force 2>&1 | ForEach-Object { Write-Host "  $_" }
            $removed = $true
            $currentOem = $null
        }
    }
}
if (-not $removed) {
    Write-Host "  No UltraRes driver package found in driver store." -ForegroundColor Yellow
}
Write-Host ""

# Step 3: Clean up staging directory
Write-Host "[3/3] Cleaning up staging files..." -ForegroundColor Yellow
$stageDir = Join-Path $PSScriptRoot "stage"
if (Test-Path $stageDir) {
    Remove-Item $stageDir -Recurse -Force
    Write-Host "  Staging directory removed." -ForegroundColor Green
} else {
    Write-Host "  No staging directory found." -ForegroundColor Yellow
}

Write-Host ""
Write-Host "Driver uninstalled." -ForegroundColor Green
Write-Host "The device should no longer appear in Device Manager."
