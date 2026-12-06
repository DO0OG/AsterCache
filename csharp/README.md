**English** | [한국어](README.ko.md)

# AsterCache C#

This document describes the C# tray, the CLI, and the recording service, together with the Python reference implementation (`relayout/`, `prefetch/`, `bench/`). File-cache work is done by the Rust resident service (`AsterCacheResident`). Python stays as the reference implementation and as the generator of ground truth for cross-validation.

## Build and test

```
dotnet build  csharp\AsterCache.sln -c Release
dotnet test   csharp\AsterCache.sln -c Release --filter "Category!=Live"
dotnet test   csharp\AsterCache.sln -c Release --filter "Category=Live"    # needs D:\AsterBench and the Python reference, non-administrator
dotnet format csharp\AsterCache.sln --verify-no-changes
```

The target is .NET 10 (`global.json` uses SDK 10.0.400, `latestPatch`). CI (`.github/workflows/csharp-ci.yml`) runs build, test, and format without the Live tests.

## Publishing the executables

The scripts use the locations below by default. Publishing is done by the user.

```
dotnet publish csharp\src\AsterCache.Cli\AsterCache.Cli.csproj -c Release -r win-x64 --self-contained -o csharp\publish\cli
dotnet publish csharp\src\AsterCache.Service\AsterCache.Service.csproj -c Release -r win-x64 --self-contained -o csharp\publish\service
```

Check the CLI commands (`aster plan`, `probe`, `apply`, `verify`, `revert`, `trace`, `prefetch`, `status`, `launch`, `stream-bench`, `learn`, `profile`) and their options with `aster <command> --help`. The relocation and prefetch commands use the same names as Python `relayout/cli.py` and `prefetch/cli.py`.

`aster discover [--json]` lists the games found in the supported launchers' libraries, read only, with the anticheat marker. The `launcher` value of each entry can also be `riot`, `uninstall`, or `xbox`. `aster status --auto-status` prints the automatic mode state (`auto_status.json`).

`aster tier status [--data-dir <folder>]` prints the optional SSD assist storage (`auto.ssd_tier`) state as one JSON line: the enabled flag, budget, chosen root (or the reason none was found), and per-game active links, bytes, and corrupt journal flags. `aster tier apply --game <name>`, `aster tier revert --game <name>` or `--all`, and `aster tier clean` need administrator rights. The installed service does not apply SSD assist storage automatically, so apply, revert, and clean are run from the command line. `apply` copies the selected files, chosen from those read during loading, to the SSD, checks size and a sampled SHA-256, and replaces each original with a link, keeping the original as `<name>.aster-orig`. It refuses (with an `error` such as `ssd_tier_disabled`, `system_volume`, `not_an_hdd`, `game_running`, `anti_cheat`, `no_ssd_root`, or `no_trace`) when the feature is off or the game does not qualify. `revert` removes the links and restores the originals. `clean` deletes only copies that no link uses. The journal is `tier\<game>.json` in the data folder.

`aster learn --exe <name>... --root <folder> [--seconds N] [--window-mib M] [--max-mib M] [--mode stream|gap|bounded|adaptive] [--saturation-mbps N] [--gap-ms N] [--seq-runs N] [--out trace.json] [--json]` runs the first-run learning (trace plus read-ahead) without the service, for measurement and debugging. It needs administrator rights. Its output includes `read_ahead_bytes`, `game_read_bytes`, `hit_ratio`, `events`, and `events_lost`. The new JSON keys are `resolved_reads`, `late_reads`, `unresolved_reads`, `sequential_files`, `hit_bytes`, `gap_count`, `yielded_requests`, and `read_ahead_while_idle_bytes`.

- `--gap-ms` (default 100): read-ahead starts only after this much time has passed since the game's last read (read-ahead only in the gaps between the game's reads).
- `--seq-runs` (default 6): a file counts as sequential only when increasing reads of 4 MiB or less continue for this many runs and at least 8 MiB of the file was read.
- The total read-ahead is capped at game reads × 1.5 + 64 MiB.
- `--mode stream` (default) reads ahead in 16 MiB steps without waiting for gaps in the game's reads; `--mode gap` is the earlier method (reads only after 100 ms of quiet, 1 MiB requests); `--mode bounded` reads ahead only sequential files, 16 MiB ahead, total ≤ game reads + 32 MiB, pausing 50 ms after each game read (measured in E7e: no gain); `--mode adaptive` adds to bounded a pause while the game's reads over the last 500 ms run at `--saturation-mbps` (default 80 MiB/s) or more and a 200 ms pause when our request latency doubles, reported as `saturated_ms` and `paused_requests` (measured in E7f: no gain). Stream is the default because alternating 1 MiB reads with the game's reads costs a rotational delay at each switch, and the mode that reads only in the gaps between the game's reads was about 2 times slower in the E7b re-measurement (`results\csharp_e7b_gen\README.md`: synthetic 19.82 → 38.71 s, Frostpunk with the relocation area starting at 42% of the volume 18.98 → 37.40 s). Stream was measured in E7d and is not adopted either (no gain), so read-ahead stays off by default.

