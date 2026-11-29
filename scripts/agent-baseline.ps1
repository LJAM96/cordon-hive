[CmdletBinding()]
param(
    [ValidateSet('NoAgent', 'Process')]
    [string]$Mode = 'Process',

    [string]$ProcessName = 'Hive.Agent',

    [ValidateRange(1, 604800)]
    [int]$DurationSeconds = 600,

    [ValidateRange(1, 3600)]
    [int]$IntervalSeconds = 5,

    [ValidateRange(0, 86400)]
    [int]$SettleSeconds = 60,

    [string]$Label = '',

    [string]$OutputDirectory = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss')
    $OutputDirectory = Join-Path $repoRoot ("artifacts\agent-baseline\{0}-{1}" -f $stamp, $Mode)
}
elseif (-not [System.IO.Path]::IsPathRooted($OutputDirectory)) {
    $OutputDirectory = Join-Path $repoRoot $OutputDirectory
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

function Get-RepoMetadata {
    param([string]$Root)
    $commit = 'unknown'
    $dirty = $null
    try {
        $commitOut = & git -C $Root rev-parse HEAD 2>$null
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($commitOut)) {
            $commit = $commitOut.Trim()
        }
        $porcelain = & git -C $Root status --porcelain 2>$null
        if ($LASTEXITCODE -eq 0) {
            $dirty = -not [string]::IsNullOrWhiteSpace(($porcelain -join "`n"))
        }
    }
    catch {
        # Best effort if git unavailable
    }

    return [PSCustomObject]@{
        Commit = $commit
        Dirty  = $dirty
    }
}

function Get-MachineCpuPercent {
    param([ref]$Notes)
    try {
        $sample = Get-Counter '\Processor(_Total)\% Processor Time' -ErrorAction Stop
        $val = $sample.CounterSamples | Select-Object -First 1 -ExpandProperty CookedValue
        if ($null -ne $val) {
            return [Math]::Round([double]$val, 4)
        }
    }
    catch {
        $note = 'Machine CPU Get-Counter unavailable; used Win32_PerfFormattedData_PerfOS_Processor fallback.'
        if ($Notes.Value -notcontains $note) {
            $Notes.Value += $note
        }
    }

    try {
        $osProc = Get-CimInstance -ClassName Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'" -ErrorAction Stop | Select-Object -First 1
        if ($null -ne $osProc -and $null -ne $osProc.PercentProcessorTime) {
            return [Math]::Round([double]$osProc.PercentProcessorTime, 4)
        }
    }
    catch {
        $note = 'Machine CPU fallback Win32_PerfFormattedData_PerfOS_Processor unavailable.'
        if ($Notes.Value -notcontains $note) {
            $Notes.Value += $note
        }
    }

    return $null
}

function Get-Percentile {
    param(
        [double[]]$SortedValues,
        [double]$Percentile
    )
    if ($null -eq $SortedValues -or $SortedValues.Count -eq 0) {
        return $null
    }
    if ($SortedValues.Count -eq 1) {
        return $SortedValues[0]
    }
    $rank = ($Percentile / 100.0) * ($SortedValues.Count - 1)
    $low = [int][Math]::Floor($rank)
    $high = [int][Math]::Ceiling($rank)
    $frac = $rank - $low
    return $SortedValues[$low] + (($SortedValues[$high] - $SortedValues[$low]) * $frac)
}

function Compute-MetricStats {
    param(
        [object[]]$Values,
        [int]$TotalSamples
    )
    $numeric = @(
        $Values |
            Where-Object { $null -ne $_ -and -not ($_ -is [string] -and $_ -eq '') } |
            ForEach-Object { [double]$_ }
    )
    $count = $numeric.Count
    $missing = $TotalSamples - $count

    if ($count -eq 0) {
        return [ordered]@{
            count   = 0
            missing = $missing
            mean    = $null
            p50     = $null
            p95     = $null
            max     = $null
            stdev   = $null
        }
    }

    $sorted = [double[]]($numeric | Sort-Object)
    $sum = 0.0
    foreach ($v in $sorted) {
        $sum += $v
    }
    $mean = $sum / $count

    $sqDiff = 0.0
    foreach ($v in $sorted) {
        $d = $v - $mean
        $sqDiff += ($d * $d)
    }
    $stdev = if ($count -gt 1) { [Math]::Sqrt($sqDiff / ($count - 1)) } else { 0.0 }

    return [ordered]@{
        count   = $count
        missing = $missing
        mean    = [Math]::Round($mean, 4)
        p50     = [Math]::Round((Get-Percentile -SortedValues $sorted -Percentile 50), 4)
        p95     = [Math]::Round((Get-Percentile -SortedValues $sorted -Percentile 95), 4)
        max     = [Math]::Round($sorted[$sorted.Count - 1], 4)
        stdev   = [Math]::Round($stdev, 4)
    }
}

