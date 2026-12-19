param(
    [string[]]$Architectures = @('x64'),
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$srcDir = Join-Path $repoRoot 'native\vesper-pitch'
$thirdPartyDir = Join-Path $srcDir 'third_party'
$outBaseDir = Join-Path $repoRoot 'local-data\native-pitch'
$compilerFlagsSignature = 'msvc-mt-o2-cpp17-w3-v1'

$sourceFiles = @(
    (Join-Path $srcDir 'vesper_pitch.h'),
    (Join-Path $srcDir 'vesper_pitch.cpp'),
    (Join-Path $thirdPartyDir 'signalsmith-stretch\signalsmith-stretch.h'),
    (Join-Path $thirdPartyDir 'signalsmith-linear\stft.h'),
    (Join-Path $thirdPartyDir 'signalsmith-linear\fft.h')
)

foreach ($sf in $sourceFiles) {
    if (-not (Test-Path -LiteralPath $sf -PathType Leaf)) {
        throw "Missing required native pitch source file: $sf"
    }
}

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

function Compute-SourcesDigest([string[]]$Paths, [string]$Signature) {
    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.AppendLine($Signature)
    foreach ($p in $Paths) {
        $hash = (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLowerInvariant()
        $name = [System.IO.Path]::GetFileName($p)
        [void]$sb.AppendLine("$name=$hash")
    }
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($sb.ToString())
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        return ([System.BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
}

$isArm64Host = $false
try {
    $isArm64Host = ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq [System.Runtime.InteropServices.Architecture]::Arm64)
}
catch {
    $isArm64Host = ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64')
}

$archSpecs = @{
    'x64' = [pscustomobject]@{
        Key               = 'x64'
        Rid               = 'win-x64'
        VcVarsArch        = if ($isArm64Host) { 'arm64_amd64' } else { 'amd64' }
        ToolSubdir        = 'x64'
        ExpectedPeMachine = [uint16]0x8664
    }
    'arm64' = [pscustomobject]@{
        Key               = 'arm64'
        Rid               = 'win-arm64'
        VcVarsArch        = if ($isArm64Host) { 'arm64' } else { 'amd64_arm64' }
        ToolSubdir        = 'arm64'
        ExpectedPeMachine = [uint16]0xAA64
    }
}

$targets = [System.Collections.Generic.List[pscustomobject]]::new()
$seen = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($raw in $Architectures) {
    foreach ($part in ($raw -split ',')) {
        $key = $part.Trim().ToLowerInvariant()
        if ([string]::IsNullOrWhiteSpace($key)) { continue }
        if (-not $archSpecs.ContainsKey($key)) {
            throw "Unsupported architecture '$key'. Supported values: x64, arm64."
        }
        if ($seen.Add($key)) {
            $targets.Add($archSpecs[$key])
        }
    }
}
if ($targets.Count -eq 0) {
    throw 'At least one architecture (x64 or arm64) must be specified.'
}

$sourcesDigest = Compute-SourcesDigest -Paths $sourceFiles -Signature $compilerFlagsSignature

$pendingTargets = [System.Collections.Generic.List[pscustomobject]]::new()
foreach ($target in $targets) {
    $targetDir = Join-Path $outBaseDir $target.Rid
    $dllPath = Join-Path $targetDir 'vesper_pitch.dll'
    $stampPath = Join-Path $targetDir '.pitch-stamp.json'
    $upToDate = $false
    if (-not $Force -and (Test-Path -LiteralPath $dllPath -PathType Leaf) -and (Test-Path -LiteralPath $stampPath -PathType Leaf)) {
        try {
            $stamp = Get-Content -LiteralPath $stampPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($stamp.Digest -eq $sourcesDigest -and (Get-PeMachine $dllPath) -eq $target.ExpectedPeMachine) {
                $upToDate = $true
            }
        }
        catch {
            $upToDate = $false
        }
    }

    if ($upToDate) {
        Write-Host "[PitchNative] Cached $($target.Rid) vesper_pitch.dll up to date."
    }
    else {
        $pendingTargets.Add($target)
    }
}

if ($pendingTargets.Count -eq 0) {
    exit 0
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) {
    throw "Could not find vswhere.exe at '$vswhere'. Install Visual Studio or Build Tools with C++ desktop workload."
}

$vsPath = (& $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($vsPath)) {
    $vsPath = (& $vswhere -latest -products * -property installationPath | Select-Object -First 1)
}
if ([string]::IsNullOrWhiteSpace($vsPath)) {
    throw 'Could not locate a Visual Studio installation via vswhere.exe.'
}

$vcvars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvarsall.bat'
if (-not (Test-Path -LiteralPath $vcvars -PathType Leaf)) {
    throw "Could not find vcvarsall.bat at '$vcvars'. Install the Visual Studio 'Desktop development with C++' workload, or download the 'vesper-pitch-native' artifact from GitHub Actions CI Gate into 'local-data/native-pitch'."
}

$msvcToolsRoot = Join-Path $vsPath 'VC\Tools\MSVC'
$cppFile = Join-Path $srcDir 'vesper_pitch.cpp'

foreach ($target in $pendingTargets) {
    $clMatches = @()
    if (Test-Path -LiteralPath $msvcToolsRoot -PathType Container) {
        $clMatches = @(Get-ChildItem -LiteralPath $msvcToolsRoot -Recurse -Filter 'cl.exe' -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match "\\bin\\Host[^\\]+\\$($target.ToolSubdir)\\cl\.exe$" })
    }
    if ($clMatches.Count -eq 0) {
        if ($target.Key -eq 'arm64') {
            throw "MSVC ARM64 compiler (cl.exe for arm64) was not found under '$msvcToolsRoot'. Install 'MSVC v143/v14x - VS C++ ARM64/ARM64EC build tools' in Visual Studio Installer, or build locally with '-Architectures x64' (CI compiles both x64 and arm64)."
        }
        throw "MSVC $($target.Key) compiler (cl.exe) was not found under '$msvcToolsRoot'."
    }

    $targetDir = Join-Path $outBaseDir $target.Rid
    New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
    $dllPath = Join-Path $targetDir 'vesper_pitch.dll'
    $stampPath = Join-Path $targetDir '.pitch-stamp.json'
    $tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) ("vesper-pitch-build-$($target.Rid)-$([System.Guid]::NewGuid().ToString('N'))")
    New-Item -ItemType Directory -Path $tmpDir -Force | Out-Null

    try {
        $tmpObj = Join-Path $tmpDir 'vesper_pitch.obj'
        $tmpLib = Join-Path $tmpDir 'vesper_pitch.lib'
        $tmpExp = Join-Path $tmpDir 'vesper_pitch.exp'
        $tmpCmd = Join-Path $tmpDir 'build.cmd'

        $cmdContent = @(
            '@echo off'
            "call `"$vcvars`" $($target.VcVarsArch) >nul"
            'if errorlevel 1 exit /b %errorlevel%'
            "cl.exe /nologo /LD /O2 /Oi /Ot /MT /EHsc /std:c++17 /W3 /DNDEBUG /I`"$srcDir`" /I`"$thirdPartyDir`" `"$cppFile`" /Fo`"$tmpObj`" /Fe`"$dllPath`" /link /NOLOGO /OPT:REF /OPT:ICF /IMPLIB:`"$tmpLib`""
            'if errorlevel 1 exit /b %errorlevel%'
        ) -join "`r`n"
        [System.IO.File]::WriteAllText($tmpCmd, $cmdContent, [System.Text.Encoding]::Default)

        Write-Host "[PitchNative] Building vesper_pitch.dll ($($target.Rid) via $($target.VcVarsArch))..."
        & cmd.exe /c "`"$tmpCmd`""
        if ($LASTEXITCODE -ne 0) {
            throw "Native C++ build failed for $($target.Rid) with exit code $LASTEXITCODE."
        }

        if (-not (Test-Path -LiteralPath $dllPath -PathType Leaf)) {
            throw "Expected output DLL was not produced: $dllPath"
        }

        $machine = Get-PeMachine $dllPath
        if ($machine -ne $target.ExpectedPeMachine) {
            throw ("PE machine mismatch for $dllPath : got 0x{0:X4}, expected 0x{1:X4}." -f $machine, $target.ExpectedPeMachine)
        }

        $sizeKb = [math]::Round((Get-Item -LiteralPath $dllPath).Length / 1KB, 1)
        $stampObj = [pscustomobject]@{
            Rid        = $target.Rid
            Digest     = $sourcesDigest
            Flags      = $compilerFlagsSignature
            PeMachine  = ('0x{0:X4}' -f $machine)
            BuiltAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        }
        $stampObj | ConvertTo-Json | Set-Content -LiteralPath $stampPath -Encoding UTF8
        Write-Host "[PitchNative] Ready: $dllPath ($sizeKb KB, PE 0x$($machine.ToString('X4')))"
    }
    finally {
        if (Test-Path -LiteralPath $tmpDir) {
            Remove-Item -LiteralPath $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}
