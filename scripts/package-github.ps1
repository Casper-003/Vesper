param(
    [string]$Version = '',
    [string]$OutputDir = '',
    [string[]]$Architectures = @('x64', 'arm64'),
    [switch]$RebuildFoliaStage,
    [switch]$SkipChecks
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$appProj = Join-Path $repoRoot 'src\Vesper.App\Vesper.App.csproj'
$checksProj = Join-Path $repoRoot 'tests\Vesper.Core.Checks\Vesper.Core.Checks.csproj'

function Get-PeMachine([string]$FilePath) {
    $stream = [System.IO.File]::OpenRead($FilePath)
    try {
        $reader = [System.IO.BinaryReader]::new($stream)
        if ($reader.ReadUInt16() -ne 0x5A4D) {
            throw "File is not a valid PE image (missing MZ header): $FilePath"
        }
        $stream.Seek(0x3C, [System.IO.SeekOrigin]::Begin) | Out-Null
        $peOffset = $reader.ReadInt32()
        $stream.Seek($peOffset, [System.IO.SeekOrigin]::Begin) | Out-Null
        if ($reader.ReadUInt32() -ne 0x00004550) {
            throw "File is not a valid PE image (missing PE signature): $FilePath"
        }
        return $reader.ReadUInt16()
    }
    finally {
        $stream.Dispose()
    }
}

$archMap = @{
    'x64'   = [pscustomobject]@{ Key = 'x64';   Rid = 'win-x64';   MsBuildPlatform = 'x64';   ExpectedPeMachine = [uint16]0x8664 }
    'arm64' = [pscustomobject]@{ Key = 'arm64'; Rid = 'win-arm64'; MsBuildPlatform = 'ARM64'; ExpectedPeMachine = [uint16]0xAA64 }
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
    $OutputDir = Join-Path $repoRoot 'dist'
}
elseif (-not [System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir = Join-Path $repoRoot $OutputDir
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$projXml = Get-Content $appProj -Raw -Encoding UTF8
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
        throw "Invalid version '$Version'. Expected semantic version like '0.1.0' or '0.1.0-beta.1'."
    }
    $versionPrefix = $Matches['prefix']
    $versionSuffix = if ($Matches['suffix']) { $Matches['suffix'] } else { '' }
}

if ($RebuildFoliaStage) {
    $global:LASTEXITCODE = 0
    & (Join-Path $PSScriptRoot 'build-folia-stage.ps1')
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) {
        throw "build-folia-stage.ps1 failed with exit code $LASTEXITCODE."
    }
}

$foliaEntry = Join-Path $repoRoot 'src\Vesper.App\Assets\FoliaStage\vesper-stage.html'
if (-not (Test-Path $foliaEntry)) {
    throw "Missing FoliaStage bundle at '$foliaEntry'. Run scripts/build-folia-stage.ps1 first."
}

$archKeys = ($targets | ForEach-Object { $_.Key })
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