$logicalCpus = [Math]::Max(1, [Environment]::ProcessorCount)
$osCim = $null
try {
    $osCim = Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction SilentlyContinue | Select-Object -First 1
}
catch {
}

$repoMeta = Get-RepoMetadata -Root $repoRoot
$notes = New-Object System.Collections.Generic.List[string]

Write-Host ("Baseline mode={0}, process={1}, settle={2}s, duration={3}s, interval={4}s" -f $Mode, $ProcessName, $SettleSeconds, $DurationSeconds, $IntervalSeconds)
if ($SettleSeconds -gt 0) {
    Write-Host ("Settling for {0}s before sampling..." -f $SettleSeconds)
    Start-Sleep -Seconds $SettleSeconds
}

$startUtc = (Get-Date).ToUniversalTime()
$deadline = $startUtc.AddSeconds($DurationSeconds)

$samples = New-Object System.Collections.Generic.List[object]
$prevCpuTime = $null
$prevWallUtc = $null
$prevPid = $null
$capturedProcessPath = $null
$capturedProcessVersion = $null

$sampleIndex = 0
while ($true) {
    $nowUtc = (Get-Date).ToUniversalTime()
    $sampleIndex++

    $notesArr = $notes.ToArray()
    $machineCpu = Get-MachineCpuPercent -Notes ([ref]$notesArr)
    foreach ($n in $notesArr) {
        if (-not $notes.Contains($n)) { $notes.Add($n) }
    }

    if ($Mode -eq 'NoAgent') {
        $status = if ($null -ne $machineCpu) { 'Ok' } else { 'Missing' }
        $missingReason = if ($null -ne $machineCpu) { '' } else { 'MachineCpuCounterUnavailable' }
        $samples.Add([PSCustomObject][ordered]@{
            SampleIndex            = $sampleIndex
            TimestampUtc           = $nowUtc.ToString('O')
            Mode                   = $Mode
            Status                 = $status
            MissingReason          = $missingReason
            ProcessId              = ''
            MachineCpuPercent      = $machineCpu
            ProcessCpuPercent      = ''
            WorkingSetBytes        = ''
            PrivateBytes           = ''
            PrivateWorkingSetBytes = ''
            HandleCount            = ''
            ThreadCount            = ''
            IoReadBytes            = ''
            IoWriteBytes           = ''
        })
    }
    else {
        $procs = @(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue)
        if ($procs.Count -eq 0) {
            $prevCpuTime = $null
            $prevWallUtc = $null
            $prevPid = $null
            $samples.Add([PSCustomObject][ordered]@{
                SampleIndex            = $sampleIndex
                TimestampUtc           = $nowUtc.ToString('O')
                Mode                   = $Mode
                Status                 = 'Missing'
                MissingReason          = 'ProcessNotFound'
                ProcessId              = ''
                MachineCpuPercent      = $machineCpu
                ProcessCpuPercent      = ''
                WorkingSetBytes        = ''
                PrivateBytes           = ''
                PrivateWorkingSetBytes = ''
                HandleCount            = ''
                ThreadCount            = ''
                IoReadBytes            = ''
                IoWriteBytes           = ''
            })
        }
        else {
            # Prefer highest working set if multiple instances exist (e.g. explorer), and note it once.
            if ($procs.Count -gt 1) {
                $multiNote = ("Multiple processes named '{0}' found ({1}); tracking PID with largest WorkingSet64." -f $ProcessName, $procs.Count)
                if (-not $notes.Contains($multiNote)) { $notes.Add($multiNote) }
                $proc = $procs | Sort-Object -Property WorkingSet64 -Descending | Select-Object -First 1
            }
            else {
                $proc = $procs[0]
            }

            try {
                $proc.Refresh()
                $procId = $proc.Id
                if ($null -eq $capturedProcessPath) {
                    try { $capturedProcessPath = $proc.MainModule.FileName } catch {}
                    try { $capturedProcessVersion = $proc.MainModule.FileVersionInfo.FileVersion } catch {}
                }

                $wsBytes = [double]$proc.WorkingSet64
                $privBytes = [double]$proc.PrivateMemorySize64
                $handles = [double]$proc.HandleCount
                $threads = [double]$proc.Threads.Count
                $cpuTotal = $proc.TotalProcessorTime

                $procCpuPct = $null
                if ($null -ne $prevCpuTime -and $null -ne $prevWallUtc -and $prevPid -eq $procId) {
                    $wallSec = ($nowUtc - $prevWallUtc).TotalSeconds
                    if ($wallSec -gt 0.0) {
                        $deltaCpuSec = ($cpuTotal - $prevCpuTime).TotalSeconds
                        $procCpuPct = [Math]::Round([Math]::Max(0.0, ($deltaCpuSec / ($wallSec * $logicalCpus)) * 100.0), 4)
                    }
                }
                else {
                    $firstCpuNote = 'First sample for a PID has null ProcessCpuPercent because CPU delta requires two samples.'
                    if (-not $notes.Contains($firstCpuNote)) { $notes.Add($firstCpuNote) }
                }
                $prevCpuTime = $cpuTotal
                $prevWallUtc = $nowUtc
                $prevPid = $procId

                $privWsBytes = $null
                $ioRead = $null
                $ioWrite = $null
                try {
                    $rawPerf = Get-CimInstance -ClassName Win32_PerfRawData_PerfProc_Process -Filter ("IDProcess = {0}" -f $procId) -Property IDProcess,WorkingSetPrivate,IOReadBytesPersec,IOWriteBytesPersec -ErrorAction Stop | Select-Object -First 1
                    if ($null -ne $rawPerf) {
                        if ($null -ne $rawPerf.WorkingSetPrivate) { $privWsBytes = [double]$rawPerf.WorkingSetPrivate }
                        if ($null -ne $rawPerf.IOReadBytesPersec) { $ioRead = [double]$rawPerf.IOReadBytesPersec }
                        if ($null -ne $rawPerf.IOWriteBytesPersec) { $ioWrite = [double]$rawPerf.IOWriteBytesPersec }
                    }
                }
                catch {
                    $perfNote = 'Win32_PerfRawData_PerfProc_Process (WorkingSetPrivate/IO) unavailable on at least one sample.'
                    if (-not $notes.Contains($perfNote)) { $notes.Add($perfNote) }
                }

                $samples.Add([PSCustomObject][ordered]@{
                    SampleIndex            = $sampleIndex
                    TimestampUtc           = $nowUtc.ToString('O')
                    Mode                   = $Mode
                    Status                 = 'Ok'
                    MissingReason          = ''
                    ProcessId              = $procId
                    MachineCpuPercent      = $machineCpu
                    ProcessCpuPercent      = $procCpuPct
                    WorkingSetBytes        = $wsBytes
                    PrivateBytes           = $privBytes
                    PrivateWorkingSetBytes = $privWsBytes
                    HandleCount            = $handles
                    ThreadCount            = $threads
                    IoReadBytes            = $ioRead
                    IoWriteBytes           = $ioWrite
                })
            }
            catch {
                $prevCpuTime = $null
                $prevWallUtc = $null
                $prevPid = $null
                $samples.Add([PSCustomObject][ordered]@{
                    SampleIndex            = $sampleIndex
                    TimestampUtc           = $nowUtc.ToString('O')
                    Mode                   = $Mode
                    Status                 = 'Missing'
                    MissingReason          = ("ProcessAccessError: {0}" -f $_.Exception.Message)
                    ProcessId              = ''
                    MachineCpuPercent      = $machineCpu
                    ProcessCpuPercent      = ''
                    WorkingSetBytes        = ''
                    PrivateBytes           = ''
                    PrivateWorkingSetBytes = ''
                    HandleCount            = ''
                    ThreadCount            = ''
                    IoReadBytes            = ''
                    IoWriteBytes           = ''
                })
            }
        }
    }

    $nextTick = $startUtc.AddSeconds($sampleIndex * $IntervalSeconds)
    if ($nextTick -gt $deadline) {
        break
    }

    $sleepMs = [int][Math]::Ceiling(($nextTick - (Get-Date).ToUniversalTime()).TotalMilliseconds)
    if ($sleepMs -gt 0) {
        Start-Sleep -Milliseconds $sleepMs
    }
}

