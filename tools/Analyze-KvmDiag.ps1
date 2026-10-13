#Requires -Version 7.0
<#
.SYNOPSIS
Summarises an otak-kvm diagnostics log (diag-*.jsonl) and flags anomalies.

.DESCRIPTION
Streams the file line by line (one line in memory at a time; the service may
still be writing it), keeps only the events it needs and prints:
anomalies, per-peer session timeline, reconnect loops, power and network
events, switch decisions and refusals, ownership timeline, send failures,
health trend.
See docs/LOGGING.md for the EventId catalogue and what each flag means.

.EXAMPLE
pwsh -NoProfile -File tools/Analyze-KvmDiag.ps1 -Path C:\ProgramData\otak-kvm\logs -Since 2h
#>
[CmdletBinding()]
param(
    # A diag-*.jsonl file, or a directory holding them (default: %ProgramData%\otak-kvm\logs).
    [string]$Path,

    # Ignore lines before this: a date-time ("2026-10-07 22:00") or an age before now (90s, 30m, 2h, 1d).
    [string]$Since,

    # How long the cursor may stay on a machine whose session dropped before OwnerDroppedWithoutReturn is flagged.
    [ValidateRange(0, 3600)][double]$OwnerDropWindowSeconds = 2,

    # Refusals of one switch (same target and reason) that count as "repeated".
    [ValidateRange(1, 1000000)][int]$RefusalThreshold = 5,

    # Longest list printed per section.
    [ValidateRange(5, 100000)][int]$MaxRows = 60,

    [switch]$Help
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[System.Threading.Thread]::CurrentThread.CurrentCulture = [System.Globalization.CultureInfo]::InvariantCulture

$usage = @'
Analyze-KvmDiag.ps1 - summarise an otak-kvm diagnostics log and flag anomalies

  pwsh -NoProfile -File tools/Analyze-KvmDiag.ps1 [-Path <file|dir>] [-Since <when>] [options]

  -Path <file|dir>          diag-*.jsonl file, or a directory holding them
                            (default %ProgramData%\otak-kvm\logs, oldest file first)
  -Since <when>             only lines at or after this: a date-time ("2026-10-07 22:00")
                            or an age before now (90s, 30m, 2h, 1d)
  -OwnerDropWindowSeconds   grace for the cursor to return after its owner drops (default 2)
  -RefusalThreshold         refusals of one switch counted as "repeated" (default 5)
  -MaxRows                  longest list printed per section (default 60)
  -Help                     this text

Flags: OwnerDroppedWithoutReturn, ReconnectLoopFaulted, ReconnectLoopStoppedEarly,
ReconnectLoopStalled, RepeatedRefusals, DuplicateLiveSessions.  Details: docs/LOGGING.md
'@

if ($Help) {
    Write-Output $usage
    return
}

class DiagEvent {
    [DateTimeOffset]$T
    [int]$Id
    [string]$Level
    [string]$Msg
    [string]$Ex
    [hashtable]$P
}

# ---------------------------------------------------------------- input

function ConvertTo-SinceTime([string]$text) {
    if ($text -match '^\s*(\d+(?:\.\d+)?)\s*([smhd])\s*$') {
        $n = [double]$Matches[1]
        $span = switch ($Matches[2]) {
            's' { [TimeSpan]::FromSeconds($n) }
            'm' { [TimeSpan]::FromMinutes($n) }
            'h' { [TimeSpan]::FromHours($n) }
            'd' { [TimeSpan]::FromDays($n) }
        }
        return [DateTimeOffset]::Now - $span
    }

    $t = [DateTimeOffset]::MinValue
    if ([DateTimeOffset]::TryParse($text, [System.Globalization.CultureInfo]::InvariantCulture,
            [System.Globalization.DateTimeStyles]::AssumeLocal, [ref]$t)) {
        return $t
    }

    throw "Cannot understand -Since '$text'. Use a date-time or an age such as 90s, 30m, 2h, 1d."
}

# File.ReadLines streams, but opens with FileShare.Read and so fails on the file the service is
# still writing. Fall back to the same streaming read with FileShare.ReadWrite.
$sharedLinesSource = @'
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
namespace KvmDiag
{
    public sealed class SharedLines : IEnumerable<string>
    {
        private readonly string _path;
        public SharedLines(string path) { _path = path; }
        public IEnumerator<string> GetEnumerator()
        {
            using (var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8, true, 65536))
            {
                string line;
                while ((line = sr.ReadLine()) != null) { yield return line; }
            }
        }
        IEnumerator IEnumerable.GetEnumerator() { return GetEnumerator(); }
    }
}
'@

function Get-DiagLines([string]$file) {
    try {
        return , [System.IO.File]::ReadLines($file)
    }
    catch [System.IO.IOException] {
        if (-not ('KvmDiag.SharedLines' -as [type])) {
            Add-Type -TypeDefinition $sharedLinesSource
        }

        return , [KvmDiag.SharedLines]::new($file)
    }
}

function Read-Timestamp([string]$line) {
    # Lines start with {"Timestamp":"<ISO 8601 with offset>"
    $end = $line.IndexOf('"', 14)
    $t = [DateTimeOffset]::MinValue
    if ($end -gt 14 -and [DateTimeOffset]::TryParse($line.Substring(14, $end - 14),
            [System.Globalization.CultureInfo]::InvariantCulture,
            [System.Globalization.DateTimeStyles]::None, [ref]$t)) {
        return $t
    }

    return $null
}

if (-not $Path) {
    $Path = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'otak-kvm\logs'
}

if (Test-Path -LiteralPath $Path -PathType Container) {
    $files = [System.IO.Directory]::GetFiles((Resolve-Path -LiteralPath $Path).Path, 'diag-*.jsonl')
    [Array]::Sort($files, [StringComparer]::Ordinal)
}
elseif (Test-Path -LiteralPath $Path -PathType Leaf) {
    $files = @((Resolve-Path -LiteralPath $Path).Path)
}
else {
    $files = @()
}

