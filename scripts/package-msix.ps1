param(
    [string]$Version = '',
    [string]$MsixVersion = '',
    [string]$OutputDir = '',
    [string[]]$Architectures = @('x64', 'arm64'),
    [switch]$RebuildFoliaStage,
    [switch]$SkipChecks,
    [switch]$SkipEnsureNative,
    [switch]$NoStoreUpload,
    [string]$CertificatePath = '',
    [string]$CertificatePassword = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$appProj = Join-Path $repoRoot 'src\Vesper.App\Vesper.App.csproj'
$manifestSourcePath = Join-Path $repoRoot 'src\Vesper.App\Package.appxmanifest'
$checksProj = Join-Path $repoRoot 'tests\Vesper.Core.Checks\Vesper.Core.Checks.csproj'

function Resolve-MsixVersion([string]$SemVer) {
    if ($SemVer -notmatch '^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)(?:-(?<suffix>[0-9A-Za-z.-]+))?$') {
        throw "Invalid semantic version '$SemVer'. Expected format like '0.2.0' or '0.2.0-rc.1'."
    }
    $major = [int]$Matches['major']
    $minor = [int]$Matches['minor']
    $patch = [int]$Matches['patch']
    $suffix = if ($Matches['suffix']) { $Matches['suffix'] } else { '' }

    if ([string]::IsNullOrWhiteSpace($suffix)) {
        return "$major.$minor.$patch.0"
    }

    if ($patch -gt 0) {
        $pMajor = $major
        $pMinor = $minor
        $pPatch = $patch - 1
    }
    elseif ($minor -gt 0) {
        $pMajor = $major
        $pMinor = $minor - 1
        $pPatch = 99
    }
    elseif ($major -gt 0) {
        $pMajor = $major - 1
        $pMinor = 99
        $pPatch = 99
    }
    else {
        throw "Cannot map prerelease '$SemVer' to a strictly smaller predecessor 4-part MSIX version. Pass -MsixVersion explicitly."
    }

    $rev = 1
    if ($suffix -match '(?:^|\.)(?<num>\d+)$') {
        $rev = [int]$Matches['num']
        if ($rev -lt 1 -or $rev -gt 65535) {
            throw "Prerelease revision '$rev' in '$SemVer' must be in range 1..65535."
        }
    }
    return "$pMajor.$pMinor.$pPatch.$rev"
}

function Find-SdkTool([string]$ToolName) {
    $candidates = [System.Collections.Generic.List[string]]::new()

    $nugetRoots = [System.Collections.Generic.List[string]]::new()
    if (-not [string]::IsNullOrWhiteSpace($env:NUGET_PACKAGES)) {
        $nugetRoots.Add($env:NUGET_PACKAGES)
    }
    $defaultNuget = Join-Path $env:USERPROFILE '.nuget\packages'
    if (-not $nugetRoots.Contains($defaultNuget)) {
        $nugetRoots.Add($defaultNuget)
    }

    foreach ($root in $nugetRoots) {
        $btDir = Join-Path $root 'microsoft.windows.sdk.buildtools'
        if (Test-Path -LiteralPath $btDir) {
            Get-ChildItem -LiteralPath $btDir -Recurse -Filter $ToolName -File -ErrorAction SilentlyContinue |
                Where-Object { $_.FullName -match '\\x64\\' } |
                Sort-Object FullName -Descending |
                ForEach-Object { $candidates.Add($_.FullName) }
        }
    }

    $kitsRoot = 'C:\Program Files (x86)\Windows Kits\10\bin'
    if (Test-Path -LiteralPath $kitsRoot) {
        Get-ChildItem -LiteralPath $kitsRoot -Recurse -Filter $ToolName -File -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\' } |
            Sort-Object FullName -Descending |
            ForEach-Object { $candidates.Add($_.FullName) }
    }

    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath $c -PathType Leaf) {
            return $c
        }
    }

    $fromPath = Get-Command $ToolName -ErrorAction SilentlyContinue
    if ($fromPath) {
        return $fromPath.Source
    }

    throw "Unable to locate $ToolName. Restore NuGet packages (Microsoft.Windows.SDK.BuildTools) or install Windows 10/11 SDK."
}