$endUtc = (Get-Date).ToUniversalTime()
$csvPath = Join-Path $OutputDirectory 'samples.csv'
$summaryPath = Join-Path $OutputDirectory 'summary.json'

$samples | Export-Csv -Path $csvPath -NoTypeInformation -Encoding UTF8

$totalCount = $samples.Count
$metrics = [ordered]@{
    machineCpuPercent = Compute-MetricStats -Values ($samples | ForEach-Object { $_.MachineCpuPercent }) -TotalSamples $totalCount
}

if ($Mode -eq 'Process') {
    $metrics['workingSetBytes'] = Compute-MetricStats -Values ($samples | ForEach-Object { $_.WorkingSetBytes }) -TotalSamples $totalCount
    $metrics['privateBytes'] = Compute-MetricStats -Values ($samples | ForEach-Object { $_.PrivateBytes }) -TotalSamples $totalCount
    $metrics['privateWorkingSetBytes'] = Compute-MetricStats -Values ($samples | ForEach-Object { $_.PrivateWorkingSetBytes }) -TotalSamples $totalCount
    $metrics['processCpuPercent'] = Compute-MetricStats -Values ($samples | ForEach-Object { $_.ProcessCpuPercent }) -TotalSamples $totalCount
    $metrics['handleCount'] = Compute-MetricStats -Values ($samples | ForEach-Object { $_.HandleCount }) -TotalSamples $totalCount
    $metrics['threadCount'] = Compute-MetricStats -Values ($samples | ForEach-Object { $_.ThreadCount }) -TotalSamples $totalCount
    $metrics['ioReadBytes'] = Compute-MetricStats -Values ($samples | ForEach-Object { $_.IoReadBytes }) -TotalSamples $totalCount
    $metrics['ioWriteBytes'] = Compute-MetricStats -Values ($samples | ForEach-Object { $_.IoWriteBytes }) -TotalSamples $totalCount
}