if ($files.Count -eq 0) {
    Write-Output $usage
    Write-Output ''
    Write-Output "No diag-*.jsonl found at '$Path'."
    exit 2
}

$sinceTime = $null
if ($Since) {
    $sinceTime = ConvertTo-SinceTime $Since
    # A file last written before -Since cannot hold anything newer.
    $totalFiles = $files.Count
    $files = @($files | Where-Object { [System.IO.File]::GetLastWriteTimeUtc($_) -ge $sinceTime.UtcDateTime })
}

# Everything below this set is skipped by a cheap substring test, without parsing JSON.
$relevantIds = [System.Collections.Generic.HashSet[int]]::new([int[]](
        1001, 1003, 1005, 1007, 1008, 1009, 1010, 1013, 1014, 1015, 1016, 1017, 1018, 1021, 1022, 1028, 1029, 1030, 1031, 1032, 1033, 1034, 1035,
        2002, 2003, 2004, 2005, 2013, 2014, 3001, 3002, 3003, 3004, 3010, 3020, 3050, 3051, 3052, 3053, 3054, 4001, 4002, 4003, 5003, 9001, 9002, 9003, 9004, 9007))
$levelCounts = [ordered]@{ Verbose = 0; Debug = 0; Information = 0; Warning = 0; Error = 0; Fatal = 0 }
$events = [System.Collections.Generic.List[DiagEvent]]::new()
$totalLines = 0
$malformed = 0
$logStart = $null
$logEnd = $null

foreach ($file in $files) {
    $firstLine = $null
    $lastLine = $null
    foreach ($line in (Get-DiagLines $file)) {
        if ($line.Length -lt 30) { continue }
        if ($null -eq $firstLine) { $firstLine = $line }
        $lastLine = $line

        $stamp = $null
        if ($null -ne $sinceTime) {
            $stamp = Read-Timestamp $line
            if ($null -ne $stamp -and $stamp -lt $sinceTime) { continue }
        }

        $totalLines++
        $level = 'Information'
        $at = $line.IndexOf('"Level":"', 14, [Math]::Min(120, $line.Length - 14), [StringComparison]::Ordinal)
        if ($at -ge 0) {
            $levelEnd = $line.IndexOf('"', $at + 9)
            if ($levelEnd -gt $at) { $level = $line.Substring($at + 9, $levelEnd - $at - 9) }
        }

        if ($levelCounts.Contains($level)) { $levelCounts[$level]++ } else { $levelCounts[$level] = 1 }

        $id = 0
        $at = $line.IndexOf('"EventId":{"Id":', [StringComparison]::Ordinal)
        if ($at -ge 0) {
            $s = $at + 16
            $e = $s
            while ($e -lt $line.Length -and [char]::IsDigit($line[$e])) { $e++ }
            if ($e -gt $s) { $id = [int]$line.Substring($s, $e - $s) }
        }

        $isProblem = $level -eq 'Warning' -or $level -eq 'Error' -or $level -eq 'Fatal'
        if (-not $isProblem -and -not $relevantIds.Contains($id)) { continue }

        try {
            $obj = $line | ConvertFrom-Json -AsHashtable
            if ($null -eq $stamp) { $stamp = Read-Timestamp $line }
            if ($null -eq $stamp) { throw 'bad timestamp' }
            $ev = [DiagEvent]::new()
            $ev.T = $stamp
            $ev.Id = $id
            $ev.Level = $level
            $ev.Msg = [string]$obj['RenderedMessage']
            $ev.Ex = [string]$obj['Exception']
            $ev.P = if ($obj['Properties'] -is [hashtable]) { $obj['Properties'] } else { @{} }
            $events.Add($ev)
        }
        catch {
            $malformed++
        }
    }

    foreach ($pair in @(@($firstLine, $true), @($lastLine, $false))) {
        if ($null -eq $pair[0]) { continue }
        $t = Read-Timestamp $pair[0]
        if ($null -eq $t) { continue }
        if ($pair[1]) {
            if ($null -eq $logStart -or $t -lt $logStart) { $logStart = $t }
        }
        elseif ($null -eq $logEnd -or $t -gt $logEnd) {
            $logEnd = $t
        }
    }
}

if ($events.Count -eq 0 -and $totalLines -eq 0) {
    if ($sinceTime) {
        Write-Output "No log lines at or after $sinceTime in '$Path' ($($totalFiles - $files.Count) of $totalFiles file(s) were last written before that)."
    }
    else {
        Write-Output "No log lines found in $($files.Count) file(s) at '$Path'."
    }
    return
}

$ordered = @($events | Sort-Object -Property T -Stable)
if ($null -eq $logEnd -and $ordered.Count -gt 0) { $logEnd = $ordered[-1].T }
if ($null -eq $logStart -and $ordered.Count -gt 0) { $logStart = $ordered[0].T }

# ---------------------------------------------------------------- helpers

function Format-Time($t) { if ($null -eq $t) { '-' } else { $t.ToString('MM-dd HH:mm:ss.fff') } }

function Format-Span([TimeSpan]$s) {
    if ($s.TotalSeconds -lt 10) { return ('{0:0.0}s' -f $s.TotalSeconds) }
    if ($s.TotalMinutes -lt 1) { return ('{0:0}s' -f $s.TotalSeconds) }
    if ($s.TotalHours -lt 1) { return ('{0}m{1:00}s' -f [int][Math]::Floor($s.TotalMinutes), $s.Seconds) }
    if ($s.TotalDays -lt 1) { return ('{0}h{1:00}m' -f [int][Math]::Floor($s.TotalHours), $s.Minutes) }
    return ('{0}d{1:00}h' -f [int][Math]::Floor($s.TotalDays), $s.Hours)
}

function Get-FirstLine([string]$text) {
    if ([string]::IsNullOrEmpty($text)) { return '' }
    $i = $text.IndexOfAny([char[]]"`r`n")
    if ($i -ge 0) { return $text.Substring(0, $i) }
    return $text
}

function Limit-Text([string]$text, [int]$max = 110) {
    if ($text.Length -gt $max) { return $text.Substring(0, $max - 3) + '...' }
    return $text
}