function Find-MsPdbCmf {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere -PathType Leaf) {
        $vsPaths = @(& $vswhere -all -products * -property installationPath 2>$null)
        foreach ($vs in $vsPaths) {
            if ([string]::IsNullOrWhiteSpace($vs)) { continue }
            $vcRoot = Join-Path $vs 'VC\Tools\MSVC'
            if (Test-Path -LiteralPath $vcRoot) {
                $hit = Get-ChildItem -LiteralPath $vcRoot -Recurse -Filter 'mspdbcmf.exe' -File -ErrorAction SilentlyContinue |
                    Where-Object { $_.FullName -match '\\bin\\Hostx64\\x64\\mspdbcmf\.exe$' } |
                    Sort-Object FullName -Descending |
                    Select-Object -First 1
                if ($hit) { return $hit.FullName }
            }
            $appxRoot = Join-Path $vs 'MSBuild\Microsoft\VisualStudio'
            if (Test-Path -LiteralPath $appxRoot) {
                $hit = Get-ChildItem -LiteralPath $appxRoot -Recurse -Filter 'mspdbcmf.exe' -File -ErrorAction SilentlyContinue |
                    Where-Object { $_.FullName -match '\\x64\\mspdbcmf\.exe$' } |
                    Sort-Object FullName -Descending |
                    Select-Object -First 1
                if ($hit) { return $hit.FullName }
            }
        }
    }
    return $null
}

function Get-PeMachineFromStream([System.IO.Stream]$Stream, [string]$DisplayName) {
    $ms = [System.IO.MemoryStream]::new()
    try {
        $Stream.CopyTo($ms)
        $ms.Position = 0
        $reader = [System.IO.BinaryReader]::new($ms)
        if ($ms.Length -lt 0x40 -or $reader.ReadUInt16() -ne 0x5A4D) {
            throw "Entry is not a valid PE image (missing MZ header): $DisplayName"
        }
        $ms.Seek(0x3C, [System.IO.SeekOrigin]::Begin) | Out-Null
        $peOffset = $reader.ReadInt32()
        if ($peOffset -lt 0 -or ($peOffset + 6) -gt $ms.Length) {
            throw "Entry has invalid PE header offset: $DisplayName"
        }
        $ms.Seek($peOffset, [System.IO.SeekOrigin]::Begin) | Out-Null
        if ($reader.ReadUInt32() -ne 0x00004550) {
            throw "Entry is not a valid PE image (missing PE signature): $DisplayName"
        }
        return $reader.ReadUInt16()
    }
    finally {
        $ms.Dispose()
    }
}

$archMap = @{
    'x64'   = [pscustomobject]@{ Key = 'x64';   Rid = 'win-x64';   MsBuildPlatform = 'x64';   AppxArch = 'x64';   ExpectedPeMachine = [uint16]0x8664 }
    'arm64' = [pscustomobject]@{ Key = 'arm64'; Rid = 'win-arm64'; MsBuildPlatform = 'ARM64'; AppxArch = 'arm64'; ExpectedPeMachine = [uint16]0xAA64 }
}

