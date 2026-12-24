param(
    [ValidateSet('', 'x64', 'arm64')]
    [string]$Architecture = '',
    [string]$InitialVersion = '0.1.99.1',
    [string]$UpgradeVersion = '0.1.99.2',
    [switch]$AutoUninstall,
    [switch]$SkipBuild,
    [switch]$CleanupCert,
    [switch]$UninstallOnly
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$manifestPath = Join-Path $repoRoot 'src\Vesper.App\Package.appxmanifest'
$certDir = Join-Path $repoRoot 'local-data\msix-dev-cert'
$pfxPath = Join-Path $certDir 'vesper-local-dev.pfx'
$cerPath = Join-Path $certDir 'vesper-local-dev.cer'
$pwdPath = Join-Path $certDir 'vesper-local-dev.pwd'
$testOutRoot = Join-Path $repoRoot 'dist\local-msix-test'

if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw "Missing Package.appxmanifest at '$manifestPath'."
}

[xml]$manifestXml = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8
$identityName = $manifestXml.Package.Identity.Name
$publisher = $manifestXml.Package.Identity.Publisher
$displayName = $manifestXml.Package.Properties.DisplayName

if ([string]::IsNullOrWhiteSpace($Architecture)) {
    $osArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    $Architecture = if ($osArch -eq 'arm64') { 'arm64' } else { 'x64' }
}

function Test-IsElevated {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Invoke-ElevatedPowerShell([string]$Command) {
    if (Test-IsElevated) {
        Invoke-Expression $Command
        return
    }
    $encoded = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($Command))
    $proc = Start-Process -FilePath 'powershell.exe' -Verb RunAs -Wait -PassThru -ArgumentList @(
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-EncodedCommand', $encoded
    )
    if ($proc.ExitCode -ne 0) {
        throw "Elevated certificate operation failed with exit code $($proc.ExitCode)."
    }
}

function Remove-ExistingVesperPackage {
    $existing = @(Get-AppxPackage -Name $identityName -ErrorAction SilentlyContinue)
    foreach ($pkg in $existing) {
        Write-Host "Removing installed package $($pkg.PackageFullName)..."
        Remove-AppxPackage -Package $pkg.PackageFullName
    }
    $remaining = @(Get-AppxPackage -Name $identityName -ErrorAction SilentlyContinue)
    if ($remaining.Count -gt 0) {
        throw "Failed to uninstall existing package '$identityName'."
    }
}

if ($CleanupCert) {
    Write-Host "Cleaning up local Vesper MSIX dev certificate..."
    $thumbprint = $null
    if (Test-Path -LiteralPath $cerPath -PathType Leaf) {
        $certObj = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($cerPath)
        $thumbprint = $certObj.Thumbprint
        $certObj.Dispose()
    }

    if ($thumbprint) {
        $inTrusted = Get-ChildItem Cert:\LocalMachine\TrustedPeople -ErrorAction SilentlyContinue | Where-Object { $_.Thumbprint -eq $thumbprint }
        if ($inTrusted) {
            Write-Host "Requesting UAC elevation to remove dev cert $thumbprint from LocalMachine\TrustedPeople..."
            Invoke-ElevatedPowerShell "Get-ChildItem Cert:\LocalMachine\TrustedPeople | Where-Object { `$_.Thumbprint -eq '$thumbprint' } | Remove-Item -Force"
        }
        $inMy = Get-ChildItem Cert:\CurrentUser\My -ErrorAction SilentlyContinue | Where-Object { $_.Thumbprint -eq $thumbprint }
        if ($inMy) {
            $inMy | Remove-Item -Force
        }
    }

    if (Test-Path -LiteralPath $certDir) {
        Remove-Item -LiteralPath $certDir -Recurse -Force
    }
    Write-Host 'Local MSIX dev certificate cleanup complete.'
    exit 0
}

if ($UninstallOnly) {
    Remove-ExistingVesperPackage
    Write-Host "Clean uninstall verified for '$identityName'."
    exit 0
}

# 1. Ensure local self-signed dev certificate matching Package.appxmanifest Identity/@Publisher
New-Item -ItemType Directory -Path $certDir -Force | Out-Null
$certPassword = $null
$certThumbprint = $null
$needCreateCert = $true

