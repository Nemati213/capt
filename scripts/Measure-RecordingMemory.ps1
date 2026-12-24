# Measure a running Capt and its recognition worker from outside while the user records (stage 15.3).
# Only process counters and the size of the WAV file are read. Audio and transcripts are never opened for their content.
#
# Start Capt, run this script, then record as usual. It stops by itself after the recording and its final pass.
[CmdletBinding()]
param(
    [ValidateRange(1, 60)] [int] $IntervalSeconds = 5,
    # Upper limit for the whole run, including the time before the recording and the final pass.
    [ValidateRange(0.1, 720)] [double] $MaxMinutes = 45,
    # How long to watch Capt after the worker has gone, to see what memory it gives back.
    [ValidateRange(0, 3600)] [int] $SettleSeconds = 60,
    [string] $OutputDirectory = (Join-Path (Split-Path $PSScriptRoot) 'TestResults\recording-memory')
)

$ErrorActionPreference = 'Stop'
# Decimal points in the CSV files whatever the language of Windows is.
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture

if (!('CaptMeasure.Memory' -as [type])) {
    Add-Type -Namespace CaptMeasure -Name Memory -MemberDefinition @'
[StructLayout(LayoutKind.Sequential)]
public struct Counters
{
    public uint Size, PageFaultCount;
    public UIntPtr PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool, PeakNonPagedPool, NonPagedPool,
        Pagefile, PeakPagefile, PrivateBytes, PrivateWorkingSet;
    public ulong SharedCommit;
}

[DllImport("kernel32.dll", SetLastError = true)]
private static extern bool K32GetProcessMemoryInfo(IntPtr process, out Counters counters, uint size);

public static Counters Read(IntPtr process)
{
    Counters counters;
    if (!K32GetProcessMemoryInfo(process, out counters, (uint)Marshal.SizeOf(typeof(Counters))))
        throw new System.ComponentModel.Win32Exception();
    return counters;
}
'@
}

function Get-CaptCommand([int] $Id) {
    Get-CimInstance Win32_Process -Filter "ProcessId=$Id" -Property ProcessId, ParentProcessId, CommandLine
}

# Listing the instances takes seconds, reading a known one takes milliseconds.
# So the adapters are listed once and the instance names for each process are built from them.
function Get-GpuAdapters {
    try {
        $category = New-Object Diagnostics.PerformanceCounterCategory 'GPU Process Memory'
        @($category.GetInstanceNames() | ForEach-Object { $_ -replace '^pid_\d+_', '' } | Sort-Object -Unique)
    }
    catch {
        Write-Warning "GPU memory is not available: $($_.Exception.Message)"
        @()
    }
}

$gpuCounters = @{}
function Read-Gpu([int] $Id, [string] $Counter) {
    if (!$adapters) { return $null }
    $sum = 0.0
    foreach ($adapter in $adapters) {
        $key = "$Id|$adapter|$Counter"
        try {
            if (!$gpuCounters[$key]) {
                $gpuCounters[$key] = New-Object Diagnostics.PerformanceCounter 'GPU Process Memory', $Counter, "pid_${Id}_$adapter", $true
            }
            $sum += $gpuCounters[$key].NextValue()
        }
        catch {
            $gpuCounters.Remove($key)
            # No such instance: the process does not use this adapter, or does not use it yet.
            if ($_.Exception.GetBaseException() -isnot [InvalidOperationException]) { throw }
        }
    }
    $sum
}

function ConvertTo-MB($Bytes) {
    if ($null -ne $Bytes) { [math]::Round([double]$Bytes / 1MB, 1) }
}

function Read-Process([Diagnostics.Process] $Process) {
    try {
        $memory = [CaptMeasure.Memory]::Read($Process.Handle)
        $shared = Read-Gpu $Process.Id 'Shared Usage'
        if ($null -ne $shared) { $shared += Read-Gpu $Process.Id 'Dedicated Usage' }
        [pscustomobject]@{
            PrivateMB   = ConvertTo-MB $memory.PrivateBytes.ToUInt64()
            PrivateWsMB = ConvertTo-MB $memory.PrivateWorkingSet.ToUInt64()
            WsMB        = ConvertTo-MB $memory.WorkingSet.ToUInt64()
            GpuSharedMB = ConvertTo-MB $shared
            GpuLocalMB  = ConvertTo-MB (Read-Gpu $Process.Id 'Local Usage')
            Cpu         = $Process.TotalProcessorTime.TotalSeconds
            Handles     = $Process.HandleCount
        }
    }
    catch {
        # The process ended between listing and reading.
        $null
    }
}