$targets = [System.Collections.Generic.List[pscustomobject]]::new()
$seenArch = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($rawArch in $Architectures) {
    foreach ($part in ($rawArch -split ',')) {
        $arch = $part.Trim().ToLowerInvariant()
        if ([string]::IsNullOrWhiteSpace($arch)) { continue }
        if (-not $archMap.ContainsKey($arch)) {
            throw "Unsupported architecture '$arch'. Supported values: x64, arm64."
        }
        if ($seenArch.Add($arch)) {
            $targets.Add($archMap[$arch])
        }
    }
}
if ($targets.Count -eq 0) {
    throw 'At least one architecture (x64 or arm64) must be specified.'
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot 'dist\msix'
}
elseif (-not [System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir = Join-Path $repoRoot $OutputDir
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$projXml = Get-Content -LiteralPath $appProj -Raw -Encoding UTF8
    $props = $projXml.Project.PropertyGroup | Select-Object -First 1
    $versionPrefix = ($props.VersionPrefix | Out-String).Trim()
    $versionSuffix = ($props.VersionSuffix | Out-String).Trim()
    if ([string]::IsNullOrWhiteSpace($versionPrefix)) {
        throw "Missing <VersionPrefix> in $appProj."
    }
    $Version = if ([string]::IsNullOrWhiteSpace($versionSuffix)) {
        $versionPrefix
    }
    else {
        "$versionPrefix-$versionSuffix"
    }
}
else {
    $Version = $Version.Trim().TrimStart('v', 'V')
    if ($Version -notmatch '^(?<prefix>\d+\.\d+\.\d+)(?:-(?<suffix>[0-9A-Za-z.-]+))?$') {
        throw "Invalid version '$Version'. Expected semantic version like '0.2.0' or '0.2.0-rc.1'."
    }
    $versionPrefix = $Matches['prefix']
    $versionSuffix = if ($Matches['suffix']) { $Matches['suffix'] } else { '' }
}

if ([string]::IsNullOrWhiteSpace($MsixVersion)) {
    $MsixVersion = Resolve-MsixVersion $Version
}
elseif ($MsixVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "Invalid -MsixVersion '$MsixVersion'. Expected 4-part numeric version like '0.2.0.0'."
}

if (-not (Test-Path -LiteralPath $manifestSourcePath -PathType Leaf)) {
    throw "Missing Package.appxmanifest at '$manifestSourcePath'."
}

[xml]$sourceManifestXml = Get-Content -LiteralPath $manifestSourcePath -Raw -Encoding UTF8
$expectedIdentityName = $sourceManifestXml.Package.Identity.Name
$expectedPublisher = $sourceManifestXml.Package.Identity.Publisher
$expectedDisplayName = $sourceManifestXml.Package.Properties.DisplayName
$expectedPublisherDisplayName = $sourceManifestXml.Package.Properties.PublisherDisplayName

if ($RebuildFoliaStage) {
    $global:LASTEXITCODE = 0
    & (Join-Path $PSScriptRoot 'build-folia-stage.ps1')
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) {
        throw "build-folia-stage.ps1 failed with exit code $LASTEXITCODE."
    }
}

$foliaEntry = Join-Path $repoRoot 'src\Vesper.App\Assets\FoliaStage\vesper-stage.html'
if (-not (Test-Path -LiteralPath $foliaEntry -PathType Leaf)) {
    throw "Missing FoliaStage bundle at '$foliaEntry'. Run scripts/build-folia-stage.ps1 first."
}

$msixAssetProbe = Join-Path $repoRoot 'src\Vesper.App\Assets\Msix\StoreLogo.scale-100.png'
if (-not (Test-Path -LiteralPath $msixAssetProbe -PathType Leaf)) {
    throw "Missing MSIX visual assets at '$msixAssetProbe'. Run scripts/generate-msix-assets.ps1 first."
}

$archKeys = @($targets | ForEach-Object { $_.Key })
if (-not $SkipEnsureNative) {
    Write-Host "Ensuring FFmpeg LGPL binaries ($($archKeys -join ', '))..."
    $global:LASTEXITCODE = 0
    & (Join-Path $PSScriptRoot 'fetch-ffmpeg.ps1') -Architectures $archKeys
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) {
        throw "fetch-ffmpeg.ps1 failed with exit code $LASTEXITCODE."
    }

    Write-Host "Ensuring native Signalsmith Stretch pitch-shift DLLs ($($archKeys -join ', '))..."
    $global:LASTEXITCODE = 0
    & (Join-Path $PSScriptRoot 'build-pitch-native.ps1') -Architectures $archKeys
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) {
        throw "build-pitch-native.ps1 failed with exit code $LASTEXITCODE."
    }
}