function Write-Section([string]$title) {
    Write-Output ''
    Write-Output "== $title"
}

function Write-Grid($rows) {
    $rows = @($rows)
    if ($rows.Count -eq 0) {
        Write-Output '  (none)'
        return
    }

    $shown = if ($rows.Count -gt $MaxRows) { $rows | Select-Object -First $MaxRows } else { $rows }
    # -Property *: without it Format-Table shows only the first 10 columns.
    $shown | Format-Table -Property * -AutoSize | Out-String -Width 400 -Stream |
        Where-Object { $_.Trim() -ne '' } | ForEach-Object { '  ' + $_.TrimEnd() }
    if ($rows.Count -gt $MaxRows) { Write-Output "  ... $($rows.Count - $MaxRows) more rows (raise -MaxRows)" }
}

# Prints (time, key, text) items; consecutive items with the same key collapse into one line.
function Write-Timeline($items) {
    $items = @($items)
    if ($items.Count -eq 0) { Write-Output '  (none)'; return }
    $printed = 0
    $hidden = 0
    $i = 0
    while ($i -lt $items.Count) {
        $j = $i + 1
        while ($j -lt $items.Count -and $items[$j].Key -ceq $items[$i].Key) { $j++ }
        if ($printed -lt $MaxRows) {
            Write-Output ('  {0}  {1}' -f (Format-Time $items[$i].T), $items[$i].Text)
            $printed++
            if ($j - $i -gt 1) {
                Write-Output ('  {0}  ... {1} more identical, last at {2}' -f (' ' * 18), ($j - $i - 1), (Format-Time $items[$j - 1].T))
            }
        }
        else {
            $hidden += $j - $i
        }

        $i = $j
    }

    if ($hidden -gt 0) { Write-Output "  ... $hidden more entries (raise -MaxRows)" }
}

function New-Entry($t, [string]$key, [string]$text) { [pscustomobject]@{ T = $t; Key = $key; Text = $text } }

# ---------------------------------------------------------------- derived facts

$names = @{}
$self = $null
foreach ($e in $ordered) {
    switch ($e.Id) {
        { $_ -in 1001, 1013, 3020, 4001 } {
            $pid0 = $e.P['PeerId']
            $nm = $e.P['Name']
            if ($pid0 -and $nm) { $names[$pid0] = $nm }
        }
        # 9001 carried the matrix itself before 9007 existed.
        { $_ -in 9001, 9007 } {
            if ($null -eq $self -and $e.P['SelfId']) { $self = $e.P['SelfId'] }
            foreach ($p in @($e.P['Peers']) + @($e.P['Matrix'])) {
                if ($p -is [hashtable] -and $p['Id'] -and $p['Name']) { $names[$p['Id']] = $p['Name'] }
            }
        }
    }
}

if ($null -eq $self) {
    $firstOwnership = $ordered | Where-Object { $_.Id -eq 3004 } | Select-Object -First 1
    if ($firstOwnership) { $self = $firstOwnership.P['From'] }
}

function Format-Machine($id) {
    if (-not $id) { return '-' }
    if ($id -eq '0x00000000') { return '(none)' }
    if ($names.ContainsKey($id)) { return "$id ($($names[$id]))" }
    return [string]$id
}

function Select-ById([int[]]$ids) { return , @($ordered | Where-Object { $ids -contains $_.Id }) }

# ---------------------------------------------------------------- analysis: switch refusals (shared by report and anomalies)

$refusals = [ordered]@{}
foreach ($e in (Select-ById @(3002, 3003))) {
    $key = '{0}|{1}' -f $e.P['Target'], $e.P['Reason']
    if (-not $refusals.Contains($key)) {
        $refusals[$key] = [pscustomobject]@{
            Target = $e.P['Target']; Reason = $e.P['Reason']; Total = 0L; Logged = 0; First = $e.T; Last = $e.T
            Triggers = [System.Collections.Generic.SortedSet[string]]::new()
        }
    }

    $r = $refusals[$key]
    $r.Last = $e.T
    $suppressed = [long]($e.P['Suppressed'] ?? 0)
    if ($e.Id -eq 3002) {
        $r.Total += 1 + $suppressed
        $r.Logged++
        if ($e.P['Trigger']) { [void]$r.Triggers.Add([string]$e.P['Trigger']) }
    }
    else {
        $r.Total += $suppressed
    }
}

# ---------------------------------------------------------------- analysis: anomalies

$anomalies = [System.Collections.Generic.List[object]]::new()
function Add-Anomaly($t, [string]$flag, [string]$text) {
    $anomalies.Add([pscustomobject]@{ T = $t; Flag = $flag; Text = $text })
}

# OwnerDroppedWithoutReturn: the machine that owns the cursor loses its session and the cursor
# is not back on this machine within the window.
if ($null -ne $self) {
    $owner = $null
    for ($i = 0; $i -lt $ordered.Count; $i++) {
        $e = $ordered[$i]
        if ($e.Id -eq 9001) { if ($e.P['ActiveMachine']) { $owner = $e.P['ActiveMachine'] }; continue }
        if ($e.Id -eq 3004) { $owner = $e.P['To']; continue }
        if ($e.Id -ne 1003) { continue }

        $peerId = $e.P['PeerId']
        $reason = $e.P['Reason']
        if ($null -eq $owner -or $owner -eq $self -or $peerId -ne $owner) { continue }
        if ($reason -in 'Replaced', 'Shutdown', 'StandbyLost', 'StandbyReplaced') { continue }
        # A standby promoted right after (1009) keeps the machine attached.
        $promoted = $false
        for ($j = $i + 1; $j -lt $ordered.Count -and $ordered[$j].T -le $e.T.AddSeconds(1); $j++) {
            if ($ordered[$j].Id -eq 1009 -and $ordered[$j].P['PeerId'] -eq $peerId) { $promoted = $true; break }
        }
        if ($promoted) { continue }

        $deadline = $e.T.AddSeconds($OwnerDropWindowSeconds)
        if ($logEnd -lt $deadline) { continue } # the log ends inside the window: undecidable
        $back = $null
        for ($j = $i + 1; $j -lt $ordered.Count; $j++) {
            $f = $ordered[$j]
            if ($f.T -gt $e.T.AddMinutes(10)) { break }
            if (($f.Id -eq 3004 -and $f.P['To'] -eq $self) -or
                ($f.Id -eq 3001 -and $f.P['Result'] -eq 'Committed' -and $f.P['Target'] -eq $self) -or
                ($f.Id -eq 3010 -and $f.P['Action'] -eq 'ReturnLocal')) {
                $back = $f
                break
            }
        }

        if ($null -ne $back -and $back.T -le $deadline) { $owner = $self; continue }
        $outcome = if ($null -eq $back) { 'not back within 10 min / before the log ends' }
        else { 'back only after ' + (Format-Span ($back.T - $e.T)) + ' (' + (Format-Time $back.T) + ')' }
        Add-Anomaly $e.T 'OwnerDroppedWithoutReturn' (
            'cursor owner {0} lost its session (reason {1}); control did not return to {2} within {3}s: {4}' -f
            (Format-Machine $peerId), $reason, (Format-Machine $self), $OwnerDropWindowSeconds, $outcome)
    }
}

