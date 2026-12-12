#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Build catalog, self-sign, and install the UltraRes Virtual Display Driver.
.DESCRIPTION
    Creates a test certificate (if needed), generates a .cat from the INF,
    signs it, and installs via pnputil.
#>

$ErrorActionPreference = "Stop"
$releaseDir = Join-Path $PSScriptRoot "x64\Release"
$inf = Join-Path $releaseDir "UltraResVDD.inf"
$cat = Join-Path $releaseDir "UltraResVDD.cat"
$certName = "UltraPlus"
$versionFile = Join-Path $PSScriptRoot "version.txt"

# Read and display version
$version = "1.0.0"
if (Test-Path $versionFile) { $version = (Get-Content $versionFile -Raw).Trim() }

$wdkBin = "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.0.26100.0"
$inf2cat = Join-Path $wdkBin "x86\inf2cat.exe"
$signtool = Join-Path $wdkBin "x64\signtool.exe"

if (-not (Test-Path $inf)) {
    Write-Error "INF not found at $inf. Build the driver first."
    exit 1
}

Write-Host "=== UltraRes Virtual Display Driver Installer v$version ===" -ForegroundColor Cyan
Write-Host ""

# Step 1: Create self-signed test certificate if not already in store
$cert = Get-ChildItem Cert:\LocalMachine\Root | Where-Object { $_.FriendlyName -eq $certName } | Select-Object -First 1
if (-not $cert) {
    Write-Host "[1/5] Creating self-signed test certificate..." -ForegroundColor Yellow
    $cert = New-SelfSignedCertificate `
        -Type Custom `
        -Subject "CN=$certName" `
        -KeyUsage DigitalSignature `
        -FriendlyName $certName `
        -CertStoreLocation "Cert:\LocalMachine\My" `
        -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3","2.5.29.19={text}") `
        -NotAfter (Get-Date).AddYears(10)

    $certBytes = $cert.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Cert)
    $rootStore = New-Object System.Security.Cryptography.X509Certificates.X509Store("Root", "LocalMachine")
    $rootStore.Open("ReadWrite")
    $rootStore.Add($cert)
    $rootStore.Close()
    Write-Host "  Certificate '$certName' created and added to Trusted Root." -ForegroundColor Green
} else {
    Write-Host "[1/5] Test certificate '$certName' already exists." -ForegroundColor Green
    $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.FriendlyName -eq $certName } | Select-Object -First 1
    if (-not $cert) {
        Write-Error "Certificate found in Root but not in My store. Delete it from Root and re-run."
        exit 1
    }
}

$thumbprint = $cert.Thumbprint
Write-Host "  Thumbprint: $thumbprint"
Write-Host ""

# Step 2: Generate catalog file — stage clean directory with just INF + DLL
Write-Host "[2/4] Generating catalog file..." -ForegroundColor Yellow
$stageDir = Join-Path $PSScriptRoot "stage"
if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
New-Item -ItemType Directory -Path $stageDir | Out-Null
Copy-Item (Join-Path $releaseDir "UltraResVDD.inf") $stageDir
Copy-Item (Join-Path $releaseDir "UltraResVDD.dll") $stageDir

# Stamp our version into the staged INF (override MSBuild's auto-timestamp version)
$stagedInf = Join-Path $stageDir "UltraResVDD.inf"
$dateStr = (Get-Date).ToString('MM\/dd\/yyyy')
$verStr = "$($version).0"
$driverVerLine = "DriverVer = $dateStr,$verStr"
(Get-Content $stagedInf -Raw) -replace 'DriverVer\s*=\s*[^\r\n]+', $driverVerLine | Set-Content $stagedInf -NoNewline

& $inf2cat /driver:"$stageDir" /os:10_x64 /uselocaltime 2>&1 | ForEach-Object { Write-Host "  $_" }
if ($LASTEXITCODE -ne 0) {
    Write-Error "inf2cat failed."
    exit 1
}

# Copy catalog back and update paths for signing/install
$cat = Join-Path $stageDir "UltraResVDD.cat"
$inf = Join-Path $stageDir "UltraResVDD.inf"
Write-Host "  Catalog generated." -ForegroundColor Green
Write-Host ""

