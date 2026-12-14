#Requires -Version 5.1
<#
    File Rescue
    Copy or move ticked folders from one drive to another - built for failing drives.
    Works offline: nothing to install. AI help is optional and off by default.
    Start it with "Start File Rescue.bat".
#>
param(
    [string]$SelfTestShot,      # internal testing: save a picture of the window here, then close
    [string]$SelfTestFolder,    # internal testing: folder to show in the details panel / rescue
    [string]$SelfTestDest       # internal testing: run a rescue of SelfTestFolder into this folder
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
try {
    if (-not ('FileRescue.RescueJob' -as [type])) {
        $engine = [IO.File]::ReadAllText((Join-Path $here 'RescueEngine.cs'))
        Add-Type -TypeDefinition $engine -Language CSharp -IgnoreWarnings
    }
} catch {
    [void][Windows.Forms.MessageBox]::Show("File Rescue could not start.`n`n$($_.Exception.Message)", 'File Rescue', 'OK', 'Error')
    exit 1
}

[FileRescue.Util]::Init()
try { [void][FileRescue.Native]::SetProcessDPIAware() } catch {}
[Windows.Forms.Application]::EnableVisualStyles()

$g = [Drawing.Graphics]::FromHwnd([IntPtr]::Zero); $script:S = $g.DpiX / 96.0; $g.Dispose()
# Changes a size in points to screen pixels for the current display scale.
function Px([double]$n) { [int][Math]::Round($n * $script:S) }
# Shows a byte count as text, for example "1.4 MB".
function FS([long]$b) { [FileRescue.Util]::FormatSize($b) }

$script:selfTest = [bool]$SelfTestShot
$script:selfTestLog = New-Object Collections.Generic.List[string]
$script:suppressCheck = $false
$script:scanner = $null;  $script:scanShown = $true
$script:health = $null;   $script:healthShown = $true
$script:viewFiles = $null
$script:sortCol = -1;     $script:sortAsc = $true
$script:job = $null;      $script:jobHandled = $true
$script:samples = New-Object Collections.Generic.Queue[object]
$script:drives = @()
$script:volHealth = @{}
$script:smart = @{}   # physical disk number -> its SMART report

# Optional AI features - OFF by default. Prices are USD per million tokens (Anthropic list prices).
$script:aiDir = Join-Path $env:APPDATA 'FileRescue'
# settings saved under the old name move over once
try { $was = Join-Path $env:APPDATA 'FolderRescue'; if (-not (Test-Path $script:aiDir) -and (Test-Path $was)) { Move-Item $was $script:aiDir } } catch { }
$script:aiModels = [ordered]@{
    'claude-opus-5-5'   = @{ Name = 'Claude Opus 5.5  - best answers  ($4 in / $20 out per million tokens)'; In = 4.00; Out = 20.00 }
    'claude-sonnet-5-5' = @{ Name = 'Claude Sonnet 5.5 - cheaper  ($2 in / $10 out per million tokens)'; In = 2.00; Out = 10.00 }
    'claude-haiku-5-5'  = @{ Name = 'Claude Haiku 5.5 - cheapest  ($0.10 in / $0.50 out per million tokens)'; In = 0.10; Out = 0.50 }
}
$script:aiCfg = @{ Enabled = $false; Model = 'claude-opus-5-5'; Effort = 'medium' }
$script:aiKey = ''
$script:aiKeyFromEnv = $false
$script:ai = $null
$script:aiMaxOut = 16000

# Portfolio Design System (see DESIGN.md): IBM Plex Sans from the fonts folder, Segoe UI if it isn't there
$script:plex = New-Object Drawing.Text.PrivateFontCollection
# Loads one IBM Plex Sans font file from the fonts folder. If the file is not there, it uses the fallback font.
function Get-Plex([string]$file, [string]$family, [string]$fallback) {
    try {
        $p = Join-Path (Join-Path $here 'fonts') $file
        if (Test-Path $p) {
            if (-not ('FileRescueUi.Fonts' -as [type])) {
                Add-Type -Namespace FileRescueUi -Name Fonts -MemberDefinition '[DllImport("gdi32.dll", CharSet = CharSet.Unicode)] public static extern int AddFontResourceEx(string f, uint fl, IntPtr r);'
            }
            $script:plex.AddFontFile($p)
            [void][FileRescueUi.Fonts]::AddFontResourceEx($p, 0x10, [IntPtr]::Zero)   # private to this process, for GDI text
            foreach ($f in $script:plex.Families) { if ($f.Name -eq $family) { return $f } }
        }
    } catch {}
    New-Object Drawing.FontFamily $fallback
}
$plexText = Get-Plex 'IBMPlexSans-Regular.ttf' 'IBM Plex Sans' 'Segoe UI'
$plexMed  = Get-Plex 'IBMPlexSans-Medium.ttf' 'IBM Plex Sans Medm' 'Segoe UI Semibold'
$plexSemi = Get-Plex 'IBMPlexSans-SemiBold.ttf' 'IBM Plex Sans SmBld' 'Segoe UI Semibold'
$uiFont   = New-Object Drawing.Font($plexText, 9)
$boldFont = New-Object Drawing.Font($plexSemi, 9)
$headFont = New-Object Drawing.Font($plexMed, 11)
$monoFont = New-Object Drawing.Font('Consolas', 9)
$paper  = [Drawing.Color]::FromArgb(247, 248, 246)   # paper/100
$ink    = [Drawing.Color]::FromArgb(30, 34, 32)      # graphite/900
$sage   = [Drawing.Color]::FromArgb(74, 102, 85)     # sage/600: accent, AI text
$sageHi = [Drawing.Color]::FromArgb(61, 85, 71)      # sage/700: accent hover
$green  = [Drawing.Color]::FromArgb(59, 121, 63)     # green/600: saved
$amber  = [Drawing.Color]::FromArgb(147, 90, 0)      # amber/600: saved with problems
$red    = [Drawing.Color]::FromArgb(171, 65, 58)     # red/600: lost
$gray   = [Drawing.Color]::FromArgb(79, 87, 82)      # graphite/600: secondary text

# Gives a window or dialog the page colour and the ink text colour.
function Set-Paper($f) { $f.BackColor = $paper; $f.ForeColor = $ink }
# Makes a button the main action: sage fill, white text, dark edge.
function Set-Primary($b) {
    $b.BackColor = $sage; $b.ForeColor = [Drawing.Color]::White; $b.Font = $boldFont
    $b.FlatAppearance.BorderColor = [Drawing.Color]::FromArgb(49, 69, 58)    # sage/800 edge
    $b.FlatAppearance.MouseOverBackColor = $sageHi; $b.FlatAppearance.MouseDownBackColor = [Drawing.Color]::FromArgb(49, 69, 58)
}

# ---------------------------------------------------------------- small helpers

# Shows a message box. In self-test mode, it writes the message to the log and returns "No".
function Show-Msg([string]$text, [string]$icon = 'Information', [string]$buttons = 'OK') {
    if ($script:selfTest) { $script:selfTestLog.Add("MESSAGE: $text"); return 'No' }
    return [Windows.Forms.MessageBox]::Show($form, $text, 'File Rescue', $buttons, $icon)
}

# Makes a text label. Use -Bold for strong text and -Head for a section title.
function New-Label([string]$text, [switch]$Bold, [switch]$Head) {
    $l = New-Object Windows.Forms.Label
    $l.Text = $text
    $l.AutoSize = $true
    $l.Margin = New-Object Windows.Forms.Padding 3, (Px 7), 3, 3
    if ($Bold) { $l.Font = $boldFont }
    if ($Head) { $l.Font = $headFont; $l.Margin = New-Object Windows.Forms.Padding 0, (Px 6), 3, (Px 4) }
    $l
}

# Makes a flat button with the house style. The button grows to fit its text.
function New-Button([string]$text, [int]$width = 0) {
    $b = New-Object Windows.Forms.Button
    $b.Text = $text
    $b.AutoSize = $true
    $b.AutoSizeMode = 'GrowAndShrink'
    $b.Padding = New-Object Windows.Forms.Padding (Px 8), (Px 4), (Px 8), (Px 4)
    if ($width) { $b.MinimumSize = New-Object Drawing.Size (Px $width), 0 }
    # secondary button: white face, ink border
    $b.FlatStyle = 'Flat'; $b.UseVisualStyleBackColor = $false
    $b.BackColor = [Drawing.Color]::White; $b.ForeColor = $ink
    $b.FlatAppearance.BorderColor = $ink
    $b.FlatAppearance.MouseOverBackColor = [Drawing.Color]::FromArgb(242, 243, 241)
    $b.FlatAppearance.MouseDownBackColor = [Drawing.Color]::FromArgb(226, 231, 225)
    $b
}

# Makes a panel that puts controls in a row and wraps them to the next line.
function New-Flow {
    $f = New-Object Windows.Forms.FlowLayoutPanel
    $f.AutoSize = $true
    $f.AutoSizeMode = 'GrowAndShrink'
    $f.Dock = 'Fill'
    $f.WrapContents = $true
    $f.Margin = New-Object Windows.Forms.Padding 0
    $f
}

# Makes a grid layout with the given number of rows and columns.
function New-Table([int]$rows, [int]$cols = 1) {
    $t = New-Object Windows.Forms.TableLayoutPanel
    $t.Dock = 'Fill'
    $t.RowCount = $rows
    $t.ColumnCount = $cols
    $t.Margin = New-Object Windows.Forms.Padding 0
    $t
}

# Adds a row to a grid layout. The kind is Auto (fits content), Fill (takes the rest) or a fixed size.
function Add-Row($table, [string]$kind, [double]$size = 0) {
    if ($kind -eq 'Auto') { [void]$table.RowStyles.Add((New-Object Windows.Forms.RowStyle ([Windows.Forms.SizeType]::AutoSize))) }
    elseif ($kind -eq 'Fill') { [void]$table.RowStyles.Add((New-Object Windows.Forms.RowStyle ([Windows.Forms.SizeType]::Percent, 100))) }
    else { [void]$table.RowStyles.Add((New-Object Windows.Forms.RowStyle ([Windows.Forms.SizeType]::Absolute, (Px $size)))) }
}

# Makes a table control with the given columns. Each column is a pair: title and width.
function New-ListView([string[][]]$cols) {
    $lv = New-Object Windows.Forms.ListView
    $lv.View = 'Details'
    $lv.FullRowSelect = $true
    $lv.GridLines = $true
    $lv.Dock = 'Fill'
    $lv.HideSelection = $false
    foreach ($c in $cols) {
        $ch = $lv.Columns.Add($c[0], (Px ([int]$c[1])))
        if ($c.Count -gt 2) { $ch.TextAlign = $c[2] }
    }
    $lv
}

# Shows a time left in words: "under a minute", minutes or hours.
function Format-Eta([double]$secs) {
    if ($secs -lt 60) { return 'under a minute' }
    if ($secs -lt 3600) { return '{0:N0} min' -f ($secs / 60) }
    return '{0:N1} hours' -f ($secs / 3600)
}

# ---------------------------------------------------------------- window layout

$form = New-Object Windows.Forms.Form
$form.Text = 'File Rescue  -  save folders from a failing drive (works offline)'
$form.Font = $uiFont; Set-Paper $form
$form.Size = New-Object Drawing.Size (Px 1280), (Px 880)
$form.MinimumSize = New-Object Drawing.Size (Px 980), (Px 680)
$form.StartPosition = 'CenterScreen'
try { $form.Icon = [Drawing.Icon]::ExtractAssociatedIcon((Join-Path $env:SystemRoot 'System32\RecoveryDrive.exe')) } catch {}

$tips = New-Object Windows.Forms.ToolTip
$tips.AutoPopDelay = 20000

$main = New-Table 2
$main.Padding = New-Object Windows.Forms.Padding (Px 10)
Add-Row $main 'Fill'; Add-Row $main 'Auto'
$form.Controls.Add($main)

$split = New-Object Windows.Forms.SplitContainer
$split.Dock = 'Fill'
$split.Orientation = 'Vertical'
$main.Controls.Add($split, 0, 0)

# ---- left: source drive + folder tree
$left = New-Table 5
Add-Row $left 'Auto'; Add-Row $left 'Auto'; Add-Row $left 'Auto'; Add-Row $left 'Fill'; Add-Row $left 'Auto'
$split.Panel1.Controls.Add($left)
$split.Panel1.Padding = New-Object Windows.Forms.Padding 0, 0, (Px 6), 0

$left.Controls.Add((New-Label '1.  Pick the drive to rescue from' -Head), 0, 0)
$srcRow = New-Flow; $srcRow.WrapContents = $false
$cmbSrc = New-Object Windows.Forms.ComboBox
$cmbSrc.DropDownStyle = 'DropDownList'
$cmbSrc.Width = Px 330
$btnRefresh = New-Button 'Refresh'
$tips.SetToolTip($btnRefresh, 'Look for drives again (for example after plugging one in).')
$btnDiskHealth = New-Button 'Disk health'
$tips.SetToolTip($btnDiskHealth, 'Show the health each disk reports about itself (SMART), like CrystalDiskInfo.')
$srcRow.Controls.AddRange(@($cmbSrc, $btnRefresh, $btnDiskHealth))
$left.Controls.Add($srcRow, 0, 1)
$hint = New-Label 'Tick the folders to save. Click a folder''s name to see what''s inside.'
$hint.ForeColor = $gray
$left.Controls.Add($hint, 0, 2)

$tree = New-Object Windows.Forms.TreeView
$tree.Dock = 'Fill'
$tree.CheckBoxes = $true
$tree.HideSelection = $false
$tree.ItemHeight = Px 22
$left.Controls.Add($tree, 0, 3)

$lblSel = New-Label 'Nothing ticked yet.' -Bold
$lblSel.MaximumSize = New-Object Drawing.Size (Px 420), 0
$left.Controls.Add($lblSel, 0, 4)

# ---- right: details
$right = New-Table 4
Add-Row $right 'Auto'; Add-Row $right 'Absolute' 128; Add-Row $right 'Auto'; Add-Row $right 'Fill'
$split.Panel2.Controls.Add($right)
$split.Panel2.Padding = New-Object Windows.Forms.Padding (Px 6), 0, 0, 0

$right.Controls.Add((New-Label 'Folder details' -Head), 0, 0)
$txtSummary = New-Object Windows.Forms.TextBox
$txtSummary.Multiline = $true
$txtSummary.ReadOnly = $true
$txtSummary.ScrollBars = 'Vertical'
$txtSummary.Dock = 'Fill'
$txtSummary.Font = $monoFont
$txtSummary.BackColor = [Drawing.SystemColors]::Window
$txtSummary.Text = 'Click a folder name on the left to see its files, sizes and types.'
$right.Controls.Add($txtSummary, 0, 1)

$healthRow = New-Flow
$btnHealth = New-Button 'Check these files for damage'
$btnHealth.Enabled = $false
$tips.SetToolTip($btnHealth, 'Reads a small part of every file in this folder to spot damaged or cut-off files before copying. Nothing is changed.')
$lblHealth = New-Label 'Reads a small part of each file to spot damage before you copy.'
$lblHealth.ForeColor = $gray
$btnAiPlan = New-Button 'Ask AI what to save first'
$btnAiDiag = New-Button 'Ask AI about damaged files'
$btnAiPlan.Visible = $false; $btnAiDiag.Visible = $false
$btnAiPlan.ForeColor = $sage; $btnAiDiag.ForeColor = $sage
$tips.SetToolTip($btnAiPlan, 'Sends a short summary of this folder (sub-folder names, sizes, file types, a few file names) to Claude, which suggests what to copy first and what is safe to skip. You see the exact text, token count and cost before anything is sent.')
$tips.SetToolTip($btnAiDiag, 'Sends the names, sizes, detected problems and first 32 bytes of the damaged files to Claude, which explains each one and suggests repair steps. You see the exact text, token count and cost before anything is sent.')
$healthRow.Controls.AddRange(@($btnHealth, $btnAiPlan, $btnAiDiag, $lblHealth))
$right.Controls.Add($healthRow, 0, 2)

$tabs = New-Object Windows.Forms.TabControl
$tabs.Dock = 'Fill'
$tabFiles = New-Object Windows.Forms.TabPage 'Files'
$tabTypes = New-Object Windows.Forms.TabPage 'File types'
$tabUnread = New-Object Windows.Forms.TabPage 'Unreadable folders'
$tabProblems = New-Object Windows.Forms.TabPage 'Rescue problems'
$tabLog = New-Object Windows.Forms.TabPage 'Activity log'
$tabAI = New-Object Windows.Forms.TabPage 'AI advice'
$tabRun = New-Object Windows.Forms.TabPage 'Rescued files'
$tabs.TabPages.AddRange(@($tabFiles, $tabTypes, $tabUnread, $tabLog, $tabRun, $tabProblems, $tabAI))
$txtAI = New-Object Windows.Forms.TextBox
$txtAI.Multiline = $true
$txtAI.ReadOnly = $true
$txtAI.ScrollBars = 'Vertical'
$txtAI.Dock = 'Fill'
$txtAI.BackColor = [Drawing.SystemColors]::Window
$txtAI.Text = "AI features are off. Everything else in File Rescue works without them.`r`n`r`nTo use them, tick 'AI help' under Options and add your Claude API key. AI needs the internet; every request shows exactly what will be sent, how many tokens it uses and what it costs, and waits for your OK."
$tabAI.Controls.Add($txtAI)
$right.Controls.Add($tabs, 0, 3)

$lvFiles = New-ListView @(@('Name', '240'), @('In folder', '200'), @('Size', '85', 'Right'), @('Type', '60'), @('Category', '85'),
                          @('Modified', '120'), @('Created', '120'), @('Attributes', '90'), @('Health', '300'))
$lvFiles.VirtualMode = $true
$lvFiles.VirtualListSize = 0
$tabFiles.Controls.Add($lvFiles)
$tips.SetToolTip($lvFiles, 'Click a column heading to sort. Double-click a file to show it in Explorer.')

$lvTypes = New-ListView @(@('Type', '110'), @('Category', '110'), @('Files', '80', 'Right'), @('Total size', '100', 'Right'), @('Share of folder', '110', 'Right'))
$tabTypes.Controls.Add($lvTypes)

$lstUnread = New-Object Windows.Forms.ListBox
$lstUnread.Dock = 'Fill'
$lstUnread.HorizontalScrollbar = $true
$tabUnread.Controls.Add($lstUnread)

$lvProblems = New-ListView @(@('Result', '110'), @('Original file', '280'), @('Saved as', '280'), @('What is wrong', '300'), @('What was done', '300'), @('Problem report', '260'))
$tabProblems.Controls.Add($lvProblems)
$tips.SetToolTip($lvProblems, 'Double-click to show the saved file in Explorer.')

# live list of every file in the rescue and what happened to it
$script:runGroups = @('All', 'Copied', 'Already there', 'Saved with problems', 'Hard files (later)', 'Skipped', 'Could not be saved', 'Still to do')
$script:runView = New-Object Collections.Generic.List[object]
$script:lastRunFill = [DateTime]::MinValue
$script:fillingFilter = $false
$runTop = New-Object Windows.Forms.Panel
$runTop.Dock = 'Top'
$runTop.Height = Px 32
$lblShow = New-Label 'Show:'
$lblShow.Location = New-Object Drawing.Point (Px 4), (Px 8)
$cmbRunFilter = New-Object Windows.Forms.ComboBox
$cmbRunFilter.DropDownStyle = 'DropDownList'
$cmbRunFilter.Location = New-Object Drawing.Point (Px 50), (Px 4)
$cmbRunFilter.Width = Px 240
[void]$cmbRunFilter.Items.AddRange([object[]]$script:runGroups)
$cmbRunFilter.SelectedIndex = 0
$lblRunHint = New-Label 'Double-click a file to show it in Explorer.'
$lblRunHint.ForeColor = $gray
$lblRunHint.Location = New-Object Drawing.Point (Px 300), (Px 8)
$runTop.Controls.AddRange(@($lblShow, $cmbRunFilter, $lblRunHint))
$lvRun = New-ListView @(@('Result', '150'), @('File', '220'), @('Size', '80', 'Right'), @('Original folder', '300'), @('Saved as', '300'), @('Details', '360'))
$lvRun.VirtualMode = $true
$lvRun.VirtualListSize = 0
$tabRun.Controls.Add($lvRun)
$tabRun.Controls.Add($runTop)

$txtLog = New-Object Windows.Forms.TextBox
$txtLog.Multiline = $true
$txtLog.ReadOnly = $true
$txtLog.ScrollBars = 'Both'
$txtLog.WordWrap = $false
$txtLog.Dock = 'Fill'
$txtLog.Font = $monoFont
$txtLog.BackColor = [Drawing.SystemColors]::Window
$tabLog.Controls.Add($txtLog)

# ---- bottom: destination, options, start
$bottom = New-Table 7
$bottom.AutoSize = $true
$bottom.AutoSizeMode = 'GrowAndShrink'
1..7 | ForEach-Object { Add-Row $bottom 'Auto' }
$main.Controls.Add($bottom, 0, 1)

$bottom.Controls.Add((New-Label '2.  Choose where to save them' -Head), 0, 0)
$dstRow = New-Flow
$cmbDst = New-Object Windows.Forms.ComboBox
$cmbDst.DropDownStyle = 'DropDownList'
$cmbDst.Width = Px 330
$txtDst = New-Object Windows.Forms.TextBox
$txtDst.Width = Px 380
$btnBrowse = New-Button 'Browse...'
$lblFree = New-Label ''
$lblFree.ForeColor = $gray
$dstRow.Controls.AddRange(@((New-Label 'Drive:'), $cmbDst, (New-Label 'Folder:'), $txtDst, $btnBrowse, $lblFree))
$bottom.Controls.Add($dstRow, 0, 1)

$bottom.Controls.Add((New-Label '3.  Options' -Head), 0, 2)
$optPanel = New-Flow
$rbCopy = New-Object Windows.Forms.RadioButton -Property @{ Text = 'Copy (safest for a damaged drive)'; AutoSize = $true; Checked = $true }
$rbMove = New-Object Windows.Forms.RadioButton -Property @{ Text = 'Move (delete originals after a checked copy)'; AutoSize = $true }
$chkVerify  = New-Object Windows.Forms.CheckBox -Property @{ Text = 'Double-check every copy'; AutoSize = $true; Checked = $true }
$chkRecover = New-Object Windows.Forms.CheckBox -Property @{ Text = 'Rescue readable parts of damaged files'; AutoSize = $true; Checked = $true }
$chkRepair  = New-Object Windows.Forms.CheckBox -Property @{ Text = 'Repair cut-off photos and PDFs'; AutoSize = $true; Checked = $true }
$chkNames   = New-Object Windows.Forms.CheckBox -Property @{ Text = 'Fix names Windows can''t use'; AutoSize = $true; Checked = $true }
$chkReports = New-Object Windows.Forms.CheckBox -Property @{ Text = 'Write a .txt problem report for each damaged file'; AutoSize = $true; Checked = $true }
$chkRO      = New-Object Windows.Forms.CheckBox -Property @{ Text = 'Remove read-only flag'; AutoSize = $true }
$lblExisting = New-Label 'If a file already exists:'
$lblExisting.Margin = New-Object Windows.Forms.Padding 3, (Px 5), 3, 3
$cmbExisting = New-Object Windows.Forms.ComboBox
$cmbExisting.DropDownStyle = 'DropDownList'
$cmbExisting.Width = Px 330
[void]$cmbExisting.Items.AddRange(@(
    'Skip it if it''s the same, otherwise replace it (recommended)',
    'Always skip it',
    'Replace it',
    'Keep both (new copy gets a number, e.g. photo (2).jpg)'))
$cmbExisting.SelectedIndex = 0
$script:existingModes = @('same', 'skip', 'replace', 'both')
$lblStuck = New-Label 'Give up on a hard file:'
$lblStuck.Margin = New-Object Windows.Forms.Padding 3, (Px 5), 3, 3
$cmbStuck = New-Object Windows.Forms.ComboBox
$cmbStuck.DropDownStyle = 'DropDownList'
$cmbStuck.Width = Px 300
[void]$cmbStuck.Items.AddRange(@(
    'Skip it after 2 min of failed reads',
    'Skip it after 5 min of failed reads (recommended)',
    'Skip it after 15 min of failed reads',
    'Never skip automatically'))
$cmbStuck.SelectedIndex = 1
$script:stuckMinutes = @(2, 5, 15, 0)
$lblBad = New-Label 'Bad or slow spots:'
$lblBad.Margin = New-Object Windows.Forms.Padding 3, (Px 5), 3, 3
$cmbBad = New-Object Windows.Forms.ComboBox
$cmbBad.DropDownStyle = 'DropDownList'
$cmbBad.Width = Px 420
[void]$cmbBad.Items.AddRange(@(
    'Save easy files first, then ask me which hard files to try (recommended)',
    'Save easy files first, then try the hard files automatically',
    'Deal with each file as it comes'))
$cmbBad.SelectedIndex = 0
$chkAI = New-Object Windows.Forms.CheckBox -Property @{ Text = 'AI help (optional, needs internet)'; AutoSize = $true; ForeColor = $sage }
$btnAiSettings = New-Button 'AI settings...'
$btnAiSettings.Margin = New-Object Windows.Forms.Padding 0, 0, 3, 0
$optPanel.Controls.AddRange(@($rbCopy, $rbMove, $chkVerify, $chkRecover, $chkRepair, $chkNames, $chkReports, $chkRO, $lblExisting, $cmbExisting, $lblBad, $cmbBad, $lblStuck, $cmbStuck, $chkAI, $btnAiSettings))
$tips.SetToolTip($cmbBad, "A file that hits an unreadable or very slow spot is set aside at once instead of the drive grinding on it.`nEverything that reads cleanly is saved first; the hard files are tried at the end, carrying on from where they stopped.")
$tips.SetToolTip($cmbStuck, "Bad spots on a failing drive can make one file take hours.`nAfter this much time lost to unreadable spots, the part read so far is kept in the problem folder and the rescue moves on.`nYou can also press 'Skip this file' at any time.")
$tips.SetToolTip($chkAI, 'Turns on two optional AI buttons in the folder details. Copying, checking and repairing never use AI or the internet.')
$bottom.Controls.Add($optPanel, 0, 3)
$tips.SetToolTip($rbCopy, 'Leaves the old drive untouched. Recommended for a failing drive.')
$tips.SetToolTip($rbMove, 'Deletes each original only after its copy has been checked. Files with problems are never deleted. This writes to the old drive, which adds strain.')
$tips.SetToolTip($chkVerify, 'Re-reads every new copy from the healthy drive and compares a SHA-256 fingerprint. Does not add strain to the old drive.')
$tips.SetToolTip($chkRecover, 'When part of a file sits on a bad sector, save everything around it and fill the unreadable bits with blanks, instead of giving up on the whole file.')
$tips.SetToolTip($chkRepair, 'Photos (JPEG) and PDFs that were cut short get their missing end marker added so they open again.')
$tips.SetToolTip($chkNames, 'Renames files whose names contain characters Windows rejects (for example from a Mac or phone).')
$tips.SetToolTip($chkReports, 'At the end, a .txt file is saved next to every damaged file (or where an unsaved file would have gone) explaining what is wrong, what was done and what you can try.')
$tips.SetToolTip($cmbExisting, "Skip if same: perfect for carrying on after a stop - finished files are skipped, changed or incomplete ones copied again.`nAlways skip: never touch a file that's already there.`nReplace: always copy again over the existing file.`nKeep both: leave the existing file and save the new copy with a number.")

$actRow = New-Table 1 6
$actRow.AutoSize = $true
$actRow.AutoSizeMode = 'GrowAndShrink'
1..5 | ForEach-Object { [void]$actRow.ColumnStyles.Add((New-Object Windows.Forms.ColumnStyle ([Windows.Forms.SizeType]::AutoSize))) }
[void]$actRow.ColumnStyles.Add((New-Object Windows.Forms.ColumnStyle ([Windows.Forms.SizeType]::Percent, 100)))
Add-Row $actRow 'Auto'
$btnStart = New-Button 'Start rescue' 150; Set-Primary $btnStart
$btnStart.Font = $boldFont
$btnStart.Margin = New-Object Windows.Forms.Padding 0, (Px 8), (Px 6), 0
$btnPause = New-Button 'Pause' 90
$btnPause.Enabled = $false
$btnPause.Margin = New-Object Windows.Forms.Padding 0, (Px 8), (Px 6), 0
$tips.SetToolTip($btnPause, 'Pauses the rescue: nothing is read from the old drive until you press Continue. Handy to let a struggling drive cool down.')
$btnSkip = New-Button 'Skip this file' 110
$btnSkip.Enabled = $false
$btnSkip.Margin = New-Object Windows.Forms.Padding 0, (Px 8), (Px 6), 0
$tips.SetToolTip($btnSkip, 'Gives up on the file being copied now and moves on. Whatever was read so far is kept in the "_Problem Files" folder.')
$btnStop = New-Button 'Stop' 80
$btnStop.Enabled = $false
$btnStop.Margin = New-Object Windows.Forms.Padding 0, (Px 8), (Px 6), 0
$btnReports = New-Button 'Write problem reports (.txt)'
$btnReports.Visible = $false
$btnReports.Margin = New-Object Windows.Forms.Padding 0, (Px 8), (Px 10), 0
$tips.SetToolTip($btnReports, 'Saves a .txt file next to every damaged or unsaved file, explaining the problem, what was done and what you can try.')
$progress = New-Object Windows.Forms.ProgressBar
$progress.Dock = 'Fill'
$progress.Maximum = 1000
$progress.Margin = New-Object Windows.Forms.Padding 0, (Px 10), 0, (Px 2)
$actRow.Controls.Add($btnStart, 0, 0); $actRow.Controls.Add($btnPause, 1, 0); $actRow.Controls.Add($btnSkip, 2, 0); $actRow.Controls.Add($btnStop, 3, 0)
$actRow.Controls.Add($btnReports, 4, 0); $actRow.Controls.Add($progress, 5, 0)
$bottom.Controls.Add($actRow, 0, 4)

$lblStatus = New-Label 'Ready.' -Bold
$bottom.Controls.Add($lblStatus, 0, 5)
$lblCurrent = New-Object Windows.Forms.Label
$lblCurrent.AutoSize = $false
$lblCurrent.Dock = 'Fill'
$lblCurrent.Height = Px 100
$lblCurrent.Font = $monoFont
$lblCurrent.BackColor = [Drawing.SystemColors]::Window
$lblCurrent.Padding = New-Object Windows.Forms.Padding (Px 6), (Px 4), (Px 6), (Px 2)
$lblCurrent.Visible = $false
$bottom.Controls.Add($lblCurrent, 0, 6)

# ---------------------------------------------------------------- drives

# Starts reading the health that Windows reports for each drive letter. It does not wait for the answer.
# A failing disk can make Get-Volume stop. Thus it runs in a separate process, and the window stays usable.
# Update-VolumeHealth collects the answer.
function Start-VolumeHealth {
    if ($script:healthProc) { return }   # one check at a time
    try {
        $psi = New-Object Diagnostics.ProcessStartInfo 'powershell.exe', '-NoProfile -NonInteractive -Command "Get-Volume | Where-Object DriveLetter | ForEach-Object { [string]$_.DriveLetter + ''='' + [string]$_.HealthStatus }"'
        $psi.UseShellExecute = $false; $psi.RedirectStandardOutput = $true; $psi.CreateNoWindow = $true
        $p = [Diagnostics.Process]::Start($psi)
        $script:healthRead = $p.StandardOutput.ReadToEndAsync()
        $script:healthDeadline = (Get-Date).AddSeconds(20)
        $script:healthProc = $p
    } catch {}
}

# Collects the health answer when it is ready and shows it in the drive lists. The window's timer calls it.
# After 20 s the check is stopped. Then the health stays unknown.
function Update-VolumeHealth {
    $p = $script:healthProc
    if (-not $p) { return }
    if (-not $p.HasExited) {
        if ((Get-Date) -lt $script:healthDeadline) { return }
        try { $p.Kill() } catch {}
    }
    $script:healthProc = $null
    $h = @{}
    try {
        if ($script:healthRead.Wait(500)) {
            foreach ($line in $script:healthRead.Result -split "`n") {
                $kv = $line.Trim() -split '='
                if ($kv.Count -eq 2 -and $kv[0].Length -eq 1) { $h[$kv[0]] = $kv[1] }
            }
        }
    } catch {}
    $p.Dispose()
    $script:volHealth = $h
    Show-VolumeHealth
}

# Puts the new health into the drive lists. It keeps the user's choices, but it never leaves a drive with problems as the destination.
function Show-VolumeHealth {
    if ($cmbSrc.Items.Count -ne $script:drives.Count) { return }
    $si = $cmbSrc.SelectedIndex; $di = $cmbDst.SelectedIndex
    $script:settingDrives = $true
    try {
        for ($i = 0; $i -lt $script:drives.Count; $i++) { $t = Get-DriveText $script:drives[$i]; $cmbSrc.Items[$i] = $t; $cmbDst.Items[$i] = $t }
        $cmbSrc.SelectedIndex = $si; $cmbDst.SelectedIndex = $di
    } finally { $script:settingDrives = $false }
    # No source chosen yet: suggest the drive that Windows reports problems for.
    if ($si -lt 0) {
        for ($i = 0; $i -lt $script:drives.Count; $i++) {
            if (Test-Unhealthy $script:drives[$i].Name) { $cmbSrc.SelectedIndex = $i; break }
        }
    }
    $di = $cmbDst.SelectedIndex
    if ($di -ge 0) {
        if (Test-Unhealthy $script:drives[$di].Name) { Select-SafeDest }
    }
}

# The health a drive's physical disk reports about itself (SMART), or $null if it has not answered.
function Get-Smart([string]$name) {
    $dn = $script:diskOf[$name.Substring(0, 1)]
    if ($null -eq $dn) { return $null }
    return $script:smart[[uint32]$dn]
}

# Returns true if Windows or the disk itself reports problems for this drive.
function Test-Unhealthy([string]$name) {
    $st = $script:volHealth[$name.Substring(0, 1)]
    if ($st -and $st -ne 'Healthy') { return $true }
    $r = Get-Smart $name
    return ($null -ne $r -and ($r.Verdict -eq 'Bad' -or $r.Verdict -eq 'Caution'))
}

# Keeps a health report. A full answer (for example from the administrator read) is not replaced by an empty one.
function Save-Smart($r) {
    $old = $script:smart[$r.Disk]
    if ($r.Replaces($old)) { $script:smart[$r.Disk] = $r }
}

# Starts reading each disk's own health (SMART) on a background thread. Update-SmartScan collects the answers.
function Start-SmartScan {
    if ($script:smartScan) { return }   # one read at a time
    $disks = @($script:diskOf.Values | Sort-Object -Unique | ForEach-Object { [uint32]$_ })
    if (-not $disks.Count) { return }
    $script:smartScan = New-Object FileRescue.SmartScan
    $script:smartScan.Start([uint32[]]$disks)
    $script:smartDeadline = (Get-Date).AddSeconds(20)
}

# Collects the health answers when they are ready. The window's timer calls it. A stuck disk gets 20 s at most.
function Update-SmartScan {
    $s = $script:smartScan
    if ($s -and ($s.Done -or (Get-Date) -ge $script:smartDeadline)) {
        $script:smartScan = $null
        [Threading.Monitor]::Enter($s.Reports)
        try { $got = $s.Reports.ToArray() } finally { [Threading.Monitor]::Exit($s.Reports) }
        foreach ($r in $got) { Save-Smart $r }
        Show-VolumeHealth
    }
    $p = $script:adminProc
    $ended = $false; if ($p) { try { $ended = $p.HasExited } catch { $ended = $true } }
    if ($p -and ($ended -or (Get-Date) -ge $script:adminDeadline)) {
        $script:adminProc = $null
        try { foreach ($line in [IO.File]::ReadAllLines($script:adminFile)) { $r = [FileRescue.SmartReport]::FromLine($line); if ($r) { Save-Smart $r } } } catch {}
        try { [IO.File]::Delete($script:adminFile) } catch {}
        Show-VolumeHealth
        Show-DiskHealth
    }
}

# Shows the health each physical disk reports about itself (SMART), like CrystalDiskInfo.
# If a disk gave no data (a USB disk gives it only to an administrator), it offers to read it with administrator rights.
function Show-DiskHealth {
    $text = "Each disk reports its own health (SMART). Reading it sends only status commands to the disk: no files are read.`n"
    $missing = @()
    foreach ($dn in @($script:diskOf.Values | Sort-Object -Unique)) {
        $letters = (@($script:diskOf.Keys | Where-Object { $script:diskOf[$_] -eq $dn } | Sort-Object) | ForEach-Object { "${_}:" }) -join ', '
        $r = $script:smart[[uint32]$dn]
        if (-not $r -or -not $r.Available) { $missing += [uint32]$dn }
        $text += "`n[$letters]  " + $(if ($r) { $r.Details } else { "Disk ${dn}: the disk did not answer in time. Press Refresh, then try again.`n" })
    }
    if ($missing.Count -and -not $script:adminProc) {
        if ((Show-Msg ($text + "`nRead the disks without health data with administrator rights?") 'Question' 'YesNo') -eq 'Yes') { Start-SmartAdmin $missing }
    } else { [void](Show-Msg $text) }
}

# Reads SMART with administrator rights in a separate PowerShell process (Windows asks the user first).
# The answer comes back in a file. Update-SmartScan collects it.
function Start-SmartAdmin([uint32[]]$disks) {
    $script:adminFile = Join-Path $env:TEMP ('FileRescue-smart-' + [guid]::NewGuid().ToString('N') + '.txt')
    $cmd = "Add-Type -TypeDefinition ([IO.File]::ReadAllText('{0}')) -Language CSharp -IgnoreWarnings; [FileRescue.Smart]::Save('{1}', [uint32[]]@({2}))" -f `
        ((Join-Path $here 'RescueEngine.cs') -replace "'", "''"), ($script:adminFile -replace "'", "''"), ($disks -join ',')
    try {
        $script:adminProc = Start-Process powershell.exe -Verb RunAs -WindowStyle Hidden -PassThru -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', ([Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($cmd)))
        $script:adminDeadline = (Get-Date).AddSeconds(60)
    } catch { [void](Show-Msg 'Administrator rights were not given.' 'Warning') }
}

# Makes the text for one drive in the drive lists: letter, name, free space, type and any health warning.
function Get-DriveText($d) {
    $label = $d.VolumeLabel; if (-not $label) { $label = 'Local Disk' }
    $kind = switch ([string]$d.DriveType) { 'Removable' { 'USB stick/card' } 'Network' { 'network' } 'CDRom' { 'CD/DVD' } default { 'disk' } }
    $text = '{0}  {1}   -  {2} free of {3}  ({4}, {5})' -f $d.Name, $label, (FS $d.AvailableFreeSpace), (FS $d.TotalSize), $d.DriveFormat, $kind
    $state = $script:volHealth[$d.Name.Substring(0, 1)]
    if ($state -and $state -ne 'Healthy') { $text += '   [!] Windows reports problems' }
    $dn = $script:diskOf[$d.Name.Substring(0, 1)]
    if ($null -ne $dn) { $text += "   - physical disk $dn" }
    $r = Get-Smart $d.Name
    if ($r -and $r.Available) { $text += $(if ($r.Verdict -eq 'Good') { '   ' } else { '   [!] ' }) + $r.Short }
    $text
}

# Picks the healthy drive with the most free space that isn't on the same physical disk as the source.
function Select-SafeDest {
    $si = $cmbSrc.SelectedIndex
    $di = -1; $best = -1
    for ($i = 0; $i -lt $script:drives.Count; $i++) {
        $d = $script:drives[$i]
        if ($si -ge 0 -and (Test-SameDisk $d.Name $script:drives[$si].Name)) { continue }
        if ((Test-Unhealthy $d.Name) -or $d.DriveType -eq 'CDRom') { continue }
        if ($d.AvailableFreeSpace -gt $best) { $best = $d.AvailableFreeSpace; $di = $i }
    }
    if ($di -ge 0) { $cmbDst.SelectedIndex = $di }
}

# Returns true if two paths are on the same physical disk. One failing disk can have more than one drive letter.
function Test-SameDisk([string]$a, [string]$b) {
    if (-not $a -or -not $b) { return $false }
    if ($a.StartsWith('\\') -or $b.StartsWith('\\')) { return $false }   # a network share is never on the local failing disk
    $x = $a.Substring(0, 1); $y = $b.Substring(0, 1)
    if ($x -eq $y) { return $true }
    $dx = $script:diskOf[$x]; $dy = $script:diskOf[$y]
    return ($null -ne $dx -and $null -ne $dy -and $dx -eq $dy)
}

# Reads the drives again and fills both drive lists. It keeps the drives that were chosen before.
function Update-DriveList {
    $prevSrc = $null; $prevDst = $null
    if ($cmbSrc.SelectedIndex -ge 0) { $prevSrc = $script:drives[$cmbSrc.SelectedIndex].Name }
    if ($cmbDst.SelectedIndex -ge 0) { $prevDst = $script:drives[$cmbDst.SelectedIndex].Name }
    Start-VolumeHealth   # the answer comes later; until then the last known health is used
    # which physical disk each drive letter is on (a failing disk can have several drive letters)
    $script:diskOf = @{}
    try { Get-Partition -ErrorAction Stop | Where-Object { $_.DriveLetter } | ForEach-Object { $script:diskOf[[string]$_.DriveLetter] = $_.DiskNumber } } catch {}
    Start-SmartScan   # the answer comes later, like the Windows health above
    $script:drives = @([IO.DriveInfo]::GetDrives() | Where-Object { $ok = $false; try { $ok = $_.IsReady } catch {}; $ok })
    $script:settingDrives = $true
    $cmbSrc.Items.Clear(); $cmbDst.Items.Clear()
    foreach ($d in $script:drives) { $t = Get-DriveText $d; [void]$cmbSrc.Items.Add($t); [void]$cmbDst.Items.Add($t) }
    $script:settingDrives = $false

    # source: keep previous choice, else a drive Windows flags as unhealthy
    $si = -1
    for ($i = 0; $i -lt $script:drives.Count; $i++) {
        $n = $script:drives[$i].Name
        if ($prevSrc -and $n -eq $prevSrc) { $si = $i; break }
        if (-not $prevSrc -and $si -lt 0 -and (Test-Unhealthy $n)) { $si = $i }
    }
    if ($si -ge 0) { $cmbSrc.SelectedIndex = $si } else { $tree.Nodes.Clear() }

    # destination: keep previous choice, else the drive with the most free space that isn't the source
    $di = -1; $best = -1
    for ($i = 0; $i -lt $script:drives.Count; $i++) {
        $d = $script:drives[$i]
        if ($prevDst -and $d.Name -eq $prevDst) { $di = $i; break }
        $risky = ($si -ge 0 -and (Test-SameDisk $d.Name $script:drives[$si].Name)) -or (Test-Unhealthy $d.Name)
        if (-not $risky -and $d.DriveType -ne 'CDRom' -and $d.AvailableFreeSpace -gt $best) { $best = $d.AvailableFreeSpace; $di = $i }
    }
    if ($di -ge 0) { $cmbDst.SelectedIndex = $di }
}

# Shows the free space on the drive of the destination folder.
function Update-FreeLabel {
    $lblFree.Text = ''
    try {
        $root = [IO.Path]::GetPathRoot($txtDst.Text)
        if ($root) { $d = New-Object IO.DriveInfo $root; if ($d.IsReady) { $lblFree.Text = '{0} free on {1}' -f (FS $d.AvailableFreeSpace), $d.Name } }
    } catch {}
}

# ---------------------------------------------------------------- folder tree

# Makes one folder in the tree. Its sub-folders load only when the user opens it.
function New-FolderNode([string]$text, [string]$path, [bool]$filesOnly) {
    $n = New-Object Windows.Forms.TreeNode $text
    $n.Tag = @{ Path = $path; FilesOnly = $filesOnly; Loaded = $filesOnly }
    if (-not $filesOnly) { [void]$n.Nodes.Add((New-Object Windows.Forms.TreeNode 'Loading...')) }
    $n
}

# Loads the sub-folders of one tree node. A folder that cannot be opened shows the error as a node.
function Expand-FolderNode($node) {
    $node.Tag.Loaded = $true
    $tree.BeginUpdate()
    try {
        $node.Nodes.Clear()
        $info = [FileRescue.Util]::ListChildren($node.Tag.Path)
        if ($info.Error) {
            $en = New-Object Windows.Forms.TreeNode ("(Can't open this folder: " + $info.Error.Trim() + ")")
            $en.ForeColor = $red
            [void]$node.Nodes.Add($en)
        }
        if ($info.FileCount -gt 0 -and $info.Dirs.Count -gt 0) {
            $fn = New-FolderNode ('[only the {0:N0} files directly in here, {1}]' -f $info.FileCount, (FS $info.FileBytes)) $node.Tag.Path $true
            $fn.ForeColor = $gray
            [void]$node.Nodes.Add($fn)
        }
        foreach ($d in $info.Dirs) {
            $t = $d.Name
            if ($d.Hidden) { $t += '   (hidden)' }
            [void]$node.Nodes.Add((New-FolderNode $t $d.FullPath $false))
        }
        $script:suppressCheck = $true
        foreach ($c in $node.Nodes) { if ($c.Tag) { $c.Checked = $node.Checked } }
        $script:suppressCheck = $false
    } finally { $tree.EndUpdate() }
}

# Clears the tree and shows the root of the chosen source drive.
function Reset-Tree {
    $tree.Nodes.Clear()
    Reset-Details
    $i = $cmbSrc.SelectedIndex
    if ($i -lt 0) { return }
    $d = $script:drives[$i]
    $label = $d.VolumeLabel; if (-not $label) { $label = 'Local Disk' }
    $root = New-FolderNode ('{0}  {1}   (tick to save the whole drive)' -f $d.Name, $label) $d.Name $false
    $root.NodeFont = $boldFont
    $root.Text = $root.Text   # re-measure with the bold font
    [void]$tree.Nodes.Add($root)
    $root.Expand()
    Update-SelectionLabel
}

# Ticks or clears all the folders below a node.
function Set-ChildChecks($node, [bool]$state) {
    foreach ($c in $node.Nodes) { if ($c.Tag) { $c.Checked = $state; Set-ChildChecks $c $state } }
}

# Returns the highest ticked node of each branch. A ticked folder includes everything below it.
function Get-Ticked {
    $list = New-Object Collections.ArrayList
    function Walk-Nodes($nodes) {
        foreach ($n in $nodes) {
            if (-not $n.Tag) { continue }
            if ($n.Checked) { [void]$list.Add($n) }
            elseif ($n.Tag.Loaded) { Walk-Nodes $n.Nodes }
        }
    }
    Walk-Nodes $tree.Nodes
    , $list
}

# Gives a short name for a ticked node, for the "Ticked" line.
function Get-NodeLabel($n) {
    if ($n.Tag.FilesOnly) { return ('files in ' + (Split-Path -Leaf $n.Tag.Path)) }
    if ($n.Parent -eq $null) { return ('whole drive ' + $n.Tag.Path) }
    return $n.Tag.Path.Substring($n.Tag.Path.LastIndexOf('\') + 1)
}

# Shows how many items are ticked and the names of the first four.
function Update-SelectionLabel {
    $t = Get-Ticked
    if ($t.Count -eq 0) { $lblSel.Text = 'Nothing ticked yet.'; return }
    $names = @($t | Select-Object -First 4 | ForEach-Object { Get-NodeLabel $_ })
    $more = ''; if ($t.Count -gt 4) { $more = ' and {0} more' -f ($t.Count - 4) }
    $lblSel.Text = 'Ticked ({0}): {1}{2}' -f $t.Count, ($names -join ', '), $more
}

$tree.add_BeforeExpand({
    param($s, $e)
    if ($e.Node.Tag -and -not $e.Node.Tag.Loaded) { Expand-FolderNode $e.Node }
})

$tree.add_AfterCheck({
    param($s, $e)
    if ($script:suppressCheck) { return }
    $script:suppressCheck = $true
    try {
        $n = $e.Node
        if (-not $n.Tag) { $n.Checked = $false; return }
        Set-ChildChecks $n $n.Checked
        if (-not $n.Checked) {
            # unticking something inside a ticked folder: untick the parents but keep the brothers and sisters ticked
            $child = $n; $p = $n.Parent
            while ($p -and $p.Checked) {
                $p.Checked = $false
                foreach ($c in $p.Nodes) { if ($c.Tag -and $c -ne $child) { $c.Checked = $true } }
                $child = $p; $p = $p.Parent
            }
        }
    } finally {
        $script:suppressCheck = $false
        Update-SelectionLabel
    }
})

$tree.add_AfterSelect({
    param($s, $e)
    if ($e.Node.Tag) { Show-Details $e.Node.Tag.Path ([bool]$e.Node.Tag.FilesOnly) }
})

# ---------------------------------------------------------------- details panel

# Stops any folder scan or damage check, and clears the details panel.
function Reset-Details {
    if ($script:scanner) { $script:scanner.CancelRequested = $true }
    if ($script:health) { $script:health.CancelRequested = $true }
    $script:scanner = $null; $script:scanShown = $true
    $script:health = $null; $script:healthShown = $true
    $script:viewFiles = $null
    $lvFiles.VirtualListSize = 0
    $lvTypes.Items.Clear()
    $lstUnread.Items.Clear()
    $tabFiles.Text = 'Files'; $tabUnread.Text = 'Unreadable folders'
    $btnHealth.Enabled = $false
    $btnHealth.Text = 'Check these files for damage'
    $lblHealth.Text = 'Reads a small part of each file to spot damage before you copy.'
    $txtSummary.Text = 'Click a folder name on the left to see its files, sizes and types.'
}

# Starts a background scan of one folder. The timer shows the result when the scan is done.
function Show-Details([string]$path, [bool]$filesOnly) {
    Reset-Details
    $script:scanner = [FileRescue.FolderScanner]::new($path, $filesOnly)
    $script:scanShown = $false
    $txtSummary.Text = "Reading $path ..."
    $script:scanner.Start()
}

# Tells if a given size fits on the destination drive. Returns nothing if the drive is not known.
function Get-FitText([long]$bytes) {
    try {
        $root = [IO.Path]::GetPathRoot($txtDst.Text)
        if (-not $root) { return $null }
        $d = New-Object IO.DriveInfo $root
        if (-not $d.IsReady) { return $null }
        if ($bytes -lt $d.AvailableFreeSpace) { return 'Space:       fits on {0} ({1} free there)' -f $d.Name, (FS $d.AvailableFreeSpace) }
        return 'Space:       DOES NOT FIT on {0} - needs {1}, only {2} free' -f $d.Name, (FS $bytes), (FS $d.AvailableFreeSpace)
    } catch { return $null }
}

# Fills the details panel with the totals, warnings and file list of a finished scan.
function Show-ScanResult($sc) {
    $files = $sc.Files
    $sum = [FileRescue.Util]::Summarize($files)
    $lines = New-Object Collections.Generic.List[string]
    $only = ''; if ($sc.FilesOnly) { $only = '   (only the files directly inside)' }
    $lines.Add('Folder:      ' + $sc.Root + $only)
    $lines.Add(('Contents:    {0:N0} files in {1:N0} sub-folders, {2} in total' -f $sum.Files, [Math]::Max(0, $sc.FolderCount - 1), (FS $sum.Bytes)))
    if ($sum.Files -gt 0) {
        if ($sum.Oldest -le $sum.Newest) { $lines.Add(('Dates:       last changed between {0:d MMM yyyy} and {1:d MMM yyyy}' -f $sum.Oldest, $sum.Newest)) }
        $lines.Add(('Biggest:     {0} ({1})' -f $sum.Largest.RelPath, (FS $sum.Largest.Size)))
        $lines.Add(('Attributes:  {0:N0} hidden, {1:N0} system, {2:N0} read-only, {3:N0} empty (0-byte) files' -f $sum.Hidden, $sum.SystemFiles, $sum.ReadOnly, $sum.Empty))
    }
    $warn = @()
    if ($sc.Errors.Count) { $warn += ('{0:N0} places could not be read (see "Unreadable folders")' -f $sc.Errors.Count) }
    if ($sum.LongPaths) { $warn += ('{0:N0} very long paths (handled automatically)' -f $sum.LongPaths) }
    if ($sum.OddNames) { $warn += ('{0:N0} names Windows can''t use (will be renamed)' -f $sum.OddNames) }
    if ($warn.Count) { $lines.Add('Watch out:   ' + ($warn -join '; ')) } else { $lines.Add('Watch out:   nothing unusual in the folder listing') }
    $fit = Get-FitText $sum.Bytes
    if ($fit) { $lines.Add($fit) }
    $txtSummary.Text = $lines -join "`r`n"

    $script:viewFiles = $files
    $script:sortCol = -1
    $lvFiles.VirtualListSize = $files.Count
    $lvFiles.Invalidate()
    $tabFiles.Text = 'Files ({0:N0})' -f $files.Count

    $lvTypes.BeginUpdate()
    $lvTypes.Items.Clear()
    foreach ($t in [FileRescue.Util]::TypeStats($files)) {
        $pct = '-'; if ($sum.Bytes -gt 0) { $pct = '{0:N1} %' -f (100.0 * $t.Bytes / $sum.Bytes) }
        $item = [Windows.Forms.ListViewItem]::new([string[]]@($t.Ext, [FileRescue.Util]::Category($t.Ext), ('{0:N0}' -f $t.Count), (FS $t.Bytes), $pct))
        [void]$lvTypes.Items.Add($item)
    }
    $lvTypes.EndUpdate()

    $lstUnread.BeginUpdate()
    foreach ($er in $sc.Errors) { [void]$lstUnread.Items.Add($er) }
    $lstUnread.EndUpdate()
    if ($sc.Errors.Count) { $tabUnread.Text = 'Unreadable folders ({0})' -f $sc.Errors.Count }
    $btnHealth.Enabled = ($files.Count -gt 0) -and -not $btnStop.Enabled
}

# Called by the timer. Shows the scan progress, then the result when the scan is done.
function Update-ScanView {
    $sc = $script:scanner
    if (-not $sc -or $script:scanShown) { return }
    if (-not $sc.Done) {
        $txtSummary.Text = "Reading {0} ...`r`n{1:N0} files in {2:N0} folders so far" -f $sc.Root, $sc.FileCount, $sc.FolderCount
        return
    }
    $script:scanShown = $true
    Show-ScanResult $sc
}

$lvFiles.add_RetrieveVirtualItem({
    param($s, $e)
    $f = $null
    if ($script:viewFiles -and $e.ItemIndex -lt $script:viewFiles.Count) { $f = $script:viewFiles[$e.ItemIndex] }
    if ($f) {
        $h = $f.Health
        if ($f.HealthDetail) { $h = $f.Health + ': ' + $f.HealthDetail }
        $item = [Windows.Forms.ListViewItem]::new([string[]]@(
            $f.Name, $f.Folder, (FS $f.Size), $f.Ext, [FileRescue.Util]::Category($f.Ext),
            $f.Modified.ToString('yyyy-MM-dd HH:mm'), $f.Created.ToString('yyyy-MM-dd HH:mm'),
            [FileRescue.Util]::AttrText($f.Attributes), $h))
        if ($f.Health -like 'Damaged*' -or $f.Health -eq 'Unreadable') { $item.ForeColor = $red }
    } else {
        $item = [Windows.Forms.ListViewItem]::new([string[]]@('', '', '', '', '', '', '', '', ''))
    }
    $e.Item = $item
})

$lvFiles.add_ColumnClick({
    param($s, $e)
    if (-not $script:viewFiles) { return }
    if ($script:sortCol -eq $e.Column) { $script:sortAsc = -not $script:sortAsc }
    else { $script:sortCol = $e.Column; $script:sortAsc = -not ($e.Column -eq 2 -or $e.Column -eq 5 -or $e.Column -eq 6) }
    [FileRescue.Util]::SortFiles($script:viewFiles, $e.Column, $script:sortAsc)
    $lvFiles.Invalidate()
})

$lvFiles.add_DoubleClick({
    if ($lvFiles.SelectedIndices.Count -and $script:viewFiles) {
        $f = $script:viewFiles[$lvFiles.SelectedIndices[0]]
        Start-Process explorer.exe -ArgumentList ('/select,"' + $f.FullPath + '"')
    }
})

$btnHealth.add_Click({
    if ($script:health -and -not $script:health.Done) { $script:health.CancelRequested = $true; return }
    if (-not $script:scanner -or -not $script:scanner.Done) { return }
    $script:health = [FileRescue.HealthChecker]::new($script:scanner.Files)
    $script:healthShown = $false
    $btnHealth.Text = 'Stop checking'
    $script:health.Start()
})

# Called by the timer. Shows the damage-check progress, then the result when the check is done.
function Update-HealthView {
    $h = $script:health
    if (-not $h -or $script:healthShown) { return }
    $lblHealth.Text = 'Checking {0:N0} of {1:N0} files... {2:N0} problems so far' -f $h.Checked, $h.Total, $h.Problems
    $lvFiles.Invalidate()
    if ($h.Done) {
        $script:healthShown = $true
        $btnHealth.Text = 'Check these files for damage'
        if ($h.Problems -gt 0) {
            $lblHealth.Text = 'Checked {0:N0} of {1:N0} files: {2:N0} look damaged (red). Click the Health heading to list them first.' -f $h.Checked, $h.Total, $h.Problems
            $lblHealth.ForeColor = $red
        } else {
            $lblHealth.Text = 'Checked {0:N0} of {1:N0} files: no damage found.' -f $h.Checked, $h.Total
            $lblHealth.ForeColor = $green
        }
    }
}

# ---------------------------------------------------------------- destination

$cmbSrc.add_SelectedIndexChanged({
    if ($script:settingDrives) { return }
    Reset-Tree
    # never leave the destination on the disk being rescued
    if ($cmbSrc.SelectedIndex -ge 0 -and (Test-SameDisk $txtDst.Text $script:drives[$cmbSrc.SelectedIndex].Name)) { Select-SafeDest }
})
$cmbDst.add_SelectedIndexChanged({
    if ($script:settingDrives -or $cmbDst.SelectedIndex -lt 0) { return }
    $txtDst.Text = Join-Path $script:drives[$cmbDst.SelectedIndex].Name 'Rescued Files'
})
$txtDst.add_TextChanged({ Update-FreeLabel })
$btnRefresh.add_Click({ Update-DriveList })
$btnDiskHealth.add_Click({ Show-DiskHealth })
$btnBrowse.add_Click({
    $fb = New-Object Windows.Forms.FolderBrowserDialog
    $fb.Description = 'Choose the folder where the rescued folders will be saved'
    $fb.ShowNewFolderButton = $true
    if ($txtDst.Text -and (Test-Path -LiteralPath $txtDst.Text)) { $fb.SelectedPath = $txtDst.Text }
    elseif ($cmbDst.SelectedIndex -ge 0) { $fb.SelectedPath = $script:drives[$cmbDst.SelectedIndex].Name }
    if ($fb.ShowDialog($form) -eq 'OK') { $txtDst.Text = $fb.SelectedPath }
})

# ---------------------------------------------------------------- the rescue

# Locks the choices while a rescue runs, and unlocks them after it stops.
function Set-Busy([bool]$busy) {
    foreach ($c in @($cmbSrc, $btnRefresh, $btnDiskHealth, $tree, $cmbDst, $txtDst, $btnBrowse, $optPanel, $btnStart)) { $c.Enabled = -not $busy }
    $btnHealth.Enabled = (-not $busy) -and $script:scanner -and $script:scanner.Done -and $script:scanner.Files.Count -gt 0
    $btnStop.Enabled = $busy
    $btnPause.Enabled = $busy
    if (-not $busy) { $btnPause.Text = 'Pause'; $btnSkip.Enabled = $false }
}

$btnSkip.add_Click({
    $j = $script:job
    if (-not $j -or $j.Finished) { return }
    if ($j.SkipCurrent()) {
        $btnSkip.Enabled = $false
        $txtLog.AppendText(((Get-Date).ToString('HH:mm:ss')) + "  Skipping this file - if the drive is in the middle of a slow read, it can take up to a minute to let go.`r`n")
    }
})

# Refreshes the "Rescued files" tab (every couple of seconds while copying).
function Update-RunList($j, [bool]$force) {
    if (-not $force -and ([DateTime]::UtcNow - $script:lastRunFill).TotalSeconds -lt 2) { return }
    if ($j.Phase -eq 'Scanning' -or $j.Phase -eq 'Waiting') { return }
    $script:lastRunFill = [DateTime]::UtcNow
    $want = $null
    if ($cmbRunFilter.SelectedIndex -gt 0) { $want = $script:runGroups[$cmbRunFilter.SelectedIndex] }
    $counts = @{}
    $view = New-Object Collections.Generic.List[object]
    $n = $j.Records.Count
    for ($i = 0; $i -lt $n; $i++) {
        $r = $j.Records[$i]
        if (-not $r.NormalDest) { continue }   # unreadable folders are in the problems tab
        $g = $r.Group()
        $counts[$g] = 1 + [int]$counts[$g]
        if (-not $want -or $want -eq $g) { $view.Add($r) }
    }
    $script:runView = $view
    $lvRun.VirtualListSize = $view.Count
    $lvRun.Invalidate()
    $script:fillingFilter = $true
    $total = 0; foreach ($v in $counts.Values) { $total += $v }
    for ($i = 0; $i -lt $script:runGroups.Count; $i++) {
        if ($i -eq 0) { $c = $total } else { $c = [int]$counts[$script:runGroups[$i]] }
        $label = '{0} ({1:N0})' -f $script:runGroups[$i], $c
        if ([string]$cmbRunFilter.Items[$i] -ne $label) { $cmbRunFilter.Items[$i] = $label }
    }
    $script:fillingFilter = $false
    $tabRun.Text = 'Rescued files ({0:N0})' -f $view.Count
}

$cmbRunFilter.add_SelectedIndexChanged({ if ($script:job -and -not $script:fillingFilter) { Update-RunList $script:job $true } })

$lvRun.add_RetrieveVirtualItem({
    param($s, $e)
    $r = $null
    if ($e.ItemIndex -lt $script:runView.Count) { $r = $script:runView[$e.ItemIndex] }
    if (-not $r) { $e.Item = [Windows.Forms.ListViewItem]::new([string[]]@('', '', '', '', '', '')); return }
    $g = $r.Group()
    if (-not $r.Done) { if ($script:job -and $r.Source -eq $script:job.CurrentFile) { $res = 'Working on it...' } else { $res = 'Waiting' } }
    elseif ($r.Status) { $res = $r.Status } else { $res = $g }
    $sl = $r.Source.LastIndexOf('\')
    $det = $r.Problem; if (-not $det) { $det = $r.Fix }
    $folder = ''; if ($sl -gt 0) { $folder = $r.Source.Substring(0, $sl) }
    $item = [Windows.Forms.ListViewItem]::new([string[]]@($res, $r.Source.Substring($sl + 1), (FS $r.Size), $folder, $r.Dest, $det))
    switch ($g) {
        'Could not be saved' { $item.ForeColor = $red }
        'Saved with problems' { $item.ForeColor = $amber }
        'Skipped' { $item.ForeColor = $amber }
        'Already there' { $item.ForeColor = $gray }
        'Still to do' { $item.ForeColor = $gray }
    }
    $e.Item = $item
})

$lvRun.add_DoubleClick({
    if ($lvRun.SelectedIndices.Count -eq 0) { return }
    $i = $lvRun.SelectedIndices[0]
    if ($i -ge $script:runView.Count) { return }
    $r = $script:runView[$i]
    if ($r.Dest -and (Test-Path -LiteralPath $r.Dest)) { Start-Process explorer.exe -ArgumentList ('/select,"' + $r.Dest + '"') }
})

# Gets how many characters fit on one line of the "current file" box.
function Get-DetailsWidthChars {
    $cw = [Windows.Forms.TextRenderer]::MeasureText('MMMMMMMMMM', $monoFont).Width / 10.0
    return [int][Math]::Max(30, ($lblCurrent.Width - (Px 20)) / [Math]::Max(1, $cw) - 14)
}

# Pauses the rescue, or continues it after a pause.
function Switch-Pause {
    $j = $script:job
    if (-not $j -or $j.Finished) { return }
    $j.Paused = -not $j.Paused
    $script:samples.Clear()
    $stamp = (Get-Date).ToString('HH:mm:ss')
    if ($j.Paused) {
        $btnPause.Text = 'Continue'
        $txtLog.AppendText("$stamp  Paused - the old drive is not being read. Press Continue when ready.`r`n")
    } else {
        $btnPause.Text = 'Pause'
        $txtLog.AppendText("$stamp  Continuing...`r`n")
    }
    Update-JobView
}
$btnPause.add_Click({ Switch-Pause })

$btnReports.add_Click({
    $j = $script:job
    if (-not $j -or -not $j.Finished) { return }
    $n = $j.WriteProblemReports()
    Flush-Log $j
    Update-ProblemList $j
    $btnReports.Text = "Problem reports saved ($n)"
    [void](Show-Msg ("$n problem report(s) saved.`n`nEach damaged file now has a "".PROBLEM.txt"" file next to it, and each file that couldn't be saved has a "".NOT SAVED.txt"" file where it would have gone. Double-click a row in the ""Rescue problems"" tab to open its report."))
})

# Checks the choices, then starts the rescue on a background thread. It stops with a message if a choice is not safe.
function Start-Rescue($sources, [string]$dest) {
    # $sources: list of @{ Path; FilesOnly }
    if ($sources.Count -eq 0) { [void](Show-Msg 'Tick at least one folder on the left first.' 'Information'); return }
    $dest = $dest.Trim().Trim('"')
    if (-not $dest -or -not [IO.Path]::IsPathRooted($dest)) { [void](Show-Msg 'Choose the folder where the rescued files should be saved (step 2).' 'Information'); return }
    try { $dest = [FileRescue.Util]::NormalizeFolder($dest) } catch { [void](Show-Msg "That destination folder name isn't valid:`n$dest" 'Warning'); return }
    $root = [IO.Path]::GetPathRoot($dest)
    if (-not (Test-Path -LiteralPath $root)) { [void](Show-Msg "Drive $root is not available." 'Warning'); return }

    foreach ($s in $sources) {
        if (-not $s.FilesOnly -and [FileRescue.Util]::IsInside($dest, $s.Path)) {
            [void](Show-Msg ("The destination is inside a folder you are rescuing:`n{0}`n`nPick a destination outside it." -f $s.Path) 'Warning'); return
        }
    }
    $srcRoot = [IO.Path]::GetPathRoot($sources[0].Path)
    if (Test-SameDisk $srcRoot $root) {
        if ($srcRoot -eq $root) { $what = "the same drive you are rescuing from ($root)" }
        else { $what = "$root, which is on the same physical disk as the drive you are rescuing from ($srcRoot)" }
        $a = Show-Msg ("You are saving onto {0}.`n`nIf that disk is failing, the copies could be lost with it, and it adds strain. A different disk is much safer.`n`nContinue anyway?" -f $what) 'Warning' 'YesNo'
        if ($a -ne 'Yes' -and -not $script:selfTest) { return }
    }
    if ($rbMove.Checked) {
        $a = Show-Msg "Move deletes each original after its copy has been checked. Files with problems are never deleted.`n`nOn a failing drive, Copy is safer: deleting means writing to the old drive, which adds strain.`n`nContinue with Move?" 'Warning' 'YesNo'
        if ($a -ne 'Yes') { return }
    }

    $job = [FileRescue.RescueJob]::new()
    foreach ($s in $sources) { $job.Sources.Add([FileRescue.SourceItem]::new([string]$s.Path, [bool]$s.FilesOnly)) }
    $job.DestRoot = $dest
    $job.Move = $rbMove.Checked
    $job.Verify = $chkVerify.Checked -or $rbMove.Checked
    $job.RecoverPartial = $chkRecover.Checked
    $job.RepairFormats = $chkRepair.Checked
    $job.FixNames = $chkNames.Checked
    $job.ExistingMode = $script:existingModes[$cmbExisting.SelectedIndex]
    $job.WriteReports = $chkReports.Checked
    $job.ClearReadOnly = $chkRO.Checked
    $job.AutoSkipMinutes = $script:stuckMinutes[$cmbStuck.SelectedIndex]
    $job.TwoPass = $cmbBad.SelectedIndex -ne 2
    $job.AutoTryHard = $cmbBad.SelectedIndex -eq 1
    $script:choosingShown = $false
    $btnReports.Visible = $false
    $script:runView = New-Object Collections.Generic.List[object]
    $lvRun.VirtualListSize = 0
    $tabRun.Text = 'Rescued files'

    $script:job = $job
    $script:jobHandled = $false
    $script:samples.Clear()
    $txtLog.Clear()
    $lvProblems.Items.Clear(); $tabProblems.Text = 'Rescue problems'
    $tabs.SelectedTab = $tabLog
    $progress.Value = 0
    Set-Busy $true
    $job.Start()
}

$btnStart.add_Click({
    $sources = New-Object Collections.ArrayList
    foreach ($n in (Get-Ticked)) { [void]$sources.Add(@{ Path = $n.Tag.Path; FilesOnly = [bool]$n.Tag.FilesOnly }) }
    Start-Rescue $sources $txtDst.Text
})

$btnStop.add_Click({
    if ($script:job -and -not $script:job.Finished) {
        $script:job.RequestStop()
        $lblStatus.Text = 'Stopping...'
    }
})

# Moves new engine log lines to the log box. It removes the oldest text when the box gets too large.
function Flush-Log($j) {
    $line = $null
    $sb = New-Object Text.StringBuilder
    while ($j.Log.TryDequeue([ref]$line)) { [void]$sb.AppendLine($line) }
    if ($sb.Length) {
        if ($txtLog.TextLength -gt 2000000) { $txtLog.Text = $txtLog.Text.Substring(1000000) }
        $txtLog.AppendText($sb.ToString())
    }
}

# Fills the "Problems" tab with the files that had problems, were skipped or failed.
function Update-ProblemList($j) {
    $lvProblems.BeginUpdate()
    $lvProblems.Items.Clear()
    $n = 0
    foreach ($r in $j.Records) {
        if (-not ($r.IsProblem -or $r.Abandoned -or $r.Status -eq 'Failed')) { continue }
        $saved = $r.Dest; if (-not $saved) { $saved = '(not saved)' }
        $rep = ''; if ($r.ReportFile) { $rep = (Split-Path -Leaf $r.ReportFile) + '  (double-click to open)' }
        $item = [Windows.Forms.ListViewItem]::new([string[]]@($r.Status, $r.Source, $saved, $r.Problem, $r.Fix, $rep))
        if ($r.Status -eq 'Failed') { $item.ForeColor = $red }
        $item.Tag = $r
        [void]$lvProblems.Items.Add($item)
        $n++
    }
    $lvProblems.EndUpdate()
    $tabProblems.Text = 'Rescue problems ({0:N0})' -f $n
}

$lvProblems.add_DoubleClick({
    # open the .txt problem report if there is one, otherwise show the file in Explorer
    if ($lvProblems.SelectedItems.Count) {
        $r = $lvProblems.SelectedItems[0].Tag
        if ($r.ReportFile -and (Test-Path -LiteralPath $r.ReportFile)) { Start-Process notepad.exe -ArgumentList ('"' + $r.ReportFile + '"') }
        elseif ($r.Dest) { Start-Process explorer.exe -ArgumentList ('/select,"' + $r.Dest + '"') }
    }
})

# First pass finished: let the user pick which hard files are worth another try.
function Show-HardChoice($j) {
    $hard = $j.HardList()
    $bytes = 0; $read = 0
    foreach ($r in $hard) { $bytes += $r.Size; $read += $r.ResumeAt }
    $dlg = New-Object Windows.Forms.Form; Set-Paper $dlg
    $dlg.Text = 'Hard files'
    $dlg.Font = $uiFont
    $dlg.Size = New-Object Drawing.Size (Px 980), (Px 580)
    $dlg.StartPosition = 'CenterParent'
    $dlg.MinimizeBox = $false
    $dlg.ShowInTaskbar = $false
    $t = New-Table 3
    $t.Padding = New-Object Windows.Forms.Padding (Px 12)
    Add-Row $t 'Auto'; Add-Row $t 'Fill'; Add-Row $t 'Auto'
    $dlg.Controls.Add($t)
    $msg = New-Object Windows.Forms.Label
    $msg.AutoSize = $true
    $msg.MaximumSize = New-Object Drawing.Size (Px 930), 0
    $msg.Margin = New-Object Windows.Forms.Padding 0, 0, 0, (Px 10)
    $msg.Text = ("First pass done. {0:N0} files that read cleanly are already saved; {1:N0} hard file(s) ({2}) hit an unreadable or very slow spot and were set aside.`r`n`r`n" +
                 "Every retry strains the drive, so untick the files you don't really need. The ticked ones are tried smallest first, carrying on from where they stopped. " +
                 "Unticked files keep the part already read ({3} in total) in the ""_Problem Files"" folder. The list is also saved in:`r`n    {4}") -f ($j.Copied + $j.Skipped + $j.Problems), $hard.Count, (FS $bytes), (FS $read), $j.HardListPath
    $t.Controls.Add($msg, 0, 0)
    $lv = New-ListView @(@('File', '230'), @('Size', '80', 'Right'), @('Read so far', '90', 'Right'), @('Why it was set aside', '280'), @('Folder', '320'))
    $lv.CheckBoxes = $true
    foreach ($r in $hard) {
        $sl = $r.Source.LastIndexOf('\')
        $pct = '-'; if ($r.Size -gt 0) { $pct = '{0:N0}%' -f (100.0 * $r.ResumeAt / $r.Size) }
        $folder = ''; if ($sl -gt 0) { $folder = $r.Source.Substring(0, $sl) }
        $it = [Windows.Forms.ListViewItem]::new([string[]]@($r.Source.Substring($sl + 1), (FS $r.Size), $pct, $r.DeferReason, $folder))
        $it.Checked = $true; $it.Tag = $r
        [void]$lv.Items.Add($it)
    }
    $t.Controls.Add($lv, 0, 1)
    $btns = New-Flow
    $btns.FlowDirection = 'RightToLeft'
    $btns.Margin = New-Object Windows.Forms.Padding 0, (Px 10), 0, 0
    $bGo = New-Button 'Try the ticked files' 170; Set-Primary $bGo
    $bGo.Font = $boldFont
    $bGo.DialogResult = 'OK'
    $bStop = New-Button 'Stop here for now' 150
    $bStop.DialogResult = 'Cancel'
    $bNone = New-Button 'Untick all' 100
    $bAll = New-Button 'Tick all' 90
    $bNone.add_Click({ foreach ($i in $lv.Items) { $i.Checked = $false } })
    $bAll.add_Click({ foreach ($i in $lv.Items) { $i.Checked = $true } })
    $btns.Controls.AddRange(@($bGo, $bStop, $bNone, $bAll))
    $t.Controls.Add($btns, 0, 2)
    $dlg.AcceptButton = $bGo
    $tips.SetToolTip($bStop, 'Ends the rescue now. Hard files keep the part already read; run the rescue again later to retry them.')
    if ($script:selfTest) {
        $dlg.add_Shown({
            $dlg.Refresh()
            $bmp = New-Object Drawing.Bitmap $dlg.Width, $dlg.Height
            $dlg.DrawToBitmap($bmp, (New-Object Drawing.Rectangle 0, 0, $dlg.Width, $dlg.Height))
            $bmp.Save(($SelfTestShot -replace '\.png$', '-hard.png'))
            $dlg.DialogResult = 'OK'
        })
    }
    $res = $dlg.ShowDialog($form)
    $stamp = (Get-Date).ToString('HH:mm:ss')
    if ($res -eq [Windows.Forms.DialogResult]::OK) {
        $n = 0
        foreach ($i in $lv.Items) { $i.Tag.HardSkip = -not $i.Checked; if ($i.Checked) { $n++ } }
        $txtLog.AppendText("$stamp  You chose to try $n of $($hard.Count) hard file(s) again.`r`n")
        $j.HardChoiceMade = $true
    } else {
        $txtLog.AppendText("$stamp  Stopped after the first pass - the hard files keep what was read so far.`r`n")
        $j.RequestStop()
    }
    $dlg.Dispose()
}

# At the end: asks the user where the files with problems go (in their own folder, or with the other files).
function Show-ProblemChoice($j) {
    $dlg = New-Object Windows.Forms.Form; Set-Paper $dlg
    $dlg.Text = 'Files with problems'
    $dlg.Font = $uiFont
    $dlg.Size = New-Object Drawing.Size (Px 960), (Px 540)
    $dlg.StartPosition = 'CenterParent'
    $dlg.MinimizeBox = $false
    $dlg.ShowInTaskbar = $false

    $t = New-Table 3
    $t.Padding = New-Object Windows.Forms.Padding (Px 12)
    Add-Row $t 'Auto'; Add-Row $t 'Fill'; Add-Row $t 'Auto'
    $dlg.Controls.Add($t)

    $probRoot = $j.DestRoot.TrimEnd('\') + '\' + [FileRescue.RescueJob]::ProblemFolderName
    $msg = New-Object Windows.Forms.Label
    $msg.AutoSize = $true
    $msg.MaximumSize = New-Object Drawing.Size (Px 900), 0
    $msg.Margin = New-Object Windows.Forms.Padding 0, 0, 0, (Px 10)
    $msg.Text = ("{0:N0} files had problems that could not be fully fixed. Everything readable was saved, and for now they are in a separate folder:`r`n    {1}`r`n`r`nDo you want to keep them in that separate folder, or put them in their normal places with the other files?" -f $j.Problems, $probRoot)
    $t.Controls.Add($msg, 0, 0)

    $lv = New-ListView @(@('File', '300'), @('What is wrong', '330'), @('What was done', '280'))
    foreach ($r in $j.Records) {
        if (-not $r.IsProblem) { continue }
        [void]$lv.Items.Add([Windows.Forms.ListViewItem]::new([string[]]@((Split-Path -Leaf $r.Source), $r.Problem, $r.Fix)))
    }
    $t.Controls.Add($lv, 0, 1)

    $btns = New-Flow
    $btns.FlowDirection = 'RightToLeft'
    $btns.Margin = New-Object Windows.Forms.Padding 0, (Px 10), 0, 0
    $bKeep = New-Button 'Keep them in the separate folder' 220
    $bKeep.DialogResult = 'Yes'
    $bKeep.Font = $boldFont
    $bPut = New-Button 'Put them with the other files' 200
    $bPut.DialogResult = 'No'
    $btns.Controls.AddRange(@($bKeep, $bPut))
    $t.Controls.Add($btns, 0, 2)
    $dlg.AcceptButton = $bKeep

    if ($script:selfTest) {
        $dlg.add_Shown({
            $dlg.Refresh()
            $bmp = New-Object Drawing.Bitmap $dlg.Width, $dlg.Height
            $dlg.DrawToBitmap($bmp, (New-Object Drawing.Rectangle 0, 0, $dlg.Width, $dlg.Height))
            $bmp.Save(($SelfTestShot -replace '\.png$', '-problems.png'))
            $dlg.DialogResult = 'Yes'
        })
    }
    $res = $dlg.ShowDialog($form)
    $dlg.Dispose()
    return ($res -ne [Windows.Forms.DialogResult]::No)
}

# Called once when the rescue ends. It unlocks the window and shows the result. It writes the problem reports if that option is on.
function Complete-Job($j) {
    Set-Busy $false
    Flush-Log $j
    $progress.Style = 'Continuous'
    $lblCurrent.Text = ''
    $lblCurrent.Visible = $false
    Update-RunList $j $true
    if ($j.Phase -eq 'NoSpace') {
        $progress.Value = 0
        $lblStatus.Text = 'Not started - not enough free space.'
        [void](Show-Msg ("There isn't enough room.`n`nThe ticked folders need {0}, but the destination drive has only {1} free.`n`nUntick some folders, or choose a different drive." -f (FS $j.NeededBytes), (FS $j.FreeBytes)) 'Warning')
        return
    }
    if ($j.Phase -eq 'Done') { $progress.Value = 1000 }
    Update-ProblemList $j
    if ($j.Problems -gt 0) {
        $keep = Show-ProblemChoice $j
        [void]$j.ResolveProblems($keep)
        Flush-Log $j
        Update-ProblemList $j
    }
    $anyBad = ($j.Problems + $j.Failed + $j.SkippedStuck) -gt 0
    if ($anyBad -and $j.WriteReports) {
        [void]$j.WriteProblemReports()
        Flush-Log $j
        Update-ProblemList $j
    }
    $btnReports.Visible = $anyBad
    if ($j.ReportsWritten -gt 0) { $btnReports.Text = 'Write problem reports again' } else { $btnReports.Text = 'Write problem reports (.txt)' }
    switch ($j.Phase) {
        'Done'      { $head = 'Rescue finished.' }
        'Cancelled' { $head = 'Rescue stopped. Press Start again later to carry on - finished files will be skipped.' }
        default     { $head = 'Rescue stopped: ' + $j.FatalError }
    }
    $lblStatus.Text = $head
    $msg = "$head`r`n`r`n" + ("Saved: {0:N0}`r`nAlready there (skipped): {1:N0}`r`nSaved, but with problems: {2:N0}`r`nSkipped because the drive got stuck: {3:N0}`r`nCould not be saved: {4:N0}" -f $j.Copied, $j.Skipped, $j.Problems, $j.SkippedStuck, $j.Failed)
    if ($j.SkippedStuck -gt 0) { $msg += "`r`n(The part read from each stuck file is in the ""_Problem Files"" folder. Rescue everything else first, then try those once more.)" }
    if ($j.NamesFixed) { $msg += "`r`nRenamed (bad names): {0:N0}" -f $j.NamesFixed }
    if ($j.Move) { $msg += "`r`nOriginals deleted: {0:N0}" -f $j.Deleted }
    if ($j.ReportsWritten -gt 0) { $msg += "`r`nProblem reports (.txt) written: {0:N0} - one next to each file with a problem" -f $j.ReportsWritten }
    if ($j.ReportPath) { $msg += "`r`n`r`nA list of every file and what happened to it:`r`n" + $j.ReportPath }
    $msg += "`r`n`r`nOpen the destination folder now?"
    if ($anyBad) { $tabs.SelectedTab = $tabProblems }
    if ((Show-Msg $msg 'Information' 'YesNo') -eq 'Yes') { Start-Process explorer.exe -ArgumentList ('"' + $j.DestRoot + '"') }
}

# Called by the timer. Shows the rescue progress for the current phase, and asks the user when the engine waits.
function Update-JobView {
    $j = $script:job
    if (-not $j -or $script:jobHandled) { return }
    Flush-Log $j
    switch ($j.Phase) {
        'Scanning' {
            if ($j.Paused) {
                if ($progress.Style -ne 'Continuous') { $progress.Style = 'Continuous' }
                $lblStatus.Text = 'Paused while looking through the ticked folders ({0:N0} files found so far). Press Continue when ready.' -f $j.Records.Count
            } else {
                if ($progress.Style -ne 'Marquee') { $progress.Style = 'Marquee' }
                $lblStatus.Text = 'Looking through the ticked folders... {0:N0} files found so far' -f $j.Records.Count
            }
        }
        'Checking space' { $lblStatus.Text = 'Checking there is enough room...' }
        'Choosing' {
            $lblCurrent.Visible = $false
            $btnSkip.Enabled = $false
            $lblStatus.Text = 'First pass done - {0:N0} hard file(s) are waiting for your choice.' -f $j.HardFiles
            Update-RunList $j $false
            if (-not $script:choosingShown) { $script:choosingShown = $true; Show-HardChoice $j }
        }
        { $_ -in @('Copying', 'Hard files') } {
            $passText = ''
            if ($j.TwoPass) { if ($j.Pass -eq 1) { $passText = 'First pass (easy files):  ' } else { $passText = 'Second pass (hard files):  ' } }
            if ($progress.Style -ne 'Continuous') { $progress.Style = 'Continuous' }
            $total = $j.TotalBytes; $done = $j.DoneBytes
            $v = 1000; if ($total -gt 0) { $v = [int][Math]::Min(1000, 1000.0 * $done / $total) }
            $progress.Value = $v
            if ($j.Paused) {
                $lblStatus.Text = $passText + ('paused at {0:N0} of {1:N0} files ({2:N0}%) - the old drive is resting. Press Continue when ready.' -f $j.FilesDone, $j.TotalFiles, ($v / 10))
                $lblCurrent.Text = $j.CurrentDetails((Get-DetailsWidthChars))
                $lblCurrent.Visible = [bool]$lblCurrent.Text
                $btnSkip.Enabled = (-not $j.SkipPending) -and [bool]$j.CurrentFile
                Update-RunList $j $false
                break
            }
            $now = [DateTime]::UtcNow
            $script:samples.Enqueue(@($now, $done))
            while ($script:samples.Count -gt 2 -and ($now - $script:samples.Peek()[0]).TotalSeconds -gt 20) { [void]$script:samples.Dequeue() }
            $first = $script:samples.Peek()
            $secs = ($now - $first[0]).TotalSeconds
            $speed = ''
            if ($secs -gt 2) {
                $bps = ($done - $first[1]) / $secs
                if ($bps -gt 0) { $speed = '   |   {0}/s, about {1} left' -f (FS ([long]$bps)), (Format-Eta (($total - $done) / $bps)) }
                else { $speed = '   |   no progress in the last 20 s' }
            }
            $lblStatus.Text = $passText + ('{0:N0} of {1:N0} files   |   {2} of {3}{4}   |   {5:N0} copied, {6:N0} already there, {7:N0} with problems, {8:N0} hard (later), {9:N0} skipped, {10:N0} failed' -f $j.FilesDone, $j.TotalFiles, (FS $done), (FS $total), $speed, $j.Copied, $j.Skipped, $j.Problems, $j.HardFiles, $j.SkippedStuck, $j.Failed)
            $lblCurrent.Text = $j.CurrentDetails((Get-DetailsWidthChars))
            $lblCurrent.Visible = [bool]$lblCurrent.Text
            if ($j.CurFailedReads -gt 0) { $lblCurrent.ForeColor = $red } else { $lblCurrent.ForeColor = $ink }
            $btnSkip.Enabled = (-not $j.SkipPending) -and [bool]$j.CurrentFile
            Update-RunList $j $false
        }
    }
    if ($j.Finished) {
        $script:jobHandled = $true
        Complete-Job $j
    }
}

# ---------------------------------------------------------------- optional AI features

# Reads the AI settings and the saved API key from %APPDATA%\FileRescue. The main app reads the same ai-settings.json, but it keeps its own key file.
function Import-AiSettings {
    try {
        $p = Join-Path $script:aiDir 'ai-settings.json'
        if (Test-Path -LiteralPath $p) {
            $o = Get-Content -Raw -LiteralPath $p | ConvertFrom-Json
            if ($o.Model -and $script:aiModels.Contains([string]$o.Model)) { $script:aiCfg.Model = [string]$o.Model }
            if ($o.Effort -in @('low', 'medium', 'high')) { $script:aiCfg.Effort = [string]$o.Effort }
            $script:aiCfg.Enabled = [bool]$o.Enabled
        }
    } catch {}
    $script:aiKey = ''; $script:aiKeyFromEnv = $false
    try {
        $kp = Join-Path $script:aiDir 'api-key.dat'
        if (Test-Path -LiteralPath $kp) {
            $ss = (Get-Content -Raw -LiteralPath $kp).Trim() | ConvertTo-SecureString
            $script:aiKey = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($ss))
        }
    } catch {}
    if (-not $script:aiKey -and $env:ANTHROPIC_API_KEY) { $script:aiKey = $env:ANTHROPIC_API_KEY; $script:aiKeyFromEnv = $true }
}

# Writes the AI settings. The API key is saved only if the user asks, and Windows (DPAPI) encrypts it.
function Save-AiSettings([bool]$rememberKey) {
    try {
        [void](New-Item -ItemType Directory -Force -Path $script:aiDir)
        $script:aiCfg | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $script:aiDir 'ai-settings.json') -Encoding UTF8
        $kp = Join-Path $script:aiDir 'api-key.dat'
        if ($rememberKey -and $script:aiKey -and -not $script:aiKeyFromEnv) {
            # encrypted with Windows DPAPI: only this Windows account on this PC can read it back
            ConvertTo-SecureString $script:aiKey -AsPlainText -Force | ConvertFrom-SecureString | Set-Content -LiteralPath $kp -Encoding ASCII
        } elseif (-not $rememberKey -and (Test-Path -LiteralPath $kp)) { Remove-Item -LiteralPath $kp -Force }
    } catch { [void](Show-Msg ("Could not save the AI settings: " + $_.Exception.Message) 'Warning') }
}

# Shows or hides the AI buttons, and tells the user what to do next.
function Update-AiControls {
    $on = [bool]$script:aiCfg.Enabled
    $script:settingAi = $true; $chkAI.Checked = $on; $script:settingAi = $false
    $btnAiPlan.Visible = $on; $btnAiDiag.Visible = $on
    if (-not $on) { $txtAI.Text = "AI features are off. Everything else in File Rescue works without them.`r`n`r`nTo use them, tick 'AI help' under Options and add your Claude API key. AI needs the internet; every request shows exactly what will be sent, how many tokens it uses and what it costs, and waits for your OK." }
    elseif (-not $script:aiKey) { $txtAI.Text = 'AI help is on, but no API key is set yet. Click "AI settings..." to add one.' }
    elseif ($txtAI.Text -like 'AI features are off*' -or $txtAI.Text -like 'AI help is on, but*') {
        $txtAI.Text = "AI help is on (model: $($script:aiCfg.Model), effort: $($script:aiCfg.Effort)).`r`n`r`nClick a folder on the left, then use 'Ask AI what to save first'. After a damage check or a rescue, use 'Ask AI about damaged files'. Answers appear here."
    }
}

# Opens the AI settings dialog: on or off, model and API key.
function Show-AiSettings {
    $dlg = New-Object Windows.Forms.Form; Set-Paper $dlg
    $dlg.Text = 'AI settings'
    $dlg.Font = $uiFont
    $dlg.Size = New-Object Drawing.Size (Px 720), (Px 520)
    $dlg.StartPosition = 'CenterParent'
    $dlg.MinimizeBox = $false; $dlg.MaximizeBox = $false
    $dlg.FormBorderStyle = 'FixedDialog'

    $t = New-Table 10
    $t.Padding = New-Object Windows.Forms.Padding (Px 14)
    1..9 | ForEach-Object { Add-Row $t 'Auto' }; Add-Row $t 'Fill'
    $dlg.Controls.Add($t)

    $intro = New-Object Windows.Forms.Label
    $intro.AutoSize = $true
    $intro.MaximumSize = New-Object Drawing.Size (Px 670), 0
    $intro.Margin = New-Object Windows.Forms.Padding 0, 0, 0, (Px 10)
    $intro.Text = "AI help is optional. Copying, damage checks and repairs never use it.`r`n`r`nWhen you ask for AI help, a short text summary is sent over the internet to Anthropic's Claude API: folder and file names, sizes, file types, detected problems and (for damaged files) the first 32 bytes. Whole files are never uploaded. Before each request you see the exact text, the number of tokens and the cost, and nothing is sent until you click Send.`r`n`r`nYou need your own API key from console.anthropic.com. Usage is billed to that account."
    $t.Controls.Add($intro, 0, 0)

    $cbOn = New-Object Windows.Forms.CheckBox -Property @{ Text = 'Turn on AI features'; AutoSize = $true; Checked = [bool]$script:aiCfg.Enabled; Font = $boldFont }
    $t.Controls.Add($cbOn, 0, 1)

    $t.Controls.Add((New-Label 'Claude API key:'), 0, 2)
    $tbKey = New-Object Windows.Forms.TextBox
    $tbKey.UseSystemPasswordChar = $true
    $tbKey.Width = Px 520
    $tbKey.Text = $script:aiKey
    $t.Controls.Add($tbKey, 0, 3)
    $cbRemember = New-Object Windows.Forms.CheckBox -Property @{ Text = 'Remember the key on this PC (encrypted so only your Windows account can read it)'; AutoSize = $true; Checked = (Test-Path -LiteralPath (Join-Path $script:aiDir 'api-key.dat')) }
    if ($script:aiKeyFromEnv) { $cbRemember.Text = 'Using the key from the ANTHROPIC_API_KEY environment variable'; $cbRemember.Enabled = $false }
    $t.Controls.Add($cbRemember, 0, 4)

    $t.Controls.Add((New-Label 'Model:'), 0, 5)
    $cbModel = New-Object Windows.Forms.ComboBox
    $cbModel.DropDownStyle = 'DropDownList'
    $cbModel.Width = Px 520
    $ids = @($script:aiModels.Keys)
    foreach ($id in $ids) { [void]$cbModel.Items.Add($script:aiModels[$id].Name) }
    $cbModel.SelectedIndex = [Math]::Max(0, [Array]::IndexOf($ids, $script:aiCfg.Model))
    $t.Controls.Add($cbModel, 0, 6)

    $effRow = New-Flow
    $cbEffort = New-Object Windows.Forms.ComboBox
    $cbEffort.DropDownStyle = 'DropDownList'
    $cbEffort.Width = Px 120
    [void]$cbEffort.Items.AddRange(@('low', 'medium', 'high'))
    $cbEffort.SelectedItem = $script:aiCfg.Effort
    $effHint = New-Label 'How hard Claude thinks. Higher = more careful answers, but more output tokens (cost).'
    $effHint.ForeColor = $gray
    $effRow.Controls.AddRange(@((New-Label 'Effort:'), $cbEffort, $effHint))
    $t.Controls.Add($effRow, 0, 7)

    $btns = New-Flow
    $btns.FlowDirection = 'RightToLeft'
    $btns.Margin = New-Object Windows.Forms.Padding 0, (Px 14), 0, 0
    $bOk = New-Button 'Save' 90; $bOk.DialogResult = 'OK'; Set-Primary $bOk
    $bCancel = New-Button 'Cancel' 90; $bCancel.DialogResult = 'Cancel'
    $btns.Controls.AddRange(@($bOk, $bCancel))
    $t.Controls.Add($btns, 0, 8)
    $dlg.AcceptButton = $bOk; $dlg.CancelButton = $bCancel

    if ($script:selfTest) {
        $dlg.add_Shown({
            $dlg.Refresh()
            $bmp = New-Object Drawing.Bitmap $dlg.Width, $dlg.Height
            $dlg.DrawToBitmap($bmp, (New-Object Drawing.Rectangle 0, 0, $dlg.Width, $dlg.Height))
            $bmp.Save(($SelfTestShot -replace '\.png$', '-ai-settings.png'))
            $dlg.DialogResult = 'Cancel'
        })
    }
    if ($dlg.ShowDialog($form) -eq 'OK') {
        $newKey = $tbKey.Text.Trim()
        if ($newKey -ne $script:aiKey) { $script:aiKey = $newKey; $script:aiKeyFromEnv = $false }
        $script:aiCfg.Enabled = $cbOn.Checked
        $script:aiCfg.Model = $ids[$cbModel.SelectedIndex]
        $script:aiCfg.Effort = [string]$cbEffort.SelectedItem
        Save-AiSettings $cbRemember.Checked
    }
    $dlg.Dispose()
    Update-AiControls
}

# Shows a cost in US dollars. Very small costs show as "less than $0.01".
function Format-Cost([double]$usd) {
    if ($usd -lt 0.005) { return 'less than $0.01' }
    return '$' + $usd.ToString('N2')
}

# Gets the price per million tokens for a model.
function Get-Price([string]$model) {
    foreach ($id in $script:aiModels.Keys) { if ($model -like "$id*") { return $script:aiModels[$id] } }
    return $script:aiModels[$script:aiCfg.Model]
}

# Gets a readable error from a failed AI request.
function Get-ApiErrorText($call) {
    try { $m = ($call.Response | ConvertFrom-Json).error.message; if ($m) { return "$($call.Error): $m" } } catch {}
    return $call.Error
}

# Starts an AI request. First it counts the tokens, then it asks the user before anything is sent.
function Start-AiRequest([string]$title, [string]$system, [string]$userText, [int]$typLo, [int]$typHi) {
    if ($script:selfTest) {
        # internal testing never touches the network: just show the confirmation window
        [void](Confirm-AiRequest @{ Title = $title; System = $system; Text = $userText; Lo = $typLo; Hi = $typHi } $null)
        $script:selfTestLog.Add("AI PROMPT ($title, ~$([int](($system.Length + $userText.Length) / 3.5)) tokens):`r`n$userText")
        return
    }
    if ($script:ai -and -not $script:ai.Finished) { [void](Show-Msg 'An AI request is already running. Please wait for it to finish.'); return }
    if (-not $script:aiKey) {
        [void](Show-Msg 'Add your Claude API key in AI settings first.')
        Show-AiSettings
        if (-not $script:aiKey) { return }
    }
    $model = $script:aiCfg.Model
    # Step 1: ask Anthropic for the exact input token count (free, nothing is generated).
    $countBody = @{ model = $model; system = $system; messages = @(@{ role = 'user'; content = $userText }) } | ConvertTo-Json -Depth 6 -Compress
    $call = [FileRescue.AiCall]::new()
    $call.Url = 'https://api.anthropic.com/v1/messages/count_tokens'
    $call.ApiKey = $script:aiKey
    $call.Body = $countBody
    $script:ai = @{ Stage = 'count'; Call = $call; Title = $title; System = $system; Text = $userText; Lo = $typLo; Hi = $typHi; Finished = $false }
    $btnAiPlan.Enabled = $false; $btnAiDiag.Enabled = $false
    $lblHealth.Text = 'AI: counting tokens...'
    $lblHealth.ForeColor = $gray
    $call.Start()
}

# Shows the exact text that will be sent and the cost. It returns true only if the user agrees.
function Confirm-AiRequest($a, $exactTokens) {
    $price = Get-Price $script:aiCfg.Model
    $estimate = [int][Math]::Ceiling(($a.System.Length + $a.Text.Length) / 3.5) + 20
    if ($exactTokens) { $inTok = $exactTokens; $inNote = 'exact count from Anthropic' } else { $inTok = $estimate; $inNote = 'estimate - the exact count was not available' }
    $inCost = $inTok * $price.In / 1e6
    $lo = $inCost + $a.Lo * $price.Out / 1e6
    $hi = $inCost + $a.Hi * $price.Out / 1e6
    $max = $inCost + $script:aiMaxOut * $price.Out / 1e6

    $dlg = New-Object Windows.Forms.Form; Set-Paper $dlg
    $dlg.Text = 'Send this to Claude?'
    $dlg.Font = $uiFont
    $dlg.Size = New-Object Drawing.Size (Px 860), (Px 640)
    $dlg.StartPosition = 'CenterParent'
    $dlg.MinimizeBox = $false
    $t = New-Table 4
    $t.Padding = New-Object Windows.Forms.Padding (Px 14)
    Add-Row $t 'Auto'; Add-Row $t 'Auto'; Add-Row $t 'Fill'; Add-Row $t 'Auto'
    $dlg.Controls.Add($t)

    $info = New-Object Windows.Forms.Label
    $info.AutoSize = $true
    $info.Font = $monoFont
    $info.Margin = New-Object Windows.Forms.Padding 0, 0, 0, (Px 8)
    $info.Text = (@(
        "Request:   $($a.Title)",
        "Model:     $($script:aiCfg.Model)   (effort: $($script:aiCfg.Effort))",
        ('Input:     {0:N0} tokens  ({1})' -f $inTok, $inNote),
        ('Output:    usually {0:N0} - {1:N0} tokens (includes Claude''s thinking), never more than {2:N0}' -f $a.Lo, $a.Hi, $script:aiMaxOut),
        ('Cost:      usually {0} - {1}   |   at most {2}' -f (Format-Cost $lo), (Format-Cost $hi), (Format-Cost $max)),
        'Sent to:   Anthropic (api.anthropic.com) over the internet. Only the text below is sent.'
    ) -join "`r`n")
    $t.Controls.Add($info, 0, 0)
    $t.Controls.Add((New-Label 'Exactly what will be sent:' -Bold), 0, 1)
    $preview = New-Object Windows.Forms.TextBox
    $preview.Multiline = $true; $preview.ReadOnly = $true; $preview.ScrollBars = 'Both'; $preview.WordWrap = $false
    $preview.Dock = 'Fill'; $preview.Font = $monoFont
    $preview.BackColor = [Drawing.SystemColors]::Window
    $preview.Text = ("[Instructions for Claude]`n" + $a.System + "`n`n[Your data]`n" + $a.Text) -replace "\r?\n", "`r`n"
    $t.Controls.Add($preview, 0, 2)
    $btns = New-Flow
    $btns.FlowDirection = 'RightToLeft'
    $btns.Margin = New-Object Windows.Forms.Padding 0, (Px 10), 0, 0
    $bSend = New-Button 'Send' 100; $bSend.DialogResult = 'OK'; Set-Primary $bSend
    $bNo = New-Button 'Cancel' 100; $bNo.DialogResult = 'Cancel'
    $btns.Controls.AddRange(@($bSend, $bNo))
    $t.Controls.Add($btns, 0, 3)
    $dlg.CancelButton = $bNo
    $dlg.ActiveControl = $bNo   # nothing pre-selected; Send needs a deliberate click

    if ($script:selfTest) {
        $dlg.add_Shown({
            $dlg.Refresh()
            $bmp = New-Object Drawing.Bitmap $dlg.Width, $dlg.Height
            $dlg.DrawToBitmap($bmp, (New-Object Drawing.Rectangle 0, 0, $dlg.Width, $dlg.Height))
            $bmp.Save(($SelfTestShot -replace '\.png$', '-ai-confirm.png'))
            $dlg.DialogResult = 'Cancel'
        })
    }
    $res = $dlg.ShowDialog($form)
    $dlg.Dispose()
    return ($res -eq [Windows.Forms.DialogResult]::OK)
}

# Called by the timer. Moves an AI request to its next stage and shows the answer when it comes.
function Update-AiView {
    $a = $script:ai
    if (-not $a -or $a.Finished -or -not $a.Call.Done) { return }
    $call = $a.Call
    if ($a.Stage -eq 'count') {
        $exact = $null
        if (-not $call.Error) {
            try { $exact = [int](($call.Response | ConvertFrom-Json).input_tokens) } catch {}
        } elseif ($call.Status -eq 401 -or $call.Status -eq 403) {
            Stop-Ai ("Your Claude API key was not accepted.`n`n" + (Get-ApiErrorText $call) + "`n`nCheck the key in AI settings.")
            return
        } elseif ($call.Status -eq 0) {
            Stop-Ai ("Couldn't reach the Claude API. AI features need the internet; everything else works offline.`n`n" + $call.Error)
            return
        }
        if (-not (Confirm-AiRequest $a $exact)) { Stop-Ai $null; $lblHealth.Text = 'AI request cancelled - nothing was sent.'; return }

        # Step 2: the real request.
        $model = $script:aiCfg.Model
        $body = @{
            model         = $model
            max_tokens    = $script:aiMaxOut
            system        = $a.System
            messages      = @(@{ role = 'user'; content = $a.Text })
            output_config = @{ effort = $script:aiCfg.Effort }
        }
        $beta = ''
        if ($model -ne 'claude-haiku-5-5') {
            # if a safety check declines the request, Anthropic retries it on a suitable model automatically
            $body.fallbacks = 'default'
            $beta = 'server-side-fallback-2026-07-01'
        }
        $send = [FileRescue.AiCall]::new()
        $send.Url = 'https://api.anthropic.com/v1/messages'
        $send.ApiKey = $script:aiKey
        $send.Beta = $beta
        $send.Body = $body | ConvertTo-Json -Depth 6 -Compress
        $a.Call = $send
        $a.Stage = 'send'
        $a.Started = Get-Date
        $lblHealth.Text = 'AI: Claude is working on it (usually under a minute)...'
        $send.Start()
        return
    }

    # answer arrived
    if ($call.Error) { Stop-Ai ("The AI request failed.`n`n" + (Get-ApiErrorText $call)); return }
    try { $r = $call.Response | ConvertFrom-Json } catch { Stop-Ai 'The AI answer could not be read.'; return }
    $text = (@($r.content) | Where-Object { $_.type -eq 'text' } | ForEach-Object { $_.text }) -join "`n"
    if ($r.stop_reason -eq 'refusal') { $text = 'Claude declined to answer this request.' }
    elseif ($r.stop_reason -eq 'max_tokens') { $text += "`n`n[The answer was cut off because it reached the length limit.]" }
    $inT = [long]$r.usage.input_tokens; $outT = [long]$r.usage.output_tokens
    $price = Get-Price ([string]$r.model)
    $cost = ($inT * $price.In + $outT * $price.Out) / 1e6
    $head = '{0}   ({1:dd MMM yyyy HH:mm})' -f $a.Title, (Get-Date)
    $usage = 'Answered by {0}  |  {1:N0} input + {2:N0} output tokens  |  cost about {3}' -f $r.model, $inT, $outT, (Format-Cost $cost)
    $txtAI.Text = ($head + "`n" + $usage + "`n" + ('-' * 90) + "`n`n" + $text) -replace "\r?\n", "`r`n"
    $tabs.SelectedTab = $tabAI
    Stop-Ai $null
    $lblHealth.Text = 'AI answer ready in the "AI advice" tab (' + $usage.Split('|')[2].Trim() + ').'
    $lblHealth.ForeColor = $sage
}

# Ends an AI request and enables the AI buttons again. It shows a message if the request failed.
function Stop-Ai($message) {
    if ($script:ai) { $script:ai.Finished = $true }
    $btnAiPlan.Enabled = $true; $btnAiDiag.Enabled = $true
    if ($message) { $lblHealth.Text = 'AI request did not complete.'; [void](Show-Msg $message 'Warning') }
}

$planSystem = @'
You help someone rescue files from a failing hard drive. The drive may stop working at any time, and the destination has limited free space, so the order of copying matters.
You get a summary of one folder: its sub-folders with file counts, sizes, newest change date, main file types and a few example file names.
Based only on that summary, write:
1. Rescue first - folders that look personal and irreplaceable (own documents, photos, projects, study or work files), most important first, with a one-line reason each.
2. Rescue next - useful but less critical.
3. Probably safe to skip - things that can be re-downloaded or reinstalled (installers, programs, games, caches, temporary files), with the reason.
4. Space check - whether "Rescue first" fits in the free space given, and what to drop if not.
Use plain, friendly language for a non-technical reader and keep it short. Use folder names exactly as given. When the summary doesn't show enough to judge a folder, say so instead of guessing.
'@

$diagSystem = @'
You are a data-recovery expert helping a non-technical person whose old hard drive is failing.
A rescue tool has already copied their files off the drive. Below are the files it found damaged: for each one you get the name, size, the problem the tool detected, what the tool already did, and the first bytes of the file (as hex and as readable text).
For each file, in a few plain sentences: what probably happened, how likely it is that more can be recovered, and concrete next steps using free tools or the file's own app (for example Word or Excel "Open and Repair", 7-Zip, a photo editor), always working on a copy. If the first bytes show the file is really a different type than its name says, point that out.
Finish with a short summary of which files are worth trying to repair first. Don't claim more than the data supports.
'@

$btnAiPlan.add_Click({
    $sc = $script:scanner
    if (-not $sc -or -not $sc.Done -or $sc.Files.Count -eq 0) { [void](Show-Msg 'Click a folder name on the left first and wait until its details appear. The AI looks at that folder.'); return }
    $groups = [FileRescue.AiData]::GroupByTop($sc.Files)
    $sum = [FileRescue.Util]::Summarize($sc.Files)
    $sb = New-Object Text.StringBuilder
    [void]$sb.AppendLine("Folder being rescued: $($sc.Root)")
    [void]$sb.AppendLine(('Total: {0:N0} files, {1}' -f $sum.Files, (FS $sum.Bytes)))
    try { $d = New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($txtDst.Text)); if ($d.IsReady) { [void]$sb.AppendLine('Free space on the destination drive: ' + (FS $d.AvailableFreeSpace)) } } catch {}
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('Sub-folders, largest first (name | files | size | newest change | main types | example names):')
    $shown = 0; $restBytes = 0; $restCount = 0
    foreach ($g in $groups) {
        if ($shown -ge 150) { $restCount++; $restBytes += $g.Bytes; continue }
        $newest = '-'; if ($g.Newest -gt [DateTime]'1981-01-01') { $newest = $g.Newest.ToString('yyyy-MM') }
        [void]$sb.AppendLine(('- {0} | {1:N0} | {2} | {3} | {4} | {5}' -f $g.Name, $g.Files, (FS $g.Bytes), $newest, $g.TopTypes, (($g.Samples | Select-Object -First 6) -join '; ')))
        $shown++
    }
    if ($restCount) { [void]$sb.AppendLine(('...and {0:N0} smaller folders ({1} in total) not listed.' -f $restCount, (FS $restBytes))) }
    Start-AiRequest 'What to save first' $planSystem $sb.ToString().TrimEnd() 800 3000
})