if (-not $SkipChecks) {
    Write-Host 'Running Vesper.Core.Checks (Release)...'
    dotnet build $checksProj -c Release -warnaserror /nr:false
    if ($LASTEXITCODE -ne 0) {
        throw "Vesper.Core.Checks build failed with exit code $LASTEXITCODE."
    }
    dotnet (Join-Path $repoRoot 'tests\Vesper.Core.Checks\bin\Release\net10.0\Vesper.Core.Checks.dll')
    if ($LASTEXITCODE -ne 0) {
        throw "Vesper.Core.Checks failed with exit code $LASTEXITCODE."
    }
    dotnet (Join-Path $repoRoot 'tests\Vesper.Core.Checks\bin\Release\net10.0\Vesper.Core.Checks.dll') --monitoring-checks
    if ($LASTEXITCODE -ne 0) {
        throw "Vesper.Core.Checks --monitoring-checks failed with exit code $LASTEXITCODE."
    }
}

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$stageRoot = Join-Path $OutputDir 'msix-staging'
if (Test-Path -LiteralPath $stageRoot) {
    Remove-Item -LiteralPath $stageRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $stageRoot -Force | Out-Null

Add-Type -AssemblyName System.IO.Compression.FileSystem
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

$requiredMsixEntries = @(
    'AppxManifest.xml',
    'resources.pri',
    'Vesper.App.exe',
    'Microsoft.UI.Xaml.dll',
    'LICENSE.txt',
    'Assets/Vesper.ico',
    'Assets/VesperMono.ico',
    'Assets/FoliaStage/vesper-stage.html',
    'Assets/Msix/StoreLogo.scale-100.png',
    'Assets/Msix/Square150x150Logo.scale-100.png',
    'Assets/Msix/Wide310x150Logo.scale-100.png',
    'Assets/Msix/Square44x44Logo.targetsize-48_altform-unplated.png',
    'Assets/Msix/Square44x44Logo.targetsize-48_altform-lightunplated.png',
    'ThirdParty/FFmpeg.LICENSE.txt',
    'ThirdParty/folia-major.LICENSE.txt',
    'ThirdParty/Lyricify.Lyrics.Helper.LICENSE.txt',
    'ThirdParty/SignalsmithStretch.LICENSE.txt',
    'ThirdParty/ToolGood.Words.LICENSE.txt',
    'ThirdParty/ONNXRuntime.LICENSE.txt',
    'ThirdParty/DirectML.LICENSE.txt',
    'vesper_pitch.dll',
    'onnxruntime.dll',
    'DirectML.dll',
    'ffmpeg/avutil-60.dll',
    'ffmpeg/swresample-6.dll',
    'ffmpeg/avcodec-62.dll',
    'ffmpeg/avformat-62.dll'
)

$requiredPriResources = @(
    'App.xbf',
    'MainWindow.xbf',
    'StoreLogo.png',
    'Square44x44Logo.png',
    'Square150x150Logo.png',
    'Wide310x150Logo.png'
)

$makePriExe = Find-SdkTool 'makepri.exe'

$peEntriesToVerify = @(
    'Vesper.App.exe',
    'Microsoft.UI.Xaml.dll',
    'vesper_pitch.dll',
    'onnxruntime.dll',
    'DirectML.dll',
    'ffmpeg/avcodec-62.dll'
)

$bundleInputsDir = Join-Path $stageRoot 'bundle-inputs'
New-Item -ItemType Directory -Path $bundleInputsDir -Force | Out-Null

$builtArchPackages = [System.Collections.Generic.List[pscustomobject]]::new()
$symbolPackages = [System.Collections.Generic.List[string]]::new()

$msPdbCmfPath = if ($NoStoreUpload) { $null } else { Find-MsPdbCmf }
$enableSymbols = -not [string]::IsNullOrWhiteSpace($msPdbCmfPath)
if ($enableSymbols) {
    Write-Host "Symbol packaging enabled via: $msPdbCmfPath"
}
elseif (-not $NoStoreUpload) {
    Write-Host "Note: mspdbcmf.exe not found locally; skipping .appxsym generation (GitHub Actions windows-latest includes symbols automatically)."
}

Write-Host "Packaging MSIX (App v$Version -> MSIX $MsixVersion) for: $($archKeys -join ', ')..."

foreach ($target in $targets) {
    $archPkgDir = Join-Path $stageRoot "pkg-$($target.Key)"
    New-Item -ItemType Directory -Path $archPkgDir -Force | Out-Null

    Write-Host "Building MSIX for $($target.Rid) ($($target.MsBuildPlatform))..."
    $buildArgs = @(
        'build', $appProj,
        '-c', 'Release',
        '-r', $target.Rid,
        "-p:Platform=$($target.MsBuildPlatform)",
        '-p:WindowsPackageType=MSIX',
        '-p:EnableMsixTooling=true',
        '-p:GenerateAppxPackageOnBuild=true',
        '-p:AppxBundle=Never',
        '-p:UapAppxPackageBuildMode=SideloadOnly',
        '-p:AppxPackageSigningEnabled=false',
        "-p:VersionPrefix=$versionPrefix",
        "-p:VersionSuffix=$versionSuffix",
        "-p:MsixPackageVersion=$MsixVersion",
        "-p:AppxPackageDir=$archPkgDir\",
        '-warnaserror',
        '/nr:false'
    )
    if ($enableSymbols) {
        $buildArgs += @(
            '-p:AppxSymbolPackageEnabled=true',
            '-p:DebugType=portable',
            '-p:DebugSymbols=true',
            "-p:PdbCmfx64ExeFullPath=$msPdbCmfPath",
            "-p:PdbCmfx86ExeFullPath=$msPdbCmfPath",
            "-p:MsPdbCmfExeFullpath=$msPdbCmfPath"
        )
    }
    else {
        $buildArgs += @(
            '-p:AppxSymbolPackageEnabled=false',
            '-p:DebugType=none',
            '-p:DebugSymbols=false'
        )
    }

    & dotnet @buildArgs
    if ($LASTEXITCODE -ne 0) {
        throw "MSIX build ($($target.Rid)) failed with exit code $LASTEXITCODE."
    }

    $msixFile = Get-ChildItem -LiteralPath $archPkgDir -Recurse -Filter '*.msix' -File | Select-Object -First 1
    if (-not $msixFile) {
        throw "No .msix output found under '$archPkgDir' for $($target.Rid)."
    }

    $symFile = Get-ChildItem -LiteralPath $archPkgDir -Recurse -Filter '*.appxsym' -File | Select-Object -First 1
    if (-not $symFile) {
        $symFile = Get-ChildItem -LiteralPath $archPkgDir -Recurse -Filter '*.msixsym' -File | Select-Object -First 1
    }

    # Validate MSIX contents, manifest, resources, license files, zero PDB leakage, and PE architecture.
    $zip = [System.IO.Compression.ZipFile]::OpenRead($msixFile.FullName)
    try {
        $entryMap = @{}
        $pdbEntries = [System.Collections.Generic.List[string]]::new()
        foreach ($entry in $zip.Entries) {
            $norm = $entry.FullName.Replace('\', '/')
            $entryMap[$norm.ToLowerInvariant()] = $entry
            if ($norm.EndsWith('.pdb', [System.StringComparison]::OrdinalIgnoreCase)) {
                $pdbEntries.Add($norm)
            }
        }

        if ($pdbEntries.Count -gt 0) {
            throw "MSIX package ($($target.Rid)) unexpectedly contains PDB files: $($pdbEntries -join ', ')"
        }

        foreach ($req in $requiredMsixEntries) {
            if (-not $entryMap.ContainsKey($req.ToLowerInvariant())) {
                throw "MSIX package ($($target.Rid)) is missing required entry: $req"
            }
        }

        # Validate AppxManifest.xml inside package
        $manifestEntry = $entryMap['appxmanifest.xml']
        $mStream = $manifestEntry.Open()
        try {
            $sr = [System.IO.StreamReader]::new($mStream, [System.Text.Encoding]::UTF8)
            [xml]$builtManifest = $sr.ReadToEnd()
        }
        finally {
            $mStream.Dispose()
        }

        $idNode = $builtManifest.Package.Identity
        if ($idNode.Name -ne $expectedIdentityName) {
            throw "Manifest Identity/@Name mismatch in $($target.Rid): '$($idNode.Name)' (expected '$expectedIdentityName')."
        }
        if ($idNode.Publisher -ne $expectedPublisher) {
            throw "Manifest Identity/@Publisher mismatch in $($target.Rid): '$($idNode.Publisher)' (expected '$expectedPublisher')."
        }
        if ($idNode.Version -ne $MsixVersion) {
            throw "Manifest Identity/@Version mismatch in $($target.Rid): '$($idNode.Version)' (expected '$MsixVersion')."
        }
        if ($idNode.ProcessorArchitecture -ne $target.AppxArch) {
            throw "Manifest ProcessorArchitecture mismatch in $($target.Rid): '$($idNode.ProcessorArchitecture)' (expected '$($target.AppxArch)')."
        }
        if ($builtManifest.Package.Properties.DisplayName -ne $expectedDisplayName) {
            throw "Manifest DisplayName mismatch in $($target.Rid): '$($builtManifest.Package.Properties.DisplayName)' (expected '$expectedDisplayName')."
        }
        if ($builtManifest.Package.Properties.PublisherDisplayName -ne $expectedPublisherDisplayName) {
            throw "Manifest PublisherDisplayName mismatch in $($target.Rid): '$($builtManifest.Package.Properties.PublisherDisplayName)' (expected '$expectedPublisherDisplayName')."
        }

        # Verify Store compliance invariants (D2): desktop-only, zh-CN, minimal capabilities, no intrusive OS hooks.
        $manifestRaw = $builtManifest.OuterXml
        foreach ($forbiddenToken in @('broadFileSystemAccess', 'StartupTask', 'FileExplorerContextMenus', 'FileTypeAssociation', 'AppExecutionAlias', 'Windows.Universal')) {
            if ($manifestRaw.IndexOf($forbiddenToken, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                throw "Manifest in $($target.Rid) MSIX contains forbidden Store-compliance token: $forbiddenToken"
            }
        }
        foreach ($requiredToken in @('Windows.Desktop', 'internetClient', 'runFullTrust', 'microphone', 'ZH-CN')) {
            if ($manifestRaw.IndexOf($requiredToken, [System.StringComparison]::OrdinalIgnoreCase) -lt 0) {
                throw "Manifest in $($target.Rid) MSIX is missing required compliance token: $requiredToken"
            }
        }

        # Verify resources.pri embeds compiled XBFs and MSIX visual assets
        $priProbeDir = Join-Path $stageRoot "pri-probe-$($target.Key)"
        New-Item -ItemType Directory -Path $priProbeDir -Force | Out-Null
        $priFilePath = Join-Path $priProbeDir 'resources.pri'
        $priDumpPath = Join-Path $priProbeDir 'resources.pri.xml'
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entryMap['resources.pri'], $priFilePath, $true)
        & $makePriExe dump /if $priFilePath /of $priDumpPath /o | Out-Null
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $priDumpPath -PathType Leaf)) {
            throw "Failed to inspect resources.pri in $($target.Rid) MSIX via makepri.exe."
        }
        $priXmlText = Get-Content -LiteralPath $priDumpPath -Raw -Encoding UTF8
        foreach ($priRes in $requiredPriResources) {
            if ($priXmlText.IndexOf("name=`"$priRes`"", [System.StringComparison]::OrdinalIgnoreCase) -lt 0) {
                throw "resources.pri in $($target.Rid) MSIX is missing indexed resource: $priRes"
            }
        }

        # Verify PE machine headers inside MSIX
        foreach ($peRel in $peEntriesToVerify) {
            $peEntry = $entryMap[$peRel.ToLowerInvariant()]
            $peStream = $peEntry.Open()
            try {
                $machine = Get-PeMachineFromStream -Stream $peStream -DisplayName "$($msixFile.Name)::$peRel"
                if ($machine -ne $target.ExpectedPeMachine) {
                    throw ("Unexpected PE Machine 0x{0:X4} for $peRel in $($target.Rid) MSIX (expected 0x{1:X4})." -f $machine, $target.ExpectedPeMachine)
                }
            }
            finally {
                $peStream.Dispose()
            }
        }
    }
    finally {
        $zip.Dispose()
    }

    $stagedMsixName = "VesperKTV_${MsixVersion}_$($target.AppxArch).msix"
    $stagedMsixPath = Join-Path $bundleInputsDir $stagedMsixName
    Copy-Item -LiteralPath $msixFile.FullName -Destination $stagedMsixPath -Force

    $copiedSymPath = $null
    if ($symFile) {
        $symExt = $symFile.Extension
        $copiedSymPath = Join-Path $stageRoot "VesperKTV_${MsixVersion}_$($target.AppxArch)$symExt"
        Copy-Item -LiteralPath $symFile.FullName -Destination $copiedSymPath -Force
        $symbolPackages.Add($copiedSymPath)
    }

    $builtArchPackages.Add([pscustomobject]@{
        Key        = $target.Key
        Rid        = $target.Rid
        AppxArch   = $target.AppxArch
        MsixPath   = $stagedMsixPath
        SymbolPath = $copiedSymPath
        SizeMb     = [math]::Round((Get-Item -LiteralPath $stagedMsixPath).Length / 1MB, 2)
    })
}

$makeAppxExe = Find-SdkTool 'makeappx.exe'
$archSuffix = ($builtArchPackages | ForEach-Object { $_.AppxArch }) -join '_'
$bundleFileName = "Vesper-v${Version}-${archSuffix}.msixbundle"
$bundlePath = Join-Path $OutputDir $bundleFileName
if (Test-Path -LiteralPath $bundlePath) {
    Remove-Item -LiteralPath $bundlePath -Force
}

Write-Host "Creating MSIX bundle '$bundleFileName' via $makeAppxExe..."
& $makeAppxExe bundle /d $bundleInputsDir /p $bundlePath /bv $MsixVersion /o
if ($LASTEXITCODE -ne 0) {
    throw "makeappx.exe bundle failed with exit code $LASTEXITCODE."
}

$uploadPath = $null
$uploadShaPath = $null
if (-not $NoStoreUpload) {
    $uploadFileName = "Vesper-v${Version}-${archSuffix}.msixupload"
    $uploadPath = Join-Path $OutputDir $uploadFileName
    $uploadShaPath = Join-Path $OutputDir "$uploadFileName.sha256.txt"
    if (Test-Path -LiteralPath $uploadPath) { Remove-Item -LiteralPath $uploadPath -Force }
    if (Test-Path -LiteralPath $uploadShaPath) { Remove-Item -LiteralPath $uploadShaPath -Force }

    $uploadStageDir = Join-Path $stageRoot 'msixupload-contents'
    New-Item -ItemType Directory -Path $uploadStageDir -Force | Out-Null

    # Microsoft Store .msixupload archive contains the unsigned .msixbundle and per-arch symbol archive(s).
    $bundleInnerName = "VesperKTV_${MsixVersion}_${archSuffix}.msixbundle"
    Copy-Item -LiteralPath $bundlePath -Destination (Join-Path $uploadStageDir $bundleInnerName) -Force
    foreach ($sym in $symbolPackages) {
        Copy-Item -LiteralPath $sym -Destination (Join-Path $uploadStageDir ([System.IO.Path]::GetFileName($sym))) -Force
    }

    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $uploadStageDir,
        $uploadPath,
        [System.IO.Compression.CompressionLevel]::NoCompression,
        $false
    )

    $uploadHash = (Get-FileHash -LiteralPath $uploadPath -Algorithm SHA256).Hash.ToLowerInvariant()
    [System.IO.File]::WriteAllText($uploadShaPath, "$uploadHash  $uploadFileName`n", $utf8NoBom)
}

if (-not [string]::IsNullOrWhiteSpace($CertificatePath)) {
    if (-not (Test-Path -LiteralPath $CertificatePath -PathType Leaf)) {
        throw "Signing certificate not found: $CertificatePath"
    }
    $signToolExe = Find-SdkTool 'signtool.exe'
    Write-Host "Signing '$bundleFileName' for local sideload testing via $signToolExe..."
    $signArgs = @('sign', '/fd', 'SHA256', '/f', $CertificatePath)
    if (-not [string]::IsNullOrWhiteSpace($CertificatePassword)) {
        $signArgs += @('/p', $CertificatePassword)
    }
    $signArgs += $bundlePath
    & $signToolExe @signArgs
    if ($LASTEXITCODE -ne 0) {
        throw "signtool.exe failed with exit code $LASTEXITCODE."
    }
}

Write-Host ''
Write-Host "MSIX packaging complete (App v$Version | MSIX $MsixVersion):"
foreach ($pkg in $builtArchPackages) {
    $symInfo = if ($pkg.SymbolPath) { " + $([System.IO.Path]::GetFileName($pkg.SymbolPath))" } else { '' }
    Write-Host "  [$($pkg.Rid)] $([System.IO.Path]::GetFileName($pkg.MsixPath)) ($($pkg.SizeMb) MB)$symInfo"
}
$bundleSizeMb = [math]::Round((Get-Item -LiteralPath $bundlePath).Length / 1MB, 2)
Write-Host "  Bundle : $bundlePath ($bundleSizeMb MB)"
if ($uploadPath) {
    $uploadSizeMb = [math]::Round((Get-Item -LiteralPath $uploadPath).Length / 1MB, 2)
    Write-Host "  Store  : $uploadPath ($uploadSizeMb MB)"
    Write-Host "  SHA256 : $uploadShaPath"
}
