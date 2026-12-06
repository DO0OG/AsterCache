**English** | [한국어](ORBIT.ko.md)

# ORBIT: prewarm order adjustment

> Details that continue from [How it works](../README.md#how-it-works) in the README.

> This page describes the ORBIT calculation and benchmarks. The earlier automatic path measured the disk before a prewarm and decided whether to apply a candidate order. That automatic path was deleted from the installed service. The command-line model and calibration features (the code used by `aster orbit`, `aster orbit-bench`, and `aster plan estimate`), the model update after a trace, and the scheduling of a compute-only (`shadow`) plan that is not applied remain. "Value-weighted ready time" is the data ready time weighted per loading scenario, and it differs from the real game loading time.

ORBIT is a calculation that decides in which order a game's prewarm reads its data. It changes only the order. The data read and the amount read stay the same.

## Why it exists

Prewarm reads the data a game reads during loading into RAM in a fixed order. If a game starts while its prewarm is still running, the prewarm is interrupted, and only what was read by then helps. The data every load needs (the common blocks and the blocks read early in loading, `tier0`) is already read first.

What is left is the later part, such as the map chunks of games that are often interrupted. ORBIT asks whether a different order of those 64 MiB chunks would make the data that plays actually need ready sooner.

## How it decides

1. **Learn what is read together.** From the play records it groups the data that is read together (in this page a loading scenario is one read scenario, such as one map's loading; the set of blocks read together in each loading scenario is computed) and counts how often each loading scenario occurs.
2. **Count interruptions.** It counts how often a game starts during a prewarm and interrupts it.
3. **Measure the disk.** The earlier automatic path read a little from the disk right before the prewarm to learn the range of seek latency and transfer rate (it is now measured with the `aster orbit calibrate` command).
4. **Try other orders.** It calculates candidate orders in chunks of about 64 MiB and compares each with the current order. The chunks of the blocks read early in loading (`tier0`) stay fixed.
5. **Change only when it is safe.** It uses a candidate only if the calculation shows a gain even in the worst case of the measured range, and every loading scenario stays within `max(5% of its baseline ready time, 200 ms)`. Otherwise it prewarms exactly as before and records the reason (`episode_regression`) in the plan file. Calculating the candidate orders and deciding whether to adopt one is allowed 500 ms.

<details>
<summary>Details: disk measurement, method, where a gain can come from</summary>

- **Disk measurement.** About 12 MiB per stream, uncached reads (12 small reads for seek latency and 3 reads of 4 MiB for transfer rate).
- **Method.** Standard techniques (beam search, lower confidence bounds, split conformal intervals, exact binomial intervals) combined for this problem.
- **Where a gain can come from.** The common blocks and the blocks read early in loading (`tier0`) are already read first, so any gain may be limited to the map chunks of games that are often interrupted during prewarm. For a game where no interruption has been observed, the current order is always used (by design).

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
| `<plans>\<game>.orbit.json` | Loading scenarios, interruption risk, and recent decisions. |

Deleting these files makes the service prewarm in the current order until the calibration and the loading scenario model have been collected again (the mode returns to its default, `active`). The previous version ignores them and the new keys in `auto_status.json`.

<details>
<summary>Details: orbit.json version 2</summary>

- From version 2, `<game>.orbit.json` stores a dictionary of file paths and block ranges per loading scenario (start block, count). On the same input the file dropped from 39 MB to 2.7 MB, and reading takes tens of milliseconds.
- Version 1 files are converted automatically when read. The time allowed for calculating the candidate orders and deciding whether to adopt one (500 ms) is unchanged.

</details>

## Limits and cautions

- The measured gain is based on one game, one drive, and one session (see below). Generalizing to other games or drives is premature.
- It is a reordering only. It does not read less data.

## Measurement record

The benchmark compares how soon each loading scenario's data is ready under the baseline order (A) and the ORBIT order (B), applied crosswise in the order A-B-B-A (ABBA) (service stopped, games closed, standby list cleared before each round). Criteria 2 to 4 in the table below are the numbered pass conditions of this benchmark.

On 2026-11-09, on a test PC with Call of Duty (ABBA, 10 pairs, 20 runs):

| Check | Criterion | Result |
|---|---|---|
| Faster ready times (criterion 2) | Value-weighted prep time down by 10% or more, p<0.05 | Median down 18.8%; 10/10 pairs improved by at least 10%; sign-test p=0.001. Passed |
| Total read time (criterion 3) | Not worse by 5% or more | Down 0.1%. Passed |
| p95 delay of each loading scenario within the allowed limit (criterion 4) | No loading scenario later than max(5% of baseline, 200 ms) at p95 | Worst loading scenario p95 up by 13,096 ms. Failed |

The prep time fell, but some loading scenarios got later.

The values of an earlier run on the same day (21.3% reduction, maximum delay 18.2 s) and the full table are in the [results summary](RESULTS_SUMMARY.md#orbit-prewarm-order-bench-2026-11-09).

Rescoring with the new rule rejected the B candidate as `episode_regression`. The modeled worst loading scenario delay was 55.5 s against the measured p95 of 13.1 s, about 4.2 times larger. The model overstated the delay, so it erred toward rejecting the candidate.

<details>
<summary>For developers: how to measure again</summary>

`aster orbit-bench run|summarize` and `csharp\scripts\cs_orbit_bench.ps1` (administrator rights) run the benchmark.

**Steps**

1. Build the inputs first. On a fresh install, stop the service and close all registered games, run `aster orbit model --game <name>` to build `<plans>\<game>.orbit.json` from existing play records, and then run `aster orbit calibrate --disk <letter>`.
2. If no prewarm-interruption record exists yet, use `--lambda-per-min` (default 1.0, assuming one interruption per minute) only for the B-order candidates. It is never used for real service decisions. The result file records `lambda_source` (`model` or `bench_override`).
3. Rescore existing runs against the updated loading scenario model without overwriting them, then summarize the rescored files to report criteria 2 to 4:

   ```powershell
   aster orbit-bench rescore --orbit <orbit.json> --in <run.json>... --out-dir <rescored>
   aster orbit-bench summarize --in <rescored\run.json>...
   ```

**Notes on rescoring**

- It recalculates loading scenario timings from each recorded read completion time; it does not repeat disk reads.
- It also reevaluates the candidate with the current `Decide` rule and reports whether B would be adopted, the reason, and the modeled worst loading scenario delay.
- When the inputs contain complete ABBA groups, the output also shows the measured criterion 4 p95 delay and its result beside the modeled delay.
- It reads the loading scenario model from the file passed with `--orbit`, and reads only the device calibration (`disk_model.json`) and the game settings from the data folder. Run files outside the data folder end with `game_settings_unavailable`; `--data-dir <folder>` points the rescore at a copy of the data folder.
- `--budget-ms <ms>` sets the time allowed for calculating the candidate orders and deciding whether to adopt one, used only by rescore (default 500; the service always uses 500 ms).

</details>