# Step 3: Sign the catalog and DLL
Write-Host "[3/4] Signing driver files with test certificate..." -ForegroundColor Yellow
$filesToSign = @($cat, (Join-Path $stageDir "UltraResVDD.dll"))
foreach ($file in $filesToSign) {
    $fileName = Split-Path $file -Leaf
    & $signtool sign /fd SHA256 /sha1 $thumbprint /sm /t "http://timestamp.digicert.com" "$file" 2>&1 | ForEach-Object { Write-Host "  $_" }
    if ($LASTEXITCODE -ne 0) {
        Write-Host "  Timestamp failed for $fileName, signing without timestamp..." -ForegroundColor Yellow
        & $signtool sign /fd SHA256 /sha1 $thumbprint /sm "$file" 2>&1 | ForEach-Object { Write-Host "  $_" }
        if ($LASTEXITCODE -ne 0) {
            Write-Error "Signing $fileName failed."
            exit 1
        }
    }
}
Write-Host "  All files signed." -ForegroundColor Green
Write-Host ""

# Step 4: Install driver package
Write-Host "[4/5] Installing driver package..." -ForegroundColor Yellow
pnputil /add-driver "$inf" /install 2>&1 | ForEach-Object { Write-Host "  $_" }
if ($LASTEXITCODE -ne 0) {
    Write-Error "pnputil install failed. Is test signing enabled? Run: bcdedit /set testsigning on"
    exit 1
}
Write-Host "  Driver package staged." -ForegroundColor Green

# Write version to registry for runtime checking
$regKey = "HKLM:\SOFTWARE\UltraRes\VirtualDisplay"
if (-not (Test-Path $regKey)) { New-Item -Path $regKey -Force | Out-Null }
Set-ItemProperty $regKey -Name "DriverVersion" -Value $version

# Set permissive ACL so non-admin UltraRes can write monitor requests
$acl = Get-Acl $regKey
$rule = New-Object System.Security.AccessControl.RegistryAccessRule(
    "BUILTIN\Users", "FullControl", "ContainerInherit,ObjectInherit", "None", "Allow")
$acl.AddAccessRule($rule)
Set-Acl $regKey $acl

Write-Host "  Registry version: $version (permissions set for all users)" -ForegroundColor Green
Write-Host ""

# Step 5: Create device node via devcon (makes it appear in Device Manager)
Write-Host "[5/5] Creating device node..." -ForegroundColor Yellow
$devcon = "${env:ProgramFiles(x86)}\Windows Kits\10\Tools\10.0.26100.0\x64\devcon.exe"
if (-not (Test-Path $devcon)) {
    Write-Host "  devcon.exe not found at expected WDK path." -ForegroundColor Red
    Write-Host "  Please run manually:" -ForegroundColor Yellow
    Write-Host "    devcon install `"$inf`" Root\UltraResVDD" -ForegroundColor White
    Write-Host ""
    Write-Host "Driver package installed but device node not created." -ForegroundColor Yellow
    exit 0
}

# Check if device already exists
$existing = & $devcon find "Root\UltraResVDD" 2>&1
if ($existing -match "Root\\UltraResVDD") {
    Write-Host "  Device node already exists, updating driver..." -ForegroundColor Yellow
    & $devcon update "$inf" "Root\UltraResVDD" 2>&1 | ForEach-Object { Write-Host "  $_" }
} else {
    & $devcon install "$inf" "Root\UltraResVDD" 2>&1 | ForEach-Object { Write-Host "  $_" }
}

if ($LASTEXITCODE -ne 0) {
    Write-Host "  devcon failed (exit code $LASTEXITCODE). Device may need manual creation." -ForegroundColor Yellow
} else {
    Write-Host "  Device node created." -ForegroundColor Green
}

Write-Host ""
Write-Host "Driver v$version installed successfully." -ForegroundColor Green
Write-Host "Check Device Manager > Display adapters for 'UltraRes Virtual Display'."

# Increment patch version for next build
$parts = $version.Split('.')
$parts[2] = [string]([int]$parts[2] + 1)
$newVersion = $parts -join '.'
Set-Content $versionFile $newVersion
Write-Host "Next build version: $newVersion" -ForegroundColor DarkGray