# Reconnect loops: faulted, cancelled while the service kept running, or silently stalled.
$hostEvents = [ordered]@{}
$peerHost = @{}
foreach ($e in (Select-ById @(1010, 1013, 1014, 1015, 1016, 1017, 1018, 1035))) {
    $h = $e.P['Host']
    if ($e.Id -eq 1013 -and $e.P['PeerId']) { $peerHost[$e.P['PeerId']] = $h }
    if ($e.Id -eq 1014) { $h = $peerHost[$e.P['PeerId']] }
    if (-not $h) { continue }
    if (-not $hostEvents.Contains($h)) { $hostEvents[$h] = [System.Collections.Generic.List[DiagEvent]]::new() }
    $hostEvents[$h].Add($e)
}

foreach ($h in $hostEvents.Keys) {
    $list = $hostEvents[$h]
    foreach ($e in $list) {
        if ($e.Id -ne 1018) { continue }
        if ($e.P['Reason'] -eq 'Faulted') {
            Add-Anomaly $e.T 'ReconnectLoopFaulted' ('reconnect loop for {0} ended with an error and will not retry: {1}' -f $h, (Limit-Text (Get-FirstLine $e.Ex)))
        }
        elseif (($logEnd - $e.T).TotalSeconds -gt 10) {
            Add-Anomaly $e.T 'ReconnectLoopStoppedEarly' ('reconnect loop for {0} was cancelled, yet the log continues for another {1}' -f $h, (Format-Span ($logEnd - $e.T)))
        }
    }

    $last = $list[$list.Count - 1]
    if ($last.Id -eq 1016 -and [int]($last.P['Attempt'] ?? 0) -eq 0) {
        $due = $last.T.AddMilliseconds([double]($last.P['DelayMs'] ?? 0))
        if (($logEnd - $due).TotalSeconds -gt 15) {
            Add-Anomaly $last.T 'ReconnectLoopStalled' (
                'reconnect loop for {0} slept {1} ms and never started the next round; the log runs on for {2} after it was due' -f
                $h, $last.P['DelayMs'], (Format-Span ($logEnd - $due)))
        }
    }
    elseif ($last.Id -in 1015, 1016, 1035) {
        # During an outage the rounds after the first log at Trace (#16); a
        # live loop still logs 1035 every 10 minutes, so only a longer
        # silence (15 minutes: 10, plus a backoff and a slow round) means stalled.
        $quietFor = $logEnd - $last.T
        if ($quietFor.TotalMinutes -gt 15) {
            Add-Anomaly $last.T 'ReconnectLoopStalled' (
                'reconnect loop for {0} was failing (attempt {1}) and logged nothing more, not even its 10-minute 1035, for {2}' -f
                $h, $last.P['Attempt'], (Format-Span $quietFor))
        }
    }
}

# RepeatedRefusals: true count, including the ones the limiter did not log.
foreach ($r in $refusals.Values) {
    if ($r.Total -ge $RefusalThreshold) {
        Add-Anomaly $r.First 'RepeatedRefusals' (
            'switch to {0} refused {1} times (reason {2}, via {3}) between {4} and {5}' -f
            (Format-Machine $r.Target), $r.Total, $r.Reason, ($r.Triggers -join '/'), (Format-Time $r.First), (Format-Time $r.Last))
    }
}

# DuplicateLiveSessions: from the health snapshot (9004) and from replaying attach/detach (1001/1003).
# A standby session (1008) shares its machine's id; its 1003 (StandbyLost / StandbyReplaced) leaves the machine attached.
$dups = [ordered]@{}
function Get-DupRecord([string]$name) {
    $key = $name.ToLowerInvariant()
    if (-not $dups.Contains($key)) {
        $dups[$key] = [pscustomobject]@{
            Name = $name; First = $null; Snapshots = 0; LastSessions = $null; Overlaps = [System.Collections.Generic.List[object]]::new()
        }
    }

    return $dups[$key]
}

foreach ($e in (Select-ById @(9004))) {
    $d = Get-DupRecord ([string]$e.P['Name'])
    $d.Snapshots++
    if ($null -eq $d.First) { $d.First = $e.T }
    $d.LastSessions = @($e.P['Sessions'])
}

