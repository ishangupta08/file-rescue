# File Rescue - design system

**Who and why:** someone who isn't technical, under stress, getting files off a dying drive. The UI's one job is to answer, at any moment, *what is safe, what isn't yet, and what do I do next?*

**Main app:** the WinUI 3 app in `winui\`, built with Fluent controls dressed in the tokens below. The tokens live in `winui\Theme.xaml`; never use one-off colours. The PowerShell window (colour variables near the top of `FileRescue.ps1`) uses the same tokens, with flat ink-bordered buttons. `File Rescue.html` uses them as CSS variables at the top of its `<style>` (Light and Dark mode, see below), with offset-edge buttons and a graphite header. All three load IBM Plex Sans from `fonts\` (static Regular, Medium and SemiBold, OFL) and fall back to Segoe UI.

## Source: Portfolio Design System

Tokens come from the Figma file **Portfolio Design System** (`MbWJQBo5kIcsOSIl6KKUuc`), Light mode: sage + graphite, IBM Plex Sans. `Theme.xaml` keeps the v2 key names (ForestBrush, MossBrush...) so the pages didn't change. The comment on each line names the Figma token.

## Colour

| Key in Theme.xaml | Figma token | Hex | Used for |
|---|---|---|---|
| Forest / Ink | graphite/900 (text/primary, background/inverse) | `#1E2220` | Body text, navigation rail |
| Muted | graphite/600 (text/secondary) | `#4F5752` | Hints, captions |
| Moss | sage/600 (background/accent) | `#4A6655` | Primary buttons, Fluent accent, tab underline, focus ring |
| MossHover / MossEdge | sage/700, sage/800 | `#3D5547`, `#31453A` | Hover, the primary button's bottom edge |
| Sage | sage/300 | `#A8C3B1` | Accent on the dark rail, finished steps |
| Sand | sage/100 (background/selected) | `#DCE6DF` | The step you're on, selected drive card |
| Paper | paper/100 (background/page) | `#F7F8F6` | Window background |
| Surface | paper/50 (background/card) | `#FBFCFA` | Cards, lists |
| Line | border/subtle | graphite/400 at 40% | Card outlines, dividers |
| RailText | graphite/300 | `#A3ACA6` | Secondary text on the rail |

**Status** (text and icon / container):

| Meaning | Token | Text | Container |
|---|---|---|---|
| Saved and checked | green/600, success-subtle | `#3B793F` | `#E0E9E0` |
| Saved with problems | amber/600, warning-subtle | `#935A00` | `#EFE6DA` |
| Not saved; deletes originals | red/600, error-subtle | `#AB413A` | `#F0E3E1` |
| Waiting | graphite/600 on mist/200 | `#4F5752` | `#E2E7E1` |
| Info banners | blue/600, info-subtle | `#316CA5` | `#E1E9F0` |

Drive map blocks: saved green/600, already there green/300, problems amber/500, not saved red/600, waiting graphite/300, working graphite/900. Every text pair passes WCAG AA on paper.

## Dark mode and the switch

Dark values come from the same Figma file, Theme collection, **Dark** mode. The rail switch (System / Light / Dark) in the main app and the header switch in `File Rescue.html` both default to System, which follows Windows' app mode.

- **Main app:** `winui\Theme.cs` holds the Dark value for each brush and swaps the shared brushes' colours, so every page repaints at once. `Theme.xaml` has a `Dark` theme dictionary for the Fluent accent and banners, and `RootGrid.RequestedTheme` switches the native controls. The choice is saved in `%APPDATA%\FileRescue\theme.txt`.
- **HTML page:** `:root[data-theme="dark"]` in the `<style>`; a small script before `<body>` sets `data-theme` and saves the choice in `localStorage` (`fileRescue.theme`).
- **Not themed:** the PowerShell window stays light.
- **Switch:** at the bottom of the step rail, full rail width, three equal parts (System, Light, Dark), each with a Segoe Fluent icon and a word. The chosen part is sage with dark text.

| Role | Dark token | Hex |
|---|---|---|
| Page / card / section | background/page, card, section | `#121514`, `#262C29`, `#1E2220` |
| Text / muted | text/primary, text/secondary | `#E2E7E1`, `#A3ACA6` |
| Accent / hover / edge | background/accent, accent-hover, shadow/offset-accent | `#A8C3B1`, `#BBD1C2`, `#96B4A0` |
| Text on accent or error | text/on-accent | `#121514` |
| Selected | background/selected | `#23332B` |
| Lines | border/subtle | `#6F7A74` at 40% |
| Success / warning / error / info | */300, containers at 14% | `#A2CAA2`, `#E0B587`, `#F3A79E`, `#9BC2EB` |

