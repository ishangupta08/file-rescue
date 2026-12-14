# File Rescue

Offline Windows tool that copies chosen folders off a failing drive.

There are three versions:
- **Main app: WinUI 3** in `winui\` (.NET 10, Windows App SDK 1.8, Fluent controls in the user's palette). It is published to `app\FileRescue.exe`, which the desktop shortcut opens. Build: `dotnet publish -c Release -o ..\app` from `winui\`.
- The PowerShell window, `FileRescue.ps1`.
- An older browser version, `File Rescue.html`.

The WinUI app has the damage check and the optional AI help (`winui\Ai.cs`). AI settings and the encrypted key are kept in `%APPDATA%\FileRescue` (the PowerShell window reads the same `ai-settings.json`; each version keeps its own key file), and nothing is sent without the "Send this to Claude?" confirmation.

All except the HTML version share one engine, `RescueEngine.cs`, written in C# 5. The WinUI project links it in. The old WinForms exe and `src\` were removed on 2026-12-13.

**The user's failing drive is real.** Never read from it, test on it or run `chkdsk` on it. Test only with generated data and simulated bad sectors.

## Project skills (in `.claude/skills`)

| Skill | Use it when |
|---|---|
| `build-file-rescue` | You've changed the engine, the main app or the PowerShell window: check, build, publish safely |
| `test-file-rescue` | You're about to ship a change: engine checks, self-tests of both windows, screenshots |
| `check-failing-drive` | The rescue is stuck or slow, or the user asks about the old drive (read-only) |

## Other skills to use

### Coding and review
| Skill | Use it when |
|---|---|
| `ponytail:ponytail` | Any code change: the smallest change that fully solves it, and a short, plain reply |
| `caveman:caveman` | **Always on** for replies to the user (the user asked). Never shortens the app's own text, code, or the safety warnings about the failing drive |
| `simplify` | A change is working: tidy it up (reuse, simpler code) before building |
| `code-review` | Before building and swapping in a new exe: look for correctness bugs in the diff |
| `security-review` | Changes to the optional AI / API-key code, network calls, or anything that deletes or moves files |

### Design (desktop app and PowerShell window)
| Skill | Use it when |
|---|---|
| `frontend-design:frontend-design` | Building or reshaping a screen, control or dialog |
| `design-council:design-council` | Weighing a bigger design decision (layout, flow, look) |
| `design:design-critique` | Reviewing the self-test screenshots after a UI change |
| `design:ux-copy` | Writing or changing button labels, warnings, messages and reports. Keep them plain, for a non-technical user |
| `design:accessibility-review` | New controls or colours: keyboard use, contrast, screen-reader basics |
| `agentic-council:artisan-visual-audit` | Checking all screens for visual consistency and polish |

### Safety and quality (this app runs against a dying disk)
| Skill | Use it when |
|---|---|
| `agentic-council:skeptic-failure-mode-analysis` | Changes to the copy engine: the drive drops out, the disk fills up, reads hang, the app is closed mid-copy |
| `agentic-council:skeptic-edge-case-enumeration` | New file handling: long paths, bad names, 0-byte or huge files, unplugged drives, files that already exist |
| `agentic-council:craftsman-testing-strategy` | New engine behaviour: plan which checks to add to `tests\Test-Engine.ps1` |

### Decisions on bigger changes
| Skill | Use it when |
|---|---|
| `agentic-council:brainstorm` | A quick gut check (Architect / Advocate / Skeptic) before starting a new feature |
| `llm-council:llm-council` | A hard trade-off where several opinions help |

## Design
Follow [DESIGN.md](DESIGN.md): the user's Portfolio Design System (sage + graphite, IBM Plex Sans), status colours, the type scale, the offset-edge primary / secondary / tertiary / destructive buttons, and purposeful motion. Use the resources in `winui\Theme.xaml` (and the colour variables in `FileRescue.ps1` and the HTML page), never one-off colours.

## House rules
- Keep the main app and the PowerShell window in step; both use `RescueEngine.cs`.
- C# 5 only in `RescueEngine.cs` (no `$""`, `?.`, `nameof`, `out var`, `=>` members). Windows' built-in compiler and PowerShell's `Add-Type` need it.
- Copy over Move; never write to the source drive; never save onto the same physical disk as the source.
- Everything works offline. AI help stays optional, off by default, and shows what will be sent before sending it.
