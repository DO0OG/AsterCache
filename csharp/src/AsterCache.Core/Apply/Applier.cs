using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using AsterCache.Core.Json;
using AsterCache.Core.Model;
using AsterCache.Core.Plan;

namespace AsterCache.Core.Apply;

/// relayout/apply.py 의 apply_plan, _execute, _run_tasks, _finish, _move_chunk, moved_ranges.
/// 취소 토큰은 조각 사이에서만 봅니다 (한 조각의 MOVE_FILE 은 끝까지 감). 취소되면 Stopped = "cancelled" 이고 다음 실행이 이어받습니다.
/// 저널은 이어하기 힌트일 뿐이고 진실은 매번 다시 조회한 extent 입니다. Execute 가 아니면 아무것도 옮기지 않고 저널도 쓰지 않습니다.
public static class Applier
{
    public const int MoveRetries = 3;

    /// 대상 클러스터가 이미 쓰이는 중이라 이동이 거부된 작업의 이유 (작업별 실패로 기록하고 다음 작업을 계속).
    public const string TargetBusy = "target busy";

    /// 이 횟수를 넘겨 연속으로 TargetBusy 면 존이 점유됐다고 보고 멈춥니다 (남은 작업을 하나씩 실패시키지 않음).
    public const int MaxBusyInARow = 20;

    /// 위 경우 report.Stopped 에 넣는 이유. 서비스는 이 문자열을 보면 계획을 다시 세웁니다.
    public const string ZoneOccupied = "zone region appears occupied, stopping";

    /// 이동 전후 비교 표본 규칙의 이름. 저널 header 의 digest_rule 이 없으면 옛 규칙 (파일 단위: 처음·가운데·끝 1 MiB + 옮긴 범위) 입니다.
    /// edge64k-v3 (새 저널): v2 와 같은 작업 단위 표본인데 verify=sample 이면 각 파일의 첫 작업과 인덱스가 4 의 배수인 작업만 읽음.
    /// edge64k-v2: 작업 단위 표본 (그 작업 범위의 앞뒤 64 KiB, 파일당 합계 1 MiB 상한) 을 모든 작업의 이동 직전과 직후에 읽음 (이어하기만 지원, verify=sample 이어도 전부).
    /// edge64k-v1: 파일 단위 같은 표본 (이어하기만 지원).
    public const string EdgeRule = "edge64k-v3";
    public const string EdgeTaskRule = "edge64k-v2";
    public const string EdgeFileRule = "edge64k-v1";

    /// verify=sample 에서 표본을 읽는 작업: 각 파일의 첫 작업과 작업 인덱스가 이 수의 배수인 작업.
    public const int SampleEvery = 4;

    /// planned 행을 미리 기록하는 작업 수: 이만큼의 from 을 한 번에 쓰고 fsync 한 뒤 이동합니다.
    public const int PlanAhead = 32;

    /// 동시에 옮기는 파일 수의 상한 (ApplyOptions.Parallel 은 이 범위로 맞춤).
    public const int MaxParallel = 8;

    /// 새 규칙: 파일당 표본 합계 상한.
    public const long DigestCapBytes = 1 << 20;

    private const int ErrorAccessDenied = 5;
    private const int StatusAlreadyCommitted = unchecked((int)0xC0000021); // 때로 Win32 오류 5 로 보이지만 NTSTATUS 그대로 오기도 함

    /// 옮긴 범위마다 앞뒤 이만큼의 바이트를 SHA 표본에 넣습니다.
    public const long TaskSpan = 64 << 10;

    public static ApplyReport Apply(PlanFile plan, IVolume vol, IReadOnlyList<string> roots, string journalPath, ApplyHooks hooks,
        ApplyOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new ApplyOptions();
        Func<string, long, IReadOnlyList<(long Offset, long Length)>, string> digest = hooks.Digest ?? throw new ArgumentException("hooks.Digest is required");
        Func<string, string?> skipReason = hooks.SkipReason ?? throw new ArgumentException("hooks.SkipReason is required");
        plan = PlanFile.FromJson(JsonRead.Parse(plan.Dumps())); // 계획 파일은 믿을 수 없는 입력: 형식 검증을 다시 통과해야 함
        PlanGuards.CheckPlan(plan, roots, vol.Letter, hooks);
        long cb = vol.ClusterBytes;
        if (cb != plan.ClusterBytes)
        {
            throw new PlanRejectedException($"cluster size {cb} != plan {plan.ClusterBytes}");
        }

        var skippedByPath = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string path in plan.Tasks.Select(t => t.Path).Distinct(StringComparer.Ordinal))
        {
            if (skipReason(path) is { } why)
            {
                skippedByPath[path] = why;
            }
            else if (!plan.SparseAllocations.ContainsKey(path) && hooks.IsSparse?.Invoke(path) == true)
            {
                skippedByPath[path] = "sparse"; // 계획이 할당 기준값을 모르는 스파스 파일 (이전 형식 계획, 계획 뒤 스파스가 된 파일): 예전처럼 건너뜀
            }
        }

        IReadOnlySet<string> changedSparse = PlanGuards.ChangedSparseFiles(plan, hooks.Extents, hooks.Stat);
        foreach (string path in changedSparse.Where(p => !skippedByPath.ContainsKey(p)))
        {
            skippedByPath[path] = "sparse allocation changed";
        }

        bool autoZone = plan.Zone.StartLcn is null;
        plan = PlanGuards.ResolveZone(plan, vol, hooks.Extents, journalPath, out bool rezoned, options.Reserved, changedSparse.Count > 0 ? changedSparse : null); // 구역 확인에서는 할당이 바뀐 스파스 파일만 뺌
        long chunk = Math.Max(1, options.ChunkBytes / cb);
        var rep = new ApplyReport();
        rep.SparseAllocationChangedFiles = changedSparse.Count;
        foreach ((string p, string reason) in skippedByPath.OrderBy(kv => kv.Key, CodePointComparer.Instance))
        {
            rep.SkippedFiles.Add(new(p, reason));
        }

        var skipped = rep.SkippedFiles.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        var todo = new List<(int Idx, PlanTask Task, long Done)>();
        var sourceLcn = new Dictionary<int, long>();
        var sources = new List<(long A, long B, int Owner)>();
        bool bySource = options.Order == RelocateOrder.Source;
        for (int i = 0; i < plan.Tasks.Count; i++)
        {
            PlanTask t = plan.Tasks[i];
            IReadOnlyList<Extent>? ext = ApplyTimings.Time(ref rep.Timings.OpenTicks, () => hooks.Extents(t.Path));
            long d = PlanGuards.DonePrefix(ext, t.Vcn, t.Clusters, t.TargetLcn);
            if (!skipped.Contains(t.Path) && d < t.Clusters)
            {
                todo.Add((i, t, d));
                if (bySource)
                {
                    // 실행 순서만 바꿈: 대상 LCN 은 계획에 고정이고 저널·되돌리기는 작업 인덱스로 찾음. 원본을 모르면 맨 뒤.
                    var pieces = ZoneAllocator.Pieces(ext ?? [], t.Vcn + d, t.Vcn + t.Clusters);
                    sourceLcn[i] = pieces.Select(x => x.Lcn).DefaultIfEmpty(long.MaxValue).First();
                    sources.AddRange(pieces.Select(x => (x.Lcn, x.Lcn + x.N, i)));
                }
            }
        }

        if (bySource)
        {
            if (TargetsOverlapSources(todo, sources))
            {
                rep.OrderUsed = RelocateOrder.Target; // 어떤 작업의 대상이 다른 작업의 현재 원본이면 원본 순서가 이동을 막을 수 있음: 계획 순서 그대로
                rep.OrderFallbackReason = OverlapReason;
            }
            else
            {
                rep.OrderUsed = RelocateOrder.Source;
                todo = todo.OrderBy(x => sourceLcn[x.Idx]).ThenBy(x => x.Idx).ToList();
            }
        }