if ((Test-Path -LiteralPath $pfxPath -PathType Leaf) -and (Test-Path -LiteralPath $cerPath -PathType Leaf) -and (Test-Path -LiteralPath $pwdPath -PathType Leaf)) {
    try {
        $existingCert = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($cerPath)
        if ($existingCert.Subject -eq $publisher -and $existingCert.NotAfter -gt (Get-Date).AddDays(7)) {
            $certThumbprint = $existingCert.Thumbprint
            $certPassword = (Get-Content -LiteralPath $pwdPath -Raw -Encoding UTF8).Trim()
            $needCreateCert = $false
        }
        $existingCert.Dispose()
    }
    catch {
        $needCreateCert = $true
    }
}

if ($needCreateCert) {
    Write-Host "Generating local self-signed MSIX dev certificate for Subject '$publisher' in '$certDir'..."
    $certPassword = [Guid]::NewGuid().ToString('N')
    $securePwd = ConvertTo-SecureString -String $certPassword -Force -AsPlainText

    $newCert = New-SelfSignedCertificate `
        -Type Custom `
        -Subject $publisher `
        -KeyUsage DigitalSignature `
        -FriendlyName 'Vesper Local MSIX Dev Test Cert (Do Not Commit)' `
        -CertStoreLocation 'Cert:\CurrentUser\My' `
        -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}') `
        -NotAfter (Get-Date).AddYears(1)

    $certThumbprint = $newCert.Thumbprint
    Export-PfxCertificate -Cert $newCert -FilePath $pfxPath -Password $securePwd | Out-Null
    Export-Certificate -Cert $newCert -FilePath $cerPath | Out-Null
    [System.IO.File]::WriteAllText($pwdPath, $certPassword, [System.Text.UTF8Encoding]::new($false))
    Remove-Item -LiteralPath "Cert:\CurrentUser\My\$certThumbprint" -Force
}

$trusted = Get-ChildItem Cert:\LocalMachine\TrustedPeople -ErrorAction SilentlyContinue | Where-Object { $_.Thumbprint -eq $certThumbprint }
if (-not $trusted) {
    Write-Host "Local dev certificate ($certThumbprint) is not yet trusted in LocalMachine\TrustedPeople."
    Write-Host "Requesting one-time UAC elevation to trust '$cerPath' (run with -CleanupCert anytime to remove)..."
    $escapedCer = $cerPath.Replace("'", "''")
    Invoke-ElevatedPowerShell "Import-Certificate -FilePath '$escapedCer' -CertStoreLocation 'Cert:\LocalMachine\TrustedPeople' | Out-Null"
    $trusted = Get-ChildItem Cert:\LocalMachine\TrustedPeople -ErrorAction SilentlyContinue | Where-Object { $_.Thumbprint -eq $certThumbprint }
    if (-not $trusted) {
        throw 'Certificate trust verification failed after elevation.'
    }
}

# 2. Build & sign v1 (InitialVersion) and v2 (UpgradeVersion) MSIX bundles
$v1Dir = Join-Path $testOutRoot 'v1'
$v2Dir = Join-Path $testOutRoot 'v2'
$v1Bundle = Join-Path $v1Dir "Vesper-v0.2.0-rc.1-$Architecture.msixbundle"
$v2Bundle = Join-Path $v2Dir "Vesper-v0.2.0-rc.2-$Architecture.msixbundle"