$live = @{}
$open = @{}
foreach ($e in (Select-ById @(1001, 1003))) {
    $peerId = $e.P['PeerId']
    if ($e.Id -eq 1001) {
        $nm = [string]$e.P['Name']
        $live[$peerId] = [pscustomobject]@{ Id = $peerId; Name = $nm; Text = '{0} {1} {2}' -f $peerId, $e.P['Direction'], ($e.P['Endpoint'] ?? 'unknown endpoint') }
        $twins = @($live.Values | Where-Object { $_.Name -ieq $nm -and $_.Id -ne $peerId })
        $key = $nm.ToLowerInvariant()
        if ($nm -and $twins.Count -gt 0 -and -not $open.ContainsKey($key)) {
            $open[$key] = [pscustomobject]@{ Start = $e.T; Sessions = @($twins.Text) + @($live[$peerId].Text) }
        }
    }
    elseif ($live.ContainsKey($peerId) -and [string]$e.P['Reason'] -notin 'StandbyLost', 'StandbyReplaced') {
        $gone = $live[$peerId]
        $live.Remove($peerId)
        $key = $gone.Name.ToLowerInvariant()
        $remaining = @($live.Values | Where-Object { $_.Name -ieq $gone.Name })
        if ($open.ContainsKey($key) -and $remaining.Count -lt 2) {
            $o = $open[$key]
            $open.Remove($key)
            $d = Get-DupRecord $gone.Name
            if ($null -eq $d.First -or $o.Start -lt $d.First) { $d.First = $o.Start }
            $d.Overlaps.Add([pscustomobject]@{ Start = $o.Start; End = $e.T; Sessions = $o.Sessions; Closed = $true })
        }
    }
}

foreach ($key in @($open.Keys)) {
    $o = $open[$key]
    $nm = ($live.Values | Where-Object { $_.Name -ieq $key } | Select-Object -First 1).Name
    $d = Get-DupRecord $nm
    if ($null -eq $d.First -or $o.Start -lt $d.First) { $d.First = $o.Start }
    $d.Overlaps.Add([pscustomobject]@{ Start = $o.Start; End = $logEnd; Sessions = $o.Sessions; Closed = $false })
}

foreach ($d in $dups.Values) {
    $parts = [System.Collections.Generic.List[string]]::new()
    if ($d.Snapshots -gt 0) {
        $sess = @($d.LastSessions | ForEach-Object { '{0} {1} {2}' -f $_['Id'], $_['Direction'], ($_['Endpoint'] ?? 'unknown endpoint') })
        $parts.Add(('health snapshot flagged it {0} time(s): {1}' -f $d.Snapshots, ($sess -join '; ')))
    }

    if ($d.Overlaps.Count -gt 0) {
        $total = [TimeSpan]::Zero
        foreach ($o in $d.Overlaps) { $total += ($o.End - $o.Start) }
        $still = if (@($d.Overlaps | Where-Object { -not $_.Closed }).Count -gt 0) { ', still open at the end of the log' } else { '' }
        $parts.Add(('attach/detach shows {0} overlap(s), {1} in total{2}: {3}' -f $d.Overlaps.Count, (Format-Span $total), $still, ($d.Overlaps[0].Sessions -join '; ')))
    }

    Add-Anomaly $d.First 'DuplicateLiveSessions' ('"{0}" has two live sessions under different ids (broadcast input may arrive twice): {1}' -f $d.Name, ($parts -join ' | '))
}

# ---------------------------------------------------------------- report

Write-Output 'otak-kvm diagnostics report'
Write-Output ('  source   : {0} ({1} file{2})' -f $Path, $files.Count, $(if ($files.Count -ne 1) { 's' } else { '' }))
if ($null -ne $logStart) {
    Write-Output ('  window   : {0} .. {1} ({2}){3}' -f (Format-Time $logStart), (Format-Time $logEnd), (Format-Span ($logEnd - $logStart)),
        $(if ($sinceTime) { ", -Since $(Format-Time $sinceTime)" } else { '' }))
}

Write-Output ('  lines    : {0} read, {1} analysed, {2} malformed' -f $totalLines, $ordered.Count, $malformed)
Write-Output ('  levels   : ' + (($levelCounts.GetEnumerator() | Where-Object { $_.Value -gt 0 } | ForEach-Object { '{0}={1}' -f $_.Key, $_.Value }) -join ' '))
Write-Output ('  self     : ' + $(if ($self) { Format-Machine $self } else { 'unknown (no health snapshot or ownership change)' }))
$config = Select-ById @(9003) | Select-Object -Last 1
if ($config) {
    Write-Output ('  settings : diagnostics enabled={0}, level {1}, health every {2}s' -f $config.P['Enabled'], $config.P['MinimumLevel'], $config.P['HealthIntervalSeconds'])
}

Write-Section ('Anomalies ({0})' -f $anomalies.Count)
if ($anomalies.Count -eq 0) {
    Write-Output '  none found'
}
else {
    $shown = 0
    foreach ($a in ($anomalies | Sort-Object -Property T -Stable)) {
        if ($shown -ge $MaxRows) { break }
        Write-Output ('  {0}  [{1}] {2}' -f (Format-Time $a.T), $a.Flag, $a.Text)
        $shown++
    }

    if ($anomalies.Count -gt $shown) { Write-Output "  ... $($anomalies.Count - $shown) more (raise -MaxRows)" }
}

# ---- sessions per peer
Write-Section 'Sessions by peer (attach / detach / reconnect, with reasons)'
$byPeer = [ordered]@{}
foreach ($e in (Select-ById @(1001, 1003, 1005, 1007, 1008, 1009, 1013, 1014, 1021, 1022, 1032, 2013, 2014, 3020, 4003))) {
    $k = $e.P['PeerId']
    if (-not $k) { continue }
    if (-not $byPeer.Contains($k)) { $byPeer[$k] = [System.Collections.Generic.List[object]]::new() }
    $byPeer[$k].Add($e)
}

