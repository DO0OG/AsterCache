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

    /// 읽기 목록에 쓸 행: 집합 파일을 지금 파일 상태 (크기·수정 시각) 로 걸러 구간 순서대로 이은 것. 호출마다 지금 상태로 새로 걸러 업데이트가 바로 반영되고, 집합이 없거나 행이 모두 빠졌으면 null (그러면 기존 목록이 그대로).
    public static List<TraceEvent>? Rows(GameSettings g, Func<bool>? abort = null)
    {
        if (Load(g) is not { Keys.Count: > 0 } file)
        {
            return null;
        }

        Func<string, LoadRefillFileStat?> current = LoadRefillPlans.StatOf(g);
        List<TraceEvent> rows = file.Rows(path =>
        {
            if (abort?.Invoke() == true)
            {
                throw new PlanAbortedException();
            }

            return current(path);
        });
        return rows.Count == 0 ? null : rows;
    }

    /// 켜짐 설정과 추적 게이트를 통과한 게임의 집합 파일 (꺼져 있거나 추적이 금지된 게임은 파일을 조회하지 않고 null: 예전에 만든 집합이 남아 있어도 쓰지 않음).
    public static LoadPhaseSetFile? SetsOf(GameSettings g, Func<bool> enabled, Func<GameSettings, bool> traceBlocked) =>
        enabled() && !traceBlocked(g) ? Load(g) : null;

    /// 예열 목록과 그 예산 기준·서명이 같은 게이트를 지나 구간별 집합을 보게 연결합니다 (서비스가 시작할 때 한 번).
    public static void Connect(Func<bool> enabled, Func<GameSettings, bool> traceBlocked)
    {
        PrefetchStreamer.PhaseMark = g => enabled() && !traceBlocked(g) ? ActiveMark(g) : null;
        PrefetchStreamer.PhaseRows = g => enabled() && !traceBlocked(g) ? Rows(g) : null;
    }

    /// 읽는 목록의 캐시 서명: 집합 파일의 표시와 실제로 고른 목록 (행 수와 바이트 합). 집합이 목록이 되지 않으면 null.
    public static string? ActiveMark(GameSettings g) =>
        Rows(g) is { } rows ? $"{Mark(g)}|{rows.Count}:{rows.Sum(r => r.Length)}" : null;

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

    /// 집합 파일의 입력 서명: 파일이 없으면 "-".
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

    public static void Forget(GameSettings g) => Loaded.TryRemove(g.Name, out _);

    /// 플레이 기록으로 집합 파일을 다시 만들어 저장하고 (구간을 가진 열쇠가 없으면 낡은 파일을 지움) 로그 줄들을 돌려줍니다.
    /// sessionId 가 있으면 그 세션 (방금 끝난 플레이) 의 구간마다 처음 읽을 때 메모리에 있던 비율 (prewarm-eval 과 같은 계산, 같은 입력 필터) 한 줄도 냅니다.
    /// cancelled 가 참이 되면 (다른 등록 게임이 시작됨) 읽기를 멈추고 OperationCanceledException 으로 물러납니다: 아무것도 쓰지 않음.
    public static List<string> Rebuild(GameSettings g, string seriesDirectory, DateTimeOffset now, string? sessionId = null, Func<bool>? cancelled = null)
    {
        string raw = AutoTracer.RawTracePath(g);
        var table = new LoadPhasePaths();
        var skipped = new List<(string Id, string Reason)>();
        List<LoadPhasePlayRecord> plays = LoadPhaseReader.Read(Path.GetDirectoryName(raw) ?? string.Empty, seriesDirectory, g.Name, LoadPhaseRules.ReadPlays, table, skipped, cancelled);
        HashSet<string> unbuffered = UnbufferedFiles.Excluded(g);
        var sparse = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool IsSparse(string path)
        {
            if (!sparse.TryGetValue(path, out bool isSparse))
            {
                sparse[path] = isSparse = FileGuards.IsSparse(path);
            }

            return isSparse;
        }

        Func<string, LoadRefillFileStat?> stat = LoadRefillPlans.StatOf(g);
        LoadPhaseSetFile file = LoadPhaseSetBuilder.Build(plays, table, stat, p => unbuffered.Contains(p) || IsSparse(p), LoadPhaseRules.CapBlocks(SystemMemory.TotalBytes() / 1048576d), LoadPhaseSetRule.Default, now);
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

        if (sessionId is null)
        {
            return lines;
        }

        var verdict = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase);
        bool Unusable(long key)
        {
            string name = table.Paths[(int)(key >> 32)];
            if (!verdict.TryGetValue(name, out LoadRefillFileStat? v))
            {
                verdict[name] = v = IsSparse(name) ? null : stat(name);
            }

            return v is not { } s || (key & 0xFFFFFFFFL) * LoadBoundaries.Block >= s.Size;
        }

        foreach (LoadPhaseRecord phase in plays.Where(p => p.SessionId == sessionId).SelectMany(p => p.Phases))
        {
            _ = phase.Without(Unusable);
            double? timely = LoadPhaseEval.TimelyShare(phase.Need, phase.DiskWaited);
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"load phase result {phase.Id}: need {phase.Need.Count * 64 / 1024} MiB, first reads in memory {(timely is { } t ? (t * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%" : "n/a (" + (phase.DiskNote ?? "no disk summary") + ")")}, window {phase.WindowS:0} s, gap {(phase.GapS is { } gap ? gap.ToString("0.0", CultureInfo.InvariantCulture) + " s" : "n/a")}"));
        }

        return lines;
    }
}