        rep.ZoneStartLcn = plan.Zone.StartLcn;
        rep.TasksTotal = plan.Tasks.Count;
        rep.TasksTodo = todo.Count;
        rep.BytesTodo = todo.Sum(x => (x.Task.Clusters - x.Done) * cb);
        rep.Executed = options.Execute;
        bool persist = options.SaveTo is not null && (autoZone || rezoned) && (options.Execute || options.DryRun); // 정한 존은 이어하기를 위해 남아야 함
        rep.ZoneRetargeted = rezoned;
        if ((autoZone || rezoned) && plan.Stats.TryGetValue(PlanGuards.ZoneMarginKey, out object? margin) && margin is long marginClusters && plan.Stats.TryGetValue(PlanGuards.ZoneRunStartKey, out object? runStart) && runStart is long runStartLcn)
        {
            rep.ZoneMarginClusters = marginClusters;
            rep.ZoneRunStartLcn = runStartLcn;
        }
        if (rezoned && (persist || options.Execute))
        {
            rep.JournalArchivedTo = ArchiveJournal(journalPath, hooks); // 새 계획은 다른 저널 header 를 쓰므로, 끝난 저널은 되돌리기 기록으로 옆에 보관
        }

        if (persist)
        {
            CheckJournalBelongs(plan, journalPath); // 계획 파일을 바꾸기 전에: 다른 계획의 저널이 남았는데 저장하면 이후 실행이 모두 거절됨 (dry-run 포함)
            plan.Save(options.SaveTo!);
        }