if ($byPeer.Count -eq 0) { Write-Output '  (no session events)' }
foreach ($k in $byPeer.Keys) {
    Write-Output ('{0}' -f (Format-Machine $k))
    $items = [System.Collections.Generic.List[object]]::new()
    $attachedAt = $null
    $n = 0
    foreach ($e in $byPeer[$k]) {
        $n++
        $key = "u$n"
        switch ($e.Id) {
            1001 {
                $attachedAt = $e.T
                $text = 'attached        {0} {1} {2}{3}' -f $e.P['Kind'], $e.P['Direction'], ($e.P['Endpoint'] ?? 'unknown endpoint'), $(if ($e.P['DisposeOnDetach']) { ' (bridge-owned)' } else { '' })
            }
            1003 {
                if ($e.P['Reason'] -in 'StandbyLost', 'StandbyReplaced') { $text = 'standby left    reason={0}' -f $e.P['Reason']; break }
                $lived = if ($attachedAt) { ', session lived ' + (Format-Span ($e.T - $attachedAt)) } else { '' }
                $attachedAt = $null
                $text = 'DETACHED        reason={0}{1}' -f $e.P['Reason'], $lived
            }
            1005 { $text = 'detach handler failed'; $key = '1005' }
            1008 { $text = 'standby         {0} {1} {2}' -f $e.P['Kind'], $e.P['Direction'], ($e.P['Endpoint'] ?? 'unknown endpoint') }
            1009 {
                $attachedAt = $e.T
                $text = 'standby PROMOTED {0} {1} ({2})' -f $e.P['Direction'], ($e.P['Endpoint'] ?? 'unknown endpoint'), $e.P['Reason']
            }
            1007 { $text = 'BRIDGE REJECTED  {0} {1}, session closed ({2})' -f $e.P['Kind'], $e.P['Direction'], $e.P['Outcome'] }
            1013 { $text = 'reconnect OK     host={0} after {1} failed round(s)' -f $e.P['Host'], ([int]$e.P['Attempt'] - 1) }
            1014 { $text = 'reconnector saw the session drop ({0})' -f ($e.P['DetectedBy'] ?? 'unknown') }
            1021 { $text = 'pump ended       {0}: {1}' -f $e.P['Pump'], $e.P['Reason'] }
            1022 {
                $detail = if ($e.P['SilenceMs']) { 'silent {0} ms, limit {1} ms' -f $e.P['SilenceMs'], $e.P['LimitMs'] }
                elseif ($e.P['TimeoutMs']) { 'write blocked {0} ms' -f $e.P['TimeoutMs'] }
                else { Limit-Text (Get-FirstLine $e.Ex) 90 }
                $text = 'PUMP FAILED      {0}: {1} {2}' -f $e.P['Pump'], $e.P['Reason'], $detail
            }
            1032 { $text = 'send queue full  {0} events waiting, merging mouse moves' -f $e.P['Capacity']; $key = '1032' }
            2013 { $text = 'SEND STALLED     router skips this peer until the send completes'; $key = '2013' }
            2014 { $text = 'send resumed     after {0} ms, {1} event(s) skipped' -f $e.P['StalledMs'], $e.P['Skipped']; $key = '2014' }
            3020 { $text = 'OWNER LOST       cursor control returned to the local machine' }
            4003 { $text = 'matrix placement failed, session kept: {0}' -f (Limit-Text (Get-FirstLine $e.Ex) 70); $key = '4003' }
        }

        $items.Add((New-Entry $e.T $key ('{0}  [{1}]' -f $text, $e.Id)))
    }

    Write-Timeline $items
}

# ---- reconnect loops
Write-Section 'Reconnect loops (by host)'
if ($hostEvents.Count -eq 0) { Write-Output '  (no reconnect events)' }
foreach ($h in $hostEvents.Keys) {
    $list = $hostEvents[$h]
    # Quiet rounds log their 1010 / 1015 at Trace (#16), so count failed
    # rounds from Attempt: it rises through an outage and starts over after
    # a connect (or in a restarted agent).
    $failed = 0
    $outageMax = 0
    foreach ($e in $list) {
        if ($e.Id -eq 1013) { $failed += $outageMax; $outageMax = 0; continue }
        if ($e.Id -notin 1015, 1016, 1035) { continue }
        $a = [int]($e.P['Attempt'] ?? 0)
        if ($a -lt $outageMax) { $failed += $outageMax }
        $outageMax = $a
    }
    $failed += $outageMax
    $connected = @($list | Where-Object { $_.Id -eq 1013 }).Count
    $rounds = $failed + $connected
    $stillFailing = @($list | Where-Object { $_.Id -eq 1035 }).Count
    $woken = @($list | Where-Object { $_.Id -eq 1017 }).Count
    $delays = @($list | Where-Object { $_.Id -eq 1016 } | ForEach-Object { [long]$_.P['DelayMs'] })
    $maxDelay = if ($delays.Count -gt 0) { ($delays | Measure-Object -Maximum).Maximum } else { 0 }
    $final = $list[$list.Count - 1]
    Write-Output ('{0}: rounds={1} failed={2} connected={3} woken={4} still-failing={5} longest-backoff={6}ms last-event={7} ({8})' -f
        $h, $rounds, $failed, $connected, $woken, $stillFailing, $maxDelay, $final.Id, (Format-Time $final.T))
    $items = [System.Collections.Generic.List[object]]::new()
    $n = 0
    foreach ($e in $list) {
        $n++
        $key = "u$n"
        $text = $null
        switch ($e.Id) {
            1013 {
                $at = if ($e.P['Address']) { ' at {0} port {1}' -f $e.P['Address'], $e.P['Port'] } else { '' }
                $text = 'connected       peer {0}{1} after {2} failed round(s)' -f (Format-Machine $e.P['PeerId']), $at, ([int]$e.P['Attempt'] - 1)
            }
            1014 { $text = 'session dropped   peer {0} (seen by {1})' -f (Format-Machine $e.P['PeerId']), ($e.P['DetectedBy'] ?? 'unknown') }
            1015 {
                $why = if ($e.P['Reason']) { '[{0}] ' -f $e.P['Reason'] } else { '' }
                $text = 'round FAILED     {0}{1}' -f $why, (Limit-Text ([string]$e.P['Error'])); $key = '1015|' + $e.P['Error']
            }
            1016 { $text = 'backoff          {0} ms' -f $e.P['DelayMs']; $key = '1016|' + $e.P['DelayMs'] }
            1017 { $text = 'woken            network resume'; $key = '1017' }
            1018 { $text = 'LOOP STOPPED     {0}' -f $e.P['Reason'] }
            1035 {
                $down = Format-Span ([TimeSpan]::FromSeconds([double]($e.P['DownForSeconds'] ?? 0)))
                $text = 'still failing    down {0}, {1} round(s) [{2}] {3}' -f $down, $e.P['Attempt'], $e.P['Reason'], (Limit-Text ([string]$e.P['Error']))
            }
        }

        if ($null -eq $text) { continue } # 1010 is only counted in the summary line
        $items.Add((New-Entry $e.T $key ('{0}  [{1}]' -f $text, $e.Id)))
    }

    Write-Timeline $items
}

