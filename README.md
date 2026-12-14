# File Rescue

A Windows tool for copying your files off a hard drive that is starting to fail. It works offline.

A dying drive gets worse every time it struggles over a bad area, so File Rescue saves the easy files first. Files that hit damaged spots are set aside and tried again at the end, carrying on from where each one stopped. Every copy is read back and checked. Photos and PDFs that were cut short get repaired so they open. A file that can't be fully read is kept with a note that says what is missing.

## What it does

- **Copies without changing the old drive.** In Copy mode the source is only read. It never suggests saving onto the same physical disk you're rescuing from, and it warns you if you pick one.
- **Gets past bad sectors.** It reads around unreadable spots, keeps the parts that read, and can skip a file that hangs (by hand, or automatically after a set time).
- **Checks for damage.** Before copying, it can scan a folder for files that are already broken (JPEG, PDF, ZIP/Office and more). After copying, it lists every problem file and why.
- **Shows disk health (SMART).** It shows each disk's own health report, like CrystalDiskInfo does: Good, Caution or Bad, temperature, power-on hours, and reallocated, pending and uncorrectable sectors. USB disks need administrator rights for this. The app asks first.
- **Optional AI help.** It can ask Claude which folders to save first, or explain damaged files. This is off by default, uses your own API key (stored encrypted with Windows DPAPI), and shows you exactly what will be sent before sending anything.

## Download

Get `FileRescue-win-x64.zip` from the [latest release](https://github.com/ishangupta08/file-rescue/releases/latest), unzip it to a healthy drive, and run `FileRescue.exe`. It needs Windows 10 or 11 (64-bit). Nothing else to install.

## The three versions

| Version | Where | Run it |
|---|---|---|
| Main app (WinUI 3, .NET 10) | `winui\` | Build it (see below), then run `app\FileRescue.exe` |
| PowerShell window | `FileRescue.ps1` | Double-click `Start File Rescue.bat`. Nothing to install |
| Browser page (older, fewer features) | `File Rescue.html` | Open it in Edge or Chrome |

The main app and the PowerShell window share one copy engine, `RescueEngine.cs`. It is written in C# 5 so that Windows' built-in compiler can build it for the PowerShell version.

## Build

Needs the .NET 10 SDK on Windows 10 or 11.

```powershell
dotnet publish winui\FileRescue.WinUI.csproj -c Release -o app
```

## Tests

The tests use generated files and simulated bad sectors. They never touch a real failing drive.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests\Test-Engine.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tests\Run-SelfTests.ps1
```

`Test-Engine.ps1` checks the copy engine. `Run-SelfTests.ps1` drives both windows through a full rescue and saves screenshots.

## Before you rescue a failing drive

- Don't run `chkdsk` or "Scan and repair" on it until your files are safe. A repair can delete damaged folders.
- Plug it straight into the PC (no USB hub), and let it rest between long attempts.
- Save the folders that matter most first.
- If the drive clicks, disappears, or keeps dropping out, a professional data-recovery service is the safer choice for what's left.

## License

MIT, see [LICENSE](LICENSE). The bundled IBM Plex Sans fonts are under the SIL Open Font License.