# The directory entry of an open file is updated late, so ask the file itself.
function Get-WavLength([string] $Path) {
    try {
        $stream = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite, Delete')
        try { $stream.Length } finally { $stream.Dispose() }
    }
    catch { $null }
}

# Growth per ten minutes by least squares. The first minute is left out: buffers and the model still settle.
function Get-Growth($Rows, [string] $Column) {
    if ($Rows.Count -eq 0) { return $null }
    $from = $Rows[0].Seconds + 60
    $points = @($Rows | Where-Object { $_.Seconds -ge $from -and $null -ne $_.$Column })
    if ($points.Count -lt 12) { return $null }
    $x = ($points | Measure-Object Seconds -Average).Average
    $y = ($points | Measure-Object $Column -Average).Average
    $top = 0.0; $bottom = 0.0
    foreach ($point in $points) {
        $top += ($point.Seconds - $x) * ($point.$Column - $y)
        $bottom += [math]::Pow($point.Seconds - $x, 2)
    }
    if ($bottom -eq 0) { return $null }
    [math]::Round($top / $bottom * 600, 1)
}

$running = @(Get-Process Capt -ErrorAction SilentlyContinue)
$main = @($running | Where-Object { (Get-CaptCommand $_.Id).CommandLine -notlike '*--speech-worker*' })
if ($main.Count -ne 1) { throw "Expected one running Capt, found $($main.Count). Start Capt and run the script again." }
$mainId = $main[0].Id
$version = $main[0].MainModule.FileVersionInfo.FileVersion
$recordings = Join-Path ([Environment]::GetFolderPath('MyMusic')) 'Capt'

Write-Host "Capt $version, process $mainId, running since $($main[0].StartTime.ToString('HH:mm:ss'))."
$adapters = @(Get-GpuAdapters)
$null = New-Item -ItemType Directory -Force $OutputDirectory
$csv = Join-Path $OutputDirectory "$(Get-Date -Format 'yyyy-MM-dd_HH-mm-ss').csv"
Write-Host "Measuring every $IntervalSeconds s. Start the recording now. Ctrl+C stops early and keeps the results."

$rows = New-Object Collections.Generic.List[object]
$other = @{}            # Capt processes that are not a worker of this Capt
$workers = New-Object Collections.Generic.List[int]
$previous = @{}
$since = Get-Date       # recordings older than this are not ours
$wav = $null; $wavLength = $null; $finished = $null; $recorded = $false; $goneAt = $null
$clock = [Diagnostics.Stopwatch]::StartNew()
$next = 0.0
$reason = 'time limit'