if (-not $SkipBuild) {
    Write-Host ''
    Write-Host "=== Building signed local test package v1 ($InitialVersion, $Architecture) ==="
    & (Join-Path $PSScriptRoot 'package-msix.ps1') `
        -Version '0.2.0-rc.1' `
        -MsixVersion $InitialVersion `
        -Architectures $Architecture `
        -OutputDir $v1Dir `
        -NoStoreUpload `
        -SkipChecks `
        -CertificatePath $pfxPath `
        -CertificatePassword $certPassword
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) {
        throw "Failed to package v1 ($InitialVersion)."
    }

    Write-Host ''
    Write-Host "=== Building signed local test package v2 ($UpgradeVersion, $Architecture) ==="
    & (Join-Path $PSScriptRoot 'package-msix.ps1') `
        -Version '0.2.0-rc.2' `
        -MsixVersion $UpgradeVersion `
        -Architectures $Architecture `
        -OutputDir $v2Dir `
        -NoStoreUpload `
        -SkipChecks `
        -SkipEnsureNative `
        -CertificatePath $pfxPath `
        -CertificatePassword $certPassword
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) {
        throw "Failed to package v2 ($UpgradeVersion)."
    }
}

if (-not (Test-Path -LiteralPath $v1Bundle -PathType Leaf)) { throw "Missing v1 bundle: $v1Bundle" }
if (-not (Test-Path -LiteralPath $v2Bundle -PathType Leaf)) { throw "Missing v2 bundle: $v2Bundle" }

# Record portable LocalAppData sentinel before install/uninstall to prove uninstall never touches portable data
$portableDataDir = Join-Path $env:LOCALAPPDATA 'Vesper'
$portableExistedBefore = Test-Path -LiteralPath $portableDataDir
$portableFilesBefore = if ($portableExistedBefore) {
    @(Get-ChildItem -LiteralPath $portableDataDir -File -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name | Sort-Object)
} else { @() }

# 3. Clean slate -> Fresh Install (v1)
Write-Host ''
Write-Host "=== Step 1/3: Clean install $displayName ($InitialVersion) ==="
Remove-ExistingVesperPackage
Add-AppxPackage -Path $v1Bundle

$installedV1 = Get-AppxPackage -Name $identityName
if (-not $installedV1 -or $installedV1.Version -ne $InitialVersion) {
    throw "Expected installed version '$InitialVersion', got '$($installedV1.Version)'."
}
Write-Host "  Installed OK: $($installedV1.PackageFullName)"
Write-Host "  PFN         : $($installedV1.PackageFamilyName)"
Write-Host "  Location    : $($installedV1.InstallLocation)"

# 4. In-place Overwrite Upgrade (v1 -> v2)
Write-Host ''
Write-Host "=== Step 2/3: In-place upgrade $InitialVersion -> $UpgradeVersion ==="
Add-AppxPackage -Path $v2Bundle

$installedV2 = @(Get-AppxPackage -Name $identityName)
if ($installedV2.Count -ne 1 -or $installedV2[0].Version -ne $UpgradeVersion) {
    throw "Expected single upgraded package version '$UpgradeVersion', found $($installedV2.Count) entries (version '$($installedV2[0].Version)')."
}
$pkgV2 = $installedV2[0]
Write-Host "  Upgraded OK : $($pkgV2.PackageFullName)"
Write-Host "  PFN         : $($pkgV2.PackageFamilyName)"
Write-Host "  Location    : $($pkgV2.InstallLocation)"

if (-not $AutoUninstall) {
    Write-Host ''
    Write-Host ">>> '$displayName' ($UpgradeVersion) is now installed!"
    Write-Host ">>> Open Start Menu to inspect the tile/taskbar icon and launch '$displayName' (check Settings -> About shows '商店版')."
    Read-Host '>>> Press Enter after manual verification to execute clean uninstall'
}

# 5. Clean Uninstall & Data Isolation Check
Write-Host ''
Write-Host "=== Step 3/3: Clean uninstall & portable data safety check ==="
Remove-ExistingVesperPackage

if ($portableExistedBefore) {
    if (-not (Test-Path -LiteralPath $portableDataDir)) {
        throw "Portable data directory '$portableDataDir' disappeared after MSIX uninstall!"
    }
    $portableFilesAfter = @(Get-ChildItem -LiteralPath $portableDataDir -File -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name | Sort-Object)
    if (($portableFilesBefore -join '|') -ne ($portableFilesAfter -join '|')) {
        throw "Portable data root files changed unexpectedly after MSIX uninstall!"
    }
    Write-Host "  Portable data intact: $portableDataDir ($($portableFilesAfter.Count) top-level file(s) preserved)"
}

Write-Host ''
Write-Host "ALL LOCAL MSIX LIFECYCLE CHECKS PASSED: Install ($InitialVersion) -> Upgrade ($UpgradeVersion) -> Clean Uninstall."
Write-Host "Tip: Run 'pwsh -File scripts/test-msix-local.ps1 -CleanupCert' whenever you want to remove the local dev test certificate."
