# Builds a small "My Work" folder full of deliberately awkward files for testing File Rescue.
# Never touches a real drive. Usage:
#   powershell -ExecutionPolicy Bypass -File tests\New-TestData.ps1 -Root <folder> [-WithStuckFile]
# Creates <Root>\My Work. With -WithStuckFile it also adds a 64 MB "stuck video.mp4"; the engine's
# SourceReader.SimulateSlowSpots('stuck', ...) hook then pretends that file sits on bad sectors.
#
# Expected result of copying it (12 files, no stuck file):
#   Copied 8   (good.docx, good.pdf, good.jpg, good.png, notes.txt, report.zip, long path file.txt,
#               "bad name from phone. " -> renamed)
#   Problems 4 (blanked.xlsx = all zeros, broken.docx = cut short -> Damaged;
#               cut-off.pdf, cut-off.jpg = cut short -> Repaired)
param(
    [Parameter(Mandatory = $true)][string]$Root,
    [switch]$WithStuckFile
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Long([string]$p) { if ($p.StartsWith('\\?\')) { $p } else { '\\?\' + $p } }
function Write-Bytes([string]$path, [byte[]]$data) { [IO.File]::WriteAllBytes((Long $path), $data) }

$work = Join-Path ([IO.Path]::GetFullPath($Root)) 'My Work'
if ([IO.Directory]::Exists((Long $work))) { [IO.Directory]::Delete((Long $work), $true) }
foreach ($d in 'Docs', 'Photos', 'Empty folder') { [void][IO.Directory]::CreateDirectory((Long (Join-Path $work $d))) }

function New-Zip([hashtable]$entries) {
    $ms = New-Object IO.MemoryStream
    $zip = New-Object IO.Compression.ZipArchive($ms, [IO.Compression.ZipArchiveMode]::Create, $true)
    foreach ($k in $entries.Keys) {
        $e = $zip.CreateEntry($k)
        $w = New-Object IO.StreamWriter($e.Open())
        $w.Write($entries[$k]); $w.Dispose()
    }
    $zip.Dispose()
    , $ms.ToArray()
}

function New-Image([string]$format) {
    $bmp = New-Object Drawing.Bitmap 120, 80
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.Clear([Drawing.Color]::SteelBlue)
    $g.FillEllipse([Drawing.Brushes]::Gold, 20, 10, 60, 60)
    $g.DrawString('test', (New-Object Drawing.Font('Arial', 12)), [Drawing.Brushes]::White, 60, 50)
    $g.Dispose()
    $ms = New-Object IO.MemoryStream
    $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::$format)
    $bmp.Dispose()
    , $ms.ToArray()
}

$docx = New-Zip @{
    '[Content_Types].xml' = '<?xml version="1.0"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"/>'
    'word/document.xml'   = '<?xml version="1.0"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>' + ('Hello from the test document. ' * 40) + '</w:t></w:r></w:p></w:body></w:document>'
}
Write-Bytes (Join-Path $work 'Docs\good.docx') $docx
Write-Bytes (Join-Path $work 'Docs\broken.docx') ($docx[0..([int]($docx.Length * 0.6))])           # cut short: no end record
Write-Bytes (Join-Path $work 'Docs\blanked.xlsx') (New-Object byte[] 10000)                         # all zeros
Write-Bytes (Join-Path $work 'Docs\report.zip') (New-Zip @{ 'readme.txt' = ('Quarterly numbers. ' * 60) })
Write-Bytes (Join-Path $work 'Docs\good.pdf') ([Text.Encoding]::ASCII.GetBytes("%PDF-1.4`n1 0 obj << /Type /Catalog >> endobj`ntrailer << >>`n%%EOF`n"))
Write-Bytes (Join-Path $work 'Docs\cut-off.pdf') ([Text.Encoding]::ASCII.GetBytes("%PDF-1.4`n1 0 obj << /Type /Catalog >> en"))
Write-Bytes (Join-Path $work 'Docs\notes.txt') ([Text.Encoding]::ASCII.GetBytes('notes'))
Write-Bytes (Join-Path $work 'Docs\bad name from phone. ') ([Text.Encoding]::ASCII.GetBytes('name ends with a dot and a space'))

$jpg = New-Image 'Jpeg'
Write-Bytes (Join-Path $work 'Photos\good.jpg') $jpg
Write-Bytes (Join-Path $work 'Photos\cut-off.jpg') ($jpg[0..([int]($jpg.Length * 0.6))])           # no end-of-image marker
Write-Bytes (Join-Path $work 'Photos\good.png') (New-Image 'Png')

# a path longer than the old 260-character limit
$deep = Join-Path $work ('Deep\' + ('x' * 120) + '\' + ('y' * 120))
[void][IO.Directory]::CreateDirectory((Long $deep))
Write-Bytes (Join-Path $deep 'long path file.txt') ([Text.Encoding]::ASCII.GetBytes('deep'))

if ($WithStuckFile) {
    # 64 MB that looks like a real MP4 (an "ftyp" box at the start), random after that
    $b = New-Object byte[] (64MB)
    (New-Object Random 7).NextBytes($b)
    $hdr = [byte[]](0, 0, 0, 0x18) + [Text.Encoding]::ASCII.GetBytes('ftypisom')
    [Array]::Copy($hdr, $b, $hdr.Length)
    Write-Bytes (Join-Path $work 'stuck video.mp4') $b
}
Write-Host "Test data ready: $work"
