# DuoSync

Folder sync, backup and replication for **Windows and macOS**, modelled on ViceVersa Pro and its VVEngine scheduler.
It has a desktop app (Avalonia, the same code on both systems), a background engine with a web dashboard and REST API, and a command-line tool.

## Build

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

| | |
|---|---|
| Run from source | `dotnet run --project src/DuoSync.App` |
| Windows package | `powershell -ExecutionPolicy Bypass -File .\build-windows.ps1` → `publish\win-x64\DuoSync.exe` |
| macOS app | `./build-macos.sh` (on a Mac) → `publish/DuoSync.app` |
| CLI only | `dotnet run --project src/DuoSync.Cli -- help` |

The packages are self-contained, so the computers that run them don't need .NET installed. Each package includes `duosync-cli` (the command-line tool) next to the app.

## Projects

- `src/DuoSync.Core`: the sync engine, scheduler, web server, profiles, tracking database, compression and encryption. It has no NuGet dependencies.
- `src/DuoSync.App`: the desktop app, with the profile editor, the compare/preview window, the execution summary and a tray or menu bar icon.
- `src/DuoSync.Cli`: `duosync-cli`, which runs profiles, the headless engine, the console client, restores, snapshots and service installation.

## How it compares with ViceVersa Pro

| ViceVersa feature | DuoSync |
|---|---|
| Synchronize (two-way with file tracking), Consolidate (basic sync), Replicate, Mirror backup, Move | ✅ All five methods. Two-way sync keeps a tracking database, so it can tell a deleted file from a new one |
| Visual side-by-side comparison and preview before running | ✅ Compare window with source and target sizes and dates, status, action, filters and search |
| Manual copy/delete, change any action before executing | ✅ Select rows and choose Copy →, ← Copy, Delete in target/source, Keep both, Skip, or Reset to plan |
| Comparison review (mark reviewed, filter done/not done) | ✅ |
| Conflict tracking + rename older file | ✅ Ask / newer wins / source wins / target wins / keep both (renames the older copy) / skip |
| Deletion tracking across locations | ✅ |
| Many source/target pairs per profile, enable/disable pairs | ✅ Unlimited pairs |
| Save/load profiles to disk | ✅ Profiles are JSON files, with import and export |
| Include/exclude filters | ✅ Wildcards, `**`, regex, folder include/exclude, size, age, hidden/system/symlinks |
| CRC verification (full or spot check), SHA-256 | ✅ None / spot / CRC32 / SHA-256 for verifying copies. Comparison can also use CRC or SHA-256 |
| Timestamp tolerance, DST hour shifts | ✅ |
| Archive old file versions (fully customizable) | ✅ Archive folder, keep N versions, keep N days. Deletions go to the archive, the Recycle Bin/Trash, or are permanent |
| Cap number of deletes/overwrites | ✅ Max deletes, max % deleted, max overwrites, and a stop when the source is empty (missing drive) |
| Compression and encryption on any media | ✅ GZip or Brotli + AES-256 (encrypt-then-MAC), with `duosync-cli restore` or Restore in the app |
| Bandwidth throttling per profile | ✅ |
| Multithreaded copy and delete (up to 128) and multithreaded scanning | ✅ |
| Safe copy against network interruptions | ✅ Writes to a temp file, then swaps it in |
| Copy permissions, re-align permissions | ✅ NTFS ACLs on Windows, POSIX mode on macOS |
| Copy locked/open files | ✅ Opens files shared. On Windows it can use a Volume Shadow Copy (run as administrator) |
| Background I/O priority | ✅ Windows background mode for copy threads |
| Retry after errors | ✅ Per file and per run |
| Custom scripts before/after (bat, js, vbs, PowerShell) | ✅ Also .sh on macOS, with environment variables holding the run results |
| Email notifications after runs | ✅ Always / on errors / on changes, with the log attached |
| Status summary, execution summary, detailed logs, error summary grouped by error code | ✅ |
| Save folder listings and comparisons to CSV | ✅ |
| Folder snapshots, no-rescan for slow connections | ✅ `duosync-cli snapshot`, plus a "use snapshot instead of scanning the target" option |
| Variable paths | ✅ `%VAR%`, `{HOME}`, `{DATE:fmt}`, `{COMPUTER}`, `{DRIVE:Label}` (finds a USB drive by its label) |
| Command-line support, VVConsole | ✅ `duosync-cli run/compare/…` and `duosync-cli console run/stop/enable/disable/pause/resume/shutdown` |
| Administrative password | ✅ |
| Dark mode, High-DPI/4K, Unicode, long paths, runs without admin rights | ✅ |
| Internet time check | ✅ Shows how far your clock is from pool.ntp.org |
| **VVEngine** scheduling: every N min/hours/days, excluded days and hours | ✅ Interval / daily / weekly, with excluded hours and days |
| Real-time runs, delay for inactivity, monitor without rescanning | ✅ File watchers. Only the folders that changed are rescanned |
| Run at start-up / shutdown | ✅ |
| Run when external drives or network connections appear | ✅ |
| Skip on battery / low battery, require IP, file exists, process not running | ✅ |
| Re-run after X min on failure, alert when a profile hasn't run for X min | ✅ |
| Profile chains, categories, pause profiles | ✅ |
| Run history (last 15 per profile), all-runs page | ✅ |
| Web interface (dark mode, filters), read-only page, run/stop page, password | ✅ `/`, `/status`, `/control` |
| REST/JSON API, RSS feed | ✅ `/api/...`, `/rss` |
| Central monitoring of several engines (push sender/receiver, stale indicators) | ✅ Settings → "Send status to a central engine" |
| Run as a Windows service (no one logged on) | ✅ Settings → Install background service: a SYSTEM start-up task on Windows, launchd on macOS |
| Windows Event Log | ✅ Optional, through `eventcreate`. Uses the system log on macOS |
| Tray status icon | ✅ Tray on Windows, menu bar on macOS. It shows progress and has a Run profile menu |

### Not included

- Backing up MS SQL, Hyper-V VMs and Oracle. ViceVersa's Server Premium edition does these with VSS writers.
- The Explorer "Copy and Paste" extension, NTFS master-file-table scan acceleration, and copying NTFS alternate data streams.
- Cloud APIs. Point a pair at a synced folder (OneDrive, iCloud Drive, Dropbox), a mapped drive or an SMB share instead.

## Notes

- **Data folder**: `%APPDATA%\DuoSync` on Windows and `~/Library/Application Support/DuoSync` on macOS. You can change it with `DUOSYNC_HOME`, or by putting a `portable.flag` file next to the app.
- **Background service**: when it's installed, the app connects to it and doesn't start a second scheduler. Restart the app after installing or removing the service.
- **macOS permissions**: to sync protected folders (Desktop, Documents, external drives), grant DuoSync *Full Disk Access* in System Settings → Privacy & Security. The background agent needs this too.
- **Web interface on the network**: it listens on localhost by default. On Windows, listening on all addresses needs a one-time `netsh http add urlacl url=http://+:8765/ user=Everyone` from an admin prompt.
- **Exit codes** (`duosync-cli run`): 0 ok, 1 warnings or unresolved conflicts, 2 failed or aborted, 3 cancelled.

## License

MIT — see [LICENSE](LICENSE).