$summary = [ordered]@{
    metadata = [ordered]@{
        gitCommit         = $repoMeta.Commit
        gitDirty          = $repoMeta.Dirty
        osCaption         = if ($null -ne $osCim) { $osCim.Caption } else { [System.Runtime.InteropServices.RuntimeInformation]::OSDescription }
        osBuild           = if ($null -ne $osCim) { $osCim.BuildNumber } else { $null }
        logicalCpus       = $logicalCpus
        powerShellVersion = $PSVersionTable.PSVersion.ToString()
        mode              = $Mode
        label             = $Label
        processName       = if ($Mode -eq 'Process') { $ProcessName } else { $null }
        processPath       = $capturedProcessPath
        processVersion    = $capturedProcessVersion
        startUtc          = $startUtc.ToString('O')
        endUtc            = $endUtc.ToString('O')
        durationSeconds   = $DurationSeconds
        intervalSeconds   = $IntervalSeconds
        settleSeconds     = $SettleSeconds
        totalSamples      = $totalCount
        okSamples         = @($samples | Where-Object { $_.Status -eq 'Ok' }).Count
        missingSamples    = @($samples | Where-Object { $_.Status -eq 'Missing' }).Count
        notes             = @($notes)
    }
    metrics  = $metrics
}

$summaryJson = $summary | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText($summaryPath, $summaryJson + "`n", (New-Object System.Text.UTF8Encoding($false)))

Write-Host ("Baseline complete -> {0}" -f $OutputDirectory)
Write-Host ("  Samples: {0}/{1} Ok; Machine CPU mean={2}% p95={3}%" -f `
    $summary.metadata.okSamples, $totalCount, $metrics.machineCpuPercent.mean, $metrics.machineCpuPercent.p95)
if ($Mode -eq 'Process') {
    $cpuStr = if ($null -ne $metrics.processCpuPercent.mean) { "{0}%" -f $metrics.processCpuPercent.mean } else { 'n/a' }
    $pwsMeanMiB = if ($null -ne $metrics.privateWorkingSetBytes.mean) { "{0} MiB" -f [Math]::Round($metrics.privateWorkingSetBytes.mean / 1MB, 2) } else { 'n/a' }
    $handlesStr = if ($null -ne $metrics.handleCount.mean) { [string]$metrics.handleCount.mean } else { 'n/a' }
    Write-Host ("  Process '{0}': CPU mean={1}, PrivateWS mean={2}, Handles mean={3}" -f `
        $ProcessName, $cpuStr, $pwsMeanMiB, $handlesStr)
}
