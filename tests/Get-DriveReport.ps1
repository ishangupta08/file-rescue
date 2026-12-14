# Read-only health and progress report for a rescue from a failing drive.
# Reads only Windows' own records (disk list, event log, performance counters) and the rescue's
# log/report files on the DESTINATION. It never opens anything on the failing drive.
#   powershell -ExecutionPolicy Bypass -File tests\Get-DriveReport.ps1 [-Hours 6] [-RescueFolder 'D:\Rescued files']
param(
    [double]$Hours = 6,
    [string]$RescueFolder = 'D:\Rescued files'
)
$since = (Get-Date).AddHours(-$Hours)

Write-Host "=== Disks (physical)"
Get-Disk | Sort-Object Number | Format-Table Number, FriendlyName, BusType, @{n = 'SizeGB'; e = { [math]::Round($_.Size / 1GB) } }, OperationalStatus, HealthStatus -AutoSize | Out-String | Write-Host

Write-Host "=== Drive letters and which physical disk they are on"
$parts = @{}
try { Get-Partition | Where-Object DriveLetter | ForEach-Object { $parts[[string]$_.DriveLetter] = $_.DiskNumber } } catch { }
Get-Volume | Where-Object DriveLetter | Sort-Object DriveLetter | Format-Table DriveLetter, FileSystemLabel, @{n = 'Disk'; e = { $parts[[string]$_.DriveLetter] } },
    @{n = 'FreeGB'; e = { [math]::Round($_.SizeRemaining / 1GB) } }, @{n = 'SizeGB'; e = { [math]::Round($_.Size / 1GB) } }, HealthStatus, OperationalStatus -AutoSize | Out-String | Write-Host

Write-Host "=== Disk errors in the event log, last $Hours h"
$ev = @(Get-WinEvent -FilterHashtable @{ LogName = 'System'; StartTime = $since } -ErrorAction SilentlyContinue |
    Where-Object { ($_.ProviderName -eq 'disk' -and $_.Id -in 7, 11, 51, 153, 154, 157) -or ($_.ProviderName -match 'Ntfs' -and $_.Id -in 55, 98, 140) })
if ($ev.Count -eq 0) { Write-Host '  none' }
else {
    $names = @{ 7 = 'bad block'; 11 = 'controller error'; 51 = 'paging read error'; 153 = 'IO retried'; 154 = 'hardware error'; 157 = 'disk surprise-removed'; 55 = 'NTFS corruption'; 98 = 'NTFS needs repair'; 140 = 'NTFS could not flush' }
    $ev | Group-Object ProviderName, Id | Sort-Object Count -Descending | ForEach-Object {
        $first = $_.Group[0]
        $diskOrVol = ''
        if ($first.Message -match '(Harddisk\d+|Disk \d+|volume [A-Z]:|VolumeId: [A-Z]:)') { $diskOrVol = $Matches[1] }
        Write-Host ("  {0,7:N0} x  {1} {2} ({3})  {4}   last {5}" -f $_.Count, $first.ProviderName, $first.Id, $names[[int]$first.Id], $diskOrVol, $first.TimeCreated)
    }
    Write-Host '  Per hour:'
    $ev | Group-Object { $_.TimeCreated.ToString('yyyy-MM-dd HH:00') } | Sort-Object Name | ForEach-Object { Write-Host ("    {0}  {1,7:N0}" -f $_.Name, $_.Count) }
}

Write-Host ''
Write-Host "=== Disk activity right now"
Get-CimInstance Win32_PerfFormattedData_PerfDisk_PhysicalDisk | Where-Object Name -ne '_Total' |
    Format-Table Name, @{n = 'Read/s'; e = { '{0:N0} KB' -f ($_.DiskReadBytesPersec / 1KB) } }, @{n = 'Write/s'; e = { '{0:N0} KB' -f ($_.DiskWriteBytesPersec / 1KB) } }, PercentDiskTime, CurrentDiskQueueLength -AutoSize | Out-String | Write-Host

Write-Host "=== File Rescue running?"
$procs = @(Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'FileRescue.exe' -or ($_.Name -eq 'powershell.exe' -and $_.CommandLine -match 'FileRescue\.ps1') })
if ($procs.Count -eq 0) { Write-Host '  no' } else { $procs | ForEach-Object { Write-Host "  PID $($_.ProcessId)  $($_.Name)  started $($_.CreationDate)" } }

Write-Host ''
Write-Host "=== Rescue folder: $RescueFolder"
if (-not (Test-Path -LiteralPath $RescueFolder)) { Write-Host '  not found'; return }
$tmp = @(Get-ChildItem -LiteralPath $RescueFolder -Recurse -Force -Filter '*.rescue-tmp' -ErrorAction SilentlyContinue)
Write-Host ("  Files being copied right now (.rescue-tmp): {0}" -f $tmp.Count)
$tmp | ForEach-Object { Write-Host ("    {0}  ({1:N0} bytes, started {2})" -f $_.FullName, $_.Length, $_.CreationTime) }
$hard = Get-ChildItem -LiteralPath $RescueFolder -Filter 'Hard files *.txt' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime | Select-Object -Last 1
if ($hard) { Write-Host "  Latest hard-files list: $($hard.FullName)" }
$log = Get-ChildItem -LiteralPath $RescueFolder -Filter 'Rescue log *.txt' | Sort-Object LastWriteTime | Select-Object -Last 1
$csv = Get-ChildItem -LiteralPath $RescueFolder -Filter 'Rescue report *.csv' | Sort-Object LastWriteTime | Select-Object -Last 1
if ($csv) {
    Write-Host "  Latest report: $($csv.Name)  (written $($csv.LastWriteTime))"
    Import-Csv -LiteralPath $csv.FullName | Group-Object Result | Sort-Object Count -Descending | ForEach-Object { Write-Host ("    {0,8:N0}  {1}" -f $_.Count, $_.Name) }
}
if ($log) {
    $lines = Get-Content -LiteralPath $log.FullName
    Write-Host "  Latest log: $($log.Name)"
    Write-Host ("    FAILED {0:N0}   SKIPPED {1:N0}   LATER (set aside) {2:N0}   'not ready' {3:N0}" -f @($lines -match 'FAILED ').Count, @($lines -match 'SKIPPED ').Count, @($lines -match 'LATER ').Count, @($lines -match 'not ready').Count)
    Write-Host '    Last 8 lines:'
    $lines | Select-Object -Last 8 | ForEach-Object { Write-Host "      $_" }
}