        rep.DryRun = options.DryRun;
        rep.PlanSaved = persist;
        return options.Execute ? Execute(plan, vol, todo, rep, journalPath, chunk, options.WriteCap, options.RaiseLimit, hooks, digest, Math.Max(1, options.PlanAhead),
            VerifyMode.IsValid(options.Verify) ? options.Verify : VerifyMode.Sample, Math.Clamp(options.Parallel, 1, MaxParallel), cancellationToken, options.CanIssue) : rep;
    }

    /// order=source 를 요청했는데 target 순서로 실행한 이유 (보고서의 order_fallback_reason).
    public const string OverlapReason = "zone overlaps current extents";

    /// 어떤 작업의 남은 대상 범위가 다른 작업의 현재 원본 조각과 겹치는가. 원본 조각을 시작순으로 정렬해 접두 최대 끝 (서로 다른 소유자 둘까지) 로 훑음: O(n log n).
    internal static bool TargetsOverlapSources(List<(int Idx, PlanTask Task, long Done)> todo, List<(long A, long B, int Owner)> sources)
    {
        sources.Sort((x, y) => x.A.CompareTo(y.A));
        long[] starts = sources.Select(s => s.A).ToArray();
        var best1 = new (long End, int Owner)[sources.Count + 1]; // [k]: 앞 k 개 중 가장 먼 끝과 그 소유자
        var best2 = new long[sources.Count + 1]; // [k]: best1 과 소유자가 다른 조각 중 가장 먼 끝
        best1[0] = (long.MinValue, -1);
        best2[0] = long.MinValue;
        for (int k = 0; k < sources.Count; k++)
        {
            (long end, int owner) = (sources[k].B, sources[k].Owner);
            (long End, int Owner) b1 = best1[k];
            long b2 = best2[k];
            if (owner == b1.Owner)
            {
                b1 = (Math.Max(b1.End, end), owner);
            }
            else if (end > b1.End)
            {
                b2 = b1.End;
                b1 = (end, owner);
            }
            else
            {
                b2 = Math.Max(b2, end);
            }

            best1[k + 1] = b1;
            best2[k + 1] = b2;
        }

        foreach ((int idx, PlanTask t, long done) in todo)
        {
            long lo = t.TargetLcn + done;
            long hi = t.TargetLcn + t.Clusters;
            int k = Array.BinarySearch(starts, hi);
            k = k < 0 ? ~k : k;
            while (k > 0 && starts[k - 1] >= hi) // 시작이 hi 이상인 조각은 후보가 아님 (같은 시작이 여럿일 때 BinarySearch 의 위치가 임의)
            {
                k--;
            }

            (long End, int Owner) b = best1[k];
            if ((b.Owner != idx ? b.End : best2[k]) > lo)
            {
                return true;
            }
        }

        return false;
    }

    /// 새 규칙의 표본: 범위 (이미 각 작업의 처음·끝 TaskSpan 바이트) 를 파일 안으로 자르고 정렬해, 합계가 DigestCapBytes 를 넘으면 고르게 솎습니다. 같은 입력이면 항상 같은 결과.
    public static List<(long Offset, long Length)> EdgeRanges(IReadOnlyList<(long Offset, long Length)> ranges, long size)
    {
        List<(long Offset, long Length)> all = ranges.Where(r => r.Offset >= 0 && r.Offset < size && r.Length > 0)
            .Select(r => (r.Offset, Math.Min(r.Length, size - r.Offset))).Distinct().OrderBy(r => r.Item1).ThenBy(r => r.Item2).ToList();
        if (all.Count == 0 || all.Sum(r => r.Length) <= DigestCapBytes)
        {
            return all;
        }

        long keep = Math.Max(1, DigestCapBytes / all.Max(r => r.Length));
        return keep >= all.Count ? all : Enumerable.Range(0, (int)keep).Select(i => all[(int)(i * (long)all.Count / keep)]).ToList();
    }

    // 끝난 저널을 <이름>.<UTC 시각> 으로 옮깁니다. 저널이 없으면 null.
    private static string? ArchiveJournal(string journalPath, ApplyHooks hooks)
    {
        if (!File.Exists(journalPath))
        {
            return null;
        }

        string dest = PlanSwitch.ArchiveName(journalPath, DateTime.UnixEpoch.AddSeconds(hooks.Clock()));
        File.Move(journalPath, dest);
        return dest;
    }

    // 저널에 행이 있는데 이 계획의 header 가 없으면 거절 (Execute 의 검사와 같은 문구). 저널이 없거나 비었으면 통과.
    private static void CheckJournalBelongs(PlanFile plan, string journalPath)
    {
        if (!File.Exists(journalPath))
        {
            return;
        }

        using var jr = new Journal(journalPath);
        if (jr.Rows.Count > 0 && jr.First("header", "plan_sha", plan.Sha()) is null)
        {
            throw new PlanRejectedException("journal belongs to a different plan");
        }
    }

    /// 원본이 이동 뒤 바뀌어 검증할 수 없는 항목을 보류하는 저널 행의 type (reason = <see cref="SourceChangedReason"/>). 옛 sha_before 는 그대로 두고, 이 행이 있으면 그 키는 처리된 것으로 봅니다.
    public const string HeldType = "sha_held";

    public const string SourceChangedReason = "source_changed";

    /// 미검증 항목의 파일을 읽지 못한 거절의 문구 앞부분 (일시 사유: 검증 오류 "unverified journal entry changed" 와 구분해 호출자가 다시 시도함).
    public const string UnverifiedUnreadable = "unverified journal entry unreadable";

    /// VerifyPending 의 결과: Verified = 이번에 검증해 verified 행을 남긴 수, SourceChanged = 원본이 바뀌어 보류된 경로 (이전에 보류된 것 포함, 중복 없음).
    public sealed record PendingVerification(int Verified, IReadOnlyList<string> SourceChanged);

    /// 마지막 "검증을 마친" end 행 뒤의 행들. 지연 검증 (after_deferred) 이거나 sha_mismatch 가 남은 end 는 경계가 아닙니다: 그 앞의 미검증 SHA 는 계속 대상.
    public static List<JObject> UnsettledRows(IReadOnlyList<JObject> rows)
    {
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            JObject r = rows[i];
            if (r.TryGetValue("type", out object? t) && Equals(t, "end") && !(r.TryGetValue("after_deferred", out object? def) && Equals(def, true))
                && !(r.TryGetValue("sha_mismatch", out object? bad) && bad is System.Collections.IList { Count: > 0 }))
            {
                return rows.Skip(i + 1).ToList();
            }
        }

        return rows.ToList();
    }

    /// UnsettledRows 안에서 이미 처리된 키: verified 행이거나 보류 (sha_held) 행. 작업 단위는 "t<idx>", 파일 단위는 경로.
    private static HashSet<string> SettledKeys(IEnumerable<JObject> unsettled, bool perTask) =>
        unsettled.Where(r => Equals(r["type"], perTask ? "sha_verified" : "file_verified") || Equals(r["type"], HeldType))
            .Select(r => perTask ? (r.TryGetValue("idx", out object? i) && i is long idx ? TaskKey((int)idx) : null) : r["path"] as string)
            .OfType<string>().ToHashSet(StringComparer.Ordinal);

    /// 아직 검증하지 못한 sha_before 행 (작업 단위는 sha, 파일 단위는 file): UnsettledRows 중 verified·보류 표시가 없는 것. 저널 규칙은 header 의 digest_rule 로 정함.
    public static List<JObject> PendingBefore(IReadOnlyList<JObject> rows)
    {
        object? rule = null;
        _ = rows.FirstOrDefault(r => Equals(r["type"], "header"))?.TryGetValue("digest_rule", out rule);
        bool perTask = Equals(rule, EdgeRule) || Equals(rule, EdgeTaskRule);
        List<JObject> unsettled = UnsettledRows(rows);
        HashSet<string> settled = SettledKeys(unsettled, perTask);
        string KeyOf(JObject r) => perTask ? TaskKey((int)(long)r["idx"]!) : (string)r["path"]!;
        return unsettled.Where(r => Equals(r["type"], perTask ? "sha" : "file") && r["sha_before"] is string && !settled.Contains(KeyOf(r))).ToList();
    }

    /// 저널 교체 전 검증 (VerifyPendingDetailed 의 검증한 수만).
    public static int VerifyPending(string journalPath, ApplyHooks hooks, IReadOnlyList<PlanFile>? oldPlans = null) =>
        VerifyPendingDetailed(journalPath, hooks, oldPlans).Verified;

    /// 저널 교체 전 검증: 앞선 실행이 after 검증을 못 마친 sha_before (Execute 의 unsettled 규칙) 를 같은 표본 규칙으로 다시 읽어 비교합니다.
    /// 표본 구간은 sha 행의 ranges 를 쓰고, 없는 옛 저널은 header 의 plan_sha 와 같은 옛 계획 (oldPlans) 의 전체 task 로 정확히 다시 계산하며,
    /// 그것도 없으면 저널의 planned 행만으로 가능한 후보 (상한 적용·미적용·앞만·끝만) 중 하나라도 맞으면 일치로 봅니다.
    /// 일치하는 항목은 sha_verified / file_verified 행을 남깁니다. 불일치하면 이동 당시 파일 지문 (sha 행의 fp, 없으면 옛 계획의 지문) 과 지금을 비교해
    /// 다르거나 파일이 없으면 원본 변경: 거절하지 않고 sha_held 행 (옛 sha_before 는 그대로) 을 남기고 결과의 SourceChanged 로 알립니다.
    /// 지문이 같거나 기준이 없으면 검증 오류, 읽기 불가는 PlanRejectedException ("unverified journal entry changed" / "unreadable", 저널은 그대로).
    public static PendingVerification VerifyPendingDetailed(string journalPath, ApplyHooks hooks, IReadOnlyList<PlanFile>? oldPlans = null)
    {
        Func<string, long, IReadOnlyList<(long Offset, long Length)>, string> digestFn = hooks.Digest ?? throw new ArgumentException("hooks.Digest is required");
        var edgeFn = hooks.EdgeDigest ?? digestFn;
        if (!File.Exists(journalPath))
        {
            return new PendingVerification(0, []);
        }

        using var jr = new Journal(journalPath);
        List<JObject> rows = jr.Rows.ToList();
        object? rule = null;
        JObject? header = rows.FirstOrDefault(r => Equals(r["type"], "header"));
        _ = header?.TryGetValue("digest_rule", out rule);
        bool perTask = Equals(rule, EdgeRule) || Equals(rule, EdgeTaskRule);
        List<JObject> unsettled = UnsettledRows(rows);
        List<JObject> pending = PendingBefore(rows);
        List<string> held = unsettled.Where(r => Equals(r["type"], HeldType) && r["path"] is string).Select(r => (string)r["path"]!).ToList();
        if (pending.Count == 0)
        {
            return new PendingVerification(0, held.Distinct(StringComparer.Ordinal).ToList());
        }

        string? headerSha = header is not null && header.TryGetValue("plan_sha", out object? hs) ? hs as string : null;
        PlanFile? origin = headerSha is null ? null : oldPlans?.FirstOrDefault(p => p.Sha() == headerSha);

        long cb = rows.Select(r => r.TryGetValue("cluster_bytes", out object? c) ? c as long? : null).FirstOrDefault(c => c is not null)
            ?? throw new PlanRejectedException("journal header has no cluster_bytes");
        var steps = new Dictionary<long, JObject>();
        foreach (JObject r in rows.Where(r => Equals(r["type"], "step") && r.ContainsKey("path") && r["idx"] is long))
        {
            _ = steps.TryAdd((long)r["idx"]!, r);
        }

        (long Offset, long Length)[] Edges(JObject st)
        {
            long lo = (long)st["vcn"]! * cb;
            long hi = ((long)st["vcn"]! + (long)st["clusters"]!) * cb;
            long n = Math.Min(TaskSpan, hi - lo);
            return [(lo, n), (hi - n, n)];
        }

        List<(long Offset, long Length)> Known(string path) => steps.Values.Where(st => Equals(st["path"], path)).SelectMany(Edges).ToList();

        var sourceChanged = new HashSet<string>(StringComparer.Ordinal);
        var outcomes = new List<(JObject Row, string Path, bool Held)>();
        foreach (JObject r in pending)
        {
            string path = perTask
                ? (steps.TryGetValue((long)r["idx"]!, out JObject? st) ? (string)st["path"]! : throw new PlanRejectedException("journal has no planned row for an unverified entry"))
                : (string)r["path"]!;
            if (sourceChanged.Contains(path))
            {
                outcomes.Add((r, path, true)); // 같은 파일의 앞선 항목이 원본 변경으로 판정됨: 다시 읽지 않음
                continue;
            }

            try
            {
                long size = hooks.FileSize(path);
                bool same;
                if (perTask)
                {
                    List<(long Offset, long Length)> stored = StoredRanges(r);
                    var task = origin is not null && (long)r["idx"]! < origin.Tasks.Count && origin.Tasks[(int)(long)r["idx"]!] is { } ot && ot.Path == path ? ot : null;
                    var mine = Edges(steps[(long)r["idx"]!]).Where(x => x.Offset >= 0 && x.Offset < size).Select(x => (x.Offset, Math.Min(x.Length, size - x.Offset))).ToList();
                    List<List<(long, long)>> variants;
                    if (stored.Count > 0)
                    {
                        variants = [stored];
                    }
                    else if (task is not null)
                    {
                        HashSet<(long, long)> all = EdgeRanges(MovedRanges(origin!).GetValueOrDefault(path) ?? [], size).ToHashSet();
                        variants = [TaskRanges(task.Vcn, task.Clusters, cb, size, all)];
                    }
                    else
                    {
                        HashSet<(long, long)> keep = EdgeRanges(Known(path), size).ToHashSet();
                        List<(long, long)> capped = mine.Where(keep.Contains).Distinct().ToList();
                        variants = [capped.Count > 0 ? capped : mine.Take(1).ToList(), mine.Distinct().ToList(), mine.Take(1).ToList(), mine.Skip(1).Take(1).ToList()];
                    }

                    same = variants.All(v => v.Count == 0) || variants.Where(v => v.Count > 0).DistinctBy(v => string.Join(',', v)).Any(v => edgeFn(path, size, v) == (string)r["sha_before"]!);
                }
                else
                {
                    List<(long Offset, long Length)> all = Known(path);
                    same = (Equals(rule, EdgeFileRule) ? edgeFn(path, size, EdgeRanges(all, size)) : digestFn(path, size, all)) == (string)r["sha_before"]!;
                }

                if (!same)
                {
                    if (!ChangedSinceMove(r, path, origin, hooks))
                    {
                        throw new PlanRejectedException("unverified journal entry changed: " + path);
                    }

                    _ = sourceChanged.Add(path);
                }

                outcomes.Add((r, path, !same));
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                _ = sourceChanged.Add(path); // 파일이 없어짐 (게임 업데이트 등): 검증할 원본이 없음
                outcomes.Add((r, path, true));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
            {
                throw new PlanRejectedException($"{UnverifiedUnreadable}: {path}: {e.Message}");
            }
        }

        foreach ((JObject r, string path, bool isHeld) in outcomes)
        {
            JObject row = isHeld
                ? new JObject { { "type", HeldType }, { "path", path }, { "reason", SourceChangedReason } }
                : perTask ? new JObject { { "type", "sha_verified" }, { "idx", r["idx"] } } : new JObject { { "type", "file_verified" }, { "path", r["path"] } };
            if (isHeld && perTask)
            {
                row["idx"] = r["idx"];
            }

            jr.AddBatched(row);
        }

        jr.Close();
        return new PendingVerification(outcomes.Count(o => !o.Held), held.Concat(outcomes.Where(o => o.Held).Select(o => o.Path)).Distinct(StringComparer.Ordinal).ToList());
    }

    // sha 행의 ranges ([[offset, length], ...]), 없으면 빈 목록.
    private static List<(long Offset, long Length)> StoredRanges(JObject r) =>
        r.TryGetValue("ranges", out object? v) && v is List<object?> list
            ? list.OfType<List<object?>>().Where(p => p is [long, long]).Select(p => ((long)p[0]!, (long)p[1]!)).ToList()
            : [];

    // 불일치 항목의 파일이 그 이동 당시와 달라졌는가 (크기·수정 시각): 기준은 sha 행의 fp, 없으면 header 와 같은 옛 계획의 지문. 기준이 없으면 false (검증 오류로 다룸).
    private static bool ChangedSinceMove(JObject row, string path, PlanFile? origin, ApplyHooks hooks)
    {
        (long Size, long MtimeNs)? reference = row.TryGetValue("fp", out object? v) && v is List<object?> { Count: 2 } stamp && stamp[0] is long size && stamp[1] is long mtime ? (size, mtime)
            : origin?.Fingerprints.FirstOrDefault(f => f.Path == path) is { } fp ? (fp.Size, fp.MtimeNs) : null;
        if (reference is not { } expected)
        {
            return false;
        }

        Fingerprint now = hooks.Stat(path);
        return now.Size != expected.Size || now.MtimeNs != expected.MtimeNs;
    }

    // 한 작업의 SHA 표본 구간: 그 작업 범위의 앞뒤 TaskSpan 바이트를 파일 안으로 자른 것 중 상한 적용된 표본 (keep) 에 든 것, 없으면 첫 구간 하나.
    private static List<(long Offset, long Length)> TaskRanges(long vcn, long clusters, long cb, long size, HashSet<(long, long)> keep)
    {
        long lo = vcn * cb;
        long hi = (vcn + clusters) * cb;
        long n = Math.Min(TaskSpan, hi - lo);
        List<(long, long)> clipped = new[] { (lo, n), (hi - n, n) }.Where(r => r.Item1 >= 0 && r.Item1 < size).Select(r => (r.Item1, Math.Min(r.Item2, size - r.Item1))).ToList();
        List<(long, long)> mine = clipped.Where(keep.Contains).Distinct().ToList();
        return mine.Count > 0 ? mine : clipped.Take(1).ToList();
    }

    /// path → [(바이트 오프셋, 길이)]: 모든 작업의 VCN 범위 앞뒤 TaskSpan 바이트. SHA 표본에 들어갑니다.
    public static Dictionary<string, List<(long Offset, long Length)>> MovedRanges(PlanFile plan)
    {
        long cb = plan.ClusterBytes;
        var result = new Dictionary<string, List<(long Offset, long Length)>>(StringComparer.Ordinal);
        foreach (PlanTask t in plan.Tasks)
        {
            long lo = t.Vcn * cb;
            long hi = (t.Vcn + t.Clusters) * cb;
            long n = Math.Min(TaskSpan, hi - lo);
            if (!result.TryGetValue(t.Path, out List<(long Offset, long Length)>? list))
            {
                result[t.Path] = list = [];
            }

            list.Add((lo, n));
            list.Add((hi - n, n));
        }

        return result;
    }

    /// 한 번에 옮기는 조각. 실패하면 MoveRetries 번까지 다시 시도하고, 끝내 실패하면 마지막 오류 문구를 돌려줍니다 (성공이면 null).
    internal static string? MoveChunk(IVolume vol, string path, long vcn, long targetLcn, long off, long clusters, Action<TimeSpan> sleep) =>
        MoveChunk(vol, path, vcn, targetLcn, off, clusters, sleep, out _);

    /// busy: 마지막 실패가 대상 클러스터가 이미 쓰이는 중이라는 오류 (ERROR_ACCESS_DENIED / STATUS_ALREADY_COMMITTED) 였는가.
    internal static string? MoveChunk(IVolume vol, string path, long vcn, long targetLcn, long off, long clusters, Action<TimeSpan> sleep, out bool busy)
    {
        string? err = null;
        busy = false;
        for (int attempt = 0; attempt < MoveRetries; attempt++)
        {
            try
            {
                vol.Move(path, vcn + off, targetLcn + off, checked((uint)clusters));
                return null;
            }
            catch (Exception e) when (e is Win32Exception or IOException)
            {
                err = e.Message;
                busy = e is Win32Exception { NativeErrorCode: ErrorAccessDenied or StatusAlreadyCommitted };
                if (attempt + 1 < MoveRetries)
                {
                    sleep(TimeSpan.FromSeconds(0.2));
                }
            }
        }

        return err;
    }

    private static ApplyReport Execute(PlanFile plan, IVolume vol, List<(int Idx, PlanTask Task, long Done)> todo, ApplyReport rep,
        string journalPath, long chunk, long writeCap, long raiseLimit, ApplyHooks hooks, Func<string, long, IReadOnlyList<(long Offset, long Length)>, string> digestFn,
        int planAhead, string verify, int parallel, CancellationToken ct, Func<bool>? canIssue)
    {
        ApplyTimings tm = rep.Timings;
        bool CanIssue() => !ct.IsCancellationRequested && (canIssue?.Invoke() ?? true);
        using var jr = new Journal(journalPath);
        var before = new OrderedDictionary<string, string?>(StringComparer.Ordinal);
        Dictionary<string, List<(long Offset, long Length)>> ranges = MovedRanges(plan);

        string psha = plan.Sha();
        JObject? header = jr.Rows.Count > 0 ? jr.First("header", "plan_sha", psha) : null;
        if (jr.Rows.Count > 0 && header is null)
        {
            throw new PlanRejectedException("journal belongs to a different plan");
        }

        // 표본 규칙은 저널을 처음 만든 실행이 정함: 이어하기는 저널의 sha_before 와 같은 규칙으로 다시 계산해야 비교가 유효 (digest_rule 이 없는 옛 저널 = 옛 규칙)
        object? rule = null;
        _ = header?.TryGetValue("digest_rule", out rule);
        bool sampling = jr.Rows.Count == 0 || Equals(rule, EdgeRule); // v3: 일부 작업만 읽을 수 있음
        bool perTask = sampling || Equals(rule, EdgeTaskRule);
        bool edge = perTask || Equals(rule, EdgeFileRule);
        var firstOf = plan.Tasks.Select((t, i) => (t.Path, i)).GroupBy(x => x.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Min(x => x.i), StringComparer.Ordinal);
        (string Sha, List<(long Offset, long Length)> Ranges)? SampledDigest(int idx, PlanTask t) =>
            verify == VerifyMode.Sample && sampling && idx % SampleEvery != 0 && firstOf[t.Path] != idx ? null : TaskSample(idx, t);
        var edgeFn = hooks.EdgeDigest ?? digestFn;
        var sizes = new ConcurrentDictionary<string, long>(StringComparer.Ordinal); // 동시 실행의 작업자들이 서로 다른 파일을 조회
        var capped = new ConcurrentDictionary<string, HashSet<(long, long)>>(StringComparer.Ordinal);
        long SizeOf(string p) => sizes.TryGetValue(p, out long z) ? z : sizes[p] = hooks.FileSize(p);
        IReadOnlyList<(long Offset, long Length)> RangesOf(string p) => ranges.TryGetValue(p, out List<(long, long)>? x) ? x : [];
        string Digest(string p)
        {
            long size = SizeOf(p);
            return edge ? edgeFn(p, size, EdgeRanges(RangesOf(p), size)) : digestFn(p, size, RangesOf(p));
        }

        // 작업 단위: 파일의 상한 적용된 표본 중 이 작업의 앞뒤 구간에 해당하는 것만 (상한에 가려진 작업도 최소 한 곳은 검사: verify=all 이 일부 작업을 빠뜨리지 않게).
        // 없으면 null (읽을 것이 없음). 구간도 함께 돌려줘 저널에 남김 (이어하기가 같은 구간을 그대로 다시 읽음).
        (string Sha, List<(long Offset, long Length)> Ranges)? TaskSample(int idx, PlanTask t)
        {
            string p = t.Path;
            long size = SizeOf(p);
            HashSet<(long, long)> keep = capped.GetOrAdd(p, _ => EdgeRanges(RangesOf(p), size).ToHashSet());
            List<(long Offset, long Length)> mine = TaskRanges(t.Vcn, t.Clusters, vol.ClusterBytes, size, keep);
            return mine.Count == 0 ? null : (edgeFn(p, size, mine), mine);
        }

        string? TaskDigest(int idx, PlanTask t) => TaskSample(idx, t)?.Sha;

        if (jr.Rows.Count == 0)
        {
            var headerRow = new JObject
            {
                { "type", "header" },
                { "plan_sha", psha },
                { "zone_start_lcn", plan.Zone.StartLcn },
                { "cluster_bytes", (long)vol.ClusterBytes },
                { "started", hooks.Clock() },
                { "digest_rule", EdgeRule },
            };
            if (plan.SparseAllocations.Count > 0)
            {
                headerRow.Add("sparse_allocations", plan.ToJson()["sparse_allocations"]);
            }

            ApplyTimings.Time(ref tm.JournalTicks, () => jr.AddBatched(headerRow));
        }

        // 앞선 실행이 after 검증을 못 마쳤음 (취소로 미룸, 또는 강제 종료로 end 행이 없음): 마지막으로 검증을 마친 end 행 뒤의 sha_before 중
        // verified 표시가 없는 것을 이번 실행의 비교 대상에 추가 (이미 옮긴 작업도 포함: 이어하기가 대신 검증).
        List<JObject> allRows = jr.Rows.ToList();
        List<JObject> unsettled = UnsettledRows(allRows);
        HashSet<string> verifiedKeys = SettledKeys(unsettled, perTask);
        foreach (JObject r in unsettled)
        {
            if (perTask && Equals(r["type"], "sha") && !verifiedKeys.Contains(TaskKey((int)(long)r["idx"]!)))
            {
                before[TaskKey((int)(long)r["idx"]!)] = r["sha_before"] as string;
            }
            else if (!perTask && Equals(r["type"], "file") && !verifiedKeys.Contains((string)r["path"]!))
            {
                before[(string)r["path"]!] = r["sha_before"] as string;
            }
        }

        try
        {
            RunTasks(plan, vol, todo, rep, jr, before, chunk, writeCap, raiseLimit, hooks, Digest, perTask ? SampledDigest : null, planAhead, verify == VerifyMode.Off, parallel, ct, canIssue);
            if (rep.DeferredFiles > 0)
            {
                rep.Stopped ??= "write_cap"; // 미룬 파일이 남았으므로 끝난 것이 아님 (완료로 확정하지 않게)
            }
        }
        catch (Exception)
        {
            try
            {
                Finish(rep, jr, before, perTask ? k => TaskDigest(TaskOf(k), plan.Tasks[TaskOf(k)]) : Digest, perTask ? k => plan.Tasks[TaskOf(k)].Path : k => k, perTask, strict: false, canIssue: CanIssue);
            }
            catch (Exception)
            {
                // 원래 오류를 가리지 않음
            }

            throw;
        }

        ApplyReport done = Finish(rep, jr, before, perTask ? k => TaskDigest(TaskOf(k), plan.Tasks[TaskOf(k)]) : Digest, perTask ? k => plan.Tasks[TaskOf(k)].Path : k => k, perTask, strict: true, canIssue: CanIssue);
        tm.Stop();
        return done;
    }

    // 파일 단위 배치 계획의 파일별 남은 이동량 (바이트). 스파스 작업은 16 클러스터 경계로 내려서 시작하므로 그만큼 더 셈.
    private static Dictionary<string, long> FileNeeds(PlanFile plan, List<(int Idx, PlanTask Task, long Done)> todo, long cb)
    {
        var needs = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach ((_, PlanTask t, long d) in todo)
        {
            long from = plan.SparseAllocations.ContainsKey(t.Path) ? d / SparseAllocation.MoveClusters * SparseAllocation.MoveClusters : d;
            needs[t.Path] = needs.GetValueOrDefault(t.Path) + (t.Clusters - from) * cb;
        }

        return needs;
    }

    /// 이번 회에 쓸 바이트의 상한 추정 (하루 집계의 예정 바이트): 범위 계획은 회당 상한까지, 파일 단위 배치 계획은 첫 파일이 상한보다 크면 그 파일까지 늘릴 수 있으나 raiseLimit (하루 남은 양) 를 넘지 않음.
    /// todoBytes 는 아직 옮기지 않은 양. 실제로 쓴 양은 끝난 뒤 MovedBytes 로 바로잡힘.
    public static long EstimateWrite(PlanFile plan, long todoBytes, long writeCap, long raiseLimit)
    {
        if (!plan.Stats.ContainsKey(WholeFileLayout.RuleKey))
        {
            return Math.Min(todoBytes, writeCap);
        }

        long cb = plan.ClusterBytes;
        long largest = plan.Tasks.GroupBy(t => t.Path, StringComparer.Ordinal).Select(g => g.Sum(t => t.Clusters) * cb).DefaultIfEmpty(0).Max();
        return Math.Min(todoBytes, Math.Min(Math.Max(writeCap, largest), raiseLimit));
    }

    // 작업 단위 표본의 키: "t<idx>"
    private static string TaskKey(int idx) => "t" + idx.ToString(CultureInfo.InvariantCulture);

    private static int TaskOf(string key) => int.Parse(key.AsSpan(1), CultureInfo.InvariantCulture);

    // 쓴 양은 예외가 나도 end 행에 남도록 rep.MovedBytes 에 계속 누적합니다.
    // parallel > 1 이면 작업자 스레드 여러 개가 같은 대기열에서 작업을 가져갑니다: 가져가는 규칙은 "준비된 (지금 진행 중이 아닌) 파일 중 다음 작업 위치가 가장 앞선 것"
    // 이라 같은 파일의 작업은 항상 계획 순서로 한 번에 하나, 작업자가 하나면 todo 순서 그대로입니다. 보고서·표본 맵·대기열 같은 공유 상태는 gate 로, 저널 쓰기는 Journal 안의 잠금으로 직렬화.
    // 한 작업자가 멈춤 사유를 정하면 (취소·쓰기 상한·재배치 영역 점유·예외) 다른 작업자는 진행 중인 조각만 끝내고 단계 행 없이 멈춥니다 (planned 행이 재개 지점).
    private static void RunTasks(PlanFile plan, IVolume vol, List<(int Idx, PlanTask Task, long Done)> todo, ApplyReport rep, Journal jr,
        OrderedDictionary<string, string?> before, long chunk, long writeCap, long raiseLimit, ApplyHooks hooks, Func<string, string> digest,
        Func<int, PlanTask, (string Sha, List<(long Offset, long Length)> Ranges)?>? taskDigest, int planAhead, bool noVerify, int parallel, CancellationToken ct, Func<bool>? canIssue)
    {
        long cb = vol.ClusterBytes;
        ApplyTimings tm = rep.Timings;
        var gate = new object();
        int stopped = 0;
        int busyInARow = 0;
        var fresh = new HashSet<int>(); // 이번 실행이 planned 행을 쓴 작업
        var windowed = new bool[todo.Count]; // planned 행 쓰기를 이미 시도한 todo 위치
        var queues = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        var ready = new SortedSet<(int N, string Path)>();
        var sparseChangedPaths = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        foreach ((string path, string reason) in rep.SkippedFiles.Where(s => s.Value == "sparse allocation changed"))
        {
            sparseChangedPaths.TryAdd(path, 0);
        }
        for (int n = 0; n < todo.Count; n++)
        {
            string tp = todo[n].Task.Path;
            if (!queues.TryGetValue(tp, out Queue<int>? q))
            {
                queues[tp] = q = new Queue<int>();
                _ = ready.Add((n, tp));
            }

            q.Enqueue(n);
        }

        int remaining = todo.Count;

        // 파일 단위 배치 계획은 파일 하나를 한 작업자가 끝까지 맡고 (같은 파일의 나머지 작업을 이어 받음), 파일을 시작하기 전에 그 파일의 남은 이동량만큼 쓰기 예산을 잡아 둠:
        // 회당 상한에서도 병렬 실행에서도 파일이 도중에 멈추지 않음. reserved 는 잡아 둔 합, noNewFiles 는 예산이 모자라 새 파일을 시작하지 않는 상태 (진행 중인 파일은 끝까지 감).
        bool whole = plan.Stats.ContainsKey(WholeFileLayout.RuleKey);
        Dictionary<string, long> needs = whole ? FileNeeds(plan, todo, cb) : [];
        long reserved = 0;
        bool noNewFiles = false;
        var admitted = new HashSet<string>(StringComparer.Ordinal); // 예산을 잡고 시작한 파일: 다른 파일의 앞선 작업이 먼저 와서 놓아 주었다가 다시 이어 받아도 예산을 다시 잡지 않음

        void Stop(string? why)
        {
            lock (gate)
            {
                rep.Stopped ??= why;
                Volatile.Write(ref stopped, 1);
                Monitor.PulseAll(gate);
            }
        }

        bool Halted() => Volatile.Read(ref stopped) != 0;

        bool CanIssue() => !ct.IsCancellationRequested && (canIssue?.Invoke() ?? true);

        // 다음 작업을 가져옴. 더 할 일이 없거나 멈춰야 하면 null.
        (int N, string Path)? Take()
        {
            lock (gate)
            {
                (int N, string Path) pick;
                while (true)
                {
                    if (Halted() || remaining == 0)
                    {
                        return null;
                    }

                    if (!CanIssue()) // 다음 작업으로 넘어가기 전에도 확인: 취소된 뒤에는 새 단계의 planned 행을 남기지 않음
                    {
                        Stop("cancelled");
                        return null;
                    }

                    if (ready.Count > 0)
                    {
                        if (!whole)
                        {
                            pick = ready.Min;
                            break;
                        }

                        pick = noNewFiles ? ready.FirstOrDefault(r => admitted.Contains(r.Path)) : ready.Min; // 예산이 모자라면 새 파일은 시작하지 않고 이미 맡은 파일의 남은 작업만 이어 감
                        if (pick.Path is null || noNewFiles && ready.Min.N < pick.N)
                        {
                            return null; // 맡은 파일의 작업이 시작하지 못한 파일의 앞선 작업보다 뒤면 이어 가지 않고 이번 회를 멈춤 (순서를 어기면 그 목표가 아직 쓰이는 중이라 target busy)
                        }

                        if (admitted.Contains(pick.Path) || Admit(pick))
                        {
                            break;
                        }

                        continue; // 이번 회에 시작하지 않고 미룬 파일: 다음 파일을 봄 (예산이 모자라 멈추는 경우는 위에서 null)
                    }

                    _ = Monitor.Wait(gate); // 남은 작업이 전부 진행 중인 파일의 뒷 작업
                }

                (int n, string path) = pick;
                _ = ready.Remove(pick);
                _ = queues[path].Dequeue();
                remaining--;
                if (!CanIssue())
                {
                    Stop("cancelled");
                    return null;
                }

                if (!windowed[n])
                {
                    PlanRows(todo, n, jr, hooks, tm, fresh, planAhead, windowed); // 되돌리기의 근거 (from) 는 이동 전에 디스크에 있어야 함: PlanAhead 개를 한 번에 쓰고 fsync
                }

                return (n, path);
            }
        }

        void Release(string path)
        {
            lock (gate)
            {
                Queue<int> q = queues[path];
                if (q.Count > 0)
                {
                    _ = ready.Add((q.Peek(), path));
                }

                Monitor.PulseAll(gate);
            }
        }

        // (gate 안) ready 의 첫 파일을 이번 회에 시작해도 되는가. 되면 그 파일의 남은 이동량을 쓰기 예산에 잡고 true.
        // 하루 남은 양 (raiseLimit) 보다 큰 파일은 시작하지 않고 다음 날로 미룸 (다른 작은 파일은 계속). 단 뒤 작업의 목표가 그 파일의 원본과 겹치면 건너뛸 수 없어 새 파일을 멈춤.
        // 예산이 모자라면 새 파일을 멈추고, 이번 회 첫 파일이면 상한을 그 파일의 남은 양까지 늘려 끝까지 옮김.
        bool Admit((int N, string Path) first)
        {
            (_, string path) = first;
            long need = needs.GetValueOrDefault(path);
            if (need <= raiseLimit && (reserved == 0 || reserved + need <= writeCap))
            {
                writeCap = Math.Max(writeCap, reserved + need);
                reserved += need;
                _ = admitted.Add(path);
                return true;
            }

            if (need > raiseLimit)
            {
                rep.DeferredFiles++; // 하루 남은 양보다 큰 파일: 건너뛸 수 없어 멈추더라도 미룬 것으로 셈 (서비스가 주기마다 반복하지 않고 일시 중지함)
                if (SkipSafe(path))
                {
                    _ = ready.Remove(first);
                    remaining -= queues[path].Count;
                    queues[path].Clear();
                    return false;
                }
            }

            noNewFiles = true;
            rep.Stopped ??= "write_cap"; // Stop 을 부르지 않음: 진행 중인 파일은 끝까지 옮김
            Monitor.PulseAll(gate);
            return false;
        }

        bool SkipSafe(string path)
        {
            try
            {
                if (hooks.Extents(path) is not { } ext)
                {
                    return false;
                }

                List<(long A, long B)> src = [.. todo.Where(x => x.Task.Path == path).SelectMany(x => ZoneAllocator.Pieces(ext, x.Task.Vcn + x.Done, x.Task.Vcn + x.Task.Clusters)).Select(p => (p.Lcn, p.Lcn + p.N))];
                return !todo.Any(x => x.Task.Path != path && src.Any(s => x.Task.TargetLcn + x.Done < s.B && s.A < x.Task.TargetLcn + x.Task.Clusters));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
            {
                return false;
            }
        }

        // 파일 단위 배치: 맡은 파일의 다음 작업 (없거나 멈췄으면 null). 같은 파일이 두 작업자에게 갈리지 않게 파일을 맡은 작업자가 끝까지 이어 받음.
        int? TakeNext(string path)
        {
            lock (gate)
            {
                Queue<int> q = queues[path];
                if (Halted() || q.Count == 0)
                {
                    return null;
                }

                if (!CanIssue())
                {
                    Stop("cancelled");
                    return null;
                }

                if (ready.Count > 0 && ready.Min.N < q.Peek())
                {
                    return null; // 다른 파일의 앞선 작업이 남음: 계획 (위상) 순서를 지키려고 이 파일을 놓고 그 작업부터 (Release 가 이 파일을 다시 대기열에 추가함)
                }

                int n = q.Dequeue();
                remaining--;
                if (!windowed[n])
                {
                    PlanRows(todo, n, jr, hooks, tm, fresh, planAhead, windowed);
                }

                return n;
            }
        }

        bool HasBefore(string key)
        {
            lock (gate)
            {
                return before.ContainsKey(key);
            }
        }

        void SetBefore(string key, string? sha)
        {
            lock (gate)
            {
                before[key] = sha;
            }
        }

        void RunOne(int n)
        {
            (int i, PlanTask t, long d) = todo[n];
            string p = t.Path;
            if (sparseChangedPaths.ContainsKey(p))
            {
                const string changedReason = "sparse allocation changed";
                ApplyTimings.Time(ref tm.JournalTicks, () => jr.AddBatched(new JObject { { "type", "step" }, { "idx", (long)i }, { "state", "failed" }, { "reason", changedReason } }));
                lock (gate)
                {
                    rep.Failed.Add(new FailedStep(i, p, changedReason));
                    tm.Tasks++;
                }

                return;
            }

            if (!CanIssue()) // 이동 전 표본(파일당 읽기)도 읽지 않음: 취소 뒤에는 디스크를 더 건드리지 않음
            {
                Stop("cancelled");
                return;
            }

            bool wasFresh;
            lock (gate)
            {
                wasFresh = fresh.Contains(i);
            }

            if (d == 0 && !wasFresh && jr.First("step", "idx", (long)i) is { } planned)
            {
                // 앞선 실행이 미리 기록만 하고 시작하지 않은 작업: 이번 실행의 단계로 세도록 같은 from 을 새로 남김 (자동 재배치의 되돌리기는 이번 실행이 쓴 줄만 봄)
                ApplyTimings.Time(ref tm.JournalTicks, () => jr.AddBatched(new JObject
                {
                    { "type", "step" },
                    { "idx", (long)i },
                    { "state", "resumed" },
                    { "path", p },
                    { "vcn", t.Vcn },
                    { "clusters", t.Clusters },
                    { "target_lcn", t.TargetLcn },
                    { "from", planned["from"] },
                }));
            }

            if (!noVerify && taskDigest is null && !HasBefore(p))
            {
                if (!CanIssue())
                {
                    Stop("cancelled");
                    return;
                }

                JObject? row = jr.First("file", "path", p);
                string? sha = row is null ? ApplyTimings.Time(ref tm.DigestBeforeTicks, () => digest(p)) : row["sha_before"] as string;
                if (!CanIssue())
                {
                    Stop("cancelled");
                    return;
                }

                SetBefore(p, sha);
                if (row is null)
                {
                    ApplyTimings.Time(ref tm.JournalTicks, () => jr.Add(new JObject { { "type", "file" }, { "path", p }, { "sha_before", sha } })); // 이동 전에 fsync: 강제 종료 뒤 이어하기가 이동 후 검증을 하도록
                }
            }

            if (!noVerify && taskDigest is not null && !HasBefore(TaskKey(i)))
            {
                // 이 작업의 이동 직전에 그 범위의 가장자리만 읽음 (헤드가 원본 위치에 한 번만 감). 이어하기는 저널에 적힌 값을 씀.
                if (!CanIssue())
                {
                    Stop("cancelled");
                    return;
                }

                JObject? row = jr.First("sha", "idx", (long)i);
                (string Sha, List<(long Offset, long Length)> Ranges)? sample = row is null ? ApplyTimings.Time(ref tm.DigestBeforeTicks, () => taskDigest(i, t)) : null;
                if (!CanIssue())
                {
                    Stop("cancelled");
                    return;
                }

                string? sha = row is null ? sample?.Sha : row["sha_before"] as string;
                if (sha is not null)
                {
                    SetBefore(TaskKey(i), sha);
                    if (row is null)
                    {
                        // 표본 구간 (ranges) 과 이동 당시 파일 지문 (fp) 도 남김: 이어하기·저널 교체 검증이 같은 구간을 읽고, 불일치가 원본 변경인지 가려냄
                        var sampleRow = new JObject { { "type", "sha" }, { "idx", (long)i }, { "sha_before", sha }, { "ranges", sample!.Value.Ranges.Select(x => (object?)new List<object?> { x.Offset, x.Length }).ToList() } };
                        if (!CanIssue())
                        {
                            Stop("cancelled");
                            return;
                        }

                        if (FingerprintOrNull(hooks, p) is { } stamp)
                        {
                            sampleRow["fp"] = new List<object?> { stamp.Size, stamp.MtimeNs };
                        }

                        ApplyTimings.Time(ref tm.JournalTicks, () => jr.Add(sampleRow)); // 이동 전에 fsync: 강제 종료 뒤 이어하기가 이동 후 검증을 하도록 (verified 표시가 있어야 끝난 것)
                    }
                }
            }

            long off = plan.SparseAllocations.ContainsKey(p) ? d / SparseAllocation.MoveClusters * SparseAllocation.MoveClusters : d; // 스파스 파일은 이동 시작도 경계에 맞춤 (앞쪽에 이미 제자리인 조각이 있어도 경계부터)
            long startOff = off;
            IReadOnlyList<Extent>? beforeMoves = null; // 스파스 작업의 첫 이동 직전 배치: 이동 뒤 배치와 비교해 실제로 옮겨진 양을 셈
            long successfulClusters = 0;
            bool sparseTask = plan.SparseAllocations.ContainsKey(p);
            string? err = null;
            bool busy = false;
            while (off < t.Clusters && err is null)
            {
                if (!CanIssue()) // 진행 중이던 조각은 이미 끝났음: 저널의 planned 행이 재개 지점 (DonePrefix 가 실제 extent 로 다시 계산)
                {
                    Stop("cancelled");
                    return;
                }

                if (Halted())
                {
                    return;
                }

                long remainingClusters = t.Clusters - off;
                long c = Math.Min(sparseTask ? Math.Max(chunk, SparseAllocation.MoveClusters) : chunk, remainingClusters); // 스파스는 청크가 한 단위보다 작아도 한 단위씩
                bool capHit;
                lock (gate)
                {
                    c = Math.Min(c, Math.Max(0, writeCap - rep.MovedBytes) / cb); // 남은 예산이 한 조각보다 작으면 줄여서 옮김 (1 클러스터 미만이면 소진)
                    if (sparseTask)
                    {
                        c = remainingClusters < SparseAllocation.MoveClusters
                            ? c == remainingClusters ? c : 0
                            : c < SparseAllocation.MoveClusters ? 0 : c / SparseAllocation.MoveClusters * SparseAllocation.MoveClusters;
                    }

                    capHit = c < 1;
                    if (!capHit)
                    {
                        rep.MovedBytes += c * cb; // 상한은 동시 실행에서도 지키도록 이동 전에 잡고, 실패하면 돌려놓음
                    }
                }

                if (!capHit && sparseTask)
                {
                    lock (gate)
                    {
                        rep.SparseMovedBytes += c * cb;
                    }
                }

                if (capHit)
                {
                    Stop("write_cap");
                    return;
                }

                if (!CanIssue())
                {
                    lock (gate)
                    {
                        rep.MovedBytes -= c * cb;
                    }

                    if (sparseTask)
                    {
                        lock (gate)
                        {
                            rep.SparseMovedBytes -= c * cb;
                        }
                    }

                    Stop("cancelled");
                    return;
                }

                if (sparseTask)
                {
                    bool allocated;
                    try
                    {
                        IReadOnlyList<Extent>? current = ApplyTimings.Time(ref tm.OpenTicks, () => hooks.Extents(p));
                        beforeMoves ??= current;
                        IReadOnlyList<AllocatedRange> expected = plan.SparseAllocations[p];
                        long fileClusters = (plan.Fingerprints.First(f => f.Path == p).Size + cb - 1) / cb;
                        allocated = current is not null && expected.SequenceEqual(SparseAllocation.Normalize(current))
                            && SparseAllocation.Covers(current, t.Vcn + off, c)
                            && SparseAllocation.SupportsMove(t.Vcn + off, c, fileClusters);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
                    {
                        allocated = false;
                    }

                    if (!allocated)
                    {
                        _ = sparseChangedPaths.TryAdd(p, 0);
                        lock (gate)
                        {
                            rep.MovedBytes -= c * cb;
                            rep.SparseMovedBytes -= c * cb;
                        }

                        err = "sparse allocation changed";
                        break;
                    }
                }

                long t0 = Stopwatch.GetTimestamp();
                tm.MoveBegin();
                bool moved = false;
                try
                {
                    err = MoveChunk(vol, p, t.Vcn, t.TargetLcn, off, c, hooks.Sleep, out busy);
                    moved = err is null;
                }
                finally
                {
                    tm.MoveEnd(t0);
                    if (!moved)
                    {
                        lock (gate)
                        {
                            rep.MovedBytes -= c * cb;
                        }
                    }
                }

                if (moved && sparseTask)
                {
                    successfulClusters += c;
                }

                if (!moved && sparseTask)
                {
                    lock (gate)
                    {
                        rep.SparseMovedBytes -= c * cb;
                    }
                }

                off += c;
            }

            if (!CanIssue())
            {
                Stop("cancelled");
                return;
            }

            IReadOnlyList<Extent>? after = ApplyTimings.Time(ref tm.OpenTicks, () => hooks.Extents(p));
            long doneAfter = PlanGuards.DonePrefix(after, t.Vcn, t.Clusters, t.TargetLcn);
            bool sparseUnchanged = !plan.SparseAllocations.TryGetValue(p, out IReadOnlyList<AllocatedRange>? expectedSparse)
                || after is not null && expectedSparse.SequenceEqual(SparseAllocation.Normalize(after)) && SparseAllocation.Covers(after, t.Vcn, t.Clusters);
            if (!sparseUnchanged)
            {
                _ = sparseChangedPaths.TryAdd(p, 0);
                err ??= "sparse allocation changed";
            }

            long actuallyMoved = sparseTask && beforeMoves is not null
                ? Math.Max(0, PlanGuards.PlacedClusters(after, t.Vcn, t.Clusters, t.TargetLcn) - PlanGuards.PlacedClusters(beforeMoves, t.Vcn, t.Clusters, t.TargetLcn)) // 앞에서부터 이어진 양이 아니라 작업 전체에서 새로 목표에 놓인 양
                : successfulClusters;
            if (actuallyMoved < successfulClusters)
            {
                lock (gate)
                {
                    long notMoved = (successfulClusters - actuallyMoved) * cb; // 호출은 성공했으나 배치가 그대로인 양: 옮긴 양과 쓰기 예산에서 뺌
                    rep.SparseMovedBytes -= notMoved;
                    rep.MovedBytes -= notMoved;
                }
            }

            bool ok = err is null && doneAfter == t.Clusters && sparseUnchanged;
            bool isBusy = err is not null && busy;
            string? reason = ok ? null : isBusy ? TargetBusy : err ?? "extent_mismatch";
            ApplyTimings.Time(ref tm.JournalTicks, () => jr.AddBatched(new JObject { { "type", "step" }, { "idx", (long)i }, { "state", ok ? "done" : "failed" }, { "reason", reason } }));
            lock (gate)
            {
                tm.Tasks++;
                if (!ok)
                {
                    rep.Failed.Add(new FailedStep(i, p, reason!));
                }

                busyInARow = isBusy ? busyInARow + 1 : 0; // 동시 실행의 실패도 합산: 연속 판단은 끝난 순서 기준
                if (busyInARow > MaxBusyInARow)
                {
                    Stop(ZoneOccupied);
                }
            }
        }

        void Worker()
        {
            while (Take() is { } job)
            {
                try
                {
                    RunOne(job.N);
                    while (whole && TakeNext(job.Path) is { } next)
                    {
                        RunOne(next);
                    }
                }
                finally
                {
                    Release(job.Path);
                }
            }
        }

        if (parallel <= 1)
        {
            Worker();
            rep.SparseAllocationChangedFiles = Math.Max(rep.SparseAllocationChangedFiles, sparseChangedPaths.Count);
            return;
        }

        var errors = new List<Exception>();
        Task[] workers = Enumerable.Range(0, Math.Min(parallel, queues.Count)).Select(_ => Task.Factory.StartNew(() =>
        {
            try
            {
                Worker();
            }
            catch (Exception e)
            {
                lock (gate)
                {
                    errors.Add(e);
                }

                Stop(null);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        Task.WaitAll(workers);
        rep.SparseAllocationChangedFiles = Math.Max(rep.SparseAllocationChangedFiles, sparseChangedPaths.Count);
        rep.Failed.Sort((a, b) => a.Idx.CompareTo(b.Idx)); // 끝난 순서가 실행마다 다르므로 작업 인덱스로 정렬해 보고서를 결정적으로
        if (errors.Count > 0)
        {
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        }
    }

    // 지문을 읽지 못하면 (잠김·권한) null: 그 항목은 기준 지문 없이 기록됨.
    private static Fingerprint? FingerprintOrNull(ApplyHooks hooks, string path)
    {
        try
        {
            return hooks.Stat(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // todo[from..] 의 PlanAhead 개 중 planned 행이 없는 것을 쓰고 fsync. 맨 처음 from 을 지킴: 이어하기가 덮어쓰면 안 됨.
    private static void PlanRows(List<(int Idx, PlanTask Task, long Done)> todo, int from, Journal jr, ApplyHooks hooks, ApplyTimings tm, HashSet<int> fresh, int planAhead, bool[] windowed)
    {
        for (int n = from; n < Math.Min(todo.Count, from + planAhead); n++)
        {
            windowed[n] = true;
            (int i, PlanTask t, _) = todo[n];
            if (jr.First("step", "idx", (long)i) is not null)
            {
                continue;
            }

            var src = ZoneAllocator.Pieces(ApplyTimings.Time(ref tm.OpenTicks, () => hooks.Extents(t.Path)) ?? [], t.Vcn, t.Vcn + t.Clusters)
                .Select(x => (object?)new List<object?> { x.Vcn, x.Lcn, x.N }).ToList();
            _ = fresh.Add(i);
            ApplyTimings.Time(ref tm.JournalTicks, () => jr.AddBatched(new JObject
            {
                { "type", "step" },
                { "idx", (long)i },
                { "state", "planned" },
                { "path", t.Path },
                { "vcn", t.Vcn },
                { "clusters", t.Clusters },
                { "target_lcn", t.TargetLcn },
                { "from", src },
            }));
        }

        ApplyTimings.Time(ref tm.JournalTicks, jr.Flush);
    }

    /// 건드린 모든 파일의 SHA 표본을 다시 비교합니다. 달라졌으면 크게 알리고 (strict) 절대 삼키지 않습니다. end 행은 어느 경우든 기록.
    /// 일치한 키마다 verified 행 (perTask: sha_verified idx, 아니면 file_verified path) 을 end 행 앞에 남깁니다: 없는 sha_before 는 다음 실행이 다시 검증.
    private static ApplyReport Finish(ApplyReport rep, Journal jr, OrderedDictionary<string, string?> before, Func<string, string?> digest, Func<string, string> pathOf, bool perTask, bool strict, Func<bool>? canIssue)
    {
        ApplyTimings tm = rep.Timings;
        bool deferred = rep.Stopped == "cancelled"; // 취소 뒤에는 표본을 다시 읽지 않음: 이어하기가 저널의 sha_before 로 검증
        List<(string Key, bool Same)> checkedKeys = [];
        if (!deferred)
        {
            foreach (KeyValuePair<string, string?> kv in before)
            {
                if (canIssue is not null && !canIssue())
                {
                    deferred = true;
                    rep.Stopped ??= "cancelled";
                    break;
                }

                checkedKeys.Add((kv.Key, ApplyTimings.Time(ref tm.DigestAfterTicks, () => digest(kv.Key)) == kv.Value));
            }
        }

        var bad = checkedKeys.Where(x => !x.Same).Select(x => pathOf(x.Key)).Distinct().ToList();
        int files = before.Select(kv => pathOf(kv.Key)).Distinct().Count();
        rep.ShaChecked = checkedKeys.Select(x => pathOf(x.Key)).Distinct().Count();
        tm.Files = files;
        rep.ShaMismatch = bad;
        ApplyTimings.Time(ref tm.JournalTicks, () =>
        {
            foreach ((string key, bool same) in checkedKeys)
            {
                if (same)
                {
                    jr.AddBatched(perTask
                        ? new JObject { { "type", "sha_verified" }, { "idx", (long)TaskOf(key) } }
                        : new JObject { { "type", "file_verified" }, { "path", key } });
                }
            }

            var end = new JObject
            {
                { "type", "end" },
                { "stopped", rep.Stopped },
                { "written_bytes", rep.MovedBytes },
                { "sha_mismatch", bad.Cast<object?>().ToList() },
            };
            if (deferred)
            {
                end["after_deferred"] = true;
            }

            jr.Add(end);
            jr.Close();
        });
        tm.JournalFlushes = jr.Flushes;
        return bad.Count > 0 && strict ? throw new ShaMismatchException(bad) : rep;
    }
}
