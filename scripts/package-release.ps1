<#
.SYNOPSIS
    Packages Cordon Hive release artifacts and writes SHA256SUMS.txt and release-manifest.json.
#>
[CmdletBinding()]
param(
    [string]$Version = '0.1.0-rc1',
    [Parameter(Mandatory = $true)][string]$OutputDir,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($Version) -or $Version -match '[\\/:\*\?"<>\|]') {
    throw "Invalid release version: '$Version'"
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    throw 'OutputDir must not be empty.'
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$resolvedOutputDir = (Resolve-Path -LiteralPath $OutputDir).Path

$targets = @(
    @{ Name = 'Hive.Server'; Project = 'src\Hive.Server\Hive.Server.csproj'; Runtime = 'linux-x64' },
    @{ Name = 'Hive.Agent'; Project = 'src\Hive.Agent\Hive.Agent.csproj'; Runtime = 'win-x64' },
    @{ Name = 'Hive.Installer'; Project = 'src\Hive.Installer\Hive.Installer.csproj'; Runtime = 'win-x64' },
    @{ Name = 'Hive.App'; Project = 'src\Hive.App\Hive.App.csproj'; Runtime = 'win-x64' }
)

foreach ($target in $targets) {
    $projPath = Join-Path $repoRoot $target.Project
    if (-not (Test-Path -LiteralPath $projPath -PathType Leaf)) {
        throw "Release target project not found: $projPath"
    }
}

$gitCommit = 'unknown'
if (Test-Path -LiteralPath (Join-Path $repoRoot '.git')) {
    $gitCmd = Get-Command 'git' -ErrorAction SilentlyContinue
    if ($null -ne $gitCmd) {
        $revOutput = & $gitCmd.Source -C $repoRoot rev-parse HEAD 2>$null
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($revOutput)) {
            $gitCommit = $revOutput.Trim()
        }
    }
}

$builtAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
$packagedFiles = [System.Collections.Generic.List[object]]::new()
$checksumLines = [System.Collections.Generic.List[string]]::new()

$nativeManifest = Join-Path $repoRoot 'native\Cargo.toml'
$nativeLock = Join-Path $repoRoot 'native\Cargo.lock'
$nativeOutDir = Join-Path $resolvedOutputDir 'Hive.Agent.Native'
$nativeAgentManifestEntry = $null