`aster profile export --game <name> --out <file.json|file.zip> [--data-dir <folder>]` writes one game's trace as a file with relative paths (format `astercache-profile`, version 1: `files` with path, size, and `sample_sha256`, plus `raw_trace` and `prefetch_trace`). `aster profile import --file <file> --game <name> [--data-dir <folder>] [--json]` accepts the file only when the size and sample SHA of every file match. On a mismatch it lists the mismatches and exits with code 1. Writing needs administrator rights.

The CLI language is set with the global option `--lang ko|en` or the environment variable `ASTER_LANG` (priority: `--lang` > `ASTER_LANG` > `config.json` `"language"` > OS language). JSON output does not depend on the language.

Run the service with `AsterCache.Service.exe [--console] [--data-dir <folder>]`. The default data folder is `%ProgramData%\AsterCache`, which holds `config.json`, `plans\`, `journals\`, and `logs\`.

`AsterCache.Service.exe --console --watch-test <seconds>` does not start the service. For that duration it runs the ETW watcher on the exe names in the configuration and prints the starts it detected, the tally of Kernel-Process events that came into the session (per path and ID: raw `raw`, decoded with TDH `decoded`), the payload shape of the first event, and exceptions; it then runs the same test once more with the polling watcher (administrator required). The ETW watcher (`"watcher": "etw"`) receives start events by two paths, and if no start event arrives for 60 seconds it ends with an exception and the service falls back to polling. The ETW live session flushes its buffers about once per second, so detection latency can be larger than polling (250 ms).

`aster prefetch --timing` adds `timing_ms` to the output JSON (load, schedule, stream, plus the totals and counts of path resolution, layout lookup, and size lookup, and the total time inside the command). When publishing (`-r win-x64`), `PublishReadyToRun` is on and reduces start-up JIT.

## Management window

The tray app (`AsterCache.Tray`) has a main window "AsterCache" for seeing and operating everything at a glance, like a drive management utility. It opens by default when the app starts, and closing it sends the app to the tray (reopen with a double-click on the tray icon or the "Open" menu). No new logic is built in: the window launches `aster.exe` from the same folder as a child process and reads its one-line JSON (`aster status`, `plan`, `apply`, `verify`, `revert`, `trace`, `prefetch`), while configuration editing and service control use the tray's `ConfigEditor` and `ServiceControl`. Every executed command and its result (JSON or error) is written to `tray.log` and shown on the Log tab.

```
dotnet publish csharp\src\AsterCache.Tray\AsterCache.Tray.csproj -c Release -r win-x64 --self-contained -o csharp\publish\gui
csharp\publish\gui\AsterCache.Tray.exe [--data-dir <folder>]
```

`aster.exe` and `AsterCache.Service.exe` are published together into the same `gui` folder (the default of `--data-dir` is `%ProgramData%\AsterCache`).

| Area | Content |
|---|---|
| Header | The app name, a status badge, and a one-line summary (for example `Running · games 7 · prewarmed 3 · working 3`). The badge has four colors (healthy, working, needs attention, service off), the same as the dot on the taskbar icon. Light and dark themes are both supported; unless `--theme light|dark` forces one, the Windows setting is followed. |
| Drive list on the left | For each fixed volume: letter, label, file system, total/free capacity (with a bar), disk model, HDD/SSD (`IncursSeekPenalty` from `IOCTL_STORAGE_QUERY_PROPERTY`; "unknown" on failure), and the number of registered games. Selecting one shows only that drive's games on the right ("All drives" is at the top). |
| Status tab | A service status card (whether the service is installed and running, watcher type, and the time, MiB, and seconds of the last prewarm), five **Automatic progress** number tiles (games found, plans made, relocated, prewarmed, average hit rate), and per-game cards (games that need attention first). A per-game card shows the automatic stage chain, the layout verdict (`verdict` of `aster status --plan`), the share of target clusters inside the relocation area (`in_zone_clusters / hot_clusters`), last relocation time (journal file time), the prewarm result, `hit right after prewarm N%` (the hit rate measured right after a prewarm ends), and `SSD tier N GB` (the size of its SSD copies). Refresh button. |
| Games tab | A button row (see the table below) and the game list. The default columns are name, status (automatic stage, as a colored badge), prewarm status (colored badge), hold reason, and anti-cheat. **Show advanced columns** adds executable, origin root, plan, trace, layout, prewarm settings, source, stage, and performance gate. |
| Settings tab | Split into section cards. The **Automatic mode** card (checkboxes for use automatic mode, discover games, collect traces, relocate, and SSD assist storage; recent games to prewarm, excluded executables, relocation area limit, keep-warm interval, daily relocation write limit, and the SSD budget in GiB), the **Service** card (install, uninstall, start, stop), the process watcher poll/etw, display of prewarm defaults, open the data folder and log folder, tray and service versions, and **language** (auto / Korean / English). It scrolls when long. |
| Log tab | The last 200 lines of `service.log` and `tray.log`, with refresh. |
| Top banner | Without administrator rights: "No administrator rights: saving settings, trace, relocation, and service control require relaunching as administrator", with a [Relaunch as administrator] button. |

| Games tab button | Action |
|---|---|
| Register | Pick an exe file and a registration dialog opens with the origin root and allowed root set to the exe's folder, the name to the file name, and the volume label filled from that drive (every field is editable, including the trigger program field); it is saved only if it passes the existing configuration validation. |
| Remove | Removes the game from the configuration (files stay as they are). |
| Capture trace | Administrator. Runs `aster trace --live --exe <exe> --origin-root <root> --out plans\<name>.trace.json --stop-file <temp>` elevated. It shows "Run the game, load up to the first map, then exit", and once the game process has appeared and then disappeared (or on [Stop capture]) it creates the stop file for a clean shutdown and then shows the record count and MiB. |
| Create plan | Checks the number of bytes read during loading with `aster plan --dry-run` (relocation area 16 GiB), sets the relocation area size to 1.1 times that number of bytes rounded up to 16 MiB, and writes the plan with an elevated `aster plan --out plans\<name>.plan.json`. It shows the selected data size, the relocation area size, and the amount to move, in MiB, and the number of operations. |
| Run relocation | A confirmation dialog shows the bytes to move and a note that reverting is possible, then runs an elevated `aster apply --dry-run` followed by `--execute --allowed-root <root> --require-volume-label <label>`. Progress is shown as a count of journal lines, and the result of `aster verify` is shown at the end. |
| Revert | After confirmation, an elevated `aster revert --journal <journal> --execute`. |
| Prewarm now | The same immediate stream as the tray's "Prewarm now (stream)". |
| Measure | One `aster prefetch --execute --timing`: prefetch MiB, seconds, MB/s, and per-stage (load, schedule, stream) ms. Reading warms the file cache, so to measure the same value again you must clear the cache. |

- File locations: trace `plans\<name>.trace.json`, plan `plans\<name>.plan.json`, the read order the plan also uses `plans\<name>.plan.json.prefetch.json` (the registration dialog fills the configuration's `trace` with this name), journal `journals\<name>.jsonl` (the same file as the service's re-apply journal, so resume and revert match the service).
- Administrator rights: the data folder is writable only by administrators, so trace, plan, relocation, revert, and saving the configuration need administrator rights. When opened without them, `aster.exe` is elevated directly via UAC (arguments are passed one by one; the result is received through a file into which the global option `aster --result-file <path> <command> ...` copies standard output, in a fresh temporary subfolder for each run), and saving the configuration is refused. If ordinary users can modify the `aster.exe` folder, a warning appears above the window. Viewing, prewarm, and measurement work without administrator rights. The relaunch-as-administrator button starts a new elevated process with the same arguments and ends the current one.
- Service installation: runs the same sequence as the installer (create folders, set owner and permissions, `sc create` LocalSystem automatic start, start) with a single UAC prompt. Because the service runs the executable as SYSTEM, if ordinary users can modify the executable folder (a development folder, for example), installation is refused and you are told to use the installer. If `config.json` does not exist, register a game first.
- Relocation and revert are refused while a game is running, and the amount written at one time is limited to 2 GiB (`--write-cap-mib`), so a large move may need several runs with the note "Run again and it continues". Trace capture lasts at most 3600 seconds, and when the app exits or relaunches as administrator while a capture is in progress, it waits up to 10 seconds for the save.
- Images for documentation: `AsterCache.Tray.exe --smoke --screenshot <png> [--tab <0..3>] [--theme light|dark] [--lang ko|en] [--data-dir <folder>]` saves the main window at its window size (1180x760) as a PNG and exits. The tab numbers are 0 Status, 1 Games, 2 Settings, 3 Logs. The drive list is sample values instead of this PC's, and the game list and status are read from `config.json`, `auto_status.json`, and `prewarm_status.json` in the `--data-dir` folder, so pointing it at a temporary folder with example files keeps this PC's information out of the image. Side images named after `<png>` with `-icons`, `-register`, `-confirm`, `-toast-ok`, and so on (enlarged status icons, the register and confirm windows, notifications) are saved too. Adding `--lang en` or the environment variable `ASTER_LANG=en` renders the English UI. In `docs\images\`, `main-window` (Games tab), `status-tab`, `settings-tab`, and `dark-theme` (the Status tab in the dark theme) are made this way, and the ones with `.en` are the English versions.
- The service re-reads the whole `config.json` every 5 seconds, so registering or removing games and changing the watcher take effect without a restart. If the new configuration fails validation or the folder permission check, the previous settings stay in force and the reason is logged.
- Prewarm pinning (`prewarm.pin`) is not on the Settings tab. Set it per game in `config.json`. When the key is not written, it is on automatically with 24 GiB of RAM or more; `false` turns it off; an explicit `true` works with 16 GiB of RAM or more. A prewarm started by a trigger program is not pinned. Effect unverified (needs an experiment).
- Not done yet: editing prewarm defaults (display only), window screen tests (only view-model and command-assembly tests exist; `Avalonia.Headless` is not used), and an actual UAC test of the elevation path.

## Administrator scripts (run by the user)

The scripts in `csharp\scripts\` are each run once by the user from an administrator PowerShell. Automation and workers do not run them. Each script checks for administrator rights as its first step and stops without changing anything if it lacks them. Results accumulate in `results\csharp_<yyyyMMdd_HHmmss>\`, and revert commands are written to the `README.txt` in that folder, but the scripts do not run them.

| Script | Purpose | Pass criteria |
|---|---|---|
| S1 `cs_e2_vhdx.ps1` | Whole relocation flow on a throwaway VHDX (5 forced terminations then resume, 1 forced detach, chkdsk, revert) | 0 hash mismatches, resume 5/5, 0 chkdsk errors, throughput 20 MB/s or more |
| S2 `cs_e3_check.ps1` | On D:\AsterBench: comparison of `probe` volume check results, plan path check, dry-run, verify, stream read with an empty file cache (a) pvm, (b) overlapped reads | C# median ≤ Python median, manifest unchanged |
| S3 `cs_etw_check.ps1` | Live ETW trace (ended cleanly with `trace --live --stop-file`) and WPR .etl capture, .etl conversion diagnostics (`etl_dump.txt`) | Comparison step not implemented, verdict `not_evaluated` |
| S4 `cs_service.ps1 -Action install [-TestConfig] / test / uninstall [-PurgeData]` | Service registration (LocalSystem), data folder ACL, detection latency of a self-terminating `cmd.exe` 20 times (without killing the process; matched to the log by PID), recording of the watcher type (ETW/polling) | p95 ≤ 100 ms, no service after uninstall |
| S5 `cs_relayout_window.ps1` | A script made to evaluate grouping relocation work by time interval (option not adopted) | Exits before performing any relocation |
| S6 `wdk_install.ps1 -AcceptWdkInstall` | WDK installation only (after the user decides) | km folder exists |
| E7 `cs_e7_learn.ps1` | First-run learning and read-ahead (trace replay) | Experimental feature. Measured on synthetic data and trace replay (E7 to E7f): no gain, so read-ahead is off by default. The first version slowed the replay, with an empty file cache, of the scattered synthetic dataset from 21.67 s to 44.90 s (`results\csharp_e7_20261102_203358\README.md`) |

### Privilege boundaries

- The scripts and the installer do not load or sign drivers. They also do not change boot configuration, Secure Boot, virtualization-based security, or Hyper-V settings.
- The data folder is not removed by default. It is deleted only when you explicitly pass `cs_service.ps1 -Action uninstall -PurgeData`.
- Relocation (`apply --execute`, `revert --execute`) targets only the specified folders and volume through `--allowed-root` and `--require-volume-label`.
- The service stays resident with administrator rights. Because the service moves, as SYSTEM, the files named in `config.json` and the plan, the whole data folder (`%ProgramData%\AsterCache`: config.json, plans, journals, logs) is writable only by SYSTEM and Administrators, and ordinary users can only read it (the installer and `cs_service.ps1 install` apply the same ACL). So to register or remove games from the tray and save `config.json`, the tray must run with administrator rights; without them it shows "No permission to save settings: relaunch the tray as administrator" (the settings stay unchanged). If the tray log cannot be written, it is written to `%LocalAppData%\AsterCache\logs`.

## Service behavior

The re-apply, read-ahead, prewarm, and shared-profile descriptions in this section are the automatic paths of the old C# service; the installed service in this build (record-only) does not run them. The manual `aster apply` and `aster prewarm` options still work. The figures, including the SSD comparison, are results of read-pattern replay tests from that time.

- (old C# service) If a registered game starts during a re-apply (ETW/polling start notification), a cancellation token reaches the fragment loop of `Applier`. Only the fragment being moved (one `MOVE_FILE`) is finished, then it stops, leaving `stopped = "cancelled"` and a resume point in the journal. After the game ends, the 5-minute check continues with the same plan and journal (`aster verify` reports this state not as an error but as `verdict = "resume-needed"`).
- `aster apply --execute` adds a `timings` object to its JSON (`open_s`, `digest_before_s`, `move_s`, `digest_after_s`, `journal_s`, `other_s`, `total_s`, `tasks`, `files`: cumulative seconds per stage), and the service log line "auto relocation moved …" ends with `(open X s, digest Y s, move Z s)`. If `FSCTL_MOVE_FILE` is denied because the target clusters are already in use (access denied / already committed), only that step fails with `reason = "target busy"` and the next step continues; after more than 20 such failures in a row it stops with `stopped = "zone region appears occupied, stopping"`, and the service sets the plan aside as `.stale` so the next tick plans again.
- Before/after content comparison during relocation is controlled by `--verify all|sample|off` on `aster apply` (default `sample`) and `auto.relocate_verify` in `config.json` for the service: `sample` reads the edges of each file's first task and every 4th task and checks the others only by the move result and extent position, `all` reads every task, `off` reads none. A resumed journal keeps the rule it was started with.
- Execution order of relocation tasks is set by `--order target|source` on `aster apply` (default `target`) and `auto.relocate_order` (`auto` default, `target`, `source`) in `config.json` for the service. `target` runs in plan (relocation area) order; `source` runs by ascending current source LCN, which can cut read seeking but scatters relocation area writes; it falls back to `target` when a task's target overlaps another task's current extents. The final layout is the same. Default is `target` (`auto` means `target`); `source` is experimental (measured slower on an SMR HDD). The service log names the order used.
- (old C# service) `auto.relocate_layout` (`whole_file` default, `ranges`) in `config.json` chooses the layout inside the relocation area for the service. `ranges` moves the pieces a play reads in the order of first access. `whole_file` moves each chosen file as one whole piece (files of at most twice the size of what the plan reads, not compressed, encrypted, rewritten by the game, or sparse with holes; later files are not moved when the relocation area is full), judges each placed file as one piece in the layout check, moves a file larger than one run's write cap completely in one run without passing what is left of the daily budget, checks, once per service run, each game that still has a range plan and moves it into a new relocation area (a game already moved is not moved again), and brings the layout check of a game with a whole-file plan forward when a drive optimization ends. A file larger than twice what the plan reads from it can still put its stretches of at least 80 MiB that are read heavily (at least half of the bytes) in the relocation area as one piece each (large pieces; the 80 MiB comes from a test with a scheduled drive optimization, not from a measured gain). A game can set its own `layout` (`whole_file` or `ranges`) in `config.json`, which wins over `auto.relocate_layout` for that game; a game whose policy blocks relocation gets no whole-file plan. `aster plan --zone-cap-mib N` makes a whole-file plan by hand. If `config.json` has `ranges` written, that value is followed. On one PC with Windows Scheduled Drive Optimization enabled on a hard disk, `ranges` placement was observed to be undone and put back again and again. `whole_file` placement remained after the defragmentation stage on test files and one game; the state after the free-space consolidation stage was not checked, and the effect on load time has not been measured. With either layout, when a game's files have been placed again three times within seven days while its source files were unchanged, automatic relocation is paused for that game until its source files change and it is planned again, a new plan replaces the old one (for example for a relocation area extension), its layout setting changes, or fewer than three such rounds remain in the seven-day window (a replan of only the remaining part after the relocation area was taken does not end it). Prewarming continues during the pause. Details: [docs/AUTO_MODE.md](../docs/AUTO_MODE.md#3-relocation).
- Relocation can overlap moves of different files: `aster apply --parallel N` (1..8, default 8) and `auto.relocate_parallel` (1..8, default 8) in `config.json` for the service. Tasks of the same file still run one at a time in plan order, each worker uses its own volume handle, and the report's `timings.move_wall_s` is the wall-clock time with a move in flight (`move_s` sums all workers). Default 8; the service relocates only while idle, so the impact is not noticeable. Measured: 2.1x faster on an HDD and 3.3x on NVMe.
- (old C# service) Re-apply happens only when the layout is not contiguous by the same judgment as `aster verify` (`non-contiguous`, including a cancelled, partially applied `resume-needed`). The share of target clusters inside the relocation area (`zone hit`) is only a reference log: when the plan preserves already-contiguous stretches in place, the layout is contiguous even if the ratio is low (10.5% in a real game plan), so no re-apply happens. If an entry's file layout cannot be read, the layout judgment for that entry is deferred.
- A `config.json` with 0 registered games is normal. The service just waits without watching or re-applying, and the tray shows "No registered games". Adding or removing games takes effect within 5 seconds without a restart.
- A game whose plan or trace file does not exist yet skips the check and stream and logs only an info line (not an error). Every detection of a game process is logged as `<name>: <exe> started (pid N)`, and which watcher is used is logged as `process watcher: EtwProcessWatcher` or `PollingProcessWatcher`.
- Automatic mode (see [Automatic mode](../docs/AUTO_MODE.md)) runs inside the service. The service re-reads the whole `config.json` every 5 seconds, so changes take effect without a restart. Its state is written to `%ProgramData%\AsterCache\auto_status.json`, which only the service writes.
- (old C# service) The read-ahead engine (`Prefetch\ReadAhead`) runs first-run learning inside the service. `Tracer`'s real-time callback feeds it, and it flushes every 50 ms. See [Automatic mode](../docs/AUTO_MODE.md).
- (old C# service) Full prewarm of games with no record (`auto.full_prewarm`).
- (old C# service) Boot and service-start prewarm (0.9.0-beta.14): only recently played games (`prewarm_recent`), 5 minutes after boot, and only while the disk is idle. Full prewarm is capped at 1024 MiB by default (`auto.full_prewarm_max_mib`; 0 means 1024 MiB, not a quarter of RAM). `auto.load_boundary` is off by default and stops when the game exits.
- (old C# service) Engine-profile prewarm (`auto.engine_profiles`, embedded `Core\Profiles\engines.json`).

## Automatic boot sources: components and shared profile index

- `Service\ProfileFeed.cs`: downloads the shared profile zip (`auto.shared_profiles`) once a week with an ETag, caps the download at 64 MiB, and matches the index entries against installed games. Only https URLs are used.
- `Service\AutoRegistry.cs`: launcher discovery and the heuristic. It holds the fixed path and tool exe exclusion lists and the "looks like a game" check (a file of 256 MiB or more, or a launcher mark).
- `Windows\PrefetchFiles.cs` and `Core\Prefetch\PfParser.cs`: read the Windows prefetch `.pf` files (read-only) and turn the file list into a boot trace. Files flagged "do not prefetch" are dropped.
- `Service\AutoRelocator.cs` (`PrefetchBootstrap`) and `Service\AutoTracer.cs` (`BootFromPrefetch`): build the boot trace for a game with no record and plan from it. Only files of 64 MiB or less enter the prefetch plan.
- `Prefetch\ReadAhead.cs`: the first-run read-ahead engine (experimental, off by default; `stream`, `gap`, `bounded`, and `adaptive` modes).

### Shared profile index (for contributors)

The shared profile zip holds `index.json` and the profile files:

```json
{"format":"astercache-profile-index","version":1,"entries":[
  {"steam":{"appid":"730","depots":{"731":"<manifest gid>"}},"profile":"p/cs2.json"},
  {"epic":{"app_name":"..","version":".."},"profile":".."},
  {"exe":{"size":0,"sample_sha256":".."},"profile":".."}
]}
```

- Each entry has exactly one of `steam`, `epic`, or `exe`.
- `profile` is the path of a `.json` file inside the zip, in the `aster profile export` format.
- Matching: Steam needs the app ID and the manifest gid of every listed depot; Epic needs the app name and version; exe needs the file size and sample SHA-256 of the game exe. Even after a match, the boot trace is saved only if the profile file's size and sample hash match this PC.

## Two operating modes: concurrent prefetch / prewarm

- **Concurrent prefetch** (the old C# service's default behavior): reading starts in relocation area order the moment the game exe starts. The service reads the relocation area in disk order, at the HDD sequential limit (about 140 MB/s on the test PC), so ranges read during loading that total 1.6 GB take about 11.6 s and cannot beat an SSD (2~4 s for 2 GB).
- **Prewarm** (the old C# service; reads into the file cache in advance): *before* you start the game, the same relocation area stream (pvm, in-place execution) runs and loads the ranges read during loading into RAM (the file cache standby list). When the game starts it hits the cache and reads no disk. In measurements, when the data prewarmed before the game started was still in the cache, the replay time was shorter than reading directly from an SSD. It runs when the service starts (after boot or logon) and when a program in a game's `trigger_exes` (a launcher, for example) starts. The concurrent prefetch at game exe start stays as it is, so if the game starts during prewarm the stream is not stopped and continues (it is the same data).

Prewarm runs only if all of these hold: available RAM ≥ relocation area size + `min_free_ram_mib`, the game is not running, the cooldown has passed, and the plan and trace files exist. Otherwise it is skipped and the reason is written to `service.log`. The result (bytes, seconds, MB/s, skip reason) is recorded in `service.log` and `%ProgramData%\AsterCache\prewarm_status.json` and appears as `prewarm` in `aster status`.

When a batch holds more than one game, the blocks each game reads early in loading (`tier0`) are read first, in the order the games were most recently played, and then each game's whole relocation area is read. If a game starts during a batch, the read stops at the next 64 MiB boundary unless `auto.keep_stream_on_game_start` is `true`.

```json
{
  "language": "auto",
  "watcher": "poll",
  "games": [
    {
      "name": "frostpunk",
      "exe_names": ["Frostpunk.exe"],
      "trace": "C:\\ProgramData\\AsterCache\\plans\\frostpunk.prefetch.json",
      "plan": "C:\\ProgramData\\AsterCache\\plans\\frostpunk.plan.json",
      "origin_root": "D:\\Games\\Frostpunk",
      "allowed_roots": ["D:\\Games"],
      "max_stream_mib": 4096,
      "volume_label": "GAMES",
      "prewarm": {
        "on_service_start": true,
        "trigger_exes": ["Steam.exe"],
        "min_free_ram_mib": 4096,
        "cooldown_min": 30
      }
    }
  ]
}
```

The amount one stream or prewarm reads is the plan's relocation area size (the trace's total bytes if there is no plan or the relocation area is empty), capped by each game's `max_stream_mib` (default 4096). The RAM check for prewarm is also based on this amount, and an empty relocation area is skipped as `no zone` rather than passing. When the service's data folder fails the permission check (`canApply` is false), `prewarm_status.json` is not written.

The defaults are `on_service_start` true, `trigger_exes` empty, `min_free_ram_mib` 4096, and `cooldown_min` 30, and omitting `prewarm` gives these defaults. `aster prewarm --plan <plan.json> --origin-root <root>` is an alias of `prefetch --execute --method pvm` (same options). The tray's "Prewarm now (stream)" runs the same stream directly in the tray process (the file cache is system-wide, so the effect is the same), and the "Prewarm trigger programs" field of the game registration dialog takes `trigger_exes` separated by commas. The effect on a real game (start time on a RAM hit) has not been measured yet.

## Tray updates and the service

An installer install puts the tray, `aster.exe`, and the service in `Program Files\AsterCache`, and they share `%ProgramData%\AsterCache` (`config.json`, `plans\`, `journals\`, `logs\`). A newer version is installed by running the new installer again, which stops the service, replaces the files, and starts it again. The tray checks the fixed repository `DO0OG/AsterCache` for a newer official release (first 5 minutes after start, then every 24 hours). When the tray runs as administrator from an installer install under Program Files, it downloads the installer, checks its SHA-256 (the release asset digest or `SHA256SUMS.txt`), waits until no registered game runs and no relocation is in progress, and then runs it silently (`/SILENT /NORESTART /SUPPRESSMSGBOXES`). Otherwise it only announces the new version. The service never uses the network. The hash check proves the download is intact, not who published it (the installer is not signed). An actual download, install, and tray relaunch has not been tested.

- Format compatibility: `config.json` accepts only known keys, so if a new tray writes a new key, the old service cannot start (exit code 2); plan files require an exact `version` match (currently 1); the journal has no format version and is matched only by the plan SHA. The formats have never changed so far, but if they do, the two will go out of step.
- Decision: the update paths are not merged. The tray compares the FileVersion of the service executable registered with the SCM against its own FileVersion, and if they differ it shows "Service reinstall required (service x, tray y)" in the status bar. For the comparison to mean anything, the tray and the service must be published with the same `-p:Version` (development builds are all 1.0.0.0).

## Installer

`packaging\windows\aster.iss` (Inno Setup 6) installs the management window, `aster.exe`, the service, and the runtime into `Program Files\AsterCache`. It registers and starts the recording service `AsterCache` and the resident service `AsterCacheResident` in order (LocalSystem, automatic start) and sets the ACL of the whole data folder. It allows administrator installs only. The setup asks for the language (English or Korean, saved as `"language"` in `config.json`), desktop and Start menu shortcuts, opening the management window and keeping the tray icon at sign-in (a scheduled task `AsterCache`: logon trigger, Users group, highest available privilege, so on an administrator account the tray starts elevated without a UAC prompt and on a standard account it starts unelevated, and no battery conditions apply; the task is created only for an install under Program Files; elsewhere the old unelevated all-users Startup shortcut is used instead. An upgrade removes whichever of the two is not used, and uninstall deletes both), installing and starting the services, and starting the management window at the end. All of them are checked by default. Uninstalling first runs `aster tier revert --all` to remove the SSD assist links (the copies stay in the tier folder), then stops and removes both services (`AsterCache` and `AsterCacheResident`), quits the tray, and leaves the data folder.

Defines: `/DAppDir` (folder with the management window, `aster.exe`, and the runtime), `/DAppVersion` (version shown to the user), `/DAppNumVersion` (numeric version), and `/DOutputDir` (folder for the setup `.exe`). Compile it with `ISCC.exe /DAppDir=<gui publish path> /DAppVersion=<version> aster.iss`; the release workflow does the same.

## Distribution and CI

- `.github/workflows/csharp-ci.yml`: windows-latest, .NET 10.0.x, restore, build, test (without Live), format.
- `.github/workflows/csharp-release.yml`: manual run (`workflow_dispatch`, `version` input, default `1.0.6`, runner windows-2022). It runs verify → package (management-window zip `AsterCache-<version>-win-x64.zip`, Inno Setup installer) → release (creates the GitHub Release; a version containing `-` is marked as a pre-release; the zip and the installer `.exe` are attached as assets). There is no code signing (only the unsigned-publisher warning).

## Performance conclusions (reference measurements)

- Reading the relocation area sequentially with Python took 1.42 s. A comparison measurement that read the same data gathered into one file took 1.09 s (see `results/prefetch_methods_20261102` and `results/prefetch_sweep_20261101/contig_upper_bound.json`).
- The option that reduces the list of ranges to read gave no gain and was not adopted.
- Request coalescing breaks the read order and was not adopted. The window-batch option (S5) remains not adopted.
- Game start detection: polling by default (`"watcher": "poll"` in `config.json`, interval `poll_ms` default 50 ms). It gets only the PID list (`K32EnumProcesses`, about 0.05 ms per call) and looks up the image name of new PIDs only, which is about 1% of one core when idle, and in a 20-run test the detection latency had median 31 ms and p95 47 ms (50 ms interval; a full Toolhelp snapshot takes about 10 ms per call, so at the same interval it would be 25%). `"watcher": "etw"` is used only with administrator rights (it falls back to polling on failure), and because the live session buffers are flushed on a seconds scale, the measured S4 latency before the change was about 1.65 seconds. With the session buffer flushed with `FlushTrace` every 50 ms, the S4 measurement is p95 119 ms (VALIDATION_REPORT, item D; the S4 polling values are median 27 ms, p95 58 ms). The 20-run test above is a separate measurement, not the S4 value. The millisecond flush flag (`EVENT_TRACE_USE_MS_FLUSH_TIMER`) is not in the public SDK header (10.0.26100), so it is not used. Limits of polling: it cannot see a process that starts and ends between two ticks, nor a PID reused between ticks. The `started (pid N) via poll|etw-raw|etw-tdh` in the log shows which path caught it.

| Watcher | How it works | Permission | Detection latency (S4 measurement) | Load | Recommended |
|---|---|---|---|---|---|
| `poll` | Reads the PID list every 50 ms and looks up the names of new PIDs only | No administrator rights | median 27 ms, p95 58 ms | About 1% of one core when idle | Default and recommended |
| `etw` | Subscribes to kernel process events in a real-time session and flushes the buffer every 50 ms with `FlushTrace` | Administrator rights (the service runs as LocalSystem) | p95 119 ms (1.65 s before the 50 ms flush) | Session buffer memory | Falls back to polling if it fails |

## Limits and unverified items

- The table above has the S4 start-detection measurement. The other S1~S6 items and the Live tests have no run results in this table; they need administrator rights and the real D: disk.
- The non-administrator run check (stopping at the first step) was not done, following the instruction not to run it. Only static checks were done.
- Performance numbers come from a non-administrator test that approximates a read with an empty file cache using reads that bypass the Windows file cache (the drive's own cache may still hold data), on one suspected-SMR drive, and synthetic data. Persistence after 24 hours was not measured because of cache effects right after the move.
- The TraceEvent 3.0.2 kernel parser fields (`FileIORead`: `Offset` `IoSize` `FileKey` `FileObject` `ProcessID`; `FileIOName/FileCreate/FileRundown`: `FileKey` `FileName`; `FileIOCreate`: `FileObject` `FileName`; `ProcessStart`: `KernelImageFileName` `CommandLine` `ParentID`) were checked for name and type by assembly reflection, and `ProcessID` and `ImageName` of `Microsoft-Windows-Kernel-Process` event 1, which the service reads, were checked against the manifest registered on the test PC. Actual .etl conversion is checked with `aster trace --etl <file> --exe <name> --origin-root <root> --out <file> --dump-first 20` (a one-line summary and the first 20 reads). The live behavior of the private kernel session, whether FileIO reads include cache hits, and the synchronicity of PrefetchVirtualMemory were not confirmed.
- ETW capture buffer: the live session (`LiveSession`) opens with 256 MB buffers (increased after millions of lost events were observed in an .etl captured with WPR; if it cannot open them, it retries once with 64 MB), and the statistics line of `trace --live`/`--etl` records `'events_lost': N` (the trace JSON format is unchanged). The WPR capture in `cs_etw_check.ps1` uses `scripts\aster_fileio.wprp` (FileIO, 1 MB × 512 buffers, file mode).
- Upper bound on read recall: of 4,000 Python-replayed reads in a real .etl, the FileIO read events were about 2,811 application-level IRPs (`IoFlags` 0 or 0x60900) and 1,244 paging reads from the cache manager (0x60403). The paging reads come out once more about 50 µs later at the same offset, which causes the duplicate blocks (1,358 versus 284 in the baseline) (this is not Init/Complete double counting: Complete is a separate `FileIOOperationEnd`), and reads served from the cache (FastIO) produce no event, so the distinct blocks reached only about 72.6% of the baseline. A block-level union removes the duplicates, but cache-hit reads cannot be obtained from ETW, so you must clear the cache before capture or collect with unbuffered replay.
- Known limit: names of FileKeys that disappeared through file deletion (`FileIOFileDelete`) are not handled.
- File names prefer the FileKey (the cleanup event arrives at the end of the session) and use the FileObject name at read time as a fallback, because FileObject addresses are reused. In a real .etl from the WPR FileIO profile, large event loss (3.8M in one capture) drops some reads, so the recall of this .etl conversion cannot be evaluated separately from capture loss.
- The effect of ETW capture and a resident service on anti-cheat games (Ricochet, Vanguard) has not been controlled-validated. On this PC there are only usage records of playing a Vanguard game (League of Legends) and a Ricochet game (Call of Duty) with the installed build, and no guarantee is made about account sanctions. The service log tally from 2026-11-02 to 2026-11-10 is: League of Legends, 10 game start detections (2 traces collected and then 8 skipped, relocation completed 4 times); Call of Duty, 62 (14 trace collections started, relocation completed 5 times). Sample counts and the method are in [Real-world usage records](../docs/RESULTS_SUMMARY.md#real-world-usage-records), and the anti-cheat policy is in [Anti-cheat compatibility](../docs/ANTICHEAT.md). Check first with a game that has no anti-cheat.
- Which features are allowed for an anti-cheat game follows the policy table in the [anti-cheat page](../docs/ANTICHEAT.md). The heuristic never starts a kernel ETW session for a process it cannot open (it skips it).
- The current policy allows automatic disk tracing and conditional resident behavior for Easy Anti-Cheat and BattlEye games. No automatic ETW trace is started for Vanguard games or when detection fails (a real Vanguard client was closed twice after a trace started). Per-feature limits, such as for manual tracing, follow the policy table in the [anti-cheat page](../docs/ANTICHEAT.md).
- The automatic update (see "Tray updates and the service" above) has been tested only with fake HTTP, file system, and process launching. An actual download, silent install, and tray relaunch have not been tested.
- The WDK install size and the winget package ID were not checked.
- The kernel minifilter (AsterFlt) is at the source stage and is not loaded on the test PC. Load verification is covered only by the VM procedure.