# ---- inbound legacy connections
Write-Section 'Inbound legacy connections (accepted / rejected, with reasons)'
$items = [System.Collections.Generic.List[object]]::new()
$n = 0
foreach ($e in (Select-ById @(1033, 1034))) {
    $n++
    if ($e.Id -eq 1034) {
        $text = 'accepted         {0} as {1} ({2}) after {3} ms' -f $e.P['Endpoint'], (Format-Machine $e.P['PeerId']), $e.P['Compat'], $e.P['ElapsedMs']
        $key = "u$n"
    }
    else {
        # One client retrying for the same reason collapses into one line; only the port differs.
        $text = 'REJECTED         {0}: {1} after {2} ms' -f $e.P['Endpoint'], $e.P['Reason'], $e.P['ElapsedMs']
        $key = '1033|{0}|{1}' -f $e.P['Reason'], ([string]$e.P['Endpoint'] -replace ':\d+$', '')
    }

    $items.Add((New-Entry $e.T $key ('{0}  [{1}]' -f $text, $e.Id)))
}

Write-Timeline $items

# ---- power and network
Write-Section 'Power and network events (line them up with the drops above)'
$items = [System.Collections.Generic.List[object]]::new()
$n = 0
foreach ($e in (Select-ById @(1028, 1029))) {
    $n++
    $text = if ($e.Id -eq 1029) {
        'power {0,-12}  woke {1} reconnector(s)' -f $e.P['Mode'], $e.P['Notified']
    }
    else {
        'network changed  {0} change(s) within {1} ms ({2}), available={3}, woke {4} reconnector(s)' -f
        $e.P['Changes'], $e.P['SpanMs'], $e.P['Kinds'], $e.P['Available'], $e.P['Notified']
    }

    $items.Add((New-Entry $e.T "u$n" ('{0}  [{1}]' -f $text, $e.Id)))
}

Write-Timeline $items

# ---- input hooks
Write-Section 'Input hooks (callback faults, slow callbacks, silent hooks)'
$items = [System.Collections.Generic.List[object]]::new()
$n = 0
foreach ($e in (Select-ById @(3050, 3051, 3052, 3053, 3054))) {
    $n++
    $text = switch ($e.Id) {
        3050 { 'callback threw   {0} x{1}: {2}' -f $e.P['Kind'], $e.P['Count'], $e.P['ExceptionType'] }
        3051 { 'slow callback    {0} x{1}, longest {2} ms (threshold {3} ms)' -f $e.P['Kind'], $e.P['Count'], $e.P['MaxMs'], $e.P['ThresholdMs'] }
        3052 { 'hooks silent     {0} ms -> {1} (attempt {2})' -f $e.P['SilentMs'], $e.P['Outcome'], $e.P['Reinstalls'] }
        3053 { 'hooks resumed    after {0} reinstall(s), {1} ms after the last' -f $e.P['Reinstalls'], $e.P['SinceReinstallMs'] }
        default { 'hooks did not start (deadline {0} ms)' -f $e.P['TimeoutMs'] }
    }

    $items.Add((New-Entry $e.T "u$n" ('{0}  [{1}]' -f $text, $e.Id)))
}

Write-Timeline $items

# ---- switching
Write-Section 'Switch decisions'
$decisions = Select-ById @(3001)
$committed = @($decisions | Where-Object { $_.P['Result'] -eq 'Committed' }).Count
$reverted = $decisions.Count - $committed
$refusedTotal = 0L
foreach ($r in $refusals.Values) { $refusedTotal += $r.Total }
Write-Output ('  committed={0} reverted={1} refused={2} (true count incl. suppressed)' -f $committed, $reverted, $refusedTotal)
$items = [System.Collections.Generic.List[object]]::new()
$n = 0
foreach ($e in $decisions) {
    $n++
    $items.Add((New-Entry $e.T "u$n" ('{0} -> {1} via {2}: {3}  [3001]' -f (Format-Machine $e.P['Previous']), (Format-Machine $e.P['Target']), $e.P['Trigger'], $e.P['Result'])))
}

Write-Timeline $items

Write-Section 'Switch refusals (true counts)'
Write-Grid @($refusals.Values | Sort-Object -Property Total -Descending | ForEach-Object {
        [pscustomobject]@{
            Target = Format-Machine $_.Target; Reason = $_.Reason; Total = $_.Total; Logged = $_.Logged
            First = Format-Time $_.First; Last = Format-Time $_.Last; Triggers = ($_.Triggers -join '/')
        }
    })

# ---- ownership
Write-Section 'Cursor ownership timeline'
$changes = Select-ById @(3004)
$items = [System.Collections.Generic.List[object]]::new()
$n = 0
foreach ($e in $changes) {
    $n++
    $items.Add((New-Entry $e.T "u$n" ('{0} -> {1} ({2})  [3004]' -f (Format-Machine $e.P['From']), (Format-Machine $e.P['To']), $e.P['Cause'])))
}

Write-Timeline $items
if ($changes.Count -gt 0) {
    $dwell = @{}
    for ($i = 0; $i -lt $changes.Count; $i++) {
        $until = if ($i + 1 -lt $changes.Count) { $changes[$i + 1].T } else { $logEnd }
        $o = $changes[$i].P['To']
        $dwell[$o] = ([TimeSpan]($dwell[$o] ?? [TimeSpan]::Zero)) + ($until - $changes[$i].T)
    }

    Write-Output ('  time as owner after the first change: ' +
        (($dwell.GetEnumerator() | Sort-Object { $_.Value } -Descending | ForEach-Object { '{0} {1}' -f (Format-Machine $_.Key), (Format-Span $_.Value) }) -join '; '))
}

