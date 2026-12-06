**English** | [한국어](RESULTS_SUMMARY.ko.md)

# Results summary

This page is the home of the measurement records: how each figure was measured, the results, how to read them, and the usage records of the service. The validation scope and the items that were not verified are in [VALIDATION_REPORT.md](../VALIDATION_REPORT.md).

## What was measured and what was not

- **Measured.** Replay times of recorded read patterns (a synthetic dataset and the game Frostpunk) on a hard disk and an SSD; relocation work time; a prewarm order bench (ORBIT) on Call of Duty; several first-run read-ahead experiments (not adopted); how an SMR drive behaves after bulk writes.
- **Not measured.** The total load time of a running game, a controlled comparison of frame stutter (frame intervals were recorded in only four Call of Duty plays under different conditions; see the frame-interval record below), a comparison with prewarm turned off, CMR drives, and persistence beyond 24 hours.
- **Usage records.** The service log tally and the 2026-11-11 service records are counts of what the service did. They are not controlled benchmarks (see [Real-world usage records](#real-world-usage-records)).

## How it was measured

- **Replay, not game loading.** The benchmark tools read the recorded blocks in the recorded order. A time here is the replay time of that read pattern.
- **Cold condition.** Runs with administrator rights clear the standby list before each run. Runs without administrator rights use an unbuffered re-read instead (`FILE_FLAG_NO_BUFFERING`). The drive's own cache is not cleared in either case.
- **Repeats.** Medians of 3 runs unless a table says otherwise. The ORBIT bench alternates two orders in ABBA pairs.
- **Test machine.** WDC WD20EZAZ 2 TB SMR HDD (SATA, D:), NVMe SSD (C:), Windows 11 Pro 10.0.26200, 32 GiB of memory. Raw data is under `results/`.

## Main results at a glance

| Experiment | Main result | Note |
|---|---|---|
| [HDD and SSD loading benchmark](#hdd-and-ssd-loading-benchmark-synthetic-dataset-median-of-3-runs) | HDD cold 71.21 s, SSD cold 1.11 s (median of 3) | Synthetic dataset, about 2.0 GiB |
| [Prefetch in physical-position order](#prefetch-in-physical-position-order-separate-experiment-median-of-3-runs) | Prefetch 11.1 s + replay 0.05 s; best sweep total 7.84 s | Same synthetic dataset |
| [Relocation experiment details](#relocation-experiment-details-2026-11-01) | E2 HDD cold 27.1 s, 5.73 s after relocation; E3 prefetch median 1.05 s + replay 0.047 s | VHDX and synthetic dataset |
| [SQLite cache](#sqlite-cache-256-blocks-64-kib-median-of-3-runs) | Cold load 21.338 → 4.206 ms/block (Python 3.11) | 256 blocks of 64 KiB |
| [Stream read tuning](#stream-read-tuning-relocated-zone-non-administrator) | Queue depth 1 with handles kept 1.42 s; queue depth 4 1.66 s | Relocated 243.5 MB zone, non-administrator |
| [Concurrent stream details](#concurrent-stream-details-2026-11-01) | 1.65 s at 0 µs of game compute per request | 1.35 times the SSD cold of 1.22 s |
| [E6 cold limit](#e6-cold-limit-experiment-2026-11-02) | Cold prefetch median 11.93 s after the full move (15.05 s before relocation) | Frostpunk, 42.142% zone |
| [E7 first-run read-ahead](#e7-first-run-read-ahead) | No proven gain in six rounds; not adopted, off by default | Synthetic data and trace replay |
| [ORBIT prewarm order bench](#orbit-prewarm-order-bench-2026-11-09) | Value-weighted prep time down 18.8%; worst-episode p95 up 13.1 s (the no-late-episode check, flag 4, failed) | One game, one drive, one session |
| [E8 general HDD I/O](#e8-general-hdd-io-2026-11-03) | First cold read after 3 GB of scattered writes 58.8 s (normally 24 s) | SMR drive |
| [E10](#e10e16-hdd-general-io-2026-11-03) | Relocation work 186 s → 88 s (fewer samples, batched journal) → 41 s with eight parallel reads (4.5× in all); SMR recovery after a 2 GB move 25 min to 1.5 h | Test HDD |
| [Resident service reads on a hard disk](#resident-service-reads-on-a-hard-disk-2026-12) | 0 failures in 72 operations by another process during a read; stop signal to return 0.33 ms (median) | Test files on the test HDD, not a game |
| [Real-world usage records](#real-world-usage-records) | Call of Duty whole-hot-set prewarm 128 to 416 s (7 runs) | Service log, not a benchmark |

## Results

### HDD and SSD loading benchmark (synthetic dataset, median of 3 runs)

<details>
<summary>Details: tables and records</summary>

The dataset has 64 files, about 2.0 GiB (2,135,949,312 bytes), 4,000 trace entries, and 64 KiB blocks.

| Item | Median | Values of the 3 runs |
|---|---:|---|
| HDD cold | 71.21 s | 55.66 / 71.21 / 71.32 s |
| SSD cold | 1.11 s | 1.022 / 1.150 / 1.111 s |
| HDD warm | 0.080 s | 0.080 / 0.212 / 0.067 s |
| SSD warm | 0.063 s | — |
| Replay after naive prefetch (total including prewarm) | 29.16 s | prewarm 29.09 s, replay 0.070 s |

- HDD cold is about 64.1 times SSD cold, and the naive prefetch total is about 26.2 times SSD cold.
- Source: `results/bench_20261101/20261101_204602.json`

</details>

### Prefetch in physical-position order (separate experiment, median of 3 runs)

<details>
<summary>Details: tables and records</summary>

This was run with the same synthetic dataset (64 files, 2.1 GiB). The HDD cold in this experiment was 17.3\~19.0 s (median 17.8 s), while the benchmark's HDD cold was 55.7\~71.3 s. This data cannot tell whether the difference between the two values comes from run-to-run variation or from a difference in method.

| Configuration | Prefetch | Replay | Note |
|---|---:|---:|---|
| Physical-position sort (`final_physical`) | 11.1 s | 0.05 s | HDD cold 17.8 s; prefetch + replay 11.15 s is 13.94 times the SSD cold of 0.8 s |
| Path sort (`final_path`) | 11.4 s | 0.05 s | HDD cold 17.3 s |
| Best of the sweep: physical sort, queue depth 4, gap 0 | 7.80 s | 0.04 s | Total 7.84 s, 7.0 times the SSD cold of 1.12 s |
| Contiguous-layout upper bound: 243 MB of hot data read sequentially as a single file, 4 MiB chunks | 1.36 s | 0.04 s | Total about 1.40 s, 1.6 times the SSD cold of 0.865 s. 1 MiB chunks: 1.09 s |

- The SSD cold of the same experiment is 0.8 s (`ssd_cold`).
- Prefetch plus replay (11.15 s) is about 37% shorter than the HDD cold replay (17.8 s) (calculated value). Based on 431 MiB read, the prefetch throughput is about 39 MiB/s (calculated value).
- On this dataset the difference between physical sort and path sort is at noise level, because the files were written sequentially and had few fragments.
- Source: `results/prefetch_20261101/summary_table.json`, `results/prefetch_sweep_20261101/sweep_20261101_212410.json`, `results/prefetch_sweep_20261101/contig_upper_bound.json`

</details>

### Relocation experiment details (2026-11-01)

<details>
<summary>Details: tables and records</summary>

- **E2 HDD (VHDX, D: HDD).** Cold 27.1 s (13.7 / 64.6 / 27.1), 5.73 s after relocation (6.07 / 5.73 / 5.68). Source: `results/relayout_e2_hdd/summary.json`
- **E3 median (3 runs, after clearing the standby list with administrator rights).** Before relocation, prefetch + replay 8.04 s, SSD (C: NVMe) direct 0.763 s. After relocation, the prefetch median is 1.05 s (range 0.93~1.63 s) + replay 0.047 s, and the prefetch + replay totals of the 3 runs were 0.97 / 1.09 / 1.68 s.
  - Ratios (A: replay on the original layout, C: direct replay after relocation, D: prefetch + replay after relocation, E: direct read from the SSD): D/E 1.43, C/E 10.1, A/E 22.4, D/A 0.064 (prefetch plus replay after relocation took about 6.4% of the direct replay time before relocation)
  - Source: `results/relayout_e3/20261101_225446/summary.json` (the 3 medians and the ratios are in it).

</details>

### SQLite cache (256 blocks, 64 KiB, median of 3 runs)

<details>
<summary>Details: tables and records</summary>

| Configuration | Cold load (ms/block) | Hit (ms/block) |
|---|---:|---:|
| Before the fix, Python 3.11 | 21.338 | 1.757 |
| After the fix, Python 3.11 | 4.206 | 1.140 |
| After the fix, Python 3.12 | 3.967 | 0.979 |

- The 3.11 hit of 1.140 ms exceeds the 1.1 ms criterion set in `cache_fix_bench.json`.
- Source: `results/windows_20261101/cache_fix_bench.json`

</details>

### Stream read tuning (relocated zone, non-administrator)

<details>
<summary>Details: tables and records</summary>

Values measured on the relocated 243.5 MB zone (1,048 operations). The table values are the median of 3 runs, except `reuse_qd1.json`, which has 5 runs. The cold condition is an unbuffered substitute made without administrator rights (`cold_method: unbuffered_proxy`).

| Condition | Time | Source |
|---|---:|---|
| Queue depth 4, close handles, 1 MiB | 1.66 s | `sweep.json` |
| Queue depth 1, close handles, 1 MiB | 1.48 s | `sweep.json` |
| Queue depth 1, keep handles, 1 MiB | 1.42 s | `reuse_qd1.json` |
| Queue depth 1, chunks of 1/4/8/16 MiB (close handles) | 1.48~1.49 s (no difference) | `sweep.json` |
| 256 KiB, queue depth 1/2/4 | 6.4~6.9 s (3.9~4.6 times slower) | `sweep.json` |
| SEQUENTIAL_SCAN hint | 10.7~16.9 times slower than the same chunk and queue depth | `sweep.json` |

- Queue depth 4 versus 1 is 1.66 s versus 1.48 s within the same run (about 11%). Adding handle reuse, it is 1.66 s versus 1.42 s (about 15%), and those two values come from different runs.
- On the scattered layout before relocation, queue depth 4 helped (`results/prefetch_sweep_20261101`). So this conclusion applies only to the relocated zone.

</details>

### Concurrent stream details (2026-11-01)

<details>
<summary>Details: tables and records</summary>

| Game compute per request | Wall-clock median (run values) | Versus SSD under the same conditions |
|---|---:|---|
| 0 µs | 1.65 s (1.58 / 1.75 / 1.65) | 1.35 times the SSD cold of 1.22 s (2.2 times against the earlier run's 0.763 s) |
| 250 µs | 2.36 s | 0.79 times the non-administrator measurement of 2.98 s |
| 1000 µs | 6.13 s | 0.97 times the non-administrator measurement of 6.30 s |

- The SSD baseline values for 250 µs and 1000 µs are in `results/stream_tuning_20261101/ssd_think_baseline.json` (non-administrator, same compute conditions). They are reference values because the conditions differ from the administrator measurement.
- Source: `results/relayout_e3/20261101_235628/summary.json`, `results/relayout_e3/20261101_235628/F-concurrent.json`

</details>

### E6 cold limit experiment (2026-11-02)

<details>
<summary>Details: tables and records</summary>

The hot set of Frostpunk is 2,020,769,792 bytes (30,843 blocks) on the D: WDC WD20EZAZ (SATA). The standby list was purged before each measurement, and the game was not running. The full record is [results/cold_limit_20261102_155900/README.md](../results/cold_limit_20261102_155900/README.md). Why the experiment was run is in [research_cold_limit.md](research_cold_limit.md).

| Stage | Cold prefetch (pvm), seconds | Direct replay, seconds | Zone position | Share of hot data inside the zone |
|---|---:|---:|---|---:|
| Before relocation (original layout, 35 extents) | 15.05 (1 run) | 24.3 (1 run) | Scattered, 15.47~63.08% | Not applicable |
| First relocation, preservation rule on (earlier value) | 15.13 | 21.7 / 22.6 (2 runs) | Not recorded in the result folder | Not recorded in the result folder |
| Full move, 42.142% zone, first measurement | 12.06 (median of 3; 11.84\~12.83) | 21.64 (median of 3; 18.94\~27.32) | 42.142% (LCN 205,810,188) | 100% (493,352 of 493,352 clusters) |
| Full move, 42.142% zone, final layout | 11.93 (median of 3; 11.84\~12.19) | 17.64 (median of 3; 17.51\~18.33) | 42.142% (LCN 205,810,272) | 100% |
| Full move, zone at 90.00% of the volume | 19.06 (median of 3; 18.12\~19.08) | 27.86 (median of 3; 27.59\~31.77) | 90.00% (LCN 439,536,840) | 100% |

- Reading width and queue depth had no effect. In the original layout, queue depth 1, 2, 4, and 8 with 4 MiB requests, queue depth 4 with 1 MiB and 16 MiB requests took 16.05~16.91 s.
- The WOF compression ratio is 1.014 at 8 KiB chunks and 1.016 at 16 KiB chunks. This saves only 1.4~1.6% of the bytes read, so it is not worth the decompression cost. 97.7% of the hot bytes are in nine `.dat` files, whose ratio is 1.002~1.003.
- The zone at 90% of the volume (near the end of the LCN range, the slower inner part of an HDD) took about 1.6 times longer to prefetch than the 42% zone (19.06 s against 11.93 s, pvm). The 300 MB/s points of the LBA curve (73.7%, 78.9%, 89.4%, 94.7%, 100%) were measured on empty space, so they are not valid speeds for data.
- Conclusion: the default plan now moves everything (preservation off, `--preserve-mib 0`, no segments kept in place). Before, segments of 8 MiB or more were kept in place (preservation on), which gave the earlier cold prefetch value of 15.1 s; the 11.93 s median is the full-move result. The final layout stays in the 42.142% zone. The cost is a larger move, about 2 GB taking 270~280 s.

</details>

### E7 first-run read-ahead

Conclusion: first-run read-ahead (`auto.learn.enabled`) stays off by default. In the conditions measured, turning it on slowed the replay or showed no proven gain. Stream mode (`stream`), which reads ahead while the game is still reading, was measured as E7d and is not adopted either (see E7d below).

<details>
<summary>Details: tables and records</summary>

All figures are replay times of traced read patterns, not total load times of a running game. Cold runs purged the standby list before each run. A is the replay without read-ahead; B is the replay with read-ahead on. Runs were alternated in the order A,B,B,A,A,B, three runs each. The synthetic dataset is `D:\AsterBench_e7`, and Frostpunk is `D:\Frostpunk`.

**E7, E7b: first measurement and after the name-resolution fix**

| Configuration | Cold replay, seconds (A → B, median of 3) | Read-ahead bytes (B) | Live read names resolved (B) | Notes |
|---|---|---|---|---|
| E7 synthetic scattered, first measurement ([result](../results/csharp_e7_20261102_203358/README.md)) | 21.67 → 44.90 (A/B 0.48) | 1.67~1.84 GB | 0 (no read events) | Names unresolved; reading whole open files competed with the replay for the disk |
| E7b synthetic scattered, after the name-resolution fix ([result](../results/csharp_e7b_gen/README.md)) | 19.82 → 38.71 (A/B 0.51) | 1.14\~1.18 GB | 9,913\~14,860 resolved, 315\~384 unresolved | Hit ratio 26\~29% |
| E7b Frostpunk, 42% zone contiguous layout ([result](../results/csharp_e7b_gen/README.md)) | 18.98 → 37.40 (A/B 0.51) | 2.18\~2.42 GB | 41,730\~44,186 resolved, 369\~440 unresolved | Hit ratio 50\~58%, no gain |

The name-resolution defect (zero read events) was fixed in E7b. Even so, read-ahead competed with the replay for the same disk, and B was about twice as slow as A.

**Relocation effect (same read pattern, read-ahead off)**

| Layout | Saturated replay, A median (s) | Gapped replay, A median (s) |
|---|---:|---:|
| Scattered, a replica of the Frostpunk trace (`fpset`) | 55.3 | 41.0 |
| Frostpunk contiguous (42% zone) | 20.5 | 19.3 |

With the same read pattern, the scattered layout took 41.0\~55.3 s and the contiguous layout took 19.3\~20.5 s (about 2.1 to 2.7 times, on a median basis). This is the basis for relocation reducing read time ([result](../results/csharp_e7c_gen/README.md)).

**E7c: gap-only read-ahead (`--gap-ms` / `--seq-runs`)**

This build reads ahead only in the gaps between game reads. Saturated replay (`bench.replay`, 45 s) and gapped replay (a 120 ms wait every 100 requests) were measured separately. The times in the table are replay seconds (`replay_s` in `summary.json`).

| Dataset | Replay | A 3 runs | B 3 runs | A median | B median | Ratio (A/B) | gap_count | yielded | idle read-ahead (MB) | total read-ahead (MB) | hit ratio |
|---|---|---|---|---|---|---|---|---|---|---|---|
| Synthetic random | saturated | 22.2/37.1/32.5 | 20.1/26.3/31.4 | 32.5 | 26.3 | 1.24 | 5/13/11 | 4/12/10 | 47/40/42 | 51 | 0 |
| Frostpunk contiguous | saturated | 20.5/18.8/21.6 | 19.0/18.1/20.5 | 20.5 | 19.0 | 1.08 | 13/9/9 | 12/8/8 | 117/117/118 | 125~128 | 0.00 |
| **fpset scattered** | **saturated** | 55.3/49.0/55.8 | 49.2/54.9/49.5 | 55.3 | 49.5 | 1.12 | 12/18/12 | 12/18/12 | 6/17/9 | 18/36/21 | 0.003~0.010 |
| Synthetic random | gapped | 22.1/19.4/19.4 | 18.6/22.2/22.3 | 19.4 | 22.2 | 0.88 | 6/8/7 | 5/7/6 | 21/45/45 | 26/51/51 | 0 |
| Frostpunk contiguous | gapped | 23.4/19.3/15.2 | 16.4/19.9/15.1 | 19.3 | 16.4 | 1.18 | 149/135/128 | 148/134/126 | 616/520/600 | 766/656/731 | 0.19/0.16/0.19 |
| **fpset scattered** | **gapped** | 49.7/41.0/40.0 | 52.2/50.1/41.0 | 41.0 | 50.1 | **0.82** | 150/148/163 | 148/147/162 | 436/479/532 | 589/628/700 | 0.14/0.13/0.17 |

- Saturated replay: all three datasets ran 1.08 to 1.24 times faster with B. Read-ahead shrank to 18\~128 MB, and the earlier build's roughly twofold slowdown is gone. A varied widely (19\~37 s on the synthetic dataset), so this is not counted as a gain; the reading is only that it did no harm.
- Gapped replay, the main evidence (`fpset` scattered): the B median of 50.1 s was slower than the A median of 41.0 s (0.82). The hit ratio was 13~17%, and the 0.4~0.5 GB read ahead in the gaps probably competed with the game reads for the disk.
- The gapped Frostpunk contiguous result of 1.18 times is not significant, because A ranged from 15.2 to 23.4 s.
- Gap detection worked. gap_count was 128~163 in the gapped Frostpunk contiguous and `fpset` runs, and 6~8 in the gapped synthetic random runs.
- The replay is trace-based, and the 120 ms gap is an artificial value. It cannot be taken as matching a real game's pattern.

**E7d: stream mode (`--mode stream`, 16 MiB steps, 512 MiB window)**

Same conditions as above: cold purge before each run, order A,B,B,A,A,B, three runs each. Times are replay seconds (`replay_s` in `summary.json`). Raw data: [E7d](../results/csharp_e7d_gen/README.md).

| Condition | A median (s) | B median (s) | A/B | Notes |
|---|---:|---:|---:|---|
| fpset scattered, saturated | 45.1 | 56.2 | 0.80 | B 20% slower; about 2.0 GB read ahead competed with the game reads for the disk |
| fpset scattered, gapped | 51.4 | 46.7 | 1.10 | B runs 80.9/46.7/38.4 s; too noisy to count as a gain in 3 runs |
| Frostpunk contiguous, gapped | 17.7 | 19.5 | 0.91 | read ahead 3.2~3.4 GB, 1.6 times the replay request (2.0 GB); no gain |

Stream mode is not adopted. The saturated case fails the no-harm check (B at least 0.95 × A), and the gapped cases show no reproducible gain.

**E7e: bounded read-ahead (`--mode bounded`)**

Reads ahead only sequential files, in 16 MiB steps. The total stays at or below the game's cumulative reads plus 32 MiB, and it yields for 50 ms after each game read. Conditions are the same as E7d (cold standby list purge, order A,B,B,A,A,B, three runs each). Times are the sum of read delays (s). Raw data: [E7e](../results/csharp_e7e_gen/README.md).

| Dataset | Replay | A 3 runs (s) | B 3 runs (s) | A median | B median | A/B | Read-ahead / request | Hit ratio | yielded |
|---|---|---|---|---:|---:|---:|---|---|---|
| fpset scattered | saturated | 49.6/48.0/46.6 | 53.4/54.6/51.4 | 48.0 | 53.4 | 0.90 | about 1.00 | 0.31\~0.36 | 120\~129 |
| fpset scattered | gapped | 47.2/59.3/42.1 | 40.4/49.0/41.7 | 47.2 | 41.7 | 1.13 | about 1.01 | 0.53\~0.55 | 238\~261 |
| Frostpunk contiguous | gapped | 16.4/15.2/14.9 | 18.8/17.3/18.2 | 15.2 | 18.2 | 0.84 | about 1.01 | 0.50\~0.52 | 160\~188 |

- The total limit held (read-ahead ≈ game reads, +0 to 1%).
- The gapped fpset replay is 1.13, but the saturated fpset replay is 0.90, which misses the no-harm criterion (0.95 or more). The Frostpunk contiguous gapped replay shows no gain. Three runs are too noisy to count any gain.
- Verdict: bounded is not yet justified as a default.

**E7f: adaptive (`--mode adaptive`)**

Same as bounded, plus a pause while the game's reads over the last 500 ms run at 80 MiB/s or more, and a 200 ms pause when the read-ahead's own request latency doubles. Conditions: cold purge before each run; fpset order A,B,B,A,A,B,B,A,A,B (five runs each); Frostpunk three runs. Times are sums of read delays (s). Raw data: [E7f](../results/csharp_e7f_gen/README.md).

| Dataset | Replay | A median (s) | B median (s) | A/B | Read-ahead / request | Hit ratio | yielded |
|---|---|---:|---:|---:|---|---|---|
| fpset scattered | saturated | 45.1 | 52.6 | 0.86 | 0.83\~1.00 | 0.26\~0.29 | 98\~116 |
| fpset scattered | gapped | 38.6 | 38.8 | 0.995 | 1.01\~1.02 | 0.51\~0.53 | 217\~230 |
| Frostpunk contiguous | gapped | 14.8 | 17.4 | 0.85 | 1.01\~1.02 | 0.52\~0.53 | 160\~169 |

- Saturated fpset (0.86) misses the no-harm bar (0.95). The hit ratio is low, and most B runs were slower than most A runs.
- Gapped fpset (0.995) misses the gain bar (1.10). Read latency did not drop even though read-ahead matched the request volume. The earlier 1.13 was likely noise in A; A was stable this time (38.3~38.9 s).
- Read-ahead read about 1.3~1.5 times the replay's total disk reads on the same disk, so the time saved by hits was lost again.
- Verdict: adaptive is not justified as a default.

**Conclusion**

- First-run read-ahead (`auto.learn.enabled`) stays off by default. No gain was proven in E7 to E7f (saturated and gapped, contiguous and scattered layouts).
- Stream mode (`stream`) was measured as E7d and is not adopted. `auto.learn.enabled` stays off by default, and this is confirmed.
- The real-time read-ahead family on the same HDD (E7 to E7f, six rounds) showed no gain in any round, and is closed. `learn` stays an experimental feature, off by default. First-run improvement goes to bootstrap (shared profile and Windows prefetch).
- This record is synthetic data and trace replay. It is not the total load time of Frostpunk running in the game.
- Raw data: [E7](../results/csharp_e7_20261102_203358/README.md), [E7b](../results/csharp_e7b_gen/README.md), [E7c](../results/csharp_e7c_gen/README.md), [E7d](../results/csharp_e7d_gen/README.md), [E7e](../results/csharp_e7e_gen/README.md), [E7f](../results/csharp_e7f_gen/README.md).

</details>

### ORBIT prewarm order bench (2026-11-09)

<details>
<summary>Details: tables and records</summary>

- **Environment.** Test PC, D: WDC WD20EZAZ 2 TB SMR, Call of Duty. The prewarm list has 39,177 read ops (about 9.5 GB) and 26 episodes. Before each round the service was stopped, the game was closed, and the standby list was cleared.
- **Method.** ABBA, 10 pairs (20 runs), alternating baseline order A and ORBIT order B. An episode's ready time is when all of its blocks have been read. The value-weighted mean weights each episode by its occurrence rate.

| Metric | Value |
|---|---|
| Median reduction in value-weighted prep time (A−B)/A | 18.8% (per pair 17.1–25.0%) |
| Pairs with a reduction of 10% or more | 10/10 |
| Sign test p | 0.001 |
| Change in total read time (B−A)/A, median | −0.1% (median of A about 326 s, B about 326 s) |
| Maximum per-episode p95 delay | 13.1 s (the no-late-episode check, flag 4, failed) |
| Flags 2 / 3 / 4 (ready time, total read time, no late episode) | pass / pass / fail |

The gain comes at a cost: some episodes were later because other episodes were moved earlier. This is one game, one drive, and one session, so generalizing to other games or drives is premature.

This bench was run twice on the same day. The table above is the later run (values confirmed from the summary file of the raw data kept outside the repository).
The earlier run showed a median reduction in value-weighted prep time of 21.3% (per pair 19.5–23.4%), a change in total read time of −0.8% (A about 377 s, B about 372 s), and a maximum per-episode p95 delay of 18.2 s (the no-late-episode check, flag 4, failed). Those values survive only in the commit record of that time, and the raw data could not be found.
Both runs used the same game and the same drive, and both reached the same conclusion (the ready-time and total-read-time checks, flags 2 and 3, pass; the no-late-episode check, flag 4, fails).

Reproduce by measuring with `csharp\scripts\cs_orbit_bench.ps1 -Game <name> -Pairs 10 ...` and judging with `aster orbit-bench summarize`.

This bench is for the method described in [ORBIT: prewarm order adjustment](ORBIT.md).

</details>

### E8 general HDD I/O (2026-11-03)

<details>
<summary>Details: tables and records</summary>

- Cold-opening 3,000 files took 30 s (10 ms per file, MFT lookup). Existing prewarm opens and reads the hot files, so their metadata is also warmed as a side effect.
- The first cold read right after 3 GB of scattered writes took 58.8 s (normally 24 s). This looks like post-write cleanup on the DM-SMR drive. Prewarm right after the sequential-write relocation ran at 154 MB/s, which is normal.
- E9: after 2 GB of scattered writes, cold replay took up to 4.45× the baseline (26.3 s) and recovered after about 10 min, so the post-update delay defaults to 15 min.
- Notes: [research_hdd_general.md](research_hdd_general.md)

</details>

### E10–E16 HDD general I/O (2026-11-03)

<details>
<summary>Details: tables and records</summary>

- E10–E11: 4→16 MiB chunks made no difference (2.0 MB/s); per-file fixed cost dominates. Sample reduction, journal batching and a pre-job sample cut the time from 186 s to 88 s.
- E12–E14: original-order relocation was slower (88 → 110 s), so auto uses plan order. Eight parallel reads took the HDD to 41 s (4.5×) and NVMe to 10.6 s, which sets the default concurrency to 8.
- E15–E16: outer-zone raw bandwidth is non-monotonic and unrepresentative, so outer zones are held back. After a 2 GB move, cold reads went 19.5 → 33 s and still took 30 s 15 min after reverting (SMR slowdown).
- E16c recovery curve: after a 2 GB move, SMR recovery took 25 min to 1.5 h.
- Notes: [research_hdd_general.md](research_hdd_general.md)

</details>

### Resident service reads on a hard disk (2026-12)

<details>
<summary>Details: tables and records</summary>

- **What was measured.** The reads the resident service makes while no game runs (one asynchronous-I/O file handle per file, an RWH oplock on it, 64 KiB reads through the file cache, no mapping), run with the real service code on cold test files on the test PC's hard disk (D:). No game was running and no game file was read.
- **Other process during a read.** On a cold 64 MiB file, another process did one operation when 16 MiB had been read, 8 times per operation. The nine operations were shrinking the file, opening it with overwrite (two ways), deleting it, replacing it by moving another file over it, renaming a parent folder, opening without sharing, opening for reading, and opening for attributes. Result: 72 runs, 0 failures; the wait of the other process was 0.15 to 1.62 ms (median per operation) and 83 ms at most. (This and the stop signal below were measured before the review fixes listed further down.)
- **Stop signal.** From the stop signal to the return of the read: median 0.33 ms (0.26 to 0.41 ms, 10 runs).
- **Bytes classified as cache misses.** The ratio of the drive's disk read count to the bytes classified as cache misses was 0.997 to 1.0005 (8 runs: five full reads of a cold 512 MiB file and three reads of 4 MiB with 4 MiB skipped), so the daily read budget counts the bytes as counted, with no multiplier. When the thread's I/O priority was lowered instead of using the file-handle hint, the bytes classified as cache misses were 0 for the same 512 MiB.
- **Idle cost.** Over 5 minutes of idling, the average CPU was 0.57% of one core and the working set was about 6.7 MiB.
- **How to read it.** These are values on test files, with the service code and a separate process doing the operations. They are not game plays, and no loading time or frame interval was measured. While the service holds mapped views after a game starts (at most 300 seconds), another program that shrinks the file or opens it for overwriting can still fail, and on a busy disk another program's file operation can wait up to several hundred milliseconds (a read in progress is not cancelled).
- **Gap between opening and the oplock request.** The example `oplock_gap` put a 300 ms gap between opening and the RWH request, and another process opened the file without sharing in that gap. With an ordinary open (`CreateFileW`), 12 of 12 attempts failed with a sharing violation; `CreateFileW` with the flag behaved the same (the flag is ignored); `CreateFile2` with `FILE_FLAG_OPEN_REQUIRING_OPLOCK` succeeded 8 of 8 times after waiting about 300.7 ms (median), which is the gap. For a file another process had already opened, the open succeeded and the oplock request failed with error 300 (3 of 3, same as an ordinary open). Right after the oplock was granted, another process tried to open without sharing 2,677 times every 0.2 ms: 0 failures, wait median 0.083 ms, p99 0.238 ms, at most 0.65 ms.
- **Cache hit rule.** A 64 KiB read counts as served from the cache when it is not pending at return and took under 1 ms (reads while no game runs later changed to the completed-at-classification rule; rereading while a game runs keeps this one). On cached data (2,048 reads, 3 runs) every read returned without pending, and all but one took under 0.2 ms (that one took 0.5 to 1 ms); on a cold 512 MiB file (8,192 reads, 3 runs) every read was pending. With four busy processes on one core, 16 cold reads in one run were not pending but took 1 ms or more; counting by the pending status alone would have counted them as hits.
- **Another program using the disk.** While 512 MiB was being read into the file cache, the prewarm stops when the disk reads minus its own reads, plus the disk writes, reach 2 MiB per second over a 0.5 to 1 second window (the counters are read every 100 ms). With prewarming running alone, none of the 20 runs stopped incorrectly, and the other-disk-I/O rate computed with the same formula was at most 0.45 MiB/s. After another program started at 1.5 s, the prewarm stopped after a median 0.41 s and at most 0.93 s for 64 KiB random reads (10 runs), a median 0.09 s and at most 0.15 s for 1 MiB sequential reads (10 runs), and a median 0.59 s and at most 0.93 s for writes (10 runs).
- **Nine operations on a busy disk.** While another process read a large cold file at normal priority in 64 KiB random reads, the nine operations were done on a 32 MiB file being read (6 or 7 runs each, 56 in all, limited by the 12 GiB write limit of the test): 0 failures; the wait was 0.12 to 37.4 ms (median per operation) and at most 520 ms.
- **I/O priority.** While the 512 MiB was read into the file cache, another process read a large cold file at normal priority. Sequential reads by that process were 121.7 MiB/s alone and 44.9, 45.0, and 45.3 MiB/s with no priority set, with the file-handle hint only (the service), and with a low thread priority plus the hint; its 64 KiB random reads were 4.48 MiB/s alone and 1.90, 2.02, and 1.89 MiB/s (median of 3 runs each). On this disk the priority settings alone did not prevent interference with the other process; the service stops prewarming when the disk-use detection above finds competing I/O. Cache hits were counted correctly in all three cases.
- Reproduce the reads with the examples `guard_lab` and `oplock_gap` in `rust/resident/examples` (measurement tools, not product commands); the operations of the other process and the disk counters are driven by a separate script.

</details>

### Resident service mapping retention and staged release (2026-12)

The behavior in this section (mapping retention and staged release) was deleted from the code afterwards. What follows is the measurement record from before the deletion.

<details>
<summary>Details: tables and records</summary>

- **Estimates from replayed play records (not measured in real play).** Replaying the records of two Call of Duty plays, the first long loading would be shorter by 8.5 s and 1.1 s with the present method, and by 14.9 s and 25.3 s when mappings were released in stages at a 4,096 MiB available-memory threshold. These are estimates from the logs, not measurements of the installed build.
- **One isolated run with test files and a stand-in game process.** A 512 MiB test file (32 views) was kept mapped. When available memory fell under the lower limit, 5 batches totaling 320 MiB were released, and 192 MiB of grades 5 to 7 stayed mapped. For a sparse test file, after the service accessed it, 64 of 64 samples were still in the cache; with direct mapping as the control, 0 of 64 were.
- **Idle cost (test PC).** Over 5 minutes of idling, the average CPU was 0.62% of one core and the working set was 6.8 MiB.
- **How to read it.** These are values from one isolated run on test files, not from game plays. No loading time or stutter in a real game was measured. The sparse-file result is why sparse files are only read and never mapped. Not confirmed: the release on a Windows low-memory notification and on a commit shortage under real pressure; the effect in real play.

</details>

## Cautions when reading the results

- **Speed by drive position.** In the first curve measurement (`results/zone_curve_20261101`) there was no difference in speed by position, so the optimization of placing the relocation zone at a particular position was dropped from the design. The later E6 run found the 90% band about 1.6 times slower than the 42% zone (see E6 above).
- **No gain on the first run.** Relocation takes time to move the files. The gain appears in repeated reads after relocation.
- **Limit of prefetch before relocation.** Before relocation, the number of HDD seeks and the read throughput (about 39 MiB/s) set the lower bound. After relocation the relocation zone is read sequentially as one stretch, so this lower bound dropped substantially. Because the prewarm cost is much larger than the replay, prewarm is meaningful only when it can finish before loading.
- **Limit of the cold condition.** The non-administrator measurements replaced the cold condition with an unbuffered re-read (`FILE_FLAG_NO_BUFFERING`). The drive and controller internal caches were not cleared. The run-to-run variation of 55.7~71.3 s in the benchmark is presumed to come from concurrent disk use, but the cause was not measured.
- **Warm state.** In the warm state HDD and SSD differ by a factor of 1.28 (benchmark median). The OS file cache is already filled, so the difference is small.
- **SMR.** The WD20EZAZ has been reported as drive-managed SMR (secondary source). A measurement right after a move may be in a state before remapping. The stable sequential speed of the same drive was 90~110 MB/s (E1b). By this value the prefetch expectation is about 2.5 s.
- **Goal verdict.** The goal (p50 within 1.25 times of SSD) was not judged, because there is not yet a total game load time or the p50/p95 of repeated loads.
- **This is not game load time.** These are results reproduced with a synthetic dataset and a synthetic trace. Frostpunk was traced once with ETW and then replayed. There is not yet a Procmon trace or a measurement of the full game launch time.

## Real-world usage records

This is a tally of the log the service wrote on one PC. It is not a controlled benchmark, and it is separate from the ORBIT ABBA bench above. There is no control measurement without prewarm, and total game load time and in-game frame stutter were not measured. Every figure below was counted directly from the log and status files.

### Sources and environment

<details>
<summary>Details: tables and records</summary>

- **Sources.** `%ProgramData%\AsterCache\logs\service.log` (2026-11-02 18:27 to 2026-11-10 19:04, PC local time UTC+9, 9,625 lines when tallied), `auto_status.json`, `prewarm_status.json`, and the anti-cheat entries in the settings file. Play-time lists are not reproduced; only date ranges and counts are given.
- **Machine.** WDC WD20EZAZ 2 TB SMR HDD (D:, log line `disk D: HDD (looks like SMR)`), NVMe SSD (C:), Windows 11 Pro 10.0.26200, 31.9 GiB RAM (32 GiB). Both games are on D:.
- **Game names.** The names in the log and status files are `LeagueOfLegens` (display name League of Legends, registered manually) and `Call_of_Duty` (Steam, registered automatically).
- **Versions.** The log does not record the program version, so it is not known which line came from which version. It is confirmed that the line format changed during the period (the `hint MB/s` wording in prewarm completion lines from 2026-11-03, `gaps filled` from 2026-11-06, `partial` from 2026-11-08, and `prewarm phases` lines from 2026-11-10).
  So the data is split by date, not by version: the early period is 2026-11-02 to 2026-11-07 and the late period is 2026-11-08 to 2026-11-10. The README uses late-period figures only.

</details>

### Game start detections

<details>
<summary>Details: tables and records</summary>

| Game | Period | Detections | Days with a detection |
|---|---|---|---|
| League of Legends | 2026-11-04 to 2026-11-10 | 10 (`LeagueClient.exe` 10) | 6 |
| Call of Duty | 2026-11-02 to 2026-11-09 | 62 (`cod.exe` 31, `sp26-cod.exe` 31) | 8 |

- **Basis.** The line format is `<game>: <exe> started (pid N) via poll`, and every such line was counted (League of Legends n=10, Call of Duty n=62).
- **Caution.** This counts process starts, not matches or play sessions. Some lines are two detections in the same second. For League of Legends only client starts are counted. `plays` in `auto_status.json` keeps only the latest 30, so it could not be used for the Call of Duty total.

</details>

### Anti-cheat kind and feature outcomes

<details>
<summary>Details: tables and records</summary>

| Feature | League of Legends (Vanguard) | Call of Duty (Ricochet) |
|---|---|---|
| Detection | The Riot-game rule (`Core/Discovery/AntiCheat.cs`) decides `vanguard`. It is not an install-folder name; the condition is a Riot game on a PC that has Vanguard. | Found by a `ricochet` name in the install folder. One log line `anti-cheat detected (ricochet)` (2026-11-02) |
| Trace (ETW) | 2 collected (2026-11-04), then skipped 8 times (2026-11-04 to 2026-11-10) | 14 collections started (2026-11-04 to 2026-11-09) |
| Pin (`prewarm.pin`: the service keeps the prewarmed pages mapped read-only so the cache drops them less) | Skipped 4 times | Skipped 7 times |
| Relocation | 4 completed, 4 stopped (error lines) | 5 completed, 3 stopped (error lines) |
| Prewarm | Applied | Applied |
| SSD assist storage | Refused by policy; off in the settings of the PC in the log | Refused by policy; off in the settings of the PC in the log |

- **Basis.** The line formats are `<game>: auto trace started` (League of Legends n=2, Call of Duty n=14), `<game>: trace skipped (anti-cheat: vanguard)` (n=8), `<game>: pin skipped (anti-cheat: <kind>)` (League of Legends n=4, Call of Duty n=7), `<game>: auto relocation done` (League of Legends n=4, Call of Duty n=5), and `[ERROR] <game>: auto relocation stopped: ...`
  (League of Legends n=4, Call of Duty n=3). The policy is in `Core/Discovery/Capabilities.cs` (trace forbidden: eac, battleye, vanguard, kernel, unknown; pin forbidden: that list plus ricochet; SSD assist storage: refused when any anti-cheat is present).
- **Stop error texts.** `zone_not_free` (the zone is in use by another file), `journal belongs to a different plan`, and `zone overlaps hot data in a cycle`. None of them names anti-cheat as the reason. The cause was not analyzed further from the log alone.
- **The 2 League of Legends traces.** They were collected on 2026-11-04, and plays from that afternoon onward are skipped. The log does not say why the policy applied from that point.
- This only shows that the two games were run with these settings.

</details>

### Prewarm duration

<details>
<summary>Details: tables and records</summary>

Every prewarm completion line (`<game>: prewarm done (<reason>): ...`) was read. The line format is `N MiB requested, X MiB gaps filled in S s = R hint MB/s, Q requests, E errors`, with `partial A/B MiB, the rest does not fit in memory:` in front for a partial prewarm. `hint MB/s` is the requested amount converted to MiB and divided by the elapsed time; it is a request throughput in MiB/s that includes cache hits.
Requesting data that is already cached gives a figure faster than the disk. Across all 147 lines (League of Legends 68, Call of Duty 79) the error count is 0.

**Late period (2026-11-08 to 2026-11-10).**

| Game | Kind | n | Requested (MiB) | Time (s) min / median / max | Request throughput (MiB/s) min / median / max (log label `hint MB/s`; not the real disk transfer rate) |
|---|---|---|---|---|---|
| League of Legends | Service start (head part) | 5 | 970 to 1,023 | 11.53 / 21.38 / 22.28 | 46 / 48 / 84 |
| League of Legends | Riot client launch, partial 8,173 / 8,182 MiB | 1 | 8,173 | 48.43 | 169 |
| Call of Duty | Service start (head part) | 3 | 1,023 | 34.67 / 39.84 / 40.74 | 25 / 26 / 30 |
| Call of Duty | Whole hot set (after a new trace or relocation) | 7 | 9,081 to 10,217 | 128.12 / 249.77 / 415.54 | 22 / 41 / 80 |
| Call of Duty | Partial 8,173 / 8,948 to 10,218 MiB (after Steam launch or relocation) | 3 | 8,173 | 195.38 / 252.69 / 255.46 | 32 / 32 / 42 |
| Call of Duty | Partial 4,481 and 4,881 / 8,948 MiB (early 2026-11-08) | 2 | 4,481 to 4,881 | 50.66 / 79.02 / 107.38 | 42 / 69 / 96 |

- **Service-start prewarm.** When the service starts, it reads only the head part, up to `auto.startup_warm_max_mib` (default 1,024). The 970 to 1,023 MiB in the table is that value.
- **Spread of the 7 whole-hot-set runs.** Even the 4 runs of the same 10,217 MiB range from 128.12 to 249.77 s (request throughput 41 to 80 MiB/s, log label `hint MB/s`). The log does not show why.
- **Prewarm phase times.** There are only 2 `prewarm phases` lines. Call of Duty service start: plan 0.89, calibration 0.06, common 0.93, ORBIT 0.00, stream 44.57, other 0.47, total 46.92 s. League of Legends client launch: plan 0.53, calibration 4.82, common 0.00, ORBIT 0.00, stream 61.55, other 0.26, total 67.17 s.
  The `prewarm done` lines of the same rounds say 39.84 s and 48.43 s, so the two lines define time differently. The reason for the gap was not checked.
- **Early period (2026-11-02 to 2026-11-07).** League of Legends 62 lines, Call of Duty 64. The prewarm target kept changing during that time (requested League of Legends 0 to 8,166 MiB, Call of Duty 681 to 7,227 MiB). League of Legends has 26 lines and Call of Duty 11 lines above 1,000 hint MB/s, with a maximum of 16,482.
  These cannot come from this drive's sequential read (90 to 110 MB/s as stated in the README), so they are not treated as disk read speed and are left out of the table.

**Prewarm target size and RAM budget.** In the last `prewarm_status.json` records, the League of Legends hot set is 8,182 MiB and the Call of Duty hot set is 10,218 MiB. The `cache budget of 8173 MiB` in the log (1,973 times, a single value) is the RAM budget. It matches one quarter of the 31.9 GiB of physical RAM (about 8,173 MiB).
Note: the default prewarm cache budget has been half of physical RAM since 0.9.0-beta.32, so these records were taken under the earlier one-quarter budget; the figures are not changed. The hot set is larger than the budget, so Call of Duty repeatedly gets a partial prewarm (`partial 8173/...`).

</details>

### Prewarm hit rate and hot set ratio

<details>
<summary>Details: tables and records</summary>

- **Hit rate definition (checked in code).** `Prewarmer.HitPercent` (`csharp/src/AsterCache.Service/Prewarm.cs`) takes up to 8 places from the hot set's read-order list (the first 4 and 4 spread over the rest), reads 1 MiB from each with an ordinary read, and gives the share that finished in 0.8 ms or less (`CacheProbe.cs`).
  That is the share of places that were in the file cache (RAM). With 8 samples it moves in steps of 12.5%. `AutoMode.RecordHitAfterWarm` measures it right after a prewarm ends, when no game is running on the same physical disk, writes it to `hit_percent` in `auto_status.json`, and keeps only the latest value per game. It is not a value taken at game start or during loading.
- **Values.** League of Legends 100% (`hit_at` 2026-11-10, right after the partial prewarm of 8,173 / 8,182 MiB), Call of Duty 75% (2026-11-10, right after the service-start prewarm of 1,023 / 10,218 MiB). Each is n=1. The log has no hit-rate line, so there is no history.
- **Hot set ratio (`coverage_percent`).** This is not a hit rate. It is P in the log line `session read N MiB, plan hot set M MiB = P% of the bytes the process read (not the cache hit rate)`: the share of the bytes the game process read in that trace session that the planned hot set covers.
  Lines in this format exist from 2026-11-06 to 2026-11-10 (lines in the older `zone covers` format are left out). Call of Duty n=7: 100, 64, 6, 34, 4, 100, 8% (bytes read 127 to 123,582 MiB). League of Legends n=5: all 100% (bytes read 453 to 486 MiB). Short sessions skew to 100%. In the Call of Duty sessions with large reads, it is 4 to 8%.

</details>

### Start stream

<details>
<summary>Details: tables and records</summary>

The start stream (which reads the hot set when a game starts) did run in this log. Run records come in two formats. Lines `<game>: streamed N bytes ... s` number 8 for Call of Duty and 8 for League of Legends. Lines `start stream stopped at load boundary after N bytes, S s` (runs stopped at the load boundary, the point where the load's heavy reading dies down) number 1 for each. There are 0 lines of `start stream cancelled`.
Per game, that is 9 runs of Call of Duty and 9 of League of Legends. Bytes read range from 1,268 to 7,151 MiB for Call of Duty and from 73 to 8,168 MiB for League of Legends. Durations range from 0.3 to 363 s for Call of Duty and from 0.01 to 126 s for League of Legends. 65 `net10.0-windows: streamed` lines, which have no game name, are not counted.

| `start stream skipped (...)` reason | League of Legends | Call of Duty |
|---|---|---|
| `game already running` | 0 | 41 |
| `last stream N min ago, within restream cooldown` | 0 | 10 |
| `already warm` | 1 | 4 |
| `drive busy` | 1 | 1 |
| `disk yielded` | 0 | 1 |
| Total | 2 | 57 |

A `game already running` skip is a start that came while the game was already running; it can be a program that the game started after its first one, whose start stream could not run. The stage stream added afterwards, and since deleted, read the blocks of such a program right after it started. This log predates it, and its effect has not been measured.

</details>

### Service work records, 2026-11-11 (0.9.0-beta.34 to beta.35)

These are records of what the service did on one PC (2 TB SMR HDD, 32 GB RAM) on 2026-11-11, taken from its log. **Load time and stutter were not measured.** They show how long the service's own work took, and nothing about how fast a game loaded.

| Topic | Record |
|---|---|
| Prewarm time | Call of Duty, full re-prewarm of 10,025 MiB: 280 s (36 MiB/s) and 253 s (40 MiB/s). Supplement prewarm of 9,419 MiB: 269 s. League of Legends, 6,268 MiB: 54 s (117 MiB/s); 6,321 MiB: 38 s. |
| Keeping the prewarm | Call of Duty: at the re-prewarm check 51 minutes after a full prewarm, 2 of 8 samples were slow, so it was read again. Other programs were using memory at the same time. When available memory shrinks, Windows empties the file cache, so a prewarm may not last long. |
| After the service started | The start prewarm read 1,024 MiB. As the disk became idle the rest was read, and Call of Duty's 10,025 MiB was filled within about 10 minutes. League of Legends, held back by the start limit, was read by a waiting retry 12 minutes later. |
| Layout recovery | A disturbed layout reached reapply through the 5-minute recheck. One game moved 1 GiB and its zone hit rate rose from 35.3% to 53.1%. For a game whose reapply was rejected because another file occupied part of its zone, the service switched to automatic relocation. It moved only the remaining part to a new place, and a contiguous layout was confirmed. |
| Drive recovery wait | After relocation, the recovery check took 6 minutes after 581 MB was moved and 149 minutes after 43 MB was moved. The time to confirm recovery was not proportional to the amount moved; it ranged from 6 to 149 minutes. |
| Play record | Since 0.9.0-beta.33 the service records disk read waits during play (`play record:` log lines, `play_samples.json`). |

### Frame-interval record (1.0.5 development builds, Call of Duty, four plays)

(As of 2026-12-02: keeping the mapping and lowering background priority, which are described below, showed no gain for the game in real play and were later deleted from the code, and automatic relocation is off by default. The replay values before and after relocation in this document read the reads in the order the layout was built from, so they are not evidence of a gain in real play. The replay tests used the read order that was used to build the layout.)

From 1.0.5 the record also holds the frame interval of the game's processes per second (`play.frame_times`, `play.series`). In four plays of Call of Duty on this PC, the share of seconds in a match with a frame interval over 100 ms was 8.0% and 9.7% in the two plays before the old C# service began to keep the mapping (while a game runs, the service kept read-only mappings of the game's keep-list open as views in its own process so those pages are not pushed out of the standby list; `memory.keep_hold`), and 4.0% and 1.4% in the two plays after it. In the play with 1.4%, most of the mapping that had been kept was released right after the match began, so that play's low share cannot be credited to keeping the mapping. Several other changes went in between these plays besides keeping the mapping, the plays differed in free memory, in the programs running alongside, and in match length, and there are only four of them, so this is not a controlled comparison and does not establish the effect of keeping the mapping. No comparison of load time exists.

### Not measured, and not in the log

<details>
<summary>Details: tables and records</summary>

- Total game load time, a controlled comparison of in-game frame stutter, and a comparison with and without prewarm.
- The hit rate at the moment of game start, and any history of the hit rate (only the latest value exists).
- A split by program version (the log has no version).
- The effect of the start stream on load times.
- The effect of the deleted stage stream (the blocks of a program the game starts after its first one) on load times and on the reads in the first 2 minutes after that program starts.
- A comparison of loading or stutter using the play record (`play record:` lines, `play_samples.json`) under controlled conditions; only the four plays above exist, with different conditions.

No tally script is kept in the repository. Reading the line formats above with regular expressions gives the same values.

</details>

## Next directions

- The details of the access-order physical relocation design are in `docs/design_v1_relayout.md`. Section 1.4a has the E1 measurement results.
- The idea of block-level access-order relocation was first presented by BORG (FAST'09). The sources and the Windows API constraints are in `docs/prior_art_and_windows_api.md`.
- The SMR effect has not been isolated yet. Bulk move writes can cause write stalls, so measure with small chunks and a write cap.

## Anti-cheat policy update (2026-12-03; not a measurement)

The automatic disk-trace gate and the resident plan's access at game start and read-only mapping retention gate were opened to Easy Anti-Cheat and BattlEye (the resident service's mapping retention and access at game start were deleted afterwards, so only the permission for automatic disk trace remains). The automatic trace read cap uses the system-wide process-I/O snapshot. Manual trace, frame-time recording, pinning, `memory.keep_hold`, and SSD assist storage remain on their existing gates. Vanguard, kernel, unknown, mixed prohibited evidence, and incomplete detection remain blocked. No live Easy Anti-Cheat or BattlEye game was tested for this change, and anti-cheat vendor reactions are unknown. This section records a policy implementation, not a measured result.

## References

- Microsoft, File Caching: https://learn.microsoft.com/en-us/windows/win32/fileio/file-caching
- Microsoft, BypassIO: https://learn.microsoft.com/en-us/windows-hardware/drivers/ifs/bypassio
- Microsoft, Filter Manager concepts: https://learn.microsoft.com/en-us/windows-hardware/drivers/ifs/filter-manager-concepts
- SQLite WAL: https://sqlite.org/wal.html
- SQLite `synchronous` pragma: https://sqlite.org/pragma.html#pragma_synchronous