if (Test-Path -LiteralPath $nativeManifest -PathType Leaf) {
    if (-not (Test-Path -LiteralPath $nativeLock -PathType Leaf)) {
        throw "Native Cargo.lock not found: $nativeLock"
    }

    if ($null -eq (Get-Command 'cargo' -ErrorAction SilentlyContinue)) {
        throw 'Rust toolchain command "cargo" is required to package Hive.Agent.Native.'
    }

    New-Item -ItemType Directory -Path $nativeOutDir -Force | Out-Null

    $destLock = Join-Path $nativeOutDir 'Cargo.lock'
    Copy-Item -LiteralPath $nativeLock -Destination $destLock -Force
    $lockHash = (Get-FileHash -LiteralPath $destLock -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumLines.Add("$lockHash  Hive.Agent.Native/Cargo.lock")

    $metaRaw = & cargo metadata --manifest-path $nativeManifest --format-version 1 --filter-platform x86_64-pc-windows-msvc --locked
    if ($LASTEXITCODE -ne 0) {
        throw "cargo metadata failed with exit code $LASTEXITCODE."
    }
    $metaObj = ($metaRaw -join "`n") | ConvertFrom-Json
    $rustcVer = (& rustc --version 2>$null)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($rustcVer)) {
        $rustcVer = 'unknown'
    }
    else {
        $rustcVer = $rustcVer.Trim()
    }

    $sbomPackages = @(
        $metaObj.packages | Sort-Object name, version | ForEach-Object {
            [ordered]@{
                name       = $_.name
                version    = $_.version
                license    = $_.license
                source     = $_.source
                repository = $_.repository
            }
        }
    )

    $sbomObj = [ordered]@{
        schema         = 'cordon-hive.native-sbom/v1'
        version        = $Version
        gitCommit      = $gitCommit
        generatedAtUtc = $builtAtUtc
        toolchain      = $rustcVer
        target         = 'x86_64-pc-windows-msvc'
        lockfileSha256 = $lockHash
        packageCount   = $sbomPackages.Count
        packages       = $sbomPackages
    }
    $sbomPath = Join-Path $nativeOutDir 'native-sbom.json'
    $sbomObj | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $sbomPath -Encoding UTF8
    $sbomHash = (Get-FileHash -LiteralPath $sbomPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumLines.Add("$sbomHash  Hive.Agent.Native/native-sbom.json")

    if ($DryRun) {
        Write-Host "[DryRun] Planned native build: cargo build --manifest-path `"$nativeManifest`" --release --locked"
        $nativeAgentManifestEntry = [ordered]@{
            name         = 'Hive.Agent.Native'
            runtime      = 'x86_64-pc-windows-msvc'
            toolchain    = $rustcVer
            dryRun       = $true
            binaryPath   = $null
            binarySha256 = $null
            lockfile     = 'Hive.Agent.Native/Cargo.lock'
            lockSha256   = $lockHash
            sbom         = 'Hive.Agent.Native/native-sbom.json'
            sbomSha256   = $sbomHash
            packageCount = $sbomPackages.Count
        }
    }
    else {
        & cargo build --manifest-path $nativeManifest --release --locked
        if ($LASTEXITCODE -ne 0) {
            throw "cargo build --release --locked failed with exit code $LASTEXITCODE."
        }
        $builtExe = Join-Path $repoRoot 'native\target\release\hive-agent.exe'
        if (-not (Test-Path -LiteralPath $builtExe -PathType Leaf)) {
            throw "Expected native binary not found after build: $builtExe"
        }
        $destExe = Join-Path $nativeOutDir 'hive-agent.exe'
        Copy-Item -LiteralPath $builtExe -Destination $destExe -Force
        $exeHash = (Get-FileHash -LiteralPath $destExe -Algorithm SHA256).Hash.ToLowerInvariant()
        $exeSize = (Get-Item -LiteralPath $destExe).Length
        $authSig = Get-AuthenticodeSignature -FilePath $destExe -ErrorAction SilentlyContinue
        $sigStatus = if ($null -ne $authSig) { $authSig.Status.ToString() } else { 'Unknown' }

        $checksumLines.Add("$exeHash  Hive.Agent.Native/hive-agent.exe")
        $nativeAgentManifestEntry = [ordered]@{
            name            = 'Hive.Agent.Native'
            runtime         = 'x86_64-pc-windows-msvc'
            toolchain       = $rustcVer
            dryRun          = $false
            binaryPath      = 'Hive.Agent.Native/hive-agent.exe'
            binarySha256    = $exeHash
            sizeBytes       = [long]$exeSize
            signatureStatus = $sigStatus
            lockfile        = 'Hive.Agent.Native/Cargo.lock'
            lockSha256      = $lockHash
            sbom            = 'Hive.Agent.Native/native-sbom.json'
            sbomSha256      = $sbomHash
            packageCount    = $sbomPackages.Count
        }
    }
}

if ($DryRun) {
    foreach ($target in $targets) {
        $projPath = Join-Path $repoRoot $target.Project
        Write-Host "[DryRun] Planned publish: dotnet publish `"$projPath`" -c Release -r $($target.Runtime) -p:Version=$Version"
    }
    $checksumLines.Insert(0, "# DryRun release checksums for Cordon Hive $Version ($gitCommit)")
}
else {
    $stagingRoot = Join-Path $resolvedOutputDir '_staging'
    New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null

    try {
        foreach ($target in $targets) {
            $projPath = Join-Path $repoRoot $target.Project
            $targetStage = Join-Path $stagingRoot "$($target.Name)-$($target.Runtime)"
            $publishArgs = @(
                'publish',
                $projPath,
                '-c', 'Release',
                '-r', $target.Runtime,
                '--self-contained', 'false',
                "-p:Version=$Version",
                '-o', $targetStage
            )

            & dotnet @publishArgs
            if ($LASTEXITCODE -ne 0) {
                throw "dotnet publish failed for $($target.Name) with exit code $LASTEXITCODE."
            }

            $archiveName = "$($target.Name)-$Version-$($target.Runtime).zip"
            $archivePath = Join-Path $resolvedOutputDir $archiveName
            if (Test-Path -LiteralPath $archivePath) {
                Remove-Item -LiteralPath $archivePath -Force
            }

            Compress-Archive -Path (Join-Path $targetStage '*') -DestinationPath $archivePath -Force
            $hash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
            $sizeBytes = (Get-Item -LiteralPath $archivePath).Length

            $checksumLines.Add("$hash  $archiveName")
            $packagedFiles.Add([ordered]@{
                name      = $target.Name
                runtime   = $target.Runtime
                fileName  = $archiveName
                sha256    = $hash
                sizeBytes = [long]$sizeBytes
            })
        }
    }
    finally {
        if (Test-Path -LiteralPath $stagingRoot) {
            Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

$sumsPath = Join-Path $resolvedOutputDir 'SHA256SUMS.txt'
$checksumLines | Set-Content -LiteralPath $sumsPath -Encoding UTF8

$manifest = [ordered]@{
    version     = $Version
    gitCommit   = $gitCommit
    builtAtUtc  = $builtAtUtc
    dryRun      = [bool]$DryRun
    targets     = @($targets | ForEach-Object { [ordered]@{ name = $_.Name; runtime = $_.Runtime; project = $_.Project } })
    files       = @($packagedFiles.ToArray())
    nativeAgent = $nativeAgentManifestEntry
}

$manifestPath = Join-Path $resolvedOutputDir 'release-manifest.json'
$manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding UTF8

Write-Host "Release packaging complete at $resolvedOutputDir (Version=$Version, DryRun=$([bool]$DryRun))."