$btnAiDiag.add_Click({
    $items = New-Object Collections.ArrayList
    $j = $script:job
    if ($j -and $j.Finished) {
        foreach ($r in $j.Records) {
            if (-not ($r.IsProblem -or $r.Status -eq 'Failed')) { continue }
            $peekPath = $null; if ($r.IsProblem -and $r.Dest) { $peekPath = $r.Dest }   # read the saved copy, never the old drive
            [void]$items.Add(@{ Name = (Split-Path -Leaf $r.Source); Size = $r.Size; Problem = $r.Problem; Fix = $r.Fix; Peek = $peekPath })
        }
    }
    if ($items.Count -eq 0 -and $script:health -and $script:health.Done) {
        foreach ($f in $script:scanner.Files) {
            if ($f.Health -notlike 'Damaged*') { continue }
            [void]$items.Add(@{ Name = $f.Name; Size = $f.Size; Problem = $f.HealthDetail; Fix = 'Not copied yet'; Peek = $f.FullPath })
        }
    }
    if ($items.Count -eq 0) { [void](Show-Msg 'There are no damaged files to explain yet. Run "Check these files for damage" on a folder, or do a rescue first.'); return }

    $sb = New-Object Text.StringBuilder
    $n = 0
    foreach ($it in $items) {
        if ($n -ge 40) { [void]$sb.AppendLine(('...and {0} more damaged files not included.' -f ($items.Count - 40))); break }
        $n++
        [void]$sb.AppendLine(('File {0}: {1} ({2})' -f $n, $it.Name, (FS $it.Size)))
        [void]$sb.AppendLine('  Problem found: ' + $it.Problem)
        if ($it.Fix) { [void]$sb.AppendLine('  Already done: ' + $it.Fix) }
        if ($it.Peek) {
            $p = [FileRescue.AiData]::Peek($it.Peek, 32, 160)
            if ($p[0]) { [void]$sb.AppendLine('  First bytes (hex): ' + $p[0]) }
            if ($p[1]) { [void]$sb.AppendLine('  Readable text near the start: ' + $p[1]) }
        }
        [void]$sb.AppendLine('')
    }
    Start-AiRequest ('Explain {0} damaged file(s)' -f $n) $diagSystem $sb.ToString().TrimEnd() (300 + 120 * $n) ([Math]::Min($script:aiMaxOut, 1500 + 300 * $n))
})

