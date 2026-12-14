# Engine tests for RescueEngine.cs - no real drive involved, bad sectors are simulated.
#   powershell -ExecutionPolicy Bypass -File tests\Test-Engine.ps1 [-WorkDir <folder>] [-Slow]
# Prints PASS/FAIL per check and exits with the number of failures (0 = all good).
# -Slow adds the auto-skip check, which waits about a minute on purpose.
param(
    [string]$WorkDir = (Join-Path $env:TEMP 'FileRescueTests'),
    [switch]$Slow
)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$tool = Split-Path -Parent $here
Add-Type -TypeDefinition ([IO.File]::ReadAllText((Join-Path $tool 'RescueEngine.cs'))) -Language CSharp -IgnoreWarnings
[FileRescue.Util]::Init()

$script:fails = 0
function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if ($ok) { Write-Host "  PASS  $name" -ForegroundColor Green }
    else { Write-Host "  FAIL  $name  $detail" -ForegroundColor Red; $script:fails++ }
}
function Remove-Dir([string]$p) { $l = '\\?\' + $p; if ([IO.Directory]::Exists($l)) { [IO.Directory]::Delete($l, $true) } }

function Invoke-Job([string]$src, [string]$dest, [scriptblock]$setup) {
    $j = [FileRescue.RescueJob]::new()
    $j.Sources.Add([FileRescue.SourceItem]::new($src, $false))
    $j.DestRoot = $dest
    if ($setup) { & $setup $j }
    $j.Start()
    $deadline = (Get-Date).AddMinutes(5)
    while (-not $j.Finished -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 100
        if ($j.Phase -eq 'Choosing' -and -not $j.HardChoiceMade -and $script:onChoose) { & $script:onChoose $j }
    }
    if (-not $j.Finished) { $j.RequestStop(); throw 'Job did not finish within 5 minutes' }
    $j
}
function Find-Record($j, [string]$like) { $j.Records | Where-Object { $_.Source -like $like } | Select-Object -First 1 }
function Same-Hash([string]$a, [string]$b) { (Get-FileHash -LiteralPath $a).Hash -eq (Get-FileHash -LiteralPath $b).Hash }

New-Item -ItemType Directory -Force $WorkDir | Out-Null
$plain = Join-Path $WorkDir 'plain'; $stuck = Join-Path $WorkDir 'stuck'
& (Join-Path $here 'New-TestData.ps1') -Root $plain | Out-Null
& (Join-Path $here 'New-TestData.ps1') -Root $stuck -WithStuckFile | Out-Null
$src = Join-Path $plain 'My Work'; $srcStuck = Join-Path $stuck 'My Work'
$dest = Join-Path $WorkDir 'out'
$script:onChoose = $null
[FileRescue.SourceReader]::SimulateBad = $null

Write-Host '1) First copy'
Remove-Dir $dest
$j = Invoke-Job $src $dest $null
Check 'finished' ($j.Phase -eq 'Done') $j.Phase
Check '8 copied, 4 with problems, 0 failed' ($j.Copied -eq 8 -and $j.Problems -eq 4 -and $j.Failed -eq 0) $j.SummaryText()
Check 'blanked.xlsx damaged' ((Find-Record $j '*blanked.xlsx').Status -eq 'Damaged')
Check 'broken.docx damaged' ((Find-Record $j '*broken.docx').Status -eq 'Damaged')
Check 'cut-off.pdf repaired' ((Find-Record $j '*cut-off.pdf').Status -eq 'Repaired')
Check 'cut-off.jpg repaired' ((Find-Record $j '*cut-off.jpg').Status -eq 'Repaired')
Check 'bad name renamed' ((Find-Record $j '*bad name from phone*').Status -eq 'Copied (renamed)')
Check 'long path copied' ((Find-Record $j '*long path file.txt').Status -eq 'Copied')
Check 'good.jpg identical' (Same-Hash (Find-Record $j '*good.jpg').Source (Find-Record $j '*good.jpg').Dest)
Check '4 problem reports written' ($j.WriteProblemReports() -eq 4)
Check 'no temp files left' (@(Get-ChildItem -Recurse -Force $dest -Filter '*.rescue-tmp').Count -eq 0)

Write-Host '2) Pause holds'
Remove-Dir $dest
$p = [FileRescue.RescueJob]::new(); $p.Sources.Add([FileRescue.SourceItem]::new($src, $false)); $p.DestRoot = $dest; $p.Paused = $true
$p.Start(); Start-Sleep -Milliseconds 1500
Check 'nothing copied while paused' ($p.FilesDone -eq 0 -and -not $p.Finished) "filesDone=$($p.FilesDone)"
$p.Paused = $false
while (-not $p.Finished) { Start-Sleep -Milliseconds 100 }
Check 'finishes after Continue' ($p.Phase -eq 'Done' -and $p.Copied -eq 8)

Write-Host '3) "File already exists" choices'
$j = Invoke-Job $src $dest { param($j) $j.ExistingMode = 'same' }
Check 'same: everything skipped on a re-run' ($j.Skipped -eq 12 -and $j.Copied -eq 0) $j.SummaryText()
$notes = Join-Path $src 'Docs\notes.txt'
[IO.File]::WriteAllText($notes, 'changed!')
$j = Invoke-Job $src $dest { param($j) $j.ExistingMode = 'skip' }
Check 'skip: changed file left alone' ((Find-Record $j '*notes.txt').Status -eq 'Skipped (already exists)')
$j = Invoke-Job $src $dest { param($j) $j.ExistingMode = 'both' }
Check 'both: new copy gets a number' ((Split-Path -Leaf (Find-Record $j '*notes.txt').Dest) -eq 'notes (2).txt')
$j = Invoke-Job $src $dest { param($j) $j.ExistingMode = 'both' }
Check 'both again: no duplicate' ((Find-Record $j '*notes.txt').Status -eq 'Already copied')
$oldFile = (Find-Record $j '*notes.txt').NormalDest + '.old'; [IO.File]::WriteAllText($oldFile, 'keep me')   # a real rescued file named like a backup
$j = Invoke-Job $src $dest { param($j) $j.ExistingMode = 'replace' }
Check 'replace: copied over' ((Find-Record $j '*notes.txt').Status -eq 'Copied' -and [IO.File]::ReadAllText((Find-Record $j '*notes.txt').Dest) -eq 'changed!')
Check 'replace: a file named "<name>.old" is not touched' ([IO.File]::Exists($oldFile) -and [IO.File]::ReadAllText($oldFile) -eq 'keep me')
[IO.File]::Delete($oldFile)
[IO.File]::WriteAllText($notes, 'notes')

Write-Host '4) Two passes: bad spot that reads on the second try'
Remove-Dir $dest
[FileRescue.SourceReader]::SimulateSlowSpots('stuck', 3MB, 50)
$script:onChoose = { param($j)
    $script:hardSeen = @($j.HardList()).Count
    $script:resumeAt = ($j.HardList() | Select-Object -First 1).ResumeAt
    [FileRescue.SourceReader]::SimulateBad = $null      # the drive "recovers"
    $j.HardChoiceMade = $true }
$j = Invoke-Job $srcStuck $dest $null
$r = Find-Record $j '*stuck video.mp4'
Check 'one hard file set aside' ($script:hardSeen -eq 1) "hard=$($script:hardSeen)"
Check 'first pass kept 3 MB' ($script:resumeAt -eq 3MB) "resumeAt=$($script:resumeAt)"
Check 'copied on the second try' ($r.Status -eq 'Copied (on the second try)') $r.Status
Check 'second-try copy identical' (Same-Hash $r.Source $r.Dest)
Check 'hard-files list written' (Test-Path -LiteralPath $j.HardListPath)

Write-Host '5) Two passes: you untick the hard file'
Remove-Dir $dest
[FileRescue.SourceReader]::SimulateSlowSpots('stuck', 3MB, 50)
$script:onChoose = { param($j) foreach ($h in $j.HardList()) { $h.HardSkip = $true }; $j.HardChoiceMade = $true }
$j = Invoke-Job $srcStuck $dest $null
$r = Find-Record $j '*stuck video.mp4'
Check 'kept as "not tried again"' ($r.Status -eq 'Not tried again - partly saved') $r.Status
Check 'partial copy is 3 MB' ((Get-Item -LiteralPath $r.Dest).Length -eq 3MB)
Check 'no temp files left' (@(Get-ChildItem -Recurse -Force $dest -Filter '*.rescue-tmp').Count -eq 0)

Write-Host '5b) A later, smaller attempt never replaces a bigger saved part'
[FileRescue.SourceReader]::SimulateSlowSpots('stuck', 1MB, 50)
$script:onChoose = { param($j) foreach ($h in $j.HardList()) { $h.HardSkip = $true }; $j.HardChoiceMade = $true }
$j = Invoke-Job $srcStuck $dest $null
$r = Find-Record $j '*stuck video.mp4'
Check 'kept the earlier 3 MB part' ((Get-Item -LiteralPath $r.Dest).Length -eq 3MB) "size=$((Get-Item -LiteralPath $r.Dest).Length)"
Check 'counters add up after unticking' ($j.HardFiles -eq 0 -and $j.FilesDone -eq $j.TotalFiles) "hard=$($j.HardFiles) done=$($j.FilesDone)/$($j.TotalFiles)"

Write-Host '6) Two passes: stop at the hard-files question'
Remove-Dir $dest
[FileRescue.SourceReader]::SimulateSlowSpots('stuck', 3MB, 50)
$script:onChoose = { param($j) $j.RequestStop() }
$j = Invoke-Job $srcStuck $dest $null
$r = Find-Record $j '*stuck video.mp4'
Check 'stopped cleanly' ($j.Phase -eq 'Cancelled') $j.Phase
Check 'partial copy kept' ($r.Status -like 'Not tried again (rescue stopped)*' -and (Get-Item -LiteralPath $r.Dest).Length -eq 3MB) $r.Status
Check 'not double-counted after stop' ($j.HardFiles -eq 0) "hard=$($j.HardFiles)"

Write-Host '7) Slow (but readable) file is set aside too'
Remove-Dir $dest
[FileRescue.SourceReader]::SimulateBad = $null
$script:onChoose = $null
$j = Invoke-Job $srcStuck $dest { param($j) $j.SlowReadSeconds = 0; $j.AutoTryHard = $true }
$r = Find-Record $j '*stuck video.mp4'
Check 'set aside as very slow' ($r.DeferReason -like 'very slow*') $r.DeferReason
Check 'still copied identical' (Same-Hash $r.Source $r.Dest)

Write-Host '8) Skip this file'
Remove-Dir $dest
[FileRescue.SourceReader]::SimulateSlowSpots('stuck', 512KB, 300)
$j = [FileRescue.RescueJob]::new(); $j.Sources.Add([FileRescue.SourceItem]::new($srcStuck, $false)); $j.DestRoot = $dest
$j.TwoPass = $false
$j.Start()
while (-not $j.Finished -and $j.CurFailedReads -lt 3) { Start-Sleep -Milliseconds 100 }
Check 'skip accepted' ($j.SkipCurrent())
while (-not $j.Finished) { Start-Sleep -Milliseconds 100 }
$r = Find-Record $j '*stuck video.mp4'
Check 'skipped, part kept' ($r.Status -eq 'Skipped by you - partly saved') $r.Status
Check 'rest of the files done' ($j.Copied -eq 8 -and $j.Problems -eq 4) $j.SummaryText()

if ($Slow) {
    Write-Host '9) Auto-skip after 1 minute of failed reads (takes about a minute)'
    Remove-Dir $dest
    [FileRescue.SourceReader]::SimulateSlowSpots('stuck', 512KB, 2000)
    $j = Invoke-Job $srcStuck $dest { param($j) $j.AutoSkipMinutes = 1; $j.TwoPass = $false }
    $r = Find-Record $j '*stuck video.mp4'
    Check 'gave up automatically' ($r.Status -eq 'Skipped (drive stuck) - partly saved') $r.Status
}
[FileRescue.SourceReader]::SimulateBad = $null

# Disk health reports only. No disk is read: the reports are made from text.
Write-Host '10) Disk health (SMART) reports'
function New-Report([string[]]$f) { [FileRescue.SmartReport]::FromLine($f -join "`t") }
$full = New-Report @('3', '1', 'Caution', 'Seagate X', 'USB', '', '40', '-1', '9', '1', '0', '0', 'one reason')
$empty = New-Report @('3', '0', '', 'Seagate X', 'USB', 'needs admin', '-1', '-1', '-1', '-1', '-1', '-1', '')
$other = New-Report @('3', '0', '', 'SanDisk', 'USB', 'needs admin', '-1', '-1', '-1', '-1', '-1', '-1', '')
Check 'round trip keeps every field' ([FileRescue.SmartReport]::FromLine($full.ToLine()).ToLine() -eq $full.ToLine())
Check 'a broken line is rejected' ($null -eq [FileRescue.SmartReport]::FromLine('garbage'))
Check 'an empty answer keeps the full one' (-not $empty.Replaces($full))
Check 'another disk on the same number replaces it' $other.Replaces($full)

Write-Host ''
if ($script:fails -eq 0) { Write-Host 'All engine checks passed.' -ForegroundColor Green } else { Write-Host "$($script:fails) check(s) failed." -ForegroundColor Red }
exit $script:fails
