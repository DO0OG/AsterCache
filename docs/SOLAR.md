**English** | [한국어](SOLAR.ko.md)

# SOLAR: keeping the cache and its eviction order


> Details that continue from [How it works](../README.md#how-it-works) in the README. SOLAR stands for Standby Order LAdder & Refresh.

> **The installed service in this build does not run SOLAR.** Of what this page used to describe, keeping the mapping while a game runs (`memory.keep_hold`), keeping the blocks of sparse files (`memory.keep_sparse`), and the reverse-order re-reads that followed a prewarm (the first one right after it, and the second one for the priority 1 game; explained below) were deleted from the code. The setting keys `memory.keep_hold` and `memory.keep_sparse` are read and ignored. The current resident service's file reading, read-only mapping retention, and rereading are a separate execution path (see the [README](../README.md)).

SOLAR was a method that read the prewarmed ranges again from the file cache, without reading the disk, in the reverse of the order in which they were read, to set the order in which their pages are evicted from the standby list within the same priority. This document calls this a reverse-order re-read (the `ladder` log lines). The aim was that the data a load needs first is the last to be evicted. The read takes pages already in the cache and reads them read-only, which sends them to the back of the standby list. "Why it exists" below is the background, and the measurement record holds values measured with the feature as it was then.

## Why it exists

Prewarmed data is ordinary file cache. Windows keeps cache pages that no program is using in its standby list and reuses them for other memory allocations when memory is needed. On the test PC the file cache, prewarm cache included, sat at priority 5 of the list's priorities 0 to 7, and pages at the same priority were reused in the order they entered the list (see [the measurement record](#measurement-record)). Two things follow.

- **The cache is evicted.** Reads and memory use of other programs push cache pages out. The re-prewarm check runs about every 10 minutes. When a sample is not in the file cache, the log says `cold`; when it is still there, the log says `warm`. In the service log of the test PC, the median time from a complete prewarm to the first re-prewarm check that found the cache evicted was 29.0 minutes for League of Legends and 71.5 minutes for Call of Duty. Checks run about every 10 minutes, so these are upper bounds on when the cache was evicted. Since 2026-11-11, 47% (League of Legends) and 71% (Call of Duty) of the re-prewarm checks found that all or part of the sample was not in the cache (`cold`). Data evicted from the cache is read from the HDD again.
- **The most important data can be evicted first.** Prewarm reads the data every load needs (the common blocks and the blocks read early in loading) first. Pages read first enter the list first, so when memory runs short, the ranges read early after a prewarm can be evicted first within the same priority.

SOLAR tried to answer both without reading the disk. It made a reverse-order re-read of the cache, in the reverse of the read order, so the most important data entered the standby list last and left it last, and it repeated the read before the pages ahead of them had all been reused.

## What was deleted and what remains

- **Deleted.** Keeping the mapping while a game runs and keeping sparse-file blocks, the first reverse-order re-read right after a prewarm and the second one for the priority 1 game, and their log lines (`ladder ...`, `cache kept while playing ...`). The installed service has run record-only, so these never ran; the code was removed. The history is in the [changes](CHANGES.md).
- **Remaining.** `memory.standby_ladder` stays as an input when the block ranking list is built: turned off, the ranking list leaves out the blocks of sparse files. `memory.keep_hold_written_files` decides whether files the game writes go into the ranking list, and `memory.hold_floor_mib` is the resident service's lower limit for releasing mappings ([Configuration](CONFIGURATION.md)).
- **Prior art and the measurement record** are kept below as they were.

## Measurement record

The values below were measured with the deleted feature. They do not describe what the installed service does now.


### The cache is evicted (service log)

Service log of the test PC, 2026-11-11 onward (12 recorded sessions, 2 games). The re-prewarm checks run about every 10 minutes.

| Game | Complete prewarms | Followed by an eviction check (`cold`) | Minutes to the first `cold` check (minimum / median / maximum) | Checks where all or part of the sample was `cold` |
|---|---|---|---|---|
| League of Legends | 45 | 27 | 14.0 / 29.0 / 235.2 | 47% (34 of 72) |
| Call of Duty | 12 | 8 | 24.5 / 71.5 / 202.3 | 71% (57 of 80) |

### Experiments on the test PC (HDD D:, 32 GiB of memory, Windows 11 10.0.26200)

These use test files and an experiment tool, not the service and not a running game.

| Question | Experiment | Result |
|---|---|---|
| Did the file read again every five minutes stay in the cache longer than the file read only once? | SOLAR E9: eight 256 MiB test files; one read once, one read again every 5 minutes | The one read again every 5 minutes stayed at 100% to the end of the 40 minutes (the count of reused cache pages reached about 29 GiB). The one read once left when that count was 7.0 to 9.2 GiB, which is 0.61 to 0.81 times the estimated amount of standby memory that Windows would reuse before that file's pages (the amount reused first, about 11.4 GiB). |
| Do files leave in the order they entered the standby list? | SOLAR E9: files read with `PrefetchVirtualMemory` in turn, and files read again in turn while cached | They left in the order they entered the list. At +28 minutes the files read first were at 7%, 5%, 2%, and 17% resident while the three read again last were at 92%, 100%, and 100%. The files that were only read and never read again left before the ones read again later. |
| Can the order inside one file be set? | SOLAR E10 and E11: one file, three ranges read in the order C, A, B | With a view per range released at once, they left in the order C, A, B (at +220 s C was at 65% and A and B at 100%; at +250 s C and A were at 5% and B at 100%). With one view for all ranges, they left together in address order. |
| Can a disk read be told from a cache hit? | SOLAR E12: 256 MiB test file read through a 64 MiB view | Not in cache: 2.74 s and the system page-read count rose by 66,115 pages (258 MiB, the amount read). In cache: 0.13 to 0.15 s and a rise of 65 to 128 pages. Idle for 2 s: 449 pages. |
| Can page priority 6 or 7 be set? | SOLAR E4 | No, refused with `STATUS_INVALID_PARAMETER`. |

### Test files while the service was running (2026-11-14)

Four 512 MiB test files on the HDD were put in the cache and watched for 61 minutes while the installed service was running and the PC was in ordinary use. The three that were not read again left the cache together when a burst of reuse took the standby-list pages; the one that was read once more after 15 minutes lasted 39 minutes longer. When the service read another game again to keep its cache, the amount reused first for the test files fell from 12.4 to about 5.9 GiB; that figure is calculated from the service log and the measured reuse, it was not read directly. Reuse came in bursts: about 1.9 GiB within 30 seconds, twice. These are the facts the 2 GiB of room and rereading several games as one group rest on.

### Installed build (service log, development build 1.0.4-dev.12, 2026-11-14)

Both times League of Legends was evicted from the cache (`cold`) right after a Call of Duty reverse-order re-read. This log shows the behavior before three rules were added (see the details): the re-read right before the reverse-order re-read, writing the recorded states again as one group, and, when Call of Duty had no earlier recorded state, lowering the other games' amount reused first by what the reverse-order re-read covered.

- 17:45:17 Call of Duty `ladder ordered 8428 MiB`. 17:51:09 League of Legends `cache refresh skipped, the samples are cold (2/8 …), since the ladder 8 min ago: 2551 MiB repurposed of 11056 MiB ahead`. The re-prewarm that followed took 15.68 s and really read from the disk.
- 17:57:42 League of Legends cache re-read (the `cache refresh` log line) `0 MiB repurposed of 4903 MiB ahead`. 17:58:02 Call of Duty `ladder ordered 9428 MiB`. 17:59:18 League of Legends `cache refresh found data missing from memory after 41 of 1163 MiB (39 slow pieces, 35 MiB read from disk) …, since the ladder 1 min ago: 2603 MiB repurposed of 4972 MiB ahead`.
- Against the logged amount reused first, the reuse was 23% (2,551 / 11,056 MiB) and 52% (2,603 / 4,972 MiB), below the 0.61 to 0.81 times at which files left in SOLAR experiment E9, and the cache was evicted all the same. The judgment is that the amount reused first had been left larger than the real one, for this reason from reading the code: the reverse-order re-read of Call of Duty sent the pages that game had in the cache to the back of the standby list, so part of the pages that were reused before League of Legends' pages went behind them, and Call of Duty had no earlier recorded state, so the amount reused first was not lowered. How much went behind was not measured.

### Installed build (service log, development build 1.0.4-dev.4, 2026-11-14)

- A reverse-order re-read of 1,163 MiB took 0.5 s right after a re-prewarm, with no disk read.
- Fourteen minutes later the reuse count had grown by 4,860 MiB against 11,422 MiB reused first, above the threshold of 0.4 x 11,422 = 4,569 MiB, and the ranges still in the cache were read again: 1,163 MiB in 0.6 s, with no disk read.
- At 03:34 (and again at 03:44 and 03:54) the sample check said `warm (0/8)` for both games while the reverse-order re-read found parts missing (37 and 21 MiB were read from the disk at 03:34). This is why a missing part now leads to a re-prewarm.

## Prior art

Each technique in SOLAR has an earlier precedent. Putting a cache's replacement order into a chosen state by reading data in a set pattern from user level was done by Dust ([Burnett et al., USENIX 2002](https://static.usenix.org/event/usenix02/full_papers/burnett/burnett_html/index.html)), there to identify the replacement policy. Reading files periodically to keep them cached is what [vmtouch](https://linux.die.net/man/8/vmtouch) with a scheduled job does. Releasing the memory of background programs only under memory pressure is close to [SmartTrim in Process Lasso](https://bitsum.com/apps/process-lasso/docs/algorithms/smarttrim/), and Windows also assigns priorities to the pages of its standby list ([SuperFetch](https://learn.microsoft.com/en-us/previous-versions/technet-magazine/cc162480(v=msdn.10))).

What was specific to this program (before the deletion) was the combination: one control loop that uses a Windows statistic of the standby list per priority as its signal to decide the eviction order, when to reread cached ranges, and the lowering of background programs' priority and memory use ([lowering background program priority](AUTO_MODE.md#lowering-background-program-priority) uses the same statistics), and an importance order that comes from each game's own recorded reads. A search on 2026-11-14 did not find a product, paper, patent, or public code that does the same combination. That is a statement about the search, not proof that none exists. Keeping the mapping while the game runs, ordering the keep list by the order in which ranges were read during play, and the 5% cap were added after that search and are not covered by it. The comparison and the sources are in [prior_art_and_windows_api.md](prior_art_and_windows_api.md#f-solar-선행-기술-캐시-유지-순서-배경-프로그램-우선순위-낮추기).

## Related

- [Configuration](CONFIGURATION.md): `memory.standby_ladder`, `memory.keep_hold_written_files`, `memory.hold_floor_mib`.
- [FAQ](FAQ.md): what it means when a prewarmed cache is evicted from memory.
- [ORBIT](ORBIT.md): the order in which the prewarm reads.