# ---- failures
Write-Section 'Send / route / delivery failures per peer'
$fail = [ordered]@{}
foreach ($e in (Select-ById @(1030, 1031, 2004, 2005))) {
    $k = $e.P['PeerId']
    if (-not $k) { continue }
    if (-not $fail.Contains($k)) {
        $fail[$k] = [pscustomobject]@{ Peer = $k; Send = 0L; Route = 0L; Delivery = 0L; First = $e.T; Last = $e.T; Example = '' }
    }

    $f = $fail[$k]
    $f.Last = $e.T
    $s = [long]($e.P['Suppressed'] ?? 0)
    switch ($e.Id) {
        1030 { $f.Send += 1 + $s }
        1031 { $f.Send += $s }
        2004 { $f.Route += 1 + $s }
        2005 { $f.Delivery += 1 + $s }
    }

    if ($f.Example -eq '' -and $e.Ex) { $f.Example = Limit-Text (Get-FirstLine $e.Ex) 80 }
}

Write-Grid @($fail.Values | Sort-Object -Property Send -Descending | ForEach-Object {
        [pscustomobject]@{
            Peer = Format-Machine $_.Peer; Send = $_.Send; Route = $_.Route; Delivery = $_.Delivery
            First = Format-Time $_.First; Last = Format-Time $_.Last; Example = $_.Example
        }
    })
if ($fail.Count -gt 0) {
    Write-Output '  Send = 1030 + suppressed + 1031 (true count); Route (2004) and Delivery (2005) have no summary event, so they are lower bounds.'
}

$drops = @{}
foreach ($e in (Select-ById @(2002, 2003))) {
    $reason = [string]$e.P['Reason']
    $s = [long]($e.P['Suppressed'] ?? 0)
    $drops[$reason] = [long]($drops[$reason] ?? 0) + $s + $(if ($e.Id -eq 2002) { 1 } else { 0 })
}

if ($drops.Count -gt 0) {
    Write-Output ('  routing drops: ' + (($drops.GetEnumerator() | Sort-Object Key | ForEach-Object { '{0}={1}' -f $_.Key, $_.Value }) -join ' '))
}

# ---- health
Write-Section 'Health trend (change since the previous snapshot)'
$snapshots = Select-ById @(9001)
$rows = [System.Collections.Generic.List[object]]::new()
$prev = $null
$restarts = 0
foreach ($e in $snapshots) {
    $p = $e.P
    # Uptime going back, or a different process (agent restart, #14).
    $restart = $null -ne $prev -and ([long]$p['UptimeSeconds'] -lt [long]$prev['UptimeSeconds'] -or
        ($null -ne $p['ProcessId'] -and $null -ne $prev['ProcessId'] -and [long]$p['ProcessId'] -ne [long]$prev['ProcessId']))
    if ($restart) { $restarts++ }
    $d = {
        param([string]$name)
        if ($null -eq $prev -or $restart) { return [long]$p[$name] }
        return [long]$p[$name] - [long]$prev[$name]
    }
    $rows.Add([pscustomobject]@{
            Time = (Format-Time $e.T) + $(if ($restart) { ' *restart' } else { '' })
            Up = Format-Span ([TimeSpan]::FromSeconds([long]$p['UptimeSeconds']))
            Active = Format-Machine $p['ActiveMachine']
            Peers = $p['PeerCount']; Slots = $p['OccupiedSlots']
            In = & $d 'RoutedIn'; Out = & $d 'RoutedOut'; Echo = & $d 'EchoDropped'; Unknown = & $d 'UnknownTargetDropped'
            SendFail = & $d 'SendFailures'; DelivFail = & $d 'DeliveryFailures'; Stalled = & $d 'StalledSkipped'
            Switches = $p['CommittedSwitches']; Refused = $p['RefusedSwitchAttempts']
            LinksDown = $p['LinksDown']
        })
    $prev = $p
}

if ($rows.Count -eq 0) {
    Write-Output '  (no health snapshots: HealthIntervalSeconds is 0, or the window is too short)'
}
else {
    $skip = [Math]::Max(0, $rows.Count - $MaxRows)
    if ($skip -gt 0) { Write-Output "  showing the latest $MaxRows of $($rows.Count) snapshots" }
    Write-Grid @($rows | Select-Object -Skip $skip)
    if ($restarts -gt 0) { Write-Output "  service restarts seen: $restarts (counters restart from 0; the row after a restart shows absolute values)" }

    # Which configured links are down in the latest snapshot, why, and for how long.
    $latest = $snapshots[-1]
    $down = @(@($latest.P['Links']) | Where-Object { $_ -is [hashtable] -and $_['Phase'] -ne 'Up' })
    if ($down.Count -gt 0) {
        Write-Output "  links down at $(Format-Time $latest.T):"
        foreach ($l in $down) {
            # Not $since: that is the script's [string] -Since parameter.
            $linkSince = $l['Since']
            if ($linkSince -is [string]) { $linkSince = [DateTimeOffset]::Parse($linkSince, [cultureinfo]::InvariantCulture) }
            elseif ($linkSince -is [datetime]) { $linkSince = [DateTimeOffset]$linkSince }
            $downFor = if ($linkSince -is [DateTimeOffset]) { Format-Span ($latest.T - $linkSince) } else { '?' }
            Write-Output ('    {0} [{1}] {2}, last error {3}, for {4}, {5} attempts' -f
                $l['Target'], $l['Transport'], $l['Phase'], ($l['Error'] ?? '-'), $downFor, $l['Attempts'])
        }
    }
}

$errorCount = @($ordered | Where-Object { $_.Level -in 'Error', 'Fatal' }).Count
$warnCount = @($ordered | Where-Object { $_.Level -eq 'Warning' }).Count
Write-Output ''
Write-Output ('Done: {0} anomaly flag(s), {1} warning line(s), {2} error line(s).' -f $anomalies.Count, $warnCount, $errorCount)
