<#
.SYNOPSIS
    Stage R4 baseline comparison orchestrator across NoAgent, Rust, and optional C# agent runs.
.DESCRIPTION
    Invokes scripts/agent-baseline.ps1 against repeatable controls and emits
    comparison-report.json and comparison-report.md. Explicitly labels short synthetic
    smoke runs as non-soak checks separate from V49 24-hour / 7-day pilot benchmarks.
#>
[CmdletBinding()]
param(
    [ValidateRange(5, 86400)]
    [int]$DurationSeconds = 15,

    [ValidateRange(1, 300)]
    [int]$IntervalSeconds = 2,

    [ValidateRange(0, 3600)]
    [int]$SettleSeconds = 2,

    [string]$RustExePath = '',

    [string]$CSharpExePath = '',

    [string]$OutputDir = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$baselineScript = Join-Path $repoRoot 'scripts\agent-baseline.ps1'
if (-not (Test-Path -LiteralPath $baselineScript -PathType Leaf)) {
    throw "Baseline script not found: $baselineScript"
}

if ([string]::IsNullOrWhiteSpace($RustExePath)) {
    $RustExePath = Join-Path $repoRoot 'native\target\release\hive-agent.exe'
}
if (-not (Test-Path -LiteralPath $RustExePath -PathType Leaf)) {
    throw "Rust agent executable not found: $RustExePath (run 'cargo build --manifest-path native\Cargo.toml --release --locked' first)."
}

$stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss')
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot ("artifacts\agent-benchmark-compare\{0}" -f $stamp)
}
elseif (-not [System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir = Join-Path $repoRoot $OutputDir
}
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$resolvedOut = (Resolve-Path -LiteralPath $OutputDir).Path

function To-MiB {
    param([object]$Bytes)
    if ($null -eq $Bytes) { return $null }
    return [Math]::Round(([double]$Bytes) / 1MB, 2)
}

function Run-AgentComparisonSlice {
    param(
        [string]$Label,
        [string]$ExePath,
        [string[]]$Arguments,
        [string]$SliceOutDir
    )

    $procName = [System.IO.Path]::GetFileNameWithoutExtension($ExePath)
    $proc = Start-Process -FilePath $ExePath -ArgumentList $Arguments -PassThru -WindowStyle Hidden
    try {
        Start-Sleep -Milliseconds 500
        & powershell -NoProfile -ExecutionPolicy Bypass -File $baselineScript `
            -Mode Process `
            -ProcessName $procName `
            -DurationSeconds $DurationSeconds `
            -IntervalSeconds $IntervalSeconds `
            -SettleSeconds $SettleSeconds `
            -Label $Label `
            -OutputDirectory $SliceOutDir | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw "Baseline failed for '$Label' (exit code $LASTEXITCODE)."
        }
    }
    finally {
        if ($null -ne $proc -and -not $proc.HasExited) {
            Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        }
    }

    $summary = (Get-Content -LiteralPath (Join-Path $SliceOutDir 'summary.json') -Raw) | ConvertFrom-Json
    if ($summary.metadata.okSamples -le 0 -or $summary.metadata.missingSamples -gt 0) {
        throw "Benchmark slice '$Label' captured incomplete samples (ok=$($summary.metadata.okSamples), missing=$($summary.metadata.missingSamples))."
    }
    $binSizeMiB = [Math]::Round(((Get-Item -LiteralPath $ExePath).Length / 1MB), 2)
    return [ordered]@{
        label                  = $Label
        executablePath         = $ExePath
        binarySizeMiB          = $binSizeMiB
        okSamples              = $summary.metadata.okSamples
        totalSamples           = $summary.metadata.totalSamples
        machineCpuMeanPercent  = $summary.metrics.machineCpuPercent.mean
        processCpuMeanPercent  = $summary.metrics.processCpuPercent.mean
        processCpuP95Percent   = $summary.metrics.processCpuPercent.p95
        privateWorkingSetMiB   = To-MiB $summary.metrics.privateWorkingSetBytes.mean
        privateWorkingSetP95MiB = To-MiB $summary.metrics.privateWorkingSetBytes.p95
        privateBytesMiB        = To-MiB $summary.metrics.privateBytes.mean
        workingSetMiB          = To-MiB $summary.metrics.workingSetBytes.mean
        handleCountMean        = $summary.metrics.handleCount.mean
        threadCountMean        = $summary.metrics.threadCount.mean
    }
}

# 1. NoAgent control baseline.
$noAgentDir = Join-Path $resolvedOut 'no-agent'
& powershell -NoProfile -ExecutionPolicy Bypass -File $baselineScript `
    -Mode NoAgent `
    -DurationSeconds $DurationSeconds `
    -IntervalSeconds $IntervalSeconds `
    -SettleSeconds $SettleSeconds `
    -Label 'no-agent-control' `
    -OutputDirectory $noAgentDir | Out-Host
if ($LASTEXITCODE -ne 0) {
    throw "NoAgent baseline failed with exit code $LASTEXITCODE."
}
$noAgentSummary = (Get-Content -LiteralPath (Join-Path $noAgentDir 'summary.json') -Raw) | ConvertFrom-Json
if ($noAgentSummary.metadata.okSamples -le 0 -or $noAgentSummary.metadata.missingSamples -gt 0) {
    throw "NoAgent baseline captured incomplete samples (ok=$($noAgentSummary.metadata.okSamples), missing=$($noAgentSummary.metadata.missingSamples))."
}

# 2. Rust Release synthetic run.
$runWindow = $SettleSeconds + ($DurationSeconds * 4) + 120
$rustSlice = Run-AgentComparisonSlice `
    -Label 'rust-release-synthetic' `
    -ExePath $RustExePath `
    -Arguments @('--console', '--synthetic', '--duration-seconds', "$runWindow") `
    -SliceOutDir (Join-Path $resolvedOut 'rust-release')

# 3. Optional C# Release comparison run.
$csharpSlice = $null
if (-not [string]::IsNullOrWhiteSpace($CSharpExePath) -and (Test-Path -LiteralPath $CSharpExePath -PathType Leaf)) {
    $csharpSlice = Run-AgentComparisonSlice `
        -Label 'csharp-reference' `
        -ExePath $CSharpExePath `
        -Arguments @('--console', '--synthetic') `
        -SliceOutDir (Join-Path $resolvedOut 'csharp-reference')
}

$isFullSoak = ($DurationSeconds -ge 86400)
$report = [ordered]@{
    schema          = 'cordon-hive.benchmark-compare/v1'
    generatedAtUtc  = [DateTimeOffset]::UtcNow.ToString('o')
    durationSeconds = $DurationSeconds
    intervalSeconds = $IntervalSeconds
    settleSeconds   = $SettleSeconds
    isFull24hSoak   = $isFullSoak
    note            = if ($isFullSoak) {
        'Completed >= 24h benchmark run.'
    } else {
        'Short synthetic smoke run verifying harness execution and instantaneous resource footprint only; V49 requires >= 24h idle/workload soak and 7-day pilot comparison on clean lab hardware.'
    }
    provisionalTargets = [ordered]@{
        idlePrivateWorkingSetMiB = 30.0
        meanIdleCpuPercent       = 0.1
    }
    noAgentControl = [ordered]@{
        machineCpuMeanPercent = $noAgentSummary.metrics.machineCpuPercent.mean
        machineCpuP95Percent  = $noAgentSummary.metrics.machineCpuPercent.p95
        okSamples             = $noAgentSummary.metadata.okSamples
    }
    rustAgent       = $rustSlice
    csharpAgent     = $csharpSlice
}

$jsonOut = Join-Path $resolvedOut 'comparison-report.json'
$mdOut = Join-Path $resolvedOut 'comparison-report.md'
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $jsonOut -Encoding UTF8

$md = @(
    "# Cordon Hive Agent Benchmark Comparison",
    "",
    "- **Generated (UTC):** $($report.generatedAtUtc)",
    "- **Window:** Settle=${SettleSeconds}s, SampleDuration=${DurationSeconds}s, Interval=${IntervalSeconds}s (Full >=24h soak: $isFullSoak)",
    "- **Note:** $($report.note)",
    "",
    "| Subject | Binary Size (MiB) | Private WS Mean (MiB) | Private WS P95 (MiB) | Private Bytes Mean (MiB) | Process CPU Mean (%) | Handles Mean | Threads Mean |",
    "|---|---|---|---|---|---|---|---|",
    "| NoAgent Control | n/a | n/a | n/a | n/a | n/a (Machine CPU mean: $($report.noAgentControl.machineCpuMeanPercent)%) | n/a | n/a |",
    "| Rust Release (`hive-agent.exe`) | $($rustSlice.binarySizeMiB) | $($rustSlice.privateWorkingSetMiB) | $($rustSlice.privateWorkingSetP95MiB) | $($rustSlice.privateBytesMiB) | $($rustSlice.processCpuMeanPercent) | $($rustSlice.handleCountMean) | $($rustSlice.threadCountMean) |"
)
if ($null -ne $csharpSlice) {
    $md += "| C# Reference (`Hive.Agent.exe`) | $($csharpSlice.binarySizeMiB) | $($csharpSlice.privateWorkingSetMiB) | $($csharpSlice.privateWorkingSetP95MiB) | $($csharpSlice.privateBytesMiB) | $($csharpSlice.processCpuMeanPercent) | $($csharpSlice.handleCountMean) | $($csharpSlice.threadCountMean) |"
}
$md | Set-Content -LiteralPath $mdOut -Encoding UTF8

Write-Host "Comparison report complete -> $resolvedOut"
