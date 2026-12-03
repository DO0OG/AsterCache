**English** | [한국어](DEVELOPMENT.ko.md)

# Development

> For developers: building, testing, and how the code is organized. Users start at the [README](../README.md).

## Build from source

Publish the three executables with the .NET 10 SDK. The output goes under `csharp\publish\` and is ignored by Git. The repository's `csharp/global.json` uses SDK 10.0.400 (latestPatch).

```bat
dotnet publish csharp\src\AsterCache.Cli\AsterCache.Cli.csproj -c Release -r win-x64 --self-contained -o csharp\publish\cli
dotnet publish csharp\src\AsterCache.Service\AsterCache.Service.csproj -c Release -r win-x64 --self-contained -o csharp\publish\service
dotnet publish csharp\src\AsterCache.Tray\AsterCache.Tray.csproj -c Release -r win-x64 --self-contained -o csharp\publish\gui
```

- `csharp\publish\cli\aster.exe` is the command-line tool.
- `csharp\publish\gui\AsterCache.Tray.exe` is the management window.
- Install the service from an administrator PowerShell.

```powershell
csharp\scripts\cs_service.ps1 -Action install
```

## Build the installer

The release workflow attaches the installer `.exe` to the GitHub release. The installer's defines are listed in [csharp/README.md](../csharp/README.md). To build it yourself:

```bat
ISCC.exe /DAppDir=<gui publish path> /DAppVersion=<version> csharp\packaging\windows\aster.iss
```

The resident service executable `AsterCache.Resident.exe` must also be in the `/DAppDir` folder to be included in the installer.

## Build and test

```bat
dotnet build csharp/AsterCache.sln -c Release
dotnet test csharp/AsterCache.sln -c Release --filter "Category!=Live"
dotnet format csharp/AsterCache.sln --verify-no-changes
py -3.12 -m unittest discover -s tests
```

- `Category=Live` tests need `D:\AsterBench` and the Python reference implementation, so they are excluded above.
- The Python reference implementation requires Python 3.11 or later and has no external packages. It was validated on Python 3.11.4 and 3.12.10. For commands and layout see [PYTHON_TOOLS.md](PYTHON_TOOLS.md).
- To recreate the README screenshots, run `AsterCache.Tray.exe --smoke --screenshot <png> [--tab 0..3] [--theme light|dark] [--lang ko|en] [--data-dir <folder>]`. Details are in [csharp/README.md](../csharp/README.md).

The Rust resident service (`rust/`, toolchain 1.81) is tested and built in the `rust` folder in the same order as CI:

```bat
cargo fmt --check
cargo clippy --all-targets --locked -- -D warnings
cargo test --locked
cargo build --release --locked
```

- Rename the output `rust\target\release\astercache-resident.exe` to `AsterCache.Resident.exe` and put it in the gui publish folder (`csharp\publish\gui`). The installer takes its files from that folder (`AppDir`).
- The release workflow runs the same build with Rust 1.81.0 (`.github/workflows/csharp-release.yml`). Cargo does not accept a dot in a target name, so the build name and the shipped name differ.

## Projects

The C# projects in `csharp/AsterCache.sln` are the final implementation. They live under `csharp/src/` and reference each other in this order: Core ← Windows ← Tracer·Prefetch ← Service ← Cli·Tray. The tests are in `csharp/tests/AsterCache.Tests`.

| Project | Output | Role and main files |
|---|---|---|
| `AsterCache.Core` | library | Platform-independent rules. Planning (`Plan/HotSet.cs`, `ZoneAllocator.cs`, `PlanFile.cs`), read-only relocation estimates (`Plan/RelocationEstimate.cs`), the ORBIT planner (`Plan/Orbit/OrbitPlanner.cs`), relocation, journal, and revert (`Apply/Applier.cs`, `Journal.cs`, `Reverter.cs`, `LayoutVerifier.cs`), settings (`Settings/SettingsStore.cs`, `ConfigEditor.cs`), anti-cheat detection and the per-feature policy table (`Discovery/AntiCheat.cs`, `Capabilities.cs`), engine profiles (`Profiles/engines.json`), SSD assist storage (`Tier/`), and UI strings (`I18n/`) |
| `AsterCache.Windows` | library | Win32 calls. NTFS cluster moves (`NtfsVolume.cs`, `FSCTL_MOVE_FILE`), physical file layout lookup (`FileLayout.cs`), read-only mappings and `PrefetchVirtualMemory` (`FileMapping.cs`, `FilePin.cs`), reads that bypass the cache (`UnbufferedReader.cs`), cache hit sampling (`CacheProbe.cs`), disk kind and a volume's physical disk (`DiskInfo.cs`, `VolumeDisks.cs`), Windows prefetch `.pf` files (`PrefetchFiles.cs`), and launcher libraries (`LauncherScan.cs`) |
| `AsterCache.Tracer` | library | ETW recording. Real-time kernel session (`LiveSession.cs`, `KernelCollector.cs`), `.etl` conversion (`EtlReader.cs`), and trace building and saving (`TraceBuilder.cs`, `TraceWriter.cs`) |
| `AsterCache.Prefetch` | library | Read engines. The zone stream (`ZoneStreamer.cs`; the zone is the contiguous area the recorded blocks were moved to), whole-folder prewarm (`FolderWarm.cs`), and first-run read-ahead (`ReadAhead.cs`, experimental, off by default) |
| `AsterCache.Service` | `AsterCache.Service.exe` | The Windows service. Everything that runs automatically lives here. |
| `AsterCache.Cli` | `aster.exe` | The command line. `Commands/` holds plan, trace, apply, revert, prefetch, prewarm, status, discover, tier, orbit, profile, and more. `plan estimate` connects physical layout lookup to the Core estimator. |
| `AsterCache.Tray` | `AsterCache.Tray.exe` | The Avalonia management window, tray icon, notifications, and the automatic update (`Update/`). |

## Read-only relocation estimate

`aster plan estimate --io-summary <file> [--io-summary <file> ...] --origin-root <game folder> [--plan <file>] [--zone-mib 2048,4096,...] [--zone-start-lcn N] [--evaluate-io-summary <file> ...] [--position-base-ms 6] [--position-full-ms 12] [--transfer-mbps 150] [--session-decay 0.7]` checks anti-cheat and running games against the required folder, then reads the physical-read summary and current file metadata/layout. Files outside the folder are excluded and counted. The Windows snapshot reuses `IoLayoutScan`'s reparse-point and NTFS checks with `FileLayout`, `VolumeDisks`, and `FileGuards`. A file with only the sparse attribute is movable as relocation treats it and is counted by its allocated ranges, so a block in a hole has no location and is classified as a missing section; a sparse file with another excluded attribute stays unmovable. `Plan/RelocationEstimate.cs` (with `RelocationEstimateSegments.cs` for read segments and the position-time model, and `RelocationEstimateLinkGain.cs` for the link-gain selection) performs session deduplication, block totals, selection, and sequence calculations without filesystem access. The command does not read game-file contents or write plans or journals.

The JSON contains `inputs` for each summary and `combined` for unique blocks across sessions. `files_outside_origin_root` counts excluded files. `classification` reports movable blocks, unmovable blocks by reason, changed files, missing files or sections, and unavailable layouts. `plan_coverage` compares each block's logical range with `PlanFile.Order` and reports it as inside, outside, or unknown; it does not depend on current placement. `zones[].current_zone_coverage` separately classifies current placement for each zone size and counts a block as inside only when every physical piece is inside. Each coverage group includes blocks, requests, read bytes, and latency sum. `current_policy` separates attribute-movable blocks from policy candidates, exclusions by reason, and unknowns. `paging` separates blocks with `requests > paging_requests` from paging-only blocks and reports read mode as `unknown`. `sequence` uses the logical order of physical pieces and includes movement between pieces within a block. Zone selection budgets, move bytes, contiguous-space requirements, and virtual placement gaps use cluster-occupied lengths, including a short final block. Selections also report selected read-byte and latency ratios. `policy_exclusion_source` reports `trace_marks`, `plan`, or `unavailable`. `zone_starts` reports the volume-relative LCN, disk byte offset when available, and whether the start came from an argument, the plan, or default LCN 0. A volume's cluster size and zone start come from the first valid lookup on that volume (cluster size above 0 and a single disk extent); a volume without one is not listed. `plan_zone_clusters` is the plan's zone cluster count when the plan is for that volume. `notes` states that a zone is assumed contiguously free from its start and that the plan's fixed target positions are not counted as inside a zone. Blocks of files on a volume whose cluster is larger than the 64 KiB block are `layout_unavailable` with reason `cluster_larger_than_block`. `--origin-root` must be an existing folder.

Link-gain selection (`by_link_gain`): blocks are grouped into read segments on each device's line (`RecencyLine`: plays joined most recent first), and a join is the head move from the end of one segment to the start of the next. Segments are split where an unlocated block or a volume change breaks the chain and where a block's own pieces are not adjacent. Segments joined by a break inside one block are one selection unit (their join gain is always realized when the unit is chosen). `LinkGainSolver` runs the forward dynamic program `in[i] = max(out[i-1], in[i-1] + g_i) - lambda * s_i`, `out[i] = max(out[i-1], in[i-1])` for a value lambda, bisects lambda a fixed 48 times to the smallest value whose set fits the budget, and returns the whole selectable set when the budget covers it. Ties choose the set that leaves a unit out, so the result does not depend on hashing or input order. Limits: the set found for the budget can leave part of the budget unused (when the gain per byte grows with longer runs the optimum can lie off the value-per-byte curve; the tests state the bound against an exhaustive search), and `CalibrationReader` checks the file shape and then lets `OrbitCalibration` read it again, so a file replaced with malformed content between the two reads is not caught (the service replaces it by moving a finished temporary file, so this is unlikely). All three criteria share one candidate rule (`IsSelectable`), and every selection is placed in the zone in the recency-line order that `by_link_gain` uses, for the training model values and for `Evaluate` alike. A segment's weight sum and block count include every block physically in it; a block whose own pieces break lies in both neighbouring segments, so it is deducted once, and only from the mean of that break-inside-block join. Plays are ordered most recent first (`RecencyLine`); block weight is the sum of play weights (1, decay, decay^2, ...) and a join's weight is the mean block weight of both segments. `--evaluate-io-summary` plays go through `Evaluate`, which places the training selection's virtual positions on their blocks and never feeds back into selection. The position-time model is `RelocationEstimateModel`; the calibration throughput comes from `disk_model.json` through `CalibrationReader` after a shape check, so a malformed file is skipped instead of being renamed by the calibration loader.

## Read-only loading-phase prewarm evaluation

`aster prewarm-eval` compares loading-phase prewarm methods in the same read-only way. Splitting the phase, choosing the phase target set, grouping into chunks and the read-time model, the memory budget formula and the per-method evaluation live in `AsterCache.Core/Trace/LoadPhaseSet.cs`, `LoadPhasePlan.cs` and `LoadPhaseEval.cs`, which do not touch the file system. Reading the record files, querying file attributes and layout, and printing live in `AsterCache.Cli/Commands/PrewarmEvalCommand.cs`. The service does not call this computation, and game data files are not read. Usage is in [USAGE](USAGE.md).

## Inside the service

Files in `csharp/src/AsterCache.Service/`.

| Part | Main files | What it does |
|---|---|---|
| Service core | `Program.cs`, `Worker.cs` | Stays resident as the Windows service `AsterCache`. Runs game start detection, the periodic layout check and reapply (only with `auto.relocate` on; with it off, only the wrap-up of an interrupted move), and config reloading (every 5 seconds), and attaches the parts below. It has no channel (IPC) for outside commands; besides the config file and the plans folder it reads only its own state files in the data folder (listed under "The data folder" below). |
| Resident service (Rust) | `engine.rs`, `plan_io.rs`, `plan.rs`, `guarded_walk.rs`, `os/guarded_read.rs`, `os/disk.rs`, `touch_walk.rs`, `hold_rules.rs` in `rust/resident/src/` (the measurement examples `guard_lab.rs` and `oplock_gap.rs` are in `rust/resident/examples/`; they are not product commands and do not run in CI) | The Windows service `AsterCacheResident` (executable `AsterCache.Resident.exe`). It reads the plan file `resident_plan.json`. While no game runs, `os/guarded_read.rs` and `guarded_walk.rs` read the first-load set and check for missing parts without mapping the files: one overlapped handle per file opened with `CreateFile2` and `FILE_FLAG_OPEN_REQUIRING_OPLOCK` (a program that opens the file before the oplock request is done waits instead of failing; it has no effect with `CreateFileW`), an RWH oplock requested on that same handle right after opening, and 64 KiB reads through the file cache in the order of the ranges in the plan file. When another program opens or changes the file, the read in progress is finished and the handle is closed. A file that did not get the oplock or broke during the read is skipped and tried once more at the end of the pass. The status in `OVERLAPPED.Internal` right after each read tells a cache hit from a disk read, and the amount read, the daily read budget, and the missing share count the disk reads (not hard faults times 64 KiB; the start touch after a game starts still estimates from hard faults). A read that was not pending at return and took under 1 ms (`CACHE_HIT_MAX_MS`) is a cache hit; anything else is a disk read. The check for missing parts reads 64 samples of 4 KiB; a missed sample is charged as 64 KiB (`PROBE_MISS_COST_BYTES`), and when fewer than half of the samples were read, `missing_ratio` is unknown and no re-lift is decided. Besides the earlier stop conditions (a game starts, a busy disk, available memory at the floor, the read budget, a plan file change, the service stopping), two reads that missed the cache (64 KiB or 4 KiB) and took 250 ms or more among the latest 64 count as a busy disk. While lifting, `os/disk.rs` reads the disk performance counters every 100 ms (`IOCTL_DISK_PERFORMANCE` is kept on while the monitor is open and turned off as many times as it was queried when the monitor closes, because turning it off after each query stops the driver from counting), and when over the last 0.5 to 1 second the disk reads minus the service's own reads, plus the disk writes, reach 2 MiB per second (`FOREIGN_BUSY_BYTES_PER_SEC`, `ForeignLoadWindow` in `warm_rules.rs`), the lift stops. The I/O priority is lowered by the low-priority hint on the file handle, not by lowering the thread's I/O priority (the values are in `constants.rs`). When a game starts, `touch_walk.rs` touches the set through mapped views, and `hold_rules.rs` holds the views for up to 300 seconds only in plays assigned to hold; at most 4 plays per game are assigned not to hold, and after that the service always holds (the count is in `resident\state.json`). A set whose source is `prior_ranges` is only read while no game runs. In this release, tracing and recording stay with the old service. |
| Start detection | `ProcessWatching.cs`, `EtwProcessWatcher.cs` | Notices the start of registered games and launchers by polling (default) or ETW. If an anti-cheat game is registered, polling is used even when the setting is `etw`. |
| Automatic mode | `AutoMode.cs` | Bundles discovery, the tracer, relocation, and SSD assist storage. |
| Discovery | `AutoRegistry.cs`, `ProfileFeed.cs`, `ProfileSupplement.cs` | Finds games through launcher libraries (hourly) and a read-volume heuristic (every 2 seconds) and registers them in `config.json`. Layout information for a game without a recording is looked up in this order: shared profile, Windows prefetch record, engine profile, whole folder. |
| Tracer | `AutoTracer.cs`, `TracePhases.cs`, `LoadTiers.cs` | Records reads with an ETW session from a registered game's first run and merges several plays. Computes the ranges read repeatedly in every play (common) and decides the loading head (tier0, the blocks read first in a load). |
| Relocation | `AutoRelocator.cs`, `AutoRelocator.Layout.cs`, `AutoRelocator.Repeat.cs`, `DriveRecovery.cs` | Makes the plan from the recording, then moves and verifies while the PC is idle and the game is off. After relocation it checks drive recovery and prewarms right away. `AutoRelocator.Layout.cs` moves a game with a range plan to a whole-file plan, and `AutoRelocator.Repeat.cs` counts the rounds in which pieces already placed were placed again and pauses relocation for the game after three in seven days. |
| Prewarm and streamer | `Prewarm.cs`, `Streaming.cs`, `Rewarm.cs`, `Prewarm.PartialRewarm.cs`, `Prewarm.ReadBudget.cs`, `DiskReadLedger.cs`, `Pinning.cs`, `KeepAwake.cs` | `Prewarmer` decides the prewarm order and RAM budget at service start, launcher start, and after a game exits, and `PrefetchStreamer` reads through `ZoneStreamer`. `GameDispatcher` handles the start stream when a game starts. `Rewarmer` samples cache hits periodically and prewarms again if they went cold, `PinKeeper` keeps the prewarmed pages mapped read-only (pinning, optional), and `KeepAwake` does small reads so the HDD does not spin down. `DiskReadLedger` counts the bytes read from each game drive by purpose in a 24-hour window, `Prewarm.ReadBudget.cs` applies the daily limit to the reads without a trigger (`auto.idle_read_gib_per_day`), and `Prewarm.PartialRewarm.cs` reads a cooled front part again while a supplement prewarm is pending. |
| ORBIT | `OrbitModel.cs`, `OrbitCalibration.cs`, `OrbitRuntime.cs`, `OrbitShadow.cs` | Builds the episode model (an episode is a group of data read together, such as one map's loading) (`<game>.orbit.json`) and the disk calibration (`disk_model.json`), and applies the decision of `Core/Plan/Orbit/OrbitPlanner.cs` to the prewarm order according to the mode (`orbit_mode.json`). `shadow` mode only records. |
| Disk lease and cancellation | `DiskReadCoordinator.cs`, `GameExits.cs`, `BootQuiet.cs` | Background reads must take a lease on the physical disk. While a registered game runs on the same disk, or is in its post-exit grace period, no lease is given, and leases already held are stopped through a cancellation token. Disk work is held back briefly right after boot. |
| Game start and exit rules | `GameDispatcher.Stage.cs`, `StageStreamRule.cs`, `StageStreamPlans.cs`, `PrefetchStreamer.Stage.cs`, `QueuedStarts.cs`, `QuickExitGuard.cs`, `QuickExitRule.cs`, `PlayRecorder.cs`, `PlayPeriods.cs`, `Core/Trace/TraceStages.cs`, `Windows/KernelDrivers.cs` | The stage stream (a stage index built next to the trace, read per executable the game starts), the quick exit guard (counts short sessions, backs off for at most one run per streak until a normal run resets it, lists new kernel drivers; state in `quick_exit.json`), and the play record with its per-executable and 10-minute summaries. |
| Cache keeping (SOLAR) | `Solar.cs`, `SolarPolicy.cs`, `Rewarm.Ladder.cs`, `StreamRequeue.cs`, `Prewarm.Solar.cs`, `Prewarm.PlayTouch.cs`, `Prewarm.PlayHold.cs`, `Prewarm.PlaySparse.cs`, `PlayRanking.cs`, `WarmEstimateCache.cs`, `Windows/StandbyTouch.cs`, `Windows/CacheProbe.cs`, `Windows/FileGuards.cs` | Touches the prewarmed cache again in memory (skipping sparse files), refreshes it before it is pushed out, and protects other games' cache. While a game runs, it either touches the keep list again (`Prewarm.PlayTouch.cs`) or holds it as read-only mapped views in the service process so those pages stay out of the standby list (`Prewarm.PlayHold.cs`, `memory.keep_hold`). `Prewarm.PlaySparse.cs` re-reads the prewarmed sparse blocks (`memory.keep_sparse`), and `PlayRanking.cs` puts the first 2 GiB of the keep list in the order of the play-phase score. `WarmEstimateCache.cs` keeps the per-game size estimates of the budget for up to 10 minutes. See [SOLAR](SOLAR.md). |
| Background memory yield | `BackgroundYield.cs`, `BackgroundYield.Select.cs`, `BackgroundYield.Trim.cs`, `BackgroundYield.Fast.cs`, `BackgroundYield.InUse.cs`, `BackgroundYield.State.cs`, `BackgroundYield.Restore.cs`, `BackgroundYield.Realtime.cs` | During a game session, chooses the programs unrelated to the game, lowers their memory, disk (I/O), and optionally CPU priority, and empties working sets when memory is short. `BackgroundYield.Fast.cs` notices programs that start during the game, and `BackgroundYield.InUse.cs` lowers the memory priority of programs in use. `BackgroundYield.State.cs` writes `background_yield.json` before anything is lowered, and `BackgroundYield.Restore.cs` puts the original values back. `BackgroundYield.Realtime.cs` leaves out of the CPU priority lowering the programs seen at a check with a thread whose current priority is 16 or higher. See [Automatic mode](AUTO_MODE.md#background-memory-yield). |
| Anti-cheat check | `Core/Discovery/AntiCheat.cs`, `Capabilities.cs` | Guesses the anti-cheat kind from file and folder names in the install folder alone (it opens no files). The per-feature policy table decides whether trace, pin, and SSD assist storage are allowed. The service (`AutoTracer`, `PinKeeper`, `AutoTier`) and the command line (`Commands/AntiCheatGuard.cs`) follow the same rules. If detection fails (`unknown`), it is treated as forbidden. Per-kind policy: [ANTICHEAT.md](ANTICHEAT.md). |
| SSD assist storage | `AutoTier.cs`, `Core/Tier/` | Optional. Keeps a copy of the hot files on the SSD and puts a symbolic link at the original path. The journal is `tier\<game>.json`. |

## Data flow

The flow from recording to prewarm. Each step leaves its output as a file in the data folder, and the next step reads that file.

```mermaid
flowchart LR
    R["Discovery<br/>AutoRegistry"] --> T["Recording<br/>AutoTracer"] --> L["Plan and relocate<br/>AutoRelocator"] --> P["Prewarm<br/>Prewarmer"]
    R -.-> F0["config.json"]
    T -.-> F1["plans: game.trace.json"]
    L -.-> F2["plans: game.plan.json<br/>journals: game.jsonl"]
    P -.-> F3["prewarm_status.json"]
