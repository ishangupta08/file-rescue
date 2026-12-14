---
name: test-file-rescue
description: Test File Rescue without touching a real drive - generated test files, simulated bad sectors and stuck files, scripted engine checks, plus self-tests of the desktop app and PowerShell window that click through every step and save screenshots. Use after any change to RescueEngine.cs, winui\ or FileRescue.ps1, before swapping in a new exe, or when the user asks whether something works.
---

# Test File Rescue

**Never test against the user's failing drive** (see the `check-failing-drive` skill). Every extra read of a dying disk can make it worse. All tests below use generated data in `%TEMP%`, and bad sectors are simulated inside the engine.

## The pieces (in `tests\`)

- `New-TestData.ps1 -Root <dir> [-WithStuckFile]` builds `<dir>\My Work` with 12 awkward files:
  - good and cut-off JPEG/PDF files, a cut-short `.docx` and an all-zero `.xlsx`
  - a file name ending in ". " (not allowed on Windows)
  - a path longer than 260 characters, and an empty folder

  Copying it should give **8 copied + 4 with problems**. `-WithStuckFile` adds a 64 MB `stuck video.mp4`.
- Simulated bad sectors: `[FileRescue.SourceReader]::SimulateSlowSpots('stuck', <after bytes>, <ms per failed read>)` makes every read of a file whose path contains "stuck" fail (slowly) past that point. `SimulateBad = $null` heals it. The self-tests switch this on automatically.
- `Test-Engine.ps1 [-Slow]` runs scripted PASS/FAIL checks of the engine. Its exit code is the number of failures. It covers:
  - the first copy and pausing
  - all four "file already exists" choices
  - two passes: healed on the second try (copy must be byte-identical), unticked, stopped at the question, slow-but-readable
  - Skip this file
  - `-Slow` adds auto-skip, which waits about a minute on purpose.
- `Run-SelfTests.ps1 [-Exe <path>] [-Only exe|ps]` starts the exe with `--selftest` and `FileRescue.ps1 -SelfTestShot ...`. Both click through every step on their own: pause and continue, the hard-files pop-up, then Skip on the stuck file. Each writes a log and screenshots to `%TEMP%\FileRescueSelfTest`. Its exit code is the number of runs with errors.

## WinUI 3 app self-test

```powershell
$st = "$env:TEMP\FileRescueWinUI"
& tests\New-TestData.ps1 -Root "$st\data" -WithStuckFile
$p = Start-Process app\FileRescue.exe -ArgumentList '--selftest', "`"$st\w`"", "`"$st\data\My Work`"", "`"$st\dest`"" -PassThru; $p.WaitForExit(200000)
Get-Content "$st\w.txt"
```

- Use `winui\bin\x64\Release\...\win-x64\FileRescue.exe` to test a build before publishing it.
- Expect `RESULT: Done - 8 copied, 0 already there, 4 with problems, 1 skipped`.
- Screenshots:
  - `w-1-source`, `w-2-dest`, `w-3-options`, `w-4-ready`, `w-4-stuck`
  - `w-5-done-tab1..4` (Saved / With problems / Not saved yet / Not saved)
  - `w-dialog-*`
- Delete the test folder with `[IO.Directory]::Delete("\\?\...", $true)`: one test file name ends in ". ", which `Remove-Item` can't delete.

## Steps

1. Engine checks (about 1 minute):
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tests\Test-Engine.ps1
   ```
   Every line should say PASS. A FAIL line shows what was expected next to the actual summary.
2. Self-tests of both windows (about 1 minute). It tests `app\FileRescue.exe`. Pass `-Exe winui\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\FileRescue.exe` to test a fresh build before publishing:
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tests\Run-SelfTests.ps1
   ```
   You should see a `RESULT`/`Finished` line saying **8 copied, 4 with problems, 1 skipped**, plus `LATER`, `First pass done`, `Second pass` and `SKIPPED` lines for the stuck video.
3. **Look at the screenshots**, especially after UI changes. Read the PNGs with the Read tool:
   - exe: `exe-1-source`, `exe-2-dest`, `exe-3-options`, `exe-4-stuck`, `exe-hard`, `exe-4-done`
   - PowerShell window: `ps-stuck`, `ps-hard`, `ps-done-files`

   Check for overlapping or cut-off buttons, text that doesn't fit, and empty areas. Problems seen before:
   - buttons ignoring their `MinimumSize`
   - lines squashed together in the details box
   - stat tiles wrapping onto a second row
4. Send the most relevant screenshots to the user when the UI changed (SendUserFile).

## When adding features

- Add a numbered section with `Check` lines to `Test-Engine.ps1` for any new engine behaviour.
- If the self-test flow needs a new stage, it lives in `StartSelfTest()` in `winui\MainWindow.xaml.cs` (stages run every 1.2 s) and in the `$form.add_Shown` self-test timer in `FileRescue.ps1`. Pop-ups take their own screenshot in self-test mode and close themselves through their `Shown` event.
