**English** | [한국어](ORBIT.ko.md)

# ORBIT: prewarm order adjustment

> Details that continue from [How it works](../README.md#how-it-works) in the README.

> This page describes the ORBIT calculation and benchmarks. The automatic path in which the service calibrated the disk right before a prewarm and changed the read order (the wiring of automatic calibration, reordering, and the result gate) was deleted. The code used by `aster orbit`, `aster orbit-bench`, and `aster plan estimate`, and the scheduling of the model and shadow plan after a trace, remain. "Value-weighted ready time" is the data ready time weighted per loading scenario, and it differs from the real game loading time.

ORBIT is a calculation that decides in which order a game's prewarm reads its data. It changes only the order. The data read and the amount read stay the same.

## Why it exists

Prewarm reads a game's hot data into RAM in a fixed order. If a game starts while its prewarm is still running, the prewarm is interrupted, and only what was read by then helps. The data every load needs (the common blocks and the loading head: tier0, the blocks read first in a load) is already read first.

What is left is the later part, such as the map chunks of games that are often interrupted. ORBIT asks whether a different order of those 64 MiB chunks would make the data that plays actually need ready sooner.

## How it decides

1. **Learn what is read together.** From the play records it groups the data that is read together (in this page an episode is one read scenario, such as one map's loading; the set of blocks read together in each episode is computed) and counts how often each episode occurs.
2. **Count interruptions.** It counts how often a game starts during a prewarm and interrupts it.
3. **Measure the disk.** Right before the prewarm, the service reads a little from the disk to learn the range of seek latency and transfer rate.
4. **Try other orders.** It calculates candidate orders in chunks of about 64 MiB and compares each with the current order. The first tier0 chunks stay fixed.
5. **Change only when it is safe.** It uses a candidate only if the calculation shows a gain even in the worst case of the measured range, and every episode stays within `max(5% of its baseline ready time, 200 ms)`. Otherwise it prewarms exactly as before and records the reason (`episode_regression`) in the plan file. The whole decision has a 500 ms budget.

<details>
<summary>Details: disk measurement, method, where a gain can come from</summary>

- **Disk measurement.** About 12 MiB per stream, uncached reads (12 small reads for seek latency and 3 reads of 4 MiB for transfer rate).
- **Method.** Standard techniques (beam search, lower confidence bounds, split conformal intervals, exact binomial intervals) combined for this problem.
- **Where a gain can come from.** The common blocks and tier0 are already read first, so any gain may be limited to the map chunks of games that are often interrupted during prewarm. For a game where no interruption has been observed, the current order is always used (by design).

</details>

## Modes and safety

Change the mode with `aster orbit mode off|shadow|active`.

| Mode | Behavior |
|---|---|
| `off` | No calculation at all. |
| `shadow` | Calculates and records, but keeps the current order. |
| `active` | The default value. The installed service does not change the read order, so nothing actually changes. |

## Files

| File | Contents |
|---|---|
| `<data folder>\orbit_mode.json` | The mode. |
| `<data folder>\disk_model.json` | Per-disk calibration samples. |
| `<plans>\<game>.orbit.json` | Episodes, interruption risk, and recent decisions. |

Deleting these files makes the service prewarm in the current order until the calibration and the episode model have been collected again (the mode returns to its default, `active`). The previous build ignores them and the new keys in `auto_status.json`.

<details>
<summary>Details: orbit.json version 2</summary>

- From version 2, `<game>.orbit.json` stores a dictionary of file paths and block ranges per episode (start block, count). On the same input the file dropped from 39 MB to 2.7 MB, and reading takes tens of milliseconds.
- Version 1 files are converted automatically when read. The decision budget (500 ms) is unchanged.

</details>

## Limits and cautions

- The measured gain is based on one game, one drive, and one session (see below). Generalizing to other games or drives is premature.
- It is a reordering only. It does not read less data.

## Measurement record

The benchmark compares how soon each episode's data is ready under the baseline order (A) and the ORBIT order (B) (service stopped, games closed, standby list cleared before each round, ABBA crossover). Flags 2 to 4 in the table below are the numbered pass conditions of this benchmark.

On 2026-11-09, on a test PC with Call of Duty (ABBA, 10 pairs, 20 runs):

| Check | Criterion | Result |
|---|---|---|
| Faster ready times (flag 2) | Value-weighted prep time down by 10% or more, p<0.05 | Median down 18.8%; 10/10 pairs improved by at least 10%; sign-test p=0.001. Passed |
| Total read time (flag 3) | Not worse by 5% or more | Down 0.1%. Passed |
| No late episode (flag 4) | No episode later than max(5% of baseline, 200 ms) at p95 | Worst episode p95 up by 13,096 ms. Failed |

The prep time fell, but some episodes got later.

The values of an earlier run on the same day (21.3% reduction, maximum delay 18.2 s) and the full table are in the [results summary](RESULTS_SUMMARY.md#orbit-prewarm-order-bench-2026-11-09).

Rescoring with the new rule rejected the B candidate as `episode_regression`. The modeled worst episode delay was 55.5 s against the measured p95 of 13.1 s, about 4.2 times larger. The model overstated the delay, so it erred toward rejecting the candidate.

<details>
<summary>For developers: how to measure again</summary>

`aster orbit-bench run|summarize` and `csharp\scripts\cs_orbit_bench.ps1` (administrator rights) run the benchmark.

**Steps**

1. Build the inputs first. On a fresh install, stop the service and close all registered games, run `aster orbit model --game <name>` to build `<plans>\<game>.orbit.json` from existing play records, and then run `aster orbit calibrate --disk <letter>`.
2. If no prewarm-interruption record exists yet, use `--lambda-per-min` (default 1.0, assuming one interruption per minute) only for the B-arm candidates. It is never used for real service decisions. The result file records `lambda_source` (`model` or `bench_override`).
3. Rescore existing runs against the updated episode model without overwriting them, then summarize the rescored files to report flags 2 to 4:

   ```powershell
   aster orbit-bench rescore --orbit <orbit.json> --in <run.json>... --out-dir <rescored>
   aster orbit-bench summarize --in <rescored\run.json>...
   ```

**Notes on rescoring**

- It recalculates episode timings from each recorded read completion time; it does not repeat disk reads.
- It also reevaluates the candidate with the current `Decide` rule and reports whether B would be adopted, the reason, and the modeled worst episode delay.
- When the inputs contain complete ABBA groups, the output also shows the measured flag 4 p95 delay and its result beside the modeled delay.
- It reads the episode model from the file passed with `--orbit`, and reads only the device calibration (`disk_model.json`) and the game settings from the data folder. Run files outside the data folder end with `game_settings_unavailable`; `--data-dir <folder>` points the rescore at a copy of the data folder.
- `--budget-ms <ms>` sets the decision budget used only by rescore (default 500; the service always uses 500 ms).

</details>
