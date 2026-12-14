# Runs the built-in self-test of the main app (app\FileRescue.exe) and of the PowerShell window.
# Each one clicks through every step on generated test data (with a simulated "stuck" file),
# saves screenshots, and writes a log. No real drive is read.
#   powershell -ExecutionPolicy Bypass -File tests\Run-SelfTests.ps1 [-Exe <path>] [-OutDir <folder>] [-Only exe|ps]
# Then look at the PNGs in OutDir. Exit code = number of runs with errors.
param(
    [string]$Exe,
    [string]$OutDir = (Join-Path $env:TEMP 'FileRescueSelfTest'),
    [ValidateSet('both', 'exe', 'ps')][string]$Only = 'both'
)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$tool = Split-Path -Parent $here
if (-not $Exe) { $Exe = Join-Path $tool 'app\FileRescue.exe' }

if ([IO.Directory]::Exists("\\?\$OutDir")) { [IO.Directory]::Delete("\\?\$OutDir", $true) }   # \\?\ so names ending in ". " can be deleted
New-Item -ItemType Directory -Force $OutDir | Out-Null
& (Join-Path $here 'New-TestData.ps1') -Root (Join-Path $OutDir 'data') -WithStuckFile | Out-Null
$src = Join-Path $OutDir 'data\My Work'
$bad = 0

function Show-Log([string]$txt) {
    if (-not (Test-Path $txt)) { Write-Host '  no log written - the window probably crashed or timed out' -ForegroundColor Red; return 1 }
    $lines = Get-Content $txt
    $lines | Where-Object { $_ -match '^(RESULT|MESSAGE: Rescue|STUCK DETAILS|PAUSED|SKIP BUTTON)' -or $_ -match 'ERROR|Window error|LATER |First pass done|Second pass|SKIPPED ' } |
        ForEach-Object { Write-Host "  $_" }
    if ($lines -match 'ERROR|Window error|SKIP BUTTON WAS DISABLED') { return 1 }
    return 0
}

if ($Only -ne 'ps') {
    Write-Host "Main app: $Exe"
    $p = Start-Process -FilePath $Exe -ArgumentList '--selftest', "`"$OutDir\exe`"", "`"$src`"", "`"$OutDir\exe-dest`"" -PassThru
    if (-not $p.WaitForExit(180000)) { $p.Kill(); Write-Host '  TIMEOUT' -ForegroundColor Red; $bad++ }
    $bad += Show-Log "$OutDir\exe.txt"
}
if ($Only -ne 'exe') {
    Write-Host 'PowerShell window: FileRescue.ps1'
    $p = Start-Process powershell.exe -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$(Join-Path $tool 'FileRescue.ps1')`"",
        '-SelfTestShot', "`"$OutDir\ps.png`"", '-SelfTestFolder', "`"$src`"", '-SelfTestDest', "`"$OutDir\ps-dest`"" -PassThru
    if (-not $p.WaitForExit(180000)) { $p.Kill(); Write-Host '  TIMEOUT' -ForegroundColor Red; $bad++ }
    $bad += Show-Log "$OutDir\ps.txt"
}

Write-Host ''
Write-Host 'Screenshots:'
Get-ChildItem $OutDir -Filter *.png | ForEach-Object { Write-Host "  $($_.FullName)" }
exit $bad