$chkAI.add_CheckedChanged({
    if ($script:settingAi) { return }
    if ($chkAI.Checked -and -not $script:aiKey) { $script:aiCfg.Enabled = $true; Show-AiSettings; return }
    $script:aiCfg.Enabled = $chkAI.Checked
    Save-AiSettings (Test-Path -LiteralPath (Join-Path $script:aiDir 'api-key.dat'))
    Update-AiControls
})
$btnAiSettings.add_Click({ Show-AiSettings })

# ---------------------------------------------------------------- timer, start-up, closing

$timer = New-Object Windows.Forms.Timer
$timer.Interval = 300
$timer.add_Tick({
    try { Update-ScanView; Update-HealthView; Update-JobView; Update-AiView; Update-VolumeHealth; Update-SmartScan }
    catch { $txtLog.AppendText('Window error: ' + $_.Exception.Message + "`r`n") }
})

$form.add_Shown({
    $split.SplitterDistance = [int]($split.Width * 0.36)
    $form.Cursor = 'WaitCursor'
    try { Update-DriveList } finally { $form.Cursor = 'Default' }
    Update-FreeLabel
    if (-not $script:selfTest) { Import-AiSettings }
    Update-AiControls
    $timer.Start()

    if ($script:selfTest) {
        # pretend files with "stuck" in their name sit on a slow, damaged area after their first 512 KB
        [FileRescue.SourceReader]::SimulateSlowSpots('stuck', 512KB, 300)
        $script:stSkipped = $false
        $script:stStage = 0
        $st = New-Object Windows.Forms.Timer
        $st.Interval = 1500
        $st.add_Tick({
            try {
                switch ($script:stStage) {
                    0 { if ($SelfTestFolder) { Show-Details $SelfTestFolder $false } }
                    2 { if ($SelfTestFolder) { $btnHealth.PerformClick() } }
                    3 {
                        $script:aiCfg.Enabled = $true; $script:aiKey = 'selftest-no-network'
                        Update-AiControls
                        Show-AiSettings
                        if ($SelfTestFolder) { $btnAiPlan.PerformClick() }
                    }
                    4 {
                        $bmp = New-Object Drawing.Bitmap $form.Width, $form.Height
                        $form.DrawToBitmap($bmp, (New-Object Drawing.Rectangle 0, 0, $form.Width, $form.Height))
                        $bmp.Save($SelfTestShot)
                        if ($SelfTestDest) {
                            $src = New-Object Collections.ArrayList
                            [void]$src.Add(@{ Path = $SelfTestFolder; FilesOnly = $false })
                            Start-Rescue $src $SelfTestDest
                            Switch-Pause
                        }
                    }
                    { $_ -ge 5 } {
                        if ($script:job -and $script:job.Paused) {
                            $script:selfTestLog.Add(('PAUSED: files done={0} phase={1} finished={2} status="{3}"' -f $script:job.FilesDone, $script:job.Phase, $script:job.Finished, $lblStatus.Text))
                            $bmp = New-Object Drawing.Bitmap $form.Width, $form.Height
                            $form.DrawToBitmap($bmp, (New-Object Drawing.Rectangle 0, 0, $form.Width, $form.Height))
                            $bmp.Save(($SelfTestShot -replace '\.png$', '-paused.png'))
                            Switch-Pause
                        }
                        elseif ($script:job -and -not $script:job.Finished -and -not $script:stSkipped -and $script:job.CurFailedReads -gt 2) {
                            $script:stSkipped = $true
                            $tabs.SelectedTab = $tabRun
                            Update-JobView
                            $form.Refresh()
                            $script:selfTestLog.Add("STUCK DETAILS:`r`n" + $lblCurrent.Text)
                            $bmp = New-Object Drawing.Bitmap $form.Width, $form.Height
                            $form.DrawToBitmap($bmp, (New-Object Drawing.Rectangle 0, 0, $form.Width, $form.Height))
                            $bmp.Save(($SelfTestShot -replace '\.png$', '-stuck.png'))
                            if ($btnSkip.Enabled) { $btnSkip.PerformClick() } else { $script:selfTestLog.Add('SKIP BUTTON WAS DISABLED') }
                        }
                        elseif (-not $script:job -or $script:jobHandled) {
                            $tabs.SelectedTab = $tabRun
                            $form.Refresh()
                            $bmp = New-Object Drawing.Bitmap $form.Width, $form.Height
                            $form.DrawToBitmap($bmp, (New-Object Drawing.Rectangle 0, 0, $form.Width, $form.Height))
                            $bmp.Save(($SelfTestShot -replace '\.png$', '-done-files.png'))
                            $btnAiDiag.PerformClick()
                            $script:selfTestLog.Add('LOG:' + "`r`n" + $txtLog.Text)
                            [IO.File]::WriteAllLines(($SelfTestShot -replace '\.png$', '.txt'), $script:selfTestLog)
                            $form.Close()
                        }
                    }
                }
            } catch { $script:selfTestLog.Add('ERROR: ' + $_.Exception.Message + ' @ ' + $_.InvocationInfo.PositionMessage) }
            $script:stStage++
        })
        $st.Start()
    }
})

# Stops a health check that is still waiting on a stuck disk.
$form.add_FormClosed({ if ($script:healthProc) { try { $script:healthProc.Kill() } catch {} } })
$form.add_FormClosing({
    param($s, $e)
    if ($script:job -and -not $script:job.Finished) {
        $a = Show-Msg 'A rescue is still running. Stop it and close? Files already copied are safe; press Start next time to carry on.' 'Warning' 'YesNo'
        if ($a -ne 'Yes' -and -not $script:selfTest) { $e.Cancel = $true; return }
        $script:job.RequestStop()
        $deadline = (Get-Date).AddSeconds(5)
        while (-not $script:job.Finished -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 100 }
    }
    $timer.Stop()
})

try {
    [void]$form.ShowDialog()
} catch {
    [void][Windows.Forms.MessageBox]::Show("File Rescue hit an error and has to close.`n`n$($_.Exception.Message)", 'File Rescue', 'OK', 'Error')
}
