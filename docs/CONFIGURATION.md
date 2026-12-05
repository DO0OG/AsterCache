**English** | [한국어](CONFIGURATION.ko.md)

# Configuration

> Every `config.json` setting with its default, the watcher, and the display language. This page is the one place for defaults; other pages link here.

> **The installed service in this build is record-only.** Among the keys below, those for automatic prewarm, cache upkeep (SOLAR, pinning), background-program priority changes, automatic relocation, shared profiles, the start stream, and the C# read limits are settings of the old C# service. Their values are saved, but the installed service in this build does not apply them. The resident service's read budget is 12 GiB per physical disk per day; values passed to the resident service (such as `memory.hold_floor_mib`) are marked on their rows.

The configuration file is `%ProgramData%\AsterCache\config.json`. Editing it in the management window is recommended. When editing by hand, write JSON backslashes as `\\`.

- The service re-reads the whole file every 5 seconds (when its size or modified time changes), so changes take effect without a restart. If the new configuration fails validation or the folder permission check, the previous settings stay in force and the reason is written to the log.
- Unknown keys are rejected. Omitted keys take the defaults below.
- ORBIT is turned on and off from the CLI, not in `config.json` (`aster orbit mode off|shadow|active`). See [ORBIT](ORBIT.md).
- The management window's Settings and Games tabs write most of these keys. Its **Advanced** section (closed by default) holds seven numeric values: `prewarm.max_cache_mib`, `auto.startup_warm_games`, `auto.startup_warm_max_mib`, `auto.rewarm_after_exit_min`, `auto.max_relocations_per_day`, `auto.idle_seconds`, and `auto.start_stream_cap_seconds`. A value the window writes equal to its default is removed from the file.
- The pop-up notification switch is not in `config.json`; it is `notifications.enabled` in `tray.json`.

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
      "volume_label": "GAMES",
      "max_stream_mib": 4096,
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

## Top level

