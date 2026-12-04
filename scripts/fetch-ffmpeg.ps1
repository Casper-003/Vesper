param(
    [string[]]$Architectures = @('x64', 'arm64'),
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$ffmpegBaseDir = Join-Path $repoRoot 'local-data\ffmpeg'

$releaseTag = 'autobuild-2026-11-30-12-45'
$baseUrl = "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/$releaseTag"

$archSpecs = @{
    'x64' = [pscustomobject]@{
        Key = 'x64'
        Rid = 'win-x64'
        Archive = 'ffmpeg-n8.1.3-1018-g945159fc5b-win64-lgpl-shared-8.1.zip'
        Sha256 = 'ee25bbe9f737686b2184ff119cada3f3db3371e73d9a5839c63feaee84537d4e'
        ExpectedPeMachine = [uint16]0x8664
    }
    'arm64' = [pscustomobject]@{
        Key = 'arm64'
        Rid = 'win-arm64'
        Archive = 'ffmpeg-n8.1.3-1018-g945159fc5b-winarm64-lgpl-shared-8.1.zip'
        Sha256 = 'dde12c5d3b03a9c1d6aa1084fd792f3071da7009b4b518e51c34e5cddaaee503'
        ExpectedPeMachine = [uint16]0xAA64
    }
}

$requiredDlls = @(
    'avutil-60.dll',
    'swresample-6.dll',
    'avcodec-62.dll',
    'avformat-62.dll'
)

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

Add-Type -AssemblyName System.IO.Compression.FileSystem

foreach ($target in $targets) {
    $targetDir = Join-Path $ffmpegBaseDir $target.Rid
    $stampPath = Join-Path $targetDir '.ffmpeg-stamp.json'
    $allPresent = $true
    if (-not $Force -and (Test-Path $stampPath -PathType Leaf)) {
        try {
            $stamp = Get-Content $stampPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($stamp.Tag -ne $releaseTag -or $stamp.Sha256 -ne $target.Sha256) {
                $allPresent = $false
            }
            else {
                foreach ($dll in $requiredDlls) {
                    $dllPath = Join-Path $targetDir $dll
                    if (-not (Test-Path $dllPath -PathType Leaf) -or (Get-PeMachine $dllPath) -ne $target.ExpectedPeMachine) {
                        $allPresent = $false
                        break
                    }
                }
            }
        }
        catch {
            $allPresent = $false
        }
    }
    else {
        $allPresent = $false
    }

    if ($allPresent) {
        Write-Host "[FFmpeg] Cached $($target.Rid) DLLs up to date ($releaseTag)."
        continue
    }

    New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
    $tempZip = Join-Path ([System.IO.Path]::GetTempPath()) "vesper-$($target.Archive)"
    $url = "$baseUrl/$($target.Archive)"
    Write-Host "[FFmpeg] Downloading $($target.Archive) ($($target.Rid))..."
    try {
        Invoke-WebRequest -Uri $url -OutFile $tempZip -UseBasicParsing
        $actualHash = (Get-FileHash -Path $tempZip -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -ne $target.Sha256.ToLowerInvariant()) {
            throw "SHA-256 mismatch for $($target.Archive): expected $($target.Sha256), got $actualHash."
        }

        $zip = [System.IO.Compression.ZipFile]::OpenRead($tempZip)
        try {
            $binDlls = $zip.Entries | Where-Object { $_.FullName -match '/bin/[^/]+\.dll$' }
            $unexpected = $binDlls | Where-Object { $_.Name -notmatch '^(avcodec|avdevice|avfilter|avformat|avutil|swresample|swscale|postproc)-' }
            if ($unexpected) {
                $names = ($unexpected | ForEach-Object { $_.Name }) -join ', '
                Write-Host "[FFmpeg] Note: extra bin DLLs present in archive: $names"
            }

            foreach ($dll in $requiredDlls) {
                $entry = $zip.Entries | Where-Object { $_.FullName -match "/bin/$([regex]::Escape($dll))$" } | Select-Object -First 1
                if ($null -eq $entry) {
                    throw "Required DLL '$dll' not found inside $($target.Archive)."
                }
                $dest = Join-Path $targetDir $dll
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dest, $true)
                $machine = Get-PeMachine $dest
                if ($machine -ne $target.ExpectedPeMachine) {
                    throw ("PE machine mismatch for $dest : got 0x{0:X4}, expected 0x{1:X4}." -f $machine, $target.ExpectedPeMachine)
                }
            }

            $licenseEntry = $zip.Entries | Where-Object { $_.FullName -match '/LICENSE\.txt$' } | Select-Object -First 1
            if ($null -ne $licenseEntry) {
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($licenseEntry, (Join-Path $targetDir 'LICENSE.txt'), $true)
            }
        }
        finally {
            $zip.Dispose()
        }

        $stampObj = [pscustomobject]@{
            Tag = $releaseTag
            Archive = $target.Archive
            Sha256 = $target.Sha256
            Dlls = $requiredDlls
            FetchedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        }
        $stampObj | ConvertTo-Json | Set-Content -Path $stampPath -Encoding UTF8
        Write-Host "[FFmpeg] Ready: $targetDir"
    }
    finally {
        if (Test-Path $tempZip) { Remove-Item $tempZip -Force -ErrorAction SilentlyContinue }
    }
}