try {
    while ($clock.Elapsed.TotalMinutes -lt $MaxMinutes) {
        $now = $clock.Elapsed.TotalSeconds
        $processes = @(Get-Process Capt -ErrorAction SilentlyContinue)
        $app = $processes | Where-Object Id -eq $mainId
        if (!$app) { $reason = 'Capt was closed'; break }

        $worker = $null
        foreach ($process in $processes) {
            if ($process.Id -eq $mainId -or $other[$process.Id]) { continue }
            if (!$workers.Contains($process.Id)) {
                $command = Get-CaptCommand $process.Id
                if (!$command) { continue }
                if ($command.ParentProcessId -ne $mainId -or $command.CommandLine -notlike '*--speech-worker*') {
                    $other[$process.Id] = $true
                    continue
                }
                $workers.Add($process.Id)
                # The script may have been started in the middle of a recording.
                if ($process.StartTime -lt $since) { $since = $process.StartTime }
            }
            $worker = $process
        }

        # The WAV grows during the whole recording, silence included, even while a crashed worker is away.
        $newest = Get-ChildItem -LiteralPath $recordings -Filter *.wav -ErrorAction SilentlyContinue |
            Where-Object CreationTime -ge $since | Sort-Object CreationTime | Select-Object -Last 1 -ExpandProperty FullName
        if ($newest -ne $wav) { $wav = $newest; $wavLength = $null }
        $length = if ($wav) { Get-WavLength $wav }
        $growing = $null -ne $length -and ($null -eq $wavLength -or $length -gt $wavLength)
        $wavLength = $length

        if ($growing) { $phase = 'recording'; $recorded = $true }
        elseif ($worker -and (!$wav -or $wav -eq $finished)) { $phase = 'loading' }
        elseif ($worker) { $phase = 'final pass' }
        elseif ($recorded) { $phase = 'after'; $finished = $wav }
        else { $phase = 'before' }
        if ($phase -ne 'after') { $goneAt = $null } elseif ($null -eq $goneAt) { $goneAt = $now }

        $values = @{}
        foreach ($item in @(@('App', $app), @('Worker', $worker))) {
            $name, $process = $item
            $reading = if ($process) { Read-Process $process }
            $values[$name] = $reading
            $cpu = $null
            if ($reading) {
                $last = $previous[$process.Id]
                if ($last) { $cpu = [math]::Round(($reading.Cpu - $last.Cpu) / ($now - $last.At) * 100, 1) }
                $previous[$process.Id] = @{ Cpu = $reading.Cpu; At = $now }
            }
            $values["${name}Cpu"] = $cpu
        }
        # 48 kHz, stereo, 32-bit float after a short header.
        $audio = if ($null -ne $length) { [math]::Round([math]::Max(0, $length - 44) / 384000, 1) }
        $row = [pscustomobject][ordered]@{
            Time              = (Get-Date).ToString('HH:mm:ss')
            Seconds           = [math]::Round($now, 1)
            Phase             = $phase
            AudioSeconds      = $audio
            AppPrivateMB      = $values.App.PrivateMB
            AppPrivateWsMB    = $values.App.PrivateWsMB
            AppWsMB           = $values.App.WsMB
            AppGpuSharedMB    = $values.App.GpuSharedMB
            AppGpuLocalMB     = $values.App.GpuLocalMB
            AppCpu            = $values.AppCpu
            AppHandles        = $values.App.Handles
            WorkerId          = $worker.Id
            WorkerPrivateMB   = $values.Worker.PrivateMB
            WorkerPrivateWsMB = $values.Worker.PrivateWsMB
            WorkerWsMB        = $values.Worker.WsMB
            WorkerGpuSharedMB = $values.Worker.GpuSharedMB
            WorkerGpuLocalMB  = $values.Worker.GpuLocalMB
            WorkerCpu         = $values.WorkerCpu
            WorkerHandles     = $values.Worker.Handles
        }
        $rows.Add($row)
        # Written row by row, so that an interrupted run keeps its data.
        $row | Export-Csv -LiteralPath $csv -Append -NoTypeInformation -Encoding UTF8
        Write-Host ("{0}  {1,-10} audio {2,6} s | Capt {3,6} MB, GPU {4,6} MB | worker {5,6} MB, GPU {6,6} MB" -f
            $row.Time, $row.Phase, $row.AudioSeconds, $row.AppPrivateMB, $row.AppGpuSharedMB, $row.WorkerPrivateMB, $row.WorkerGpuSharedMB)

        if ($null -ne $goneAt -and $now - $goneAt -ge $SettleSeconds) { $reason = 'recording finished'; break }
        $next += $IntervalSeconds
        $wait = $next - $clock.Elapsed.TotalSeconds
        if ($wait -gt 0) { Start-Sleep -Milliseconds ([int]($wait * 1000)) } else { $next = $clock.Elapsed.TotalSeconds }
    }
}
finally {
    foreach ($counter in $gpuCounters.Values) { $counter.Dispose() }
    if ($rows.Count) {
        $columns = 'AppPrivateMB', 'AppPrivateWsMB', 'AppGpuSharedMB', 'AppGpuLocalMB', 'AppCpu', 'AppHandles',
            'WorkerPrivateMB', 'WorkerPrivateWsMB', 'WorkerGpuSharedMB', 'WorkerGpuLocalMB', 'WorkerCpu', 'WorkerHandles'
        $summary = foreach ($name in 'before', 'loading', 'recording', 'final pass', 'after') {
            $part = @($rows | Where-Object Phase -eq $name)
            foreach ($column in $columns) {
                $set = @($part | ForEach-Object { $_.$column } | Where-Object { $null -ne $_ })
                if ($set.Count -eq 0) { continue }
                $sorted = @($set | Sort-Object)
                $growth = if ($name -eq 'recording') { Get-Growth $part $column }
                [pscustomobject][ordered]@{
                    Phase       = $name
                    Value       = $column
                    Samples     = $set.Count
                    First       = $set[0]
                    Median      = $sorted[[int][math]::Floor(($sorted.Count - 1) / 2)]
                    Max         = $sorted[-1]
                    Last        = $set[-1]
                    Per10Min    = $growth
                }
            }
        }
        $summaryFile = [IO.Path]::ChangeExtension($csv, '.summary.csv')
        $summary | Export-Csv -LiteralPath $summaryFile -NoTypeInformation -Encoding UTF8
        $summary | Format-Table -AutoSize | Out-String -Width 160 | Write-Host
        $longest = ($rows | Measure-Object AudioSeconds -Maximum).Maximum
        Write-Host "Stopped: $reason. Audio $longest s, workers started $($workers.Count)."
        if ($workers.Count -gt 1) { Write-Warning 'More than one worker: it crashed and restarted, or something else started it.' }
        Write-Host "Samples: $csv"
        Write-Host "Summary: $summaryFile"
    }
}