```

1. **Discovery.** `AutoRegistry` registers the game in `games[]` of `config.json` with `source: auto`.
2. **Recording.** When a registered game first runs, `AutoTracer` records its reads through the real-time ETW session of `Tracer` and writes `plans\<game>.trace.json`. Later plays are collected as `.trace.runN.json` and merged. Automatic tracing also sums disk-read completions per request (`IoSummaryCollector`), and after the game exits converts them to (file, block) rows from the files' layout (`IoLayoutScan` queries the layout, `IoBlockMapper` maps), written beside each run as `.trace.runN.json.io.json`. Individual disk-read completions use that same layout scan to resolve file offsets and are written to `.trace.runN.json.reads.bin`.
3. **Plan.** `AutoRelocator` extracts the hot set (`HotSet`, all blocks read during loading) from the trace and builds the plan with `PlanFile` (which lays out the zone through `ZoneAllocator`), writing `plans\<game>.plan.json` and the read-order file `.plan.json.prefetch.json`. It is the same code as the manual `aster plan`.
4. **Relocation.** When the game is off and the PC is idle, the same `Applier` as for manual relocation moves the pieces with `FSCTL_MOVE_FILE` through `NtfsVolume`. Each move is recorded in `journals\<game>.jsonl`, and if verification fails `Reverter` rolls back along the journal.
5. **Prewarm.** `Prewarmer` maps the zone's files read-only through `ZoneStreamer`, requests them with `PrefetchVirtualMemory`, and writes the result to `prewarm_status.json`. Files with the sparse attribute are not mapped but read with an ordinary buffered read in list order, because in a test on one PC (an HDD, test files) creating a mapping for a sparse file discarded its cached pages, while buffered reads alone did not ([SOLAR](SOLAR.md)). If ORBIT is on, the prewarm order is changed before the reads.

## The data folder

Files in `%ProgramData%\AsterCache`. The service runs as SYSTEM, and only administrators can write settings or revert.

| File | Written by | Contents |
|---|---|---|
| `config.json` | management window, service | Settings and the game list. Writes lock `config.json.lock`, and the service re-reads it every 5 seconds. |
| `plans\<game>.trace.json`, `.trace.runN.json`, `.trace.common.json` | service, `aster trace` | The read recording, the per-play recordings, and the ranges repeated in every play. A recording built from prefetch or a shared profile is `.boot.trace.json`. |
| `plans\<game>.trace.runN.json.reads.bin` | service | Version 1, little-endian: `ACRREAD1`, version/header-size `uint32`, 32 ASCII hex session ID, PlayRecorder start UTC .NET ticks `int64`, observation start/end µs relative to play start `int64`, missing/truncated row counts `uint64`, file/record counts `uint32`; then `uint32` byte lengths and UTF-8 paths under allowed roots, then 40-byte rows (`int64` completion µs after play start, `int64` offset, and six `uint32` fields: request number, disk number, file number, length, latency µs, flags). File number 0 means offset is a disk offset without an allowed file mapping; 1..N index the path table. A request split across extents keeps one request number. Flags keep raw IRP bits in bits 0–29 (`IRP_NOCACHE` 0x01, `IRP_PAGING_IO` 0x02) and process attribution in bits 30–31 (unknown/game tree/other = 0/1/2). Maximum 20 MiB per file; newest 8 run files per game. Measurement data, not plan input; safe to delete. |
| `plans\<game>.trace.runN.json.io.json`, `plans\<game>.trace.json.io-only.NN.json`, `plans\<game>.trace.json.io.tried` | service | Version 4 disk-read and file-read-mode summary. Each `read_modes` row has `path`, `cache_requests`, `cache_bytes`, `nocache_requests`, `nocache_bytes`, `paging_requests`, and `paging_bytes` (and, when known, `open_options`, the sum of the sequential, no-buffering, and random-access options the target gave when it opened the file). `quality` adds `read_modes_files_dropped`, `read_modes_reads_unnamed`, `read_modes_flag_counts` (`flags` and `reads`, up to 32 values), `read_modes_flag_count_other`, and `read_modes_observed_until_utc`. `read_modes_dropped_requests` counts requests whose paths could not be retained after the dropped-path limit was reached; `read_modes_files_dropped_exact` states whether the dropped file count is exact. Version 3 remains readable with read modes unknown. Session IDs distinguish plays when deciding whether another trace is needed; standalone summaries are capped at 32. Measurement data, not plan input; safe to delete. |
| `plans\<game>.plan.json`, `.plan.json.prefetch.json`, `.warmonly.json` | service, `aster plan` | The layout plan, the prewarm input, and the prewarm-only list. |
| `plans\<game>.orbit.json` | service, `aster orbit` | The ORBIT episode model. |
| `journals\<game>.jsonl` | `Applier` | The relocation journal. Earlier journals are kept as `.jsonl.<UTC time>`. |
| `tier\<game>.json` | service | The SSD assist storage journal. |
| `auto_status.json` | service | Per-game automatic stage (`discovered`, `tracing`, `learning`, `waiting_idle`, `relocating`, `done`, `failed`, `skipped`), relocation history, play history, and prewarm hit rate. |
| `prewarm_status.json` | service | The last prewarm result per game. |
| `play_samples.json` | service | Disk read volume and latency per play interval, with the prewarm and start-stream state at game start, for the last 50 plays of each game. It also holds the stream result and +30, +60, and +120 second windows for each later executable of a play (`stageStarts`) and 10-minute summaries (`periods`). |
| `play_series\<game key>_<start time>.csv` and `.lists.csv` | service | One line per second of a play (the frame values, CPU, memory, graphics memory, and disk values, the read bytes and working set of the game, the loading judgment (whether the game is loading), and the service activity) and, every 30 seconds, the standby list sizes by priority. The newest 8 plays of each game are kept. Written while frame times are measured (for a game whose frame times the anti-cheat gate blocks, too, with the frame and graphics columns empty) and `play.series` is `true`; the columns are in [Automatic mode](AUTO_MODE.md). |
| `play_series\<game key>_<start time>.longframes.csv` | service | One line per frame of 100 ms or more: the number and bytes of the game's disk requests that overlapped that interval, the time and size of the longest read and write, the writes of the second before, the loading judgment, and whether it was checked to the end (`obs`). Matched 10 seconds after the frame ended (or when the play ends) and written once when the play ends; the newest 8 per game are kept. Present only for a play that had both the automatic trace session (which receives the disk requests) and the frame session; the columns are in [Automatic mode](AUTO_MODE.md). |
| `quick_exit.json` | service | Per game, the quick-exit streak count and run lengths, its back-off result, and the kernel drivers listed at the last normal run. Safe to delete (the counts start again). |
| `plans\<game>.trace.json.stages.json`, `.stages.tried` | service | The stage index built next to the merged trace, and the number of extra traces tried to build it. Safe to delete. |
| `orbit_mode.json`, `disk_model.json`, `benchmark_samples.json` | service | The ORBIT mode, per-disk calibration samples, and loading time samples. |
| `resident_plan.json` | service | The plan file for the resident service. For each game it holds the executable names, the permission for each feature, and the first-load set (the files and ranges in physical disk order). Format version 3: each set has a `source`, either `load_phases` (the sets per loading phase learned from tracing) or `prior_ranges` (a set made from the older prewarm range lists, for a game with no per-phase set). `idle_warm`, the permission to read while no game runs, follows the permission for reading game files while no game runs and the game's prewarm setting, not the tracing permission; `start_touch` and `hold` are given only for a `load_phases` set. The header's `limits.hold_floor_mib` is the available memory at which held views start to be released, each file has `hold` (when false the file is only lifted and never mapped), and each range has a grade from 0 to 7. Whatever the source, executable images (`MZ`), anti-cheat component files, compressed files, and files the game writes (marked volatile or matching the volatile name rules) are left out of a set, as are files outside the game's allowed roots or on another volume. A `load_phases` set also leaves out files whose size or modification time differs from the set file or that changed since the ranking list was made. Sparse files, files under `ViewHold.MinFileBytes` (16 MiB), files the game reads without the file cache, and the files of a game whose hold rules cannot be built (no raw trace) are not left out; they are put in with `hold: false` (only a file that raised an I/O error while its hold rules were read is left out, marked `hold rules unavailable` by `ResidentPlanExporter.cs`). A `prior_ranges` set also leaves out sparse files, and all its files have `hold: false`. The field list is in `rust/resident/src/plan.rs`. It is written at service start, after learning at a game's exit, and on a settings reload, and is re-stamped every 10 minutes. It is replaced atomically. |
| `resident\state.json`, `resident\resident.log`, `resident\plays.jsonl` | resident service | The state, log, and per-play record of the resident service. Only the resident service writes them. `resident.log` is rotated once when it reaches its size limit. |
| `tray.json` | tray | Tray-only settings (`notifications.enabled`). An old `update_feed_url` key is ignored. Update behavior is `update.mode` and `update.prerelease` in `config.json`. |
| `logs\service.log`, `logs\tray.log` | service, tray | Logs. If the tray cannot write to the data folder, it writes to `%LocalAppData%\AsterCache\logs`. |

## How the tray app talks to the service

There is no channel for sending commands to the service. The tray uses only files and the Windows Service Control Manager (SCM).

- **Settings.** When the management window edits `config.json` through `ConfigEditor`, the service re-reads it within 5 seconds.
- **Status.** The service writes `auto_status.json` and `prewarm_status.json`; the tray reads them every 5 seconds to update the icon, tooltip, menu, and Status tab. For the prewarm record and the per-game layout verdict, the management window runs `aster.exe status` as a child process and reads one line of JSON.
- **Actions.** For trace collection, planning, relocation, and revert, the management window runs `aster.exe`. If administrator rights are needed it elevates through UAC and receives the result through `--result-file`.
- **Service control.** Querying the state works without administrator rights through the SCM. Start, stop, install, and uninstall run `sc.exe` elevated.
- **Prewarm now.** The tray process reads directly with the same `PrefetchStreamer`.
- **Updates.** The tray checks GitHub Releases of the fixed repository and, as administrator from an installer install, runs the verified installer silently (`Update/AutoUpdater.cs`); otherwise it only announces the new version. The service downloads no updates; its only network use is the shared-profile download over HTTPS (`ProfileFeed.cs`). The tray shows a notice when the tray and service versions differ.

## Safety measures

How the code protects your data. For using it with a game and the cautions, see [GAME_GUIDE.md](GAME_GUIDE.md).

- **Content verification.** SHA-256 is compared before and after relocation. If the content differs, it is recorded as a failure.
- **Journal and revert.** A journal (JSON Lines) is written for every moved fragment, and `revert` returns to the previous physical layout. The data content does not change. The earlier journal is not deleted; it is kept as `<game>.jsonl.<UTC time>`.
- **Allowed folders and volume pinning.** Files outside `allowed_roots` and volumes whose label differs from `volume_label` are not touched.
- **Interruption handling.** If a game starts during relocation, only the fragment currently being moved is finished and then it stops. A resume point is left in the journal, and the same plan continues after the game exits.
- **Splitting relocation over several days.** If another file takes the zone still to be moved, or the plan changes, the parts already moved are not moved again. Only the remaining part is planned again into a new free area. Games on the same disk do not claim the same free area.
- **Data folder permissions.** Only SYSTEM and Administrators can write to `%ProgramData%\AsterCache`; ordinary users can only read. Uninstalling the service leaves the data folder; it is deleted only when you explicitly pass `cs_service.ps1 -Action uninstall -PurgeData`.
- **Permission check.** Without administrator rights, relocation and revert change nothing and end with `not_admin`.

## Repository layout

- `csharp/` — the final C# implementation: command-line tool `aster`, service, management window, installer script, and tests
- `kernel/` — source of the AsterFlt kernel minifilter. Experimental; it is not loaded.
- `prefetch/`, `relayout/`, `bench/` — Python reference implementation (prefetch, relocation, and measurement tools). It is the cross-validation baseline for the C# code. See [PYTHON_TOOLS.md](PYTHON_TOOLS.md).
- `scripts/` — experimental administrator PowerShell scripts for the reference implementation
- `docs/` — user guides, design and research notes, and the results summary
- `tests/` — unit and regression tests of the Python reference implementation
- `results/` — measurement result JSON and logs
- `.github/workflows/` — C# build and test workflows and the kernel build workflow
- `*.py` in the root — older versions, the SQLite cache reference implementation, and test and measurement scripts
- `VALIDATION_REPORT.md` — validation report
