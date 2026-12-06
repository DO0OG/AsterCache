**English** | [한국어](SOLAR.ko.md)

# SOLAR: keeping the cache and its eviction order


> Details that continue from [How it works](../README.md#how-it-works) in the README. SOLAR stands for Standby Order LAdder & Refresh.

> **The installed service in this build does not run SOLAR.** Of what this page used to describe, holding while a game runs (`memory.keep_hold`), keeping the blocks of sparse files (`memory.keep_sparse`), and the first ladder and the second re-reference at priority 1 right after a prewarm were deleted from the code. The setting keys `memory.keep_hold` and `memory.keep_sparse` are read and ignored. The current resident service's file reading, read-only mapping retention, and rereading are a separate execution path (see the [README](../README.md)).

SOLAR was a method that touched prewarmed data again in memory, in the reverse of the read order (reading pages already in the cache read-only, which sends them to the back of the standby list), so that the data a load needs first is the last to be evicted. "Why it exists" below is the background, and the measurement record holds values measured with the feature as it was then.

## Why it exists

Prewarmed data is ordinary file cache. Windows keeps cache pages that no program is using in its standby list and reuses them when memory is needed. On the test PC the file cache, prewarm cache included, sat at priority 5 of the list's priorities 0 to 7, and pages at the same priority were reused in the order they entered the list (see [the measurement record](#measurement-record)). Two things follow.

- **The cache goes cold.** Reads and memory use of other programs push cache pages out. A prewarmed page that has been pushed out of memory in this way, in part or whole, is called cold in this document and in the logs, and a page still in memory is called warm. In the service log of the test PC, the median time from a complete prewarm to the first re-prewarm check that found the cache cold was 29.0 minutes for League of Legends and 71.5 minutes for Call of Duty. Checks run about every 10 minutes, so these are upper bounds on when the cache cooled. Since 2026-11-11, 47% (League of Legends) and 71% (Call of Duty) of the re-prewarm checks found the cache at least partly cold. A cold cache is read from the HDD again.
- **The most important data goes first.** Prewarm reads the data every load needs (the common blocks and the loading head, the blocks read first in a load) first. Pages read first enter the list first, so the most important data is also the first to be reused when memory runs short.

SOLAR tried to answer both without reading the disk on purpose. It touched the cache again in the reverse of the read order, so the most important data entered the list last and left it last, and it did this again before the pages that Windows reuses before them had been used up.

## What was deleted and what remains

- **Deleted.** Holding while a game runs and keeping sparse-file blocks, the first ladder and the second re-reference at priority 1 right after a prewarm, and their log lines (`ladder ...`, `cache kept while playing ...`). The installed service has run record-only, so these never ran; the code was removed. The history is in the [changes](CHANGES.md).
- **Remaining.** `memory.standby_ladder` stays as an input when the block ranking list is built: turned off, the ranking list leaves out the blocks of sparse files. `memory.keep_hold_written_files` decides whether files the game writes go into the ranking list, and `memory.hold_floor_mib` is the resident service's mapping-release floor ([Configuration](CONFIGURATION.md)).
- **Prior art and the measurement record** are kept below as they were.

## Measurement record

The values below were measured with the deleted feature. They do not describe what the installed service does now.


### The cache goes cold (service log)

Service log of the test PC, 2026-11-11 onward (12 recorded sessions, 2 games). The checks run about every 10 minutes.

| Game | Complete prewarms | Followed by a cold check | Minutes to the first cold check (minimum / median / maximum) | Cold or partly cold checks |
|---|---|---|---|---|
| League of Legends | 45 | 27 | 14.0 / 29.0 / 235.2 | 47% (34 of 72) |
| Call of Duty | 12 | 8 | 24.5 / 71.5 / 202.3 | 71% (57 of 80) |

### Experiments on the test PC (HDD D:, 32 GiB of memory, Windows 11 10.0.26200)

These use test files and an experiment tool, not the service and not a running game.

| Question | Experiment | Result |
|---|---|---|
| Does a touched file stay longer than an untouched one? | SOLAR E9: eight 256 MiB test files; one read once, one touched again every 5 minutes | The one touched every 5 minutes stayed at 100% to the end of the 40 minutes (the count of reused cache pages reached about 29 GiB). The one read once left when that count was 7.0 to 9.2 GiB, which is 0.61 to 0.81 times the amount reused first (about 11.4 GiB). |
| Do files leave in the order they were put in? | SOLAR E9: files read with `PrefetchVirtualMemory` in turn, and files touched while cached in turn | They left in the order they entered the list. At +28 minutes the files read first were at 7%, 5%, 2%, and 17% resident while the three touched last were at 92%, 100%, and 100%. The files that were only read and never touched again left before the ones touched later. |
| Can the order inside one file be set? | SOLAR E10 and E11: one file, three ranges touched in the order C, A, B | With a view per range released at once, they left in the order C, A, B (at +220 s C was at 65% and A and B at 100%; at +250 s C and A were at 5% and B at 100%). With one view for all ranges, they left together in address order. |
| Can a disk read be told from a cache hit? | SOLAR E12: 256 MiB test file touched through a 64 MiB view | Not in cache: 2.74 s and the system page-read count rose by 66,115 pages (258 MiB, the amount read). In cache: 0.13 to 0.15 s and a rise of 65 to 128 pages. Idle for 2 s: 449 pages. |
| Can page priority 6 or 7 be set? | SOLAR E4 | No, refused with `STATUS_INVALID_PARAMETER`. |

### Test files while the service was running (2026-11-14)

Four 512 MiB test files on the HDD were put in the cache and watched for 61 minutes while the installed service was running and the PC was in ordinary use. The three that were not touched again left the cache together within one burst of reuse; the one that was touched once more after 15 minutes lasted 39 minutes longer. When the service refreshed another game, the amount reused first for the test files fell from 12.4 to about 5.9 GiB; that figure is calculated from the service log and the measured reuse, it was not read directly. Reuse came in bursts: about 1.9 GiB within 30 seconds, twice. These are the facts the 2 GiB of room and the group refresh rest on.

### Installed build (service log, development build 1.0.4-dev.12, 2026-11-14)

Both times League of Legends cooled right after a Call of Duty ladder. This log shows the behavior before three rules were added (see the details): the re-reference right before the ladder, writing the recorded states again as one group, and, when the stream game had no earlier recorded state, lowering the other games' amount reused first by what the ladder touched.

- 17:45:17 Call of Duty `ladder ordered 8428 MiB`. 17:51:09 League of Legends `cache refresh skipped, the samples are cold (2/8 …), since the ladder 8 min ago: 2551 MiB repurposed of 11056 MiB ahead`. The re-prewarm that followed took 15.68 s and really read from the disk.
- 17:57:42 League of Legends refresh `0 MiB repurposed of 4903 MiB ahead`. 17:58:02 Call of Duty `ladder ordered 9428 MiB`. 17:59:18 League of Legends `cache refresh found data missing from memory after 41 of 1163 MiB (39 slow pieces, 35 MiB read from disk) …, since the ladder 1 min ago: 2603 MiB repurposed of 4972 MiB ahead`.
- Against the logged amount reused first, the reuse was 23% (2,551 / 11,056 MiB) and 52% (2,603 / 4,972 MiB), below the 0.61 to 0.81 times at which files left in SOLAR experiment E9, and the cache was cold all the same. The judgment is that the amount reused first had been left larger than the real one, for this reason from reading the code: the ladder of the stream game sent the pages that game had in the cache to the back of the standby list, so part of the pages that were reused before League of Legends' pages went behind them, and the stream game had no earlier recorded state, so the amount reused first was not lowered. How much went behind was not measured.

### Installed build (service log, development build 1.0.4-dev.4, 2026-11-14)

- A ladder of 1,163 MiB was made in 0.5 s right after a re-prewarm, with no disk read.
- Fourteen minutes later the reuse count had grown by 4,860 MiB against 11,422 MiB reused first, above the threshold of 0.4 x 11,422 = 4,569 MiB, and the cache was refreshed: 1,163 MiB in 0.6 s, with no disk read.
- At 03:34 (and again at 03:44 and 03:54) the sample check said `warm (0/8)` for both games while the ladder found parts missing (37 and 21 MiB were read from the disk at 03:34). This is why a missing part now leads to a re-prewarm.

## Prior art

Each technique in SOLAR has an earlier precedent. Putting a cache's replacement order into a chosen state by reading data in a set pattern from user level was done by Dust ([Burnett et al., USENIX 2002](https://static.usenix.org/event/usenix02/full_papers/burnett/burnett_html/index.html)), there to identify the replacement policy. Touching files periodically to keep them cached is what [vmtouch](https://linux.die.net/man/8/vmtouch) with a scheduled job does. Releasing the memory of background programs only under memory pressure is close to [SmartTrim in Process Lasso](https://bitsum.com/apps/process-lasso/docs/algorithms/smarttrim/), and Windows itself ranks standby pages by value ([SuperFetch](https://learn.microsoft.com/en-us/previous-versions/technet-magazine/cc162480(v=msdn.10))).

What was specific to this program (before the deletion) was the combination: one control loop that uses a Windows statistic of the standby list per priority as its signal to decide the eviction order, the timing of the keeping, and the yielding of background memory ([background memory yield](AUTO_MODE.md#background-memory-yield) uses the same statistics), and an importance order that comes from each game's own recorded reads. A search on 2026-11-14 did not find a product, paper, patent, or public code that does the same combination. That is a statement about the search, not proof that none exists. The holding while the game runs, the play-phase order of the keep list, and the 5% cap were added after that search and are not covered by it. The comparison and the sources are in [prior_art_and_windows_api.md](prior_art_and_windows_api.md#f-solar-선행-기술-캐시-유지-순서-배경-양보).

## Related

- [Configuration](CONFIGURATION.md): `memory.standby_ladder`, `memory.keep_hold_written_files`, `memory.hold_floor_mib`.
- [FAQ](FAQ.md): what "the cache goes cold" means.
- [ORBIT](ORBIT.md): the order in which the prewarm reads.
