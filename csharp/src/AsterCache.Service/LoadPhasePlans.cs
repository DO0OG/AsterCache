using System.Collections.Concurrent;
using System.Globalization;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Windows;

namespace AsterCache.Service;

/// 구간별 집합 파일 (원시 트레이스 옆) 을 게임이 끝난 뒤의 기록 처리 때 다시 만들고, 예열이 읽을 때 목록으로 바꿉니다 (순수 계산은 Core 의 LoadPhaseReader·LoadPhaseSetBuilder).
internal static class LoadPhasePlans
{
    /// 집합을 배우는 최근 회차 수의 상한 (읽는 회차 파일 수).
    private const int MaxPlays = 8;

    private sealed record Cached(string Mark, LoadPhaseSetFile? File);

    private static readonly ConcurrentDictionary<string, Cached> Loaded = new(StringComparer.OrdinalIgnoreCase);

    public static string PathOf(GameSettings g) => LoadPhaseSetStore.PathFor(AutoTracer.RawTracePath(g));

    /// 파일의 (길이, 수정 시각) 이 같으면 읽은 내용을 다시 쓰고, 없거나 읽을 수 없으면 null.
    public static LoadPhaseSetFile? Load(GameSettings g)
    {
        string path = PathOf(g);
        string mark;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                _ = Loaded.TryRemove(g.Name, out _);
                return null;
            }

            mark = $"{path}|{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (Loaded.TryGetValue(g.Name, out Cached? hit) && hit.Mark == mark)
        {
            return hit.File;
        }