The rail stays graphite (`#1E2220`) in both modes. Drive map in dark: green/300, amber/300, red/300, graphite/450 for waiting, mist/100 for working.

## Type (Heading/M, Title/S, Body/S, Caption/M)

IBM Plex Sans (`Type/font/family`), bundled as one variable font in `winui\Assets\Fonts\IBMPlexSans.ttf` (from Google Fonts, SIL Open Font Licence in `OFL.txt` beside it). Segoe UI Variable is the fallback. Plex has no check mark, so the rail's done tick uses Segoe Fluent Icons (`E73E`).

| Style | Size / line | Weight | Used for |
|---|---|---|---|
| `HeadlineText` | 24 / 32 | Medium | One per page |
| `TitleText` | 16 | Medium | Card titles, list names |
| `BodyText` | 14 / 22 | Regular | Everything else |
| `CaptionText` | 12 / 18 | Regular, muted | Small notes under a field or list |

A monospace font appears only in the Activity log.

## Buttons (styles in Theme.xaml)

| Level | Style | Look | Used for |
|---|---|---|---|
| Primary | `PrimaryButton` | Sage fill, white text, sage/800 edge | **One per screen:** Next, Start rescue, Open rescued files |
| Secondary | `SecondaryButton` | White face, ink outline and ink edge | Pause/Continue, Skip this file, Browse, Run again |
| Tertiary | `TertiaryButton` | Sage text only, no edge | Back, Refresh drives, Open report, Ask AI |
| Destructive | `DestructiveButton` / `DestructiveFilledButton` | Red outline and red edge / red fill and red/800 edge | Outline: Stop rescue (loses nothing). Fill: delete originals (can't be undone). |

Radius 4 (radius/sm). Primary, secondary and destructive use the Portfolio offset look: a hard 3 px edge under the face. Hover adds a 10% state layer. Pressing sinks the face 2 px onto the edge in 100 ms (duration/press), like a key. Disabled: 45% opacity, no edge. Focus: sage ring with a white gap (border/focus, border/focus-offset).

## Icon

A paper file with its corner folded (sage/300) and a sage/600 arrow lifting out of it, on a graphite/900 rounded square.
- `winui\make-icon.ps1` draws it for every size from 16 to 256 px.
- It's used for the desktop shortcut, taskbar, window and the rail logo.

## Components

- **Navigation rail:** graphite, the four numbered steps joined by a line that turns sage as steps are finished. The current step sits on a sage/100 plate.
- **Cards:** paper/50, border/subtle hairline, radius 8, no shadows.
- **Choices:** Fluent `ToggleSwitch` for on/off, `RadioButtons` for one-of-many. Every option has one plain line of explanation.
- **Drive cards:** a button with name, free-space bar and a status chip (red only for real trouble).
- **Results tabs** (`TabStrip`): Saved, With problems, Not saved yet, Not saved, Activity. Each has a count badge in its status colour, and each opens with an `InfoBar` sentence explaining what's in it.
- **Drive map** (`DriveMap`): the progress bar as blocks coloured by outcome.
- **Snackbar:** `InfoBar` sliding up from the bottom, hiding after 5 s.
- **Dialogs:** `ContentDialog` with actions bottom-right, primary on the right.

## Motion (purposeful only; respects Windows' "Show animations" setting)

| Moment | What happens | Duration |
|---|---|---|
| Hover | State layer fades | 100 ms |
| Press | Button face sinks onto its edge | 100 ms |
| Changing step | Page slides in from the right (Fluent entrance) | Fluent default |
| Changing tab | Underline slides, eases out | 200 ms |
| A file finishes | Its drive-map block fades to its colour | 150 ms |
| Something lands in "Not saved" | That badge pulses once | 300 ms |
| Short confirmations | Snackbar slides up | Fluent default |
| **Rescue finished (the one orchestrated moment)** | The drive map sweeps left to right in its final colours and the summary rises in | ~700 ms |

## Writing

- Plain words: "Saved and checked", "Not saved yet", "This part of the drive is damaged. Reading slowly and skipping what can't be read."
- Buttons start with a verb and say what they do: "Ask AI what to save first", not "AI: what to rescue first".
- Errors say what happened and what to do next. No apologies, no hype.
- Jargon (sectors, SHA-256) stays in the .txt reports.

## Checking

Run the app's self-test (`app\FileRescue.exe --selftest <shot prefix> <test folder> <destination>`, see the `test-file-rescue` skill) and look at every screenshot.