if (-not $SkipChecks) {
    Write-Host 'Running Vesper.Core.Checks (Release)...'
    dotnet run --project $checksProj -c Release -- /nr:false
    if ($LASTEXITCODE -ne 0) {
        throw "Vesper.Core.Checks failed with exit code $LASTEXITCODE."
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

$requiredFiles = @(
    'Vesper.App.exe',
    'Vesper.App.pri',
    'App.xbf',
    'MainWindow.xbf',
    'Microsoft.UI.Xaml.dll',
    'LICENSE.txt',
    'Assets\Vesper.ico',
    'Assets\VesperMono.ico',
    'Assets\FoliaStage\vesper-stage.html',
    'ThirdParty\FFmpeg.LICENSE.txt',
    'ThirdParty\folia-major.LICENSE.txt',
    'ThirdParty\Lyricify.Lyrics.Helper.LICENSE.txt',
    'ThirdParty\SignalsmithStretch.LICENSE.txt',
    'ThirdParty\ToolGood.Words.LICENSE.txt',
    'ThirdParty\ONNXRuntime.LICENSE.txt',
    'ThirdParty\DirectML.LICENSE.txt',
    'vesper_pitch.dll',
    'onnxruntime.dll',
    'DirectML.dll',
    'ffmpeg\avutil-60.dll',
    'ffmpeg\swresample-6.dll',
    'ffmpeg\avcodec-62.dll',
    'ffmpeg\avformat-62.dll'
)

$results = [System.Collections.Generic.List[pscustomobject]]::new()

foreach ($target in $targets) {
    $packageName = "Vesper-v$Version-$($target.Rid)"
    $stageParent = Join-Path $OutputDir 'staging'
    $stageDir = Join-Path $stageParent $packageName
    $zipPath = Join-Path $OutputDir "$packageName.zip"
    $shaPath = Join-Path $OutputDir "$packageName.sha256.txt"

    if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    if (Test-Path $shaPath) { Remove-Item $shaPath -Force }
    New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

    Write-Host "Publishing $packageName..."
    $publishArgs = @(
        'publish', $appProj,
        '-c', 'Release',
        '-r', $target.Rid,
        "-p:Platform=$($target.MsBuildPlatform)",
        "-p:VersionPrefix=$versionPrefix",
        "-p:VersionSuffix=$versionSuffix",
        '-p:DebugType=none',
        '-p:DebugSymbols=false',
        '-o', $stageDir
    )
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish ($($target.Rid)) failed with exit code $LASTEXITCODE."
    }

    Get-ChildItem -Path $stageDir -Recurse -Filter '*.pdb' -File | Remove-Item -Force

    foreach ($relative in $requiredFiles) {
        $full = Join-Path $stageDir $relative
        if (-not (Test-Path $full -PathType Leaf)) {
            throw "Published package ($($target.Rid)) is missing required file: $relative"
        }
    }

    foreach ($forbidden in @('Package.appxmanifest', 'Assets\Msix')) {
        $forbiddenFull = Join-Path $stageDir $forbidden
        if (Test-Path $forbiddenFull) {
            throw "Portable package ($($target.Rid)) unexpectedly contains MSIX-only item: $forbidden"
        }
    }

    $exePath = Join-Path $stageDir 'Vesper.App.exe'
    $productVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($exePath).ProductVersion
    if ([string]::IsNullOrWhiteSpace($productVersion) -or -not $productVersion.StartsWith($Version, [System.StringComparison]::Ordinal)) {
        throw "Unexpected Vesper.App.exe ProductVersion '$productVersion' in $($target.Rid) (expected prefix '$Version')."
    }

    foreach ($peName in @('Vesper.App.exe', 'Microsoft.UI.Xaml.dll', 'vesper_pitch.dll', 'onnxruntime.dll', 'DirectML.dll', 'ffmpeg\avcodec-62.dll')) {
        $pePath = Join-Path $stageDir $peName
        $machine = Get-PeMachine $pePath
        if ($machine -ne $target.ExpectedPeMachine) {
            throw ("Unexpected PE Machine 0x{0:X4} for $peName in $($target.Rid) (expected 0x{1:X4})." -f $machine, $target.ExpectedPeMachine)
        }
    }

    $manifestName = '.vesper-update-manifest.json'
    $manifestPath = Join-Path $stageDir $manifestName
    if (Test-Path -LiteralPath $manifestPath) { Remove-Item -LiteralPath $manifestPath -Force }
    $stagePrefix = if ($stageDir.EndsWith([System.IO.Path]::DirectorySeparatorChar)) { $stageDir } else { $stageDir + [System.IO.Path]::DirectorySeparatorChar }
    $manifestFiles = [System.Collections.Generic.List[string]]::new()
    foreach ($absFile in [System.IO.Directory]::EnumerateFiles($stageDir, '*', [System.IO.SearchOption]::AllDirectories)) {
        $rel = $absFile.Substring($stagePrefix.Length).Replace('\', '/')
        if (-not $rel.Equals($manifestName, [System.StringComparison]::OrdinalIgnoreCase)) {
            $manifestFiles.Add($rel)
        }
    }
    $manifestFiles.Sort([System.StringComparer]::OrdinalIgnoreCase)
    $manifestObj = [ordered]@{
        schemaVersion = 1
        version       = "v$Version"
        architecture  = $target.Rid
        generatedUtc  = [DateTimeOffset]::UtcNow.ToString('o')
        files         = @($manifestFiles)
    }
    [System.IO.File]::WriteAllText($manifestPath, ($manifestObj | ConvertTo-Json -Depth 4), $utf8NoBom)

    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $stageDir,
        $zipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $true
    )

    $hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $zipFileName = [System.IO.Path]::GetFileName($zipPath)
    [System.IO.File]::WriteAllText($shaPath, "$hash  $zipFileName`n", $utf8NoBom)

    $sizeMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 2)
    $results.Add([pscustomobject]@{
        Rid     = $target.Rid
        Machine = ('0x{0:X4}' -f $target.ExpectedPeMachine)
        ZipPath = $zipPath
        SizeMb  = $sizeMb
        Sha256  = $hash
        ShaPath = $shaPath
    })
}

Write-Host 'Packages ready:'
foreach ($item in $results) {
    Write-Host "  [$($item.Rid) | PE $($item.Machine)] $($item.ZipPath) ($($item.SizeMb) MB)"
    Write-Host "    SHA256: $($item.Sha256) ($($item.ShaPath))"
}