        LoadPhaseSetFile? file = LoadPhaseSetStore.Read(path);
        Loaded[g.Name] = new Cached(mark, file);
        return file;
    }

    /// 읽기 목록에 쓸 행: 집합 파일을 지금 파일 상태로 걸러 구간 순서대로 이은 것. 집합이 없으면 (또는 비었으면) null.
    public static List<TraceEvent>? Rows(GameSettings g)
    {
        if (Load(g) is not { Keys.Count: > 0 } file)
        {
            return null;
        }

        // 파일 상태 확인 (파일마다 조회) 이 예산 추정마다 되풀이되지 않게 같은 집합 파일은 RowsTtl 동안 결과를 씀 (업데이트로 파일이 바뀌어도 그 시간 안에 읽는 목록만 낡고, 읽기 직전의 대여 확인은 그대로)
        long now = Environment.TickCount64;
        string mark = Mark(g);
        if (RowCache.TryGetValue(g.Name, out RowsEntry? hit) && hit.Mark == mark && now - hit.At < RowsTtlMs)
        {
            return hit.Rows is null ? null : [.. hit.Rows];
        }

        List<TraceEvent> rows = file.Rows(LoadRefillPlans.StatOf(g));
        List<TraceEvent>? result = rows.Count == 0 ? null : rows;
        RowCache[g.Name] = new RowsEntry(mark, now, result is null ? null : [.. result]);
        return result;
    }

    private sealed record RowsEntry(string Mark, long At, List<TraceEvent>? Rows);

    private const long RowsTtlMs = 60_000;

    private static readonly ConcurrentDictionary<string, RowsEntry> RowCache = new(StringComparer.OrdinalIgnoreCase);

    /// 한 열쇠 (구간) 가 읽을 목록: 지금 파일 상태로 거른 행을 디스크 위치 순으로 (캐시 없이만 읽히는 파일과 스파스 파일은 지금 예열 목록처럼 뜸). 쓸 블록이 없으면 null.
    public static List<ReadOp>? Ops(GameSettings g, LoadPhaseSetFile file, LoadPhaseKeySet key, Func<string, FileLayoutInfo?>? layout, CancellationToken stop)
    {
        List<TraceEvent> rows = file.Rows(LoadRefillPlans.StatOf(g), key);
        if (rows.Count == 0)
        {
            return null;
        }

        List<ReadOp> ops = Scheduler.Schedule(rows.Select(r => new ReadRange(r.Path, r.Offset, r.Length)), "physical", null, 0, layout, null, fullFileRatio: 2, cancellationToken: stop).Ops;
        ops = [.. SparseWarmExclusion.Without(g, UnbufferedFiles.Without(g, ops))];
        return ops.Count == 0 ? null : ops;
    }

    /// 집합 파일의 입력 서명 (읽는 목록의 캐시 열쇠에 더함): 파일이 없으면 "-".
    public static string Mark(GameSettings g)
    {
        try
        {
            var info = new FileInfo(PathOf(g));
            return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "-";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "?";
        }
    }

    public static void Forget(GameSettings g)
    {
        _ = Loaded.TryRemove(g.Name, out _);
        _ = RowCache.TryRemove(g.Name, out _);
    }

    /// 플레이 기록으로 집합 파일을 다시 만들어 저장하고 (구간을 가진 열쇠가 없으면 낡은 파일을 지움) 로그 줄들을 돌려줍니다. 마지막 구간마다 지금 방식의 제때 비율 (prewarm-eval 과 같은 계산) 도 한 줄씩 냅니다.
    public static List<string> Rebuild(GameSettings g, string seriesDirectory, DateTimeOffset now)
    {
        string raw = AutoTracer.RawTracePath(g);
        var table = new LoadPhasePaths();
        var skipped = new List<(string Id, string Reason)>();
        List<LoadPhasePlayRecord> plays = LoadPhaseReader.Read(Path.GetDirectoryName(raw) ?? string.Empty, seriesDirectory, g.Name, MaxPlays, table, skipped);
        HashSet<string> unbuffered = UnbufferedFiles.Excluded(g);
        var sparse = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Excluded(string path)
        {
            if (unbuffered.Contains(path))
            {
                return true;
            }

            if (!sparse.TryGetValue(path, out bool isSparse))
            {
                sparse[path] = isSparse = FileGuards.IsSparse(path);
            }

            return isSparse;
        }

        LoadPhaseSetFile file = LoadPhaseSetBuilder.Build(plays, table, LoadRefillPlans.StatOf(g), Excluded, LoadPhaseRules.CapBlocks(SystemMemory.TotalBytes() / 1048576d), LoadPhaseSetRule.Default, now);
        var lines = new List<string>();
        string path = PathOf(g);
        if (file.Keys.Count == 0)
        {
            File.Delete(path);
            Forget(g);
            lines.Add($"load phase sets: none built from {plays.Count} plays ({skipped.Count} left out; a key needs {LoadPhaseSetBuilder.MinPhases} phases covered by the logical trace)");
        }
        else
        {
            LoadPhaseSetStore.Write(path, file);
            Forget(g);
            lines.Add($"load phase sets built from {plays.Count} plays ({skipped.Count} left out): " + string.Join(", ", file.Keys.Select(k =>
                string.Create(CultureInfo.InvariantCulture, $"{k.Key} {k.Blocks.Count} blocks/{k.Blocks.Count * 64 / 1024} MiB from {k.Phases} phases, {k.Gaps.Count} gap observations"))));
        }

        foreach (IGrouping<string, LoadPhaseRecord> key in plays.SelectMany(p => p.Phases).GroupBy(p => p.Key))
        {
            LoadPhaseRecord last = key.Last();
            double? timely = LoadPhaseEval.TimelyShare(last.Need, last.DiskWaited);
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"load phase result {last.Id}: need {last.Need.Count * 64 / 1024} MiB, first reads in memory {(timely is { } t ? (t * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%" : "n/a (" + (last.DiskNote ?? "no disk summary") + ")")}, window {last.WindowS:0} s, gap {(last.GapS is { } gap ? gap.ToString("0.0", CultureInfo.InvariantCulture) + " s" : "n/a")}"));
        }

        return lines;
    }
}
