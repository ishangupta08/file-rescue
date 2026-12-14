# File Rescue: copy files off a failing hard drive (free, Windows)

File Rescue is free data recovery software for Windows. Use it when a hard drive still shows up but is slow, clicking, freezing, or throwing "cyclic redundancy check" and "the request could not be performed because of an I/O device error" messages. It copies your files to a healthy drive without giving up at the first bad sector, then tells you exactly which files came out whole and which didn't.

It works offline, costs nothing, and has no file-size or recovery limit.

**[Download File Rescue for Windows](https://github.com/ishangupta08/file-rescue/releases/latest)** (64-bit Windows 10 or 11, no install)

![File Rescue copying files from a failing hard drive: it reads slowly around a damaged spot, shows how much couldn't be read, and lists the files already saved and checked](docs/rescue-in-progress.png)

## What happens when you run it

1. Pick the failing drive (or one folder on it).
2. Pick where to save. File Rescue suggests a healthy drive and warns you if you pick the same physical disk.
3. Press Start. The easy files are copied first, while the drive still works.
4. Files that hit bad spots are set aside and tried again at the end, carrying on from where each one stopped.
5. When it's done, you get a list of every file with a problem and what happened to it.

![Choosing what to save: each drive shows its free space and S.M.A.R.T. health, and the folder panel flags long paths and file names Windows can't use](docs/choose-what-to-save.png)

## Key features

| If your drive... | File Rescue... |
|---|---|
| Has bad sectors | Reads around them, keeps every part that reads, and fills only the unreadable bytes with blanks. Windows Explorer stops the whole copy instead. |
| Freezes on one file | Lets you skip that file, or skips it for you after a time you set. The part already read is kept. |
| Might die any minute | Copies small, easy files first, so the most files get out before it gets worse. |
| Drops out halfway | Picks up where it stopped on the next run. Files already saved are not copied again. |
| Has files that were already damaged | Checks JPEG, PDF, ZIP and Office files before and after copying, and lists the broken ones. |
| Has photos or PDFs that are cut short | Repairs the missing ending so they open again (the lost part stays lost). |
| Returns wrong data without an error | Reads every copy back and compares it, so "copied" means the copy really matches. |
| Has long or odd file names | Copies paths over 260 characters and renames names Windows won't accept. |

It also shows **disk health (S.M.A.R.T.)** for every drive, like CrystalDiskInfo: Good, Caution or Bad, temperature, power-on hours, and reallocated, pending and uncorrectable sector counts. This works for internal HDDs, SSDs, NVMe drives and USB drives. USB drives need administrator rights, and the app asks before it uses them.

Your old drive is only read, never written to. Copy mode is the default; Move mode is there if you want it.

### Optional AI help

File Rescue can ask Claude which folders to save first, or why a file is damaged. It's off until you add your own Anthropic API key, which is stored encrypted on your PC. Before anything is sent, you see exactly what will be sent and can cancel.

## What it doesn't do

File Rescue copies files that Windows can still see. It does not:

- undelete files you deleted or recover a formatted drive
- rebuild a lost or RAW partition
- make a sector-by-sector disk image (use GNU ddrescue for that)
- fix a drive that isn't detected at all (that needs a data recovery lab)

## Before you rescue a failing drive

- Don't run `chkdsk` or "Scan and repair" on it until your files are safe. A repair can delete damaged folders.
- Plug it straight into the PC, not through a USB hub, and let it rest between long attempts.
- Save the folders that matter most first.
- If the drive clicks, disappears or keeps dropping out, stop. A professional data recovery service is safer for what's left.

## Other ways to run it

| Version | How to run |
|---|---|
| Main app (WinUI 3) | Download the release above, or build it yourself |
| PowerShell window | Double-click `Start File Rescue.bat`. Nothing to download or install, which helps on a PC you can't install apps on |
| Browser page (older, fewer features) | Open `File Rescue.html` in Edge or Chrome |

The main app and the PowerShell window share one copy engine, `RescueEngine.cs`.

## Build from source

Needs the .NET 10 SDK.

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

## License

MIT, see [LICENSE](LICENSE). The bundled IBM Plex Sans fonts are under the SIL Open Font License.