| Key | Default | Meaning |
|---|---|---|
| `language` | `auto` | UI language: `auto`, `ko`, or `en`. `auto` follows the Windows display language and falls back to English unless it is Korean. |
| `watcher` | `poll` | How game starts are detected: `poll` or `etw`. `etw` needs administrator rights and falls back to polling if it fails. See [Watcher](#watcher). |
| `poll_ms` | 50 | Polling interval of the `poll` watcher, in ms (50 to 5000). |
| `max_zone_mib` | 2048 | Upper limit of the zone size (the zone is the contiguous area the recorded blocks are moved to) for automatic planning, in MiB (64 to 65536), or `"auto"`: physical RAM ÷ 4, between 2048 and 8192 MiB, capped at 2048 when the disk type is unknown or the disk is on USB. On a 32 GB PC, `"auto"` is recommended over a fixed 2048. |
| `riot.champ_select_prewarm` | `false` | While a Riot game's champion select runs, reads the chosen champions' and the map's files into RAM in advance, using the local League client API. Riot announced on 2019-01-24 that players in Korea may not use applications that use the League Client API, and no withdrawal was found, so do not turn this on with a Korean account. See [the League of Legends reference](GAME_GUIDE.md#reference-league-of-legends-vanguard). |
| `riot.champ_select_budget_mib` | 2048 | The most MiB the champion select prewarm may read (64 to 16384). |
| `memory.background_yield` | `false` | While a registered game is running (a launcher alone does not start it), programs unrelated to the game give up memory: their memory priority is lowered and, only when the available memory minus the game's expected use is below a floor, as much of their working sets as is missing is emptied; programs that used the CPU or did I/O in the last minute are not emptied and get "below normal" instead of "very low" (`memory.background_in_use_memory_priority`); the priority is restored when the session ends. Game, launcher, anti-cheat, and service processes are not touched. The default is `false` (off): no gain for the game in real play has been confirmed, and it costs programs outside the game. `true` turns it on; there is no switch for it in the Settings tab. See [Background memory yield](AUTO_MODE.md#background-memory-yield). |
| `memory.background_io_priority` | `true` | During a game session, the disk (I/O) priority of the same programs is lowered from normal to low, so that their disk reads do not delay the game's; it is restored when the session ends. It does nothing while `memory.background_yield` is `false`; `false` turns off only this part. There is no switch for it in the Settings tab. See [Background memory yield](AUTO_MODE.md#background-memory-yield). |
| `memory.background_cpu_priority` | `false` | During a game session, the CPU priority class of those same programs is lowered from normal to below normal (programs at any other class are left alone), so that their threads do not compete with the game's at the same priority; it is restored when the session ends if the class is still below normal. A program that shows a thread whose current priority is 16 or higher at a check (on the test PC, programs playing audio showed such threads) is left out, and one that shows such a thread after it was lowered gets only its CPU class back at the next maintenance (with the setting off, the thread list is not read at all). It does nothing while `memory.background_yield` is `false`; `true` turns it on. There is no switch for it in the Settings tab. It is off by default because a second-by-second play record showed no difference in the other programs' CPU use between the seconds with a long frame and the seconds without. See [Background memory yield](AUTO_MODE.md#background-memory-yield). |
| `memory.background_yield_fast` | `true` | While a registered game is running, a program that starts is noticed within about 3 seconds (the list of process ids is compared every 1.5 seconds; nothing is opened for this) and gets the same priority change as the 2-minute check gives, under the same exclusions; the working set is not emptied on this path. It does nothing while `memory.background_yield` is `false`; `false` turns off only this part. There is no switch for it in the Settings tab. Its effect on loading time or stutter has not been measured. See [Background memory yield](AUTO_MODE.md#background-memory-yield). |
| `memory.background_in_use_memory_priority` | `true` | The memory priority of a program that is in use (it used the CPU or did I/O in the last minute) is lowered from normal to "below normal" (4), so that its pages are reused before the game's prewarmed cache (priority 5); its working set is not emptied by the service, a program whose original value is 4 or lower is left alone, and the original value is restored when the session ends. An idle program still gets "very low" (1). While memory is short, Windows trims the pages of a program at this priority before those at priority 5, so the program can be slower when it needs them again; `false` leaves programs in use alone as before. It does nothing while `memory.background_yield` is `false`. There is no switch for it in the Settings tab. Its effect has not been measured. See [Background memory yield](AUTO_MODE.md#background-memory-yield). |
| `memory.standby_ladder` | `true` | After a prewarm, the game's cache is touched again in memory, in the reverse of the read order (the "ladder" in the key name), so that the data a load needs first is the last to be pushed out; it is touched again before other programs push it out. Nothing is read from the disk on purpose, and it does not run on a disk where a game is running. `false` turns it off; there is no switch for it in the Settings tab. See [SOLAR](SOLAR.md). |
| `memory.keep_hold` | `false` | While the game runs, the keep list (the front of the prewarmed cache, in importance order) is held as mapped views of the service so that it is not pushed out of the standby list. Volatile files (files the game rewrites during play: judged by name, such as caches, settings, logs and saves, or marked by a trace because the game opened them for writing or they changed between plays), sparse files, files that changed after the ranking list was made, anti-cheat component files, executable images, files under 16 MiB, and files that the game reads mostly without the file cache (holding them costs more than it gains) are not held, and nothing is held for a game whose anti-cheat forbids tracing (Ricochet games are allowed as an exception) or that has no raw trace. When the available memory falls under 2 GiB (the holding floor, separate from `prewarm.min_free_ram_mib`) the less important part is released first, and everything is closed when the game ends. The default is `false` (off; no gain in real play has been confirmed): only the touching of the standby list is done (it does nothing if `memory.standby_ladder` is off). `true` turns it on. This key is used only to choose what to hold; it does not change what the prewarm ranking list and the refill list contain. Task Manager shows the memory of the service larger by the held amount and the available memory smaller by it. There is no switch for it in the Settings tab. See [SOLAR](SOLAR.md). |
| `memory.keep_hold_written_files` | `true` | Together with `memory.keep_hold`, also holds the files the game itself writes during a session (for example the `xpak_cache` of Call of Duty) when the NTFS change journal shows no truncation in at least 3 plays (without journal data: when their size never shrank in at least 3 recorded plays), the game was not updated since the last finished play ended (a state mark of the game files stored at the end of every play, a hash of the paths, sizes, and modified times of the game files the plan knows and of the registered exes, must be the same; an incomputable mark counts as updated; without a stored mark the files must not have been modified after the last finished play ended) and the file does not change in this play: it is compared every 5 seconds and the view of a changed file is closed at once and not held again in that play. These files also enter the block ranking list (only blocks read from disk in 2 or more plays) when it is rebuilt, whatever `memory.keep_hold` is. `false` leaves them out. A shrinking write by the game to a held file fails (error 1224) until the view is closed. Nothing is held while `memory.keep_hold` is off (the default). There is no switch for it in the Settings tab. See [SOLAR](SOLAR.md). |
| `memory.keep_sparse` | `false` | Together with `memory.standby_ladder`, while a game runs, re-reads with ordinary buffered reads the blocks of sparse files that were prewarmed (the sparse blocks are ranked by the same score as the other blocks of the block ranking list and are prewarmed within the budget), to keep them from being pushed out (an assumption that real play logs have to confirm). Sparse files cannot be mapped or held (a mapping drops their cache), so no mapping is made. A read that goes to disk is allowed only under the conditions used when the service holds again a part that the memory floor released ([SOLAR](SOLAR.md)): the game is not loading (the loading judgment, see [Automatic mode](AUTO_MODE.md#6-while-a-game-runs)), the game drive queue is 0, at most 32 MiB per round, and at most 512 MiB per play, counted separately from the holding again. It follows the anti-cheat gate of the holding. The default is `false` (off). The sparse blocks of the block ranking list follow `memory.standby_ladder`, not this key, so turning this key off does not change the ranking list. There is no switch for it in the Settings tab. See [SOLAR](SOLAR.md). |
| `memory.hold_floor_mib` | `4096` | The available memory in MiB (1024 to 16384) below which the resident service (`AsterCacheResident`) releases the mappings it keeps, lowest grade first. The value is passed to the service in the top-level `limits` entry of the plan file (`hold_floor_mib`). A lower value keeps the mappings longer, but leaves less free memory for other programs, which then have less RAM for their own files and may have to read them from disk again. A value outside the range is replaced by 4096 and a warning is logged. |
| `play.frame_times` | `true` | While a game runs, measure its frame interval (stutter) and keep it in the play record (`play_samples.json`) and in the `play record` lines of the service log. It opens no game process: an ordinary ETW session receives only the `Microsoft-Windows-DXGI` Present start event. For a game whose anti-cheat blocks automatic tracing, and for a game whose policy is Off or that is paused, no session is opened even when this is `true`. `false` turns it off. There is no switch for it in the Settings tab. See [Anti-cheat](ANTICHEAT.md). |
| `play.series` | `true` | While frame times are measured (`play.frame_times`), write one line per second of the play, with the frame values, CPU, memory, graphics memory, and disk values, and what the service was doing, to a file of its own in the `play_series` folder of the data folder (a CSV with a header line per play), and write the standby list sizes by priority every 30 seconds to a `.lists.csv` file beside it. The newest 8 plays of each game are kept. No game process is opened: the values come from system-wide queries and performance counters. It runs for a play whose frame times are measured (so not when `play.frame_times` is `false`), and also for a game whose anti-cheat blocks automatic tracing, where the frame columns and the graphics columns are empty (no graphics counter is opened) and only system-wide values are written. It does not run for a game whose policy is Off or that is paused. `false` turns it off. There is no switch for it in the Settings tab. See [Auto mode](AUTO_MODE.md). |
| `games` | `[]` | The game list (up to 32 games). The keys of one game are below. |

## One game: `games[]`

| Key | Default | Meaning |
|---|---|---|
| `name` | required | Internal name: 1 to 64 characters of letters, digits, `.`, `_`, `-`. It names the plan, journal, and status files. |
| `exe_names` | required | List of executable names (1 to 16, each ending in `.exe`). |
| `trace`, `plan` | required | Paths of the trace file and plan file. They must be `.json` files inside the plans folder. |
| `origin_root` | required | Game install folder. It must be inside `allowed_roots`. |
| `allowed_roots` | required | Folders where relocation is allowed (1 to 16, on the same drive as `origin_root`, never a whole drive). |
| `volume_label` | required | Label of the target volume. If it differs, nothing is relocated. |
| `reapply_interval_minutes` | 1440 | Interval of the periodic layout check, in minutes (5 to 10080). |
| `max_stream_mib` | the larger of 4096 and the zone size | Upper limit of what one stream or prewarm reads, in MiB. An explicit value wins. |
| `source` | `manual` | `auto` for a game found automatically, `manual` for a game you registered. |
| `anticheat` | none | Anti-cheat found in the install folder: `eac`, `battleye`, `vanguard`, `kernel`, `ricochet`, or `unknown`. Shown in the Games tab. Easy Anti-Cheat and BattlEye allow automatic disk trace and resident `start_touch`/`hold`; manual trace, frame recording, pinning, `memory.keep_hold`, and SSD assist storage keep their existing gates. For the policy, see [Anti-cheat compatibility](ANTICHEAT.md). |
| `display_name` | none | Game name shown on screen. When not set, uses the launcher name the service recorded, or else the key with underscores replaced by spaces. The internal key is unchanged. You can also set it in the Game options window on the Games tab (default, Korean, and English name boxes). |
| `display_names` | none | Per-language display names. Example: `{"ko": "발로란트", "en": "VALORANT"}`. Only the keys `ko` and `en` are accepted. |
| `mode` | `inherit` | What the service does for this game: `inherit` and `prewarm_only` may use the allowed resident prewarm; `relocate_only` allows automatic recording but turns off resident prewarm (access at game start, read-only mapping retention, rereading); `off` and pause block new work. This build does not run automatic relocation (in the old C# service, `prewarm_only` excluded relocation and periodic re-apply, and `relocate_only` excluded prewarm, re-prewarm, supplement prewarm, the start-up stream, and pinning). Automatic trace stays allowed unless the game is `off` or `paused`. Also set by the policy choice in the Game options window on the Games tab. |
| `paused` | `false` | When `true`, the service starts no new work for this game, whatever `mode` says. Learned data and records are kept. Also set by the Paused checkbox in the Game options window on the Games tab. |
| `layout` | (none) | The zone layout for this game: `whole_file` or `ranges`. It wins over `auto.relocate_layout` for this game; without it the game follows `auto.relocate_layout`. Set it in `config.json` (there is no window for it). Details: [Automatic mode](AUTO_MODE.md#3-relocation). |

`display_name` and `display_names` are optional keys you can write by hand. If you roll back to beta.24 with these keys in the configuration, that version rejects the settings (exit code 2), so remove both keys before rolling back.

### Prewarm: `games[].prewarm`

> This table lists the automatic prewarm settings of the old C# service. The installed service in this build does not apply them.

| Key | Default | Meaning |
|---|---|---|
| `on_service_start` | `true` | Run prewarm when the service starts. |
| `trigger_exes` | `[]` | Run prewarm when one of these programs starts, for example a launcher (up to 16). |
| `min_free_ram_mib` | 4096 | Available RAM to leave free even after prewarm. Not shown in the Settings window; edit the file. |
| `cooldown_min` | 30 | Minimum interval between prewarms, in minutes. Inside the cooldown a game is still prewarmed when a sample read shows that its cache has gone cold, for example after a reboot; if the data is still in the cache or the sample cannot be read, the cooldown applies. See [Automatic mode](AUTO_MODE.md#4-prewarm). |
| `max_cache_mib` | 0 (automatic) | Total MiB that prewarm may hold in the file cache, shared by all games. `0` or omitted = half of physical RAM; a positive value is used as is but cannot exceed physical RAM. If several games set it, the largest value applies. The `min_free_ram_mib` reserve still applies. The Advanced section writes the value to every registered game (0 removes the key). |
| `pin` | automatic | Keep prewarmed data open as read-only mappings in the service. When not written, it is on automatically with 24 GiB of RAM or more; `false` turns it off; an explicit `true` works with 16 GiB of RAM or more. Files with the sparse attribute are not pinned. Effect unverified (needs an experiment). See [Anti-cheat compatibility](ANTICHEAT.md). |

## Automatic mode: `auto`

> The relocation, shared-profile, read-limit, and start-stream keys in this section are settings of the old C# service and are not applied by the installed service in this build. Recording and learning keys (such as `auto.trace`) are used by the recording service.

What each stage does is in [Automatic mode](AUTO_MODE.md). Ranges are given in parentheses.

**Switches and lists**

| Key | Default | Meaning |
|---|---|---|
| `enabled` | `true` | Turns the whole automatic mode on or off. |
| `discover`, `trace` | `true` | Turn off one stage each: discovery, automatic disk tracing. `trace: false` disables automatic tracing globally, including the Easy Anti-Cheat/BattlEye path. |
| `relocate` | `false` | Turns on automatic relocation (off by default: no gain in real play has been confirmed). While it is off, nothing is relocated and an already placed game is not reapplied periodically. A value written in the settings is followed as written. |
| `ignore_exes` | `[]` | Executables never registered automatically (up to 64). A game you remove in the management window is added here. |
| `ssd_tier` | `enabled: false`, `budget_gib: 8`, `root: "auto"` | Optional SSD assist storage. `budget_gib` (1 to 4096) is the most SSD space one game may use. `root` is `"auto"` (the system drive if it is an SSD, otherwise the SSD with the most free space) or an absolute path on an SSD. |

**Before the first run**

| Key | Default | Meaning |
|---|---|---|
| `shared_profiles` | `enabled: true`, `url: ` the project's profiles release | Weekly download of shared profiles over HTTPS (the URL must be https). This is a setting of the old C# service; the record-only service does not download it. |
| `full_prewarm` | `true` | For a game with no trace, prewarm the whole install folder when it fits the RAM budget. |
| `full_prewarm_max_mib` | 0 | Folder size limit for that prewarm, in MiB (0 to 1048576). `0` means 1024 MiB. |
| `engine_profiles` | `true` | For a larger game with no trace, prewarm the files of its engine (Unity, Unreal, Source, and others). |
| `learn` | `enabled: false`, `mode: "stream"`, `window_mib: 512`, `max_total_mib: 0`, `saturation_mbps: 80` | Experimental first-run read-ahead; off because the E7 to E7f read-ahead experiments showed no gain. `mode` is `"stream"`, `"gap"`, `"bounded"`, or `"adaptive"`. `max_total_mib` 0 = the smaller of a quarter of physical RAM and 4096 MiB. |

**Tracing**

| Key | Default | Meaning |
|---|---|---|
| `io_summary_enabled` | `true` | In automatic tracing, collect disk-read completions until the game exits and save a per-run file summary, mapped to files after exit by reading file layouts (not file contents). It follows the automatic-trace gate, including the Easy Anti-Cheat/BattlEye permission. |
| `trace_cap_seconds` | 1800 | Time limit of the first trace window, in seconds (30 to 7200). |
| `trace_cap_mib` | 6144 | Read limit of a trace, in MiB (64 to 65536). The default value means the larger of 6144 and twice the zone limit; any other value is used as written. |
| `trace_runs` | 3 | If fewer traced plays than this value (1 to 32) have been collected, the service traces the next play again, even when a raw trace exists, and merges it into the hot set (all blocks the traces saw read) to widen the zone. |
| `trace_runs_max` | 8 | The most valid trace runs (at least 64 MiB read each) collected by the additional-run rule (1 to 32). |
| `trace_merge_min_mib` | 64 | After `trace_runs`, extra collection continues while the previous merge added at least this many MiB of new blocks (1 to 65536). |
| `trace_target_coverage` | 70 | No longer used to decide additional runs; kept only for compatibility. |
| `trace_late_interval_min` | 10 | If the game is still running after the first window, the first late window opens right after the first window, and each later one opens this many minutes after the previous one ends (1 to 1440). |
| `trace_late_window_seconds` | 90 | Recording time of each late window, in seconds (1 to 7200). |
| `trace_late_windows` | 6 | The most late windows after the first one (0 to 32). 0 turns late tracing off. |

**Relocation**

| Key | Default | Meaning |
|---|---|---|
| `idle_seconds` | 30 | How long the PC must stay idle before relocation, in seconds (10 to 86400). The older `idle_minutes` (default 3) is used only if it is written and `idle_seconds` is not. |
| `relocate_hours` | `[]` | Local hours of the day (0 to 23, no duplicates, up to 24 values) at which automatic relocation and periodic re-apply may start. Empty means no time limit. The Settings tab offers one start-to-end range that may cross midnight; a file with several ranges is kept as written and shown as custom. |
| `max_relocations_per_day` | 4 | The most relocations in 24 hours (0 to 24). |
| `max_relocate_gib_per_day` | 8 | The most GiB a day that relocation may write (0 = unlimited, up to 1048576). An explicit 8 is treated as the default, so SMR disks still use 2 GiB. |
| `idle_read_gib_per_day` | 0 | The most GiB a day, on each drive, that automatic background reads may take: the re-prewarm check (including the one check after a game exit), the supplement prewarm, the retry of such a read from the waiting list, and the prewarm after a relocation (0 to 1048576). What the SOLAR ladder reads from the disk is counted but not limited. 0 = the larger of 24 GiB and six times the size of the prewarm lists of the games on that drive; the limit is divided between the games in proportion to their lists. There is no value that turns it off: a very large value such as 1048576 does the same in practice. Reads a game start, a launcher, or a service start asks for are counted but not limited. The automatic prewarm of a game that has been played but has no play record yet follows the limit: it counts as an idle read. See [Upkeep](AUTO_MODE.md#5-upkeep). |
| `relocate_chunk_mib` | 4 | Size of one moved piece, in MiB (1 to 256). |
| `relocate_parallel` | automatic | Files moved at once (1 to 8). When not written: 1 on a drive that looks like SMR, 2 for USB or an unknown disk type, 8 otherwise. |
| `relocate_io_priority` | `low` | I/O priority hint of a move: `low` or `normal`. |
| `relocate_verify` | `sample` | Content comparison before and after a move: `sample`, `all`, or `off`. |
| `relocate_order` | `auto` | Order of moves: `auto` (same as `target`), `target`, or `source` (experimental). |
| `relocate_layout` | `whole_file` | How the zone is laid out: `whole_file` (each chosen file as one whole piece, and, for a file larger than twice what the plan reads from it, each stretch of at least 80 MiB of which the plan reads at least half of the bytes as one piece) or `ranges` (the pieces a play reads, in the order of first access). A game's own `layout` wins over this. A `config.json` that already has `ranges` written for `relocate_layout` keeps using `ranges`; the change of the default does not rewrite it. On one PC with Windows Scheduled Drive Optimization enabled on a hard disk, `ranges` placement was observed to be undone and put back again and again; `whole_file` placement remained after the defragmentation stage on test files and one game. The state after the free-space consolidation stage was not checked, and the effect on load time has not been measured. With either layout, when a game's files have been placed again three times within seven days while its source files were unchanged, automatic relocation is paused for that game until its source files change and it is planned again, a new plan replaces the old one (for example for a zone extension), its layout setting changes, or fewer than three such rounds remain in the seven-day window (a replan of only the remaining part after the zone was taken does not end it). Prewarming continues during the pause. Details: [Automatic mode](AUTO_MODE.md#3-relocation). |
| `post_update_delay_min` | 15 | After a game update is detected, re-planning, relocation, and prewarm for that game wait this many minutes (0 to 1440; 0 = no delay). |
| `post_relocate_recovery` | `probe` | How the next job on the same drive waits after a relocation: `probe` (reads a short sample, every 4 minutes by default, at most 8 samples read to the end and 1.5 GiB in 24 hours on a drive; a sample cut short counts its bytes but not one of the 8; the drive counts as recovered after 2 samples in a row at 90% or more of the baseline), `fixed` (waits `post_update_delay_min` minutes), or `off`. |
| `recovery_max_min` | 60 | The longest `probe` waits for recovery, in minutes (1 to 1440). |
| `recovery_hard_max_min` | 180 | If recovery is still unconfirmed at `recovery_max_min`, further relocations stay held up to this limit, in minutes (1 to 1440). Prewarm is not affected. |

**Prewarm upkeep and start**

| Key | Default | Meaning |
|---|---|---|
| `prewarm_recent` | 0 | `0` prewarms as many recent games as fit the budget; `1` to `32` caps the number of games; `-1` turns recent-game prewarm off. |
| `startup_warm_games` | 2 | At service start, prewarm this many of the games played in the last 14 days (0 to 32; 0 = no prewarm at service start). |
| `startup_warm_max_mib` | 1024 | Total MiB the service-start prewarm reads at once (1 to 1048576). Games beyond it are skipped. |
| `rewarm_minutes` | 10 | Interval of the cache check that prewarms again when the data went cold (0 to 1440; 0 = off). |
| `rewarm_after_exit_min` | 2 | When a game exit is detected, the cache check is pulled forward to this many minutes later (0 to 1440; 0 = off). |
| `start_stream_enabled` | `true` | When `false`, the older C# start-up stream does not run when a game starts. This switch does not control the resident plan's `start_touch`/`hold`; use that game's `mode: "relocate_only"`, `mode: "off"`, or `paused: true` to disable those actions. Also a switch in the Settings tab. |
| `stage_stream_enabled` | `true` | When `false`, no stage stream runs for the executables a game starts after its first one, and the first start-up stream reads its whole start list as before; the memory headroom check of the streams is not made either. There is no switch for it in the Settings tab. See [Stage stream](AUTO_MODE.md#6-while-a-game-runs). |
| `load_phase_prewarm_enabled` | `false` | When `true`, a game whose loading-phase sets can be learned (at least two plays of the same segment-identifying key with a logical read record that covers the phase, and tracing not forbidden) has its prewarm list become that set instead of the hot set, and when the executable starts, only the blocks of that phase set that are not in memory are read within the gap budget instead of running the start and stage streams. A game whose set cannot be learned, or whose tracing is forbidden, behaves as before even when this is on. The service of this version is record-only: whatever this key says, it can build the phase sets of games whose tracing is allowed and export them to the resident service's plan file, and it does not run the phase prewarm that this key turned on in the old service. For a game with no phase set, the plan file carries a set made from the older prewarm range lists (`prior_ranges`) that the resident service only reads while no game runs. |
| `restream_cooldown_min` | 10 | The start-up stream of the same game is not run again within this many minutes (0 to 1440). It is also skipped while the game is running or the disk is busy. |
| `start_stream_cap_seconds` | 120 | Time limit of the start-up stream, in seconds (0 to 7200). It also stops at the loading boundary (the point where the reads in a 10-second moving window fall below 10% of their peak, at most 60 seconds in). 0 means no time limit. |
| `quick_exit_seconds` | 90 | A game session shorter than this many seconds (10 to 600) counts as an exit right after launch. If the game is started again within 10 minutes, the service backs off for that one run, at most once until a normal session resets the streak. See [When a game closes right after launch](AUTO_MODE.md#6-while-a-game-runs). |
| `keep_awake` | `true` | A small 4 KiB read every 10 minutes, while a launcher is open or at the hours you usually play, so the HDD does not spin down. Windows power settings are not changed. |
| `keep_stream_on_game_start` | `false` | When `true`, a prewarm reads to the end even if its game starts (for experiments). Normally it stops at the next 64 MiB batch to yield the disk to the game. |
| `load_boundary` | `false` | When `true`, measures when the loading head (tier0, the blocks read first in a load) is in RAM at each game start. It reads the disk, so it stops when the game exits. |

## Updates: `update`

| Key | Default | Meaning |
|---|---|---|
| `mode` | `auto` | How updates are handled: `auto`, `notify`, or `off`. |
| `prerelease` | `false` | When `true`, prereleases are also considered. |

The Updates card in the Settings tab sets `update.mode` and `update.prerelease`.

Older versions reject the keys `games[].mode`, `games[].paused`, `auto.start_stream_enabled`, `auto.relocate_hours`, `update`, and `memory`, so remove them before rolling back. `memory` is new in 1.0.3: versions 1.0.2 and earlier reject a settings file that contains it, whatever its value. `memory.standby_ladder`, `auto.stage_stream_enabled`, and `auto.quick_exit_seconds` are new in 1.0.4: versions 1.0.3 and earlier reject a settings file that contains any of them, so remove them before rolling back. `auto.io_summary_enabled`, `memory.background_io_priority`, `memory.background_cpu_priority`, `memory.keep_hold`, `memory.keep_hold_written_files`, and the `play` object (`play.frame_times` and `play.series`) are new in 1.0.5: versions 1.0.4 and earlier reject a settings file that contains any of them, so remove them before rolling back. `auto.relocate_layout`, `memory.keep_sparse`, and `games[].layout` are new in 1.0.6: versions 1.0.5 and earlier reject a settings file that contains any of them, so remove them before rolling back. `auto.idle_read_gib_per_day`, `auto.load_phase_prewarm_enabled`, `memory.background_yield_fast`, and `memory.background_in_use_memory_priority` are new after 1.0.6: 1.0.6 and earlier reject a settings file that contains any of them, so remove them before rolling back.

## Watcher

| Watcher | How it works | Permission | Detection latency (measured in development test S4) | Load | Recommended |
|---|---|---|---|---|---|
| `poll` | Reads the PID list every 50 ms and looks up the names of new PIDs only | No administrator rights | median 27 ms, p95 58 ms | About 1% of one core when idle | Default and recommended |
| `etw` | Subscribes to kernel process events in a real-time session and flushes the buffer every 50 ms with `FlushTrace` | Administrator rights (the service runs as LocalSystem) | p95 119 ms (1.65 s before the 50 ms flush) | Session buffer memory | Falls back to polling if it fails |

In the **Settings** tab the saved value is `poll` or `etw`, and the label shows `poll (recommended)` or `etw`.

## Language

The management window and the `aster` CLI are available in Korean and English.

- The language is chosen by `"language"` in `config.json`: `"auto"` (default, follows the Windows display language and uses English unless it is Korean), `"ko"`, or `"en"`. You can also change it in the **Language** item on the management window's Settings tab.
- The CLI accepts the global option `--lang ko|en` and the environment variable `ASTER_LANG`. Priority: `--lang` > `ASTER_LANG` > `config.json` > OS language.
- JSON output does not depend on the language.
