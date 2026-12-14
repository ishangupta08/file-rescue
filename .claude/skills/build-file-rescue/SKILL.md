---
name: build-file-rescue
description: Build and publish the File Rescue main app (WinUI 3, app\FileRescue.exe) after changing RescueEngine.cs, winui\ or FileRescue.ps1, check that the engine still compiles for the PowerShell window, and publish safely even while the app is open. Use whenever the engine, the main app or the PowerShell window has been edited, or the user asks to build, rebuild, update or ship the app / desktop shortcut.
---

# Build File Rescue

The project has one engine and two windows that share it:

| File | What it is |
|---|---|
| `RescueEngine.cs` | Copy engine (reading past bad sectors, two passes, verify, repair, reports). Used by both windows. |
| `winui\` | Main app: WinUI 3, .NET 10, Windows App SDK 1.8. The project links `RescueEngine.cs`. |
| `winui\app.ico`, `winui\make-icon.ps1` | The app icon, and the script that draws it and `winui\Assets\logo.png`. |
| `FileRescue.ps1` (+ `Start File Rescue.bat`) | PowerShell window. It compiles `RescueEngine.cs` at start-up with `Add-Type`. |
| `File Rescue.html` | Browser version. It does **not** share the engine and lags behind. |

The desktop shortcut `%USERPROFILE%\Desktop\File Rescue.lnk` points at `app\FileRescue.exe`.

## Rules for the code

- **C# 5 only** in `RescueEngine.cs`. PowerShell's `Add-Type` does not support newer syntax: no `$"..."`, `?.`, `nameof`, `out var`, `=>` members, or `is X x` patterns. Use `string.Format` or `+`, and explicit null checks. The `winui\` code can use modern C#.
- Delegates that run on the copy thread must be C#, not PowerShell script blocks. A script block has no runspace on that thread and crashes it. Use `SourceReader.SimulateSlowSpots(...)` rather than assigning a script block to `SimulateBad`.
- Keep both windows in step. A new engine option usually needs UI in `winui\OptionsPage.xaml.cs` **and** in `FileRescue.ps1`.
- **Never use `System.Management` (WMI) in the WinUI app.** It crashed the whole process natively on start-up, with no managed exception, even off the UI thread.
  - Disk numbers come from `DeviceIoControl(IOCTL_STORAGE_GET_DEVICE_NUMBER)`.
  - Drive health comes from `Get-Volume` in a separate PowerShell process (see `Drives` in `winui\AppState.cs`).
  - Disk health (SMART, like CrystalDiskInfo) comes from `Smart` / `SmartScan` in `RescueEngine.cs`: IOCTLs on a background thread with a 20 s limit, no WMI. USB disks need administrator rights: the main app runs itself as `FileRescue.exe --smart <file> <disks>` (elevated), and the PowerShell window runs an elevated `powershell -EncodedCommand`. Both write one `SmartReport.ToLine()` per disk.
- XAML: in `Theme.xaml`, `ResourceDictionary.ThemeDictionaries` must come before any other resource, or the build fails with WMC0035.

## Steps

1. **Check that the engine compiles the way the PowerShell window loads it.** Run this in a fresh `powershell` process, because a type can only be added once per session:
   ```powershell
   $src = [IO.File]::ReadAllText("$PWD\RescueEngine.cs")
   try { Add-Type -TypeDefinition $src -Language CSharp -IgnoreWarnings -ErrorAction Stop; 'engine OK' } catch { $_.Exception.Errors | Select-Object -First 15 | ForEach-Object { "$($_.Line): $($_.ErrorText)" } }
   ```
   `tests\Test-Engine.ps1` does this too.
2. **Build:** `dotnet build winui\FileRescue.WinUI.csproj -c Release`. It needs the .NET 10 SDK. The NuGet packages are cached after the first build. The build goes to `winui\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\`, so a running copy of the app does not block it.
3. **Test** the build with the `test-file-rescue` skill. Give `-Exe` the path of the build from step 2.
4. **Publish.**
   - Check whether the app is open: `Get-Process FileRescue -ErrorAction SilentlyContinue`.
   - Running: **never kill it**. It may be in the middle of a rescue. Ask the user to close it. When the user closes it, the app asks "Stop it and close?". Finished files are skipped next time.
   - Not running: `dotnet publish winui\FileRescue.WinUI.csproj -c Release -o app`.
   - The Windows App SDK is bundled, so `app\` (~140 MB) runs offline on any Windows 10/11 PC with the .NET 10 desktop runtime.
5. **Confirm** the shortcut target and the date of the published files:
   ```powershell
   (New-Object -ComObject WScript.Shell).CreateShortcut("$env:USERPROFILE\Desktop\File Rescue.lnk").TargetPath
   Get-Item .\app\FileRescue.exe, .\app\FileRescue.dll | Select-Object Name, LastWriteTime
   ```

## When something goes wrong

- Start-up problems and unhandled errors go to `%TEMP%\FileRescue-errors.txt`.
- If the app stops with exit code -1073741189 (0xC000027B) and nothing is logged, the failure is native. Find it with temporary log lines.
- Icon: after a design change, delete `winui\app.ico` and run `powershell -ExecutionPolicy Bypass -File winui\make-icon.ps1`.
