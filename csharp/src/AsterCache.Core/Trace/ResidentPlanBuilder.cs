using AsterCache.Core.Discovery;
using AsterCache.Core.Json;
using AsterCache.Core.Prefetch;

namespace AsterCache.Core.Trace;

public sealed record ResidentPlanConfigStamp(long Length, long MTimeFileTime);

public sealed record ResidentPlanFileInfo(ulong FileReference, long Length, long MTimeTicks, long MTimeFileTime, uint Attributes);

public sealed record ResidentPlanGameInput(
    string Name,
    IReadOnlyList<string> ExeNames,
    IReadOnlyList<string> LauncherNames,
    IReadOnlyList<string> UpdateProcessNames,
    string OriginRoot,
    IReadOnlyList<string> AllowedRoots,
    string Volume,
    IReadOnlyList<uint> DiskNumbers,
    long? LastPlayEndFileTime,
    string? RegisteredAntiCheat,
    string? DetectedAntiCheat,
    bool LegacyPrewarmEnabled,
    LoadPhaseSetFile? SetFile,
    IReadOnlyList<TraceEvent>? Rows,
    IReadOnlyDictionary<string, string?> HoldExclusions,
    long CapBytes,
    IReadOnlyList<TraceEvent>? PriorRows = null,
    long? PriorBuiltAtFileTime = null,
    string? PriorProblem = null);

public sealed record ResidentPlanInput(
    long Generation,
    string ServiceVersion,
    long StampedAtFileTime,
    long BuiltAtFileTime,
    ResidentPlanConfigStamp ConfigStamp,
    IReadOnlyList<ResidentPlanGameInput> Games,
    long MinFileBytes);

/// <summary>resident_plan.json의 순수 계산. 파일 정보와 앞 2바이트, 물리 배치는 호출자가 제공한다.</summary>
public static class ResidentPlanBuilder
{
    /// 상주 서비스가 받는 범위 오프셋의 정렬 단위 (rust/resident/src/plan.rs RANGE_ALIGN).
    private const long RangeAlign = 4096;

    /// 긴 목록을 처리하는 동안 등록 게임이 떴는지 확인하는 행 간격.
    private const int CancelCheckRows = 4096;

    public static JObject Build(
        ResidentPlanInput input,
        Func<string, ResidentPlanFileInfo?> fileInfo,
        Func<string, byte[]?> headBytes,
        Func<string, FileLayoutInfo?> layout,
        Func<ResidentPlanGameInput, string, bool>? fileAllowed = null,
        Func<bool>? cancelled = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(fileInfo);
        ArgumentNullException.ThrowIfNull(headBytes);
        ArgumentNullException.ThrowIfNull(layout);

        return new JObject
        {
            { "format", "astercache-resident-plan" },
            { "version", 2L },
            { "generation", input.Generation },
            { "service_version", input.ServiceVersion },
            { "stamped_at_filetime", input.StampedAtFileTime },
            { "built_at_filetime", input.BuiltAtFileTime },
            { "config_stamp", new JObject { { "length", input.ConfigStamp.Length }, { "mtime_filetime", input.ConfigStamp.MTimeFileTime } } },
            { "games", input.Games.Select(game => (object?)BuildGame(input, game, fileInfo, headBytes, layout, fileAllowed, cancelled)).ToList() },
        };
    }

    /// 주기 갱신은 기존 내용을 유지하고 stamped_at_filetime만 바꿉니다.
    public static JObject Stamp(JObject document, long stampedAtFileTime)
    {
        var copy = new JObject();
        foreach ((string key, object? value) in document)
        {
            copy.Add(key, value);
        }

        copy["stamped_at_filetime"] = stampedAtFileTime;
        return copy;
    }

    private static JObject BuildGame(
        ResidentPlanInput plan,
        ResidentPlanGameInput game,
        Func<string, ResidentPlanFileInfo?> fileInfo,
        Func<string, byte[]?> headBytes,
        Func<string, FileLayoutInfo?> layout,
        Func<ResidentPlanGameInput, string, bool>? fileAllowed,
        Func<bool>? cancelled)
    {
        CapabilityDecision trace = DecideBoth(CapabilityFeature.AutoTrace, game.RegisteredAntiCheat, game.DetectedAntiCheat);
        CapabilityDecision baseline = DecideBoth(CapabilityFeature.BaselineRead, game.RegisteredAntiCheat, game.DetectedAntiCheat);
        CapabilityDecision startTouch = DecideBoth(CapabilityFeature.ResidentStartTouch, game.RegisteredAntiCheat, game.DetectedAntiCheat);
        CapabilityDecision hold = DecideBoth(CapabilityFeature.ResidentHold, game.RegisteredAntiCheat, game.DetectedAntiCheat);
        List<TraceEvent>? rows = trace.Outcome == CapabilityOutcome.Allow && game.Rows is { Count: > 0 } ? [.. game.Rows] : null;
        (JObject? set, string? noSetReason) = BuildSet(plan, game, trace.Outcome == CapabilityOutcome.Allow, rows, fileInfo, headBytes, layout, fileAllowed, cancelled);

        bool idle = set is not null && baseline.Outcome == CapabilityOutcome.Allow && game.LegacyPrewarmEnabled;
        // 옛 예열 범위로 만든 집합은 쥐기용 제외 판정(캐시 없는 읽기, 순위 뒤 수정)을 거치지 않으므로 게임이 뜬 뒤에는 매핑하지 않습니다.
        bool learned = set is not null && Equals(set["source"], "load_phases");
        bool start = learned && startTouch.Outcome == CapabilityOutcome.Allow && baseline.Outcome == CapabilityOutcome.Allow && game.LegacyPrewarmEnabled;
        bool canHold = start && hold.Outcome == CapabilityOutcome.Allow;
        string idleReason = set is null ? noSetReason ?? "no set"
            : baseline.Outcome != CapabilityOutcome.Allow ? baseline.Reason
            : !game.LegacyPrewarmEnabled ? "game settings disable prewarm"
            : baseline.Reason;
        string startReason = set is null ? noSetReason ?? "no set"
            : !learned ? "set source is prior_ranges"
            : startTouch.Outcome != CapabilityOutcome.Allow ? startTouch.Reason
            : baseline.Outcome != CapabilityOutcome.Allow ? baseline.Reason
            : !game.LegacyPrewarmEnabled ? "game settings disable prewarm"
            : startTouch.Reason;
        string holdReason = hold.Outcome != CapabilityOutcome.Allow ? hold.Reason : startReason;

        var allow = new JObject
        {
            { "idle_warm", idle },
            { "start_touch", start },
            { "hold", canHold },
            { "trace", trace.Outcome == CapabilityOutcome.Allow },
        };
        var reasons = new JObject
        {
            { "idle_warm", idleReason },
            { "start_touch", startReason },
            { "hold", holdReason },
            { "trace", trace.Reason },
        };

        return new JObject
        {
            { "name", game.Name },
            { "exe_names", game.ExeNames.Cast<object?>().ToList() },
            { "launcher_names", game.LauncherNames.Cast<object?>().ToList() },
            { "update_process_names", game.UpdateProcessNames.Cast<object?>().ToList() },
            { "origin_root", game.OriginRoot },
            { "allowed_roots", game.AllowedRoots.Cast<object?>().ToList() },
            { "volume", game.Volume },
            { "disk_numbers", game.DiskNumbers.Select(n => (object?)(long)n).ToList() },
            { "last_play_end_filetime", game.LastPlayEndFileTime },
            { "allow", allow },
            { "allow_reasons", reasons },
            { "set", set },
            { "set_problem", set is null ? noSetReason ?? "no set" : null },
        };
    }

    private static (JObject? Set, string? Reason) BuildSet(
        ResidentPlanInput plan,
        ResidentPlanGameInput game,
        bool traceAllowed,
        IReadOnlyList<TraceEvent>? rows,
        Func<string, ResidentPlanFileInfo?> fileInfo,
        Func<string, byte[]?> headBytes,
        Func<string, FileLayoutInfo?> layout,
        Func<ResidentPlanGameInput, string, bool>? fileAllowed,
        Func<bool>? cancelled)
    {
        if (traceAllowed && game.SetFile is { Keys.Count: > 0 } source)
        {
            return rows is { Count: > 0 }
                ? BuildLoadPhaseSet(plan, game, source, rows, fileInfo, headBytes, layout, fileAllowed)
                : (null, "no set");
        }

        return game.PriorRows is { } priorRows
            ? BuildPriorRangeSet(plan, game, priorRows, fileInfo, headBytes, layout, fileAllowed, cancelled)
            : (null, game.PriorProblem ?? "no set");
    }

    private static (JObject? Set, string? Reason) BuildLoadPhaseSet(
        ResidentPlanInput plan,
        ResidentPlanGameInput game,
        LoadPhaseSetFile source,
        IReadOnlyList<TraceEvent> rows,
        Func<string, ResidentPlanFileInfo?> fileInfo,
        Func<string, byte[]?> headBytes,
        Func<string, FileLayoutInfo?> layout,
        Func<ResidentPlanGameInput, string, bool>? fileAllowed)
    {
        var metadata = new Dictionary<string, ResidentPlanFileInfo>(StringComparer.OrdinalIgnoreCase);
        var layouts = new Dictionary<string, FileLayoutInfo>(StringComparer.OrdinalIgnoreCase);
        var ranges = new List<ReadRange>();
        foreach (IGrouping<string, TraceEvent> group in rows.GroupBy(row => row.Path, StringComparer.OrdinalIgnoreCase))
        {
            string path = group.Key;
            if (!IsAllowed(game, path, fileAllowed)
                || !source.Files.TryGetValue(path, out LoadRefillFileStat saved)
                || !game.HoldExclusions.TryGetValue(path, out string? excluded) || excluded is not null
                || AntiCheat.IsProcessName(Path.GetFileName(path)))
            {
                continue;
            }

            ResidentPlanFileInfo? info = fileInfo(path);
            if (info is null || info.FileReference == 0 || FileHoldRules.IsSmall(info.Length, plan.MinFileBytes)
                || info.Length != saved.Size || info.MTimeTicks != saved.MTimeTicks
                || FileHoldRules.IsCompressed(info.Attributes) || FileHoldRules.IsSparse(info.Attributes))
            {
                continue;
            }

            if (!IsAllowed(game, path, fileAllowed))
            {
                continue;
            }

            byte[]? head = headBytes(path);
            if (head is not { Length: 2 } || FileHoldRules.IsExecutableImage(head))
            {
                continue;
            }

            if (!IsAllowed(game, path, fileAllowed))
            {
                continue;
            }

            FileLayoutInfo? placement = layout(path);
            if (placement is null || placement.ClusterBytes <= 0 || placement.Extents.Count == 0)
            {
                continue;
            }

            metadata[path] = info;
            layouts[path] = placement;
            foreach (TraceEvent row in group)
            {
                if (row.Offset >= 0 && row.Length > 0 && row.Offset < info.Length && row.Offset % 4096 == 0)
                {
                    long length = Math.Min(row.Length, info.Length - row.Offset);
                    if (length > 0)
                    {
                        ranges.Add(new ReadRange(path, row.Offset, length));
                    }
                }
            }
        }

        if (ranges.Count == 0 || game.CapBytes <= 0)
        {
            return (null, "no eligible ranges");
        }

        long capBytes = Math.Min(game.CapBytes, LoadPhaseRules.SetCapBytes);
        if (capBytes <= 0)
        {
            return (null, "no eligible ranges");
        }

        // 물리 위치는 순서를 정하는 데만 쓰고, 내보내는 범위는 겹침을 합친 4,096 정렬 범위 그대로 둡니다.
        List<ReadRange> unioned = UnionRanges(ranges);
        (List<ReadOp> physical, _) = Scheduler.Schedule(unioned, "physical", gapBytes: 0, layoutFn: path => layouts.GetValueOrDefault(path), fullFileRatio: 2);
        var selected = new List<ReadOp>();
        long bytes = 0;
        foreach (ReadOp op in InPhysicalOrder(unioned, physical))
        {
            long left = capBytes - bytes;
            if (left <= 0)
            {
                break;
            }

            long length = FitAligned(op.Length, left);
            if (length > 0)
            {
                selected.Add(op with { Length = length });
                bytes += length;
            }
        }

        if (selected.Count == 0)
        {
            return (null, "no eligible ranges");
        }

        return (BuildSetDocument("load_phases", source.BuiltAtUtc.UtcDateTime.ToFileTimeUtc(), (long)source.Plays, capBytes, bytes, selected, metadata), null);
    }

    private static (JObject? Set, string? Reason) BuildPriorRangeSet(
        ResidentPlanInput plan,
        ResidentPlanGameInput game,
        IReadOnlyList<TraceEvent> rows,
        Func<string, ResidentPlanFileInfo?> fileInfo,
        Func<string, byte[]?> headBytes,
        Func<string, FileLayoutInfo?> layout,
        Func<ResidentPlanGameInput, string, bool>? fileAllowed,
        Func<bool>? cancelled)
    {
        if (game.PriorBuiltAtFileTime is not { } builtAt)
        {
            return (null, game.PriorProblem ?? "prior range timestamp unavailable");
        }

        long capBytes = Math.Min(game.CapBytes, LoadPhaseRules.SetCapBytes);
        if (capBytes <= 0)
        {
            return (null, "no eligible ranges");
        }

        var metadata = new Dictionary<string, ResidentPlanFileInfo>(StringComparer.OrdinalIgnoreCase);
        var layouts = new Dictionary<string, FileLayoutInfo>(StringComparer.OrdinalIgnoreCase);
        var infoByPath = new Dictionary<string, ResidentPlanFileInfo?>(StringComparer.OrdinalIgnoreCase);
        var allowedByPath = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var covered = new Dictionary<string, List<(long Start, long End)>>(StringComparer.OrdinalIgnoreCase);
        var eligible = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        bool Allowed(string path)
        {
            if (!allowedByPath.TryGetValue(path, out bool allowed))
            {
                allowedByPath[path] = allowed = IsAllowed(game, path, fileAllowed);
            }

            return allowed;
        }

        ResidentPlanFileInfo? Info(string path)
        {
            if (!infoByPath.TryGetValue(path, out ResidentPlanFileInfo? info))
            {
                infoByPath[path] = info = fileInfo(path);
            }

            return info;
        }

        // 메타데이터만으로 되는 제외를 먼저 하고, 머리와 배치는 그 파일의 범위가 상한 안에 들 때 한 번만 읽습니다.
        bool Eligible(string path)
        {
            if (eligible.TryGetValue(path, out bool result))
            {
                return result;
            }

            // 쥐지 않는 출처라 작은 파일과 쥐기 판정(없으면 탈락)은 보지 않고, 제외 목록에 사유가 있는 가변 파일만 뺍니다.
            if (!IsAllowed(game, path, fileAllowed)
                || Info(path) is not { FileReference: > 0 } info
                || FileHoldRules.IsCompressed(info.Attributes)
                || FileHoldRules.IsSparse(info.Attributes)
                || (game.HoldExclusions.TryGetValue(path, out string? excluded) && excluded is not null)
                || AntiCheat.IsProcessName(Path.GetFileName(path))
                || !IsAllowed(game, path, fileAllowed))
            {
                eligible[path] = false;
                return false;
            }

            byte[]? head = headBytes(path);
            if (head is not { Length: 2 } || FileHoldRules.IsExecutableImage(head) || !IsAllowed(game, path, fileAllowed))
            {
                eligible[path] = false;
                return false;
            }

            FileLayoutInfo? placement = layout(path);
            if (placement is null || placement.ClusterBytes <= 0 || placement.Extents.Count == 0)
            {
                eligible[path] = false;
                return false;
            }

            metadata[path] = info;
            layouts[path] = placement;
            eligible[path] = true;
            return true;
        }

        // 저장 순서대로 상한까지만 채웁니다: 상한을 넘긴 뒤의 행은 보지 않습니다.
        var selected = new List<ReadRange>();
        long bytes = 0;
        int seen = 0;
        foreach (TraceEvent row in rows)
        {
            if (bytes >= capBytes)
            {
                break;
            }

            if (++seen % CancelCheckRows == 0 && cancelled?.Invoke() == true)
            {
                throw new OperationCanceledException();
            }

            string path = row.Path;
            if (row.Offset < 0 || row.Length <= 0 || row.Offset % RangeAlign != 0 || !Allowed(path)
                || Info(path) is not { FileReference: > 0 } info || info.Length <= 0 || row.Offset >= info.Length
                || !Eligible(path))
            {
                continue;
            }

            // 끝을 4,096 의 배수로 올려(파일 끝은 그대로) 겹침을 뺀 조각의 시작도 4,096 의 배수가 되게 합니다.
            long end = Math.Min(info.Length, AlignUp(row.Offset + Math.Min(row.Length, info.Length - row.Offset)));
            if (!covered.TryGetValue(path, out List<(long Start, long End)>? prior))
            {
                covered[path] = prior = [];
            }

            foreach ((long start, long stop) in AddUncovered(prior, row.Offset, end))
            {
                long left = capBytes - bytes;
                long length = FitAligned(stop - start, left);
                if (length <= 0)
                {
                    bytes = capBytes;
                    break;
                }

                selected.Add(new ReadRange(path, start, length));
                bytes += length;
            }
        }

        if (selected.Count == 0)
        {
            return (null, "no eligible ranges");
        }

        (List<ReadOp> ordered, _) = Scheduler.Schedule(selected, "physical", gapBytes: 0, layoutFn: path => layouts.GetValueOrDefault(path), fullFileRatio: 2);
        return (BuildSetDocument("prior_ranges", builtAt, 0L, capBytes, bytes, InPhysicalOrder(selected, ordered), metadata), null);
    }

    /// [start, end) 가운데 covered(파일 하나의 시작 순으로 정렬된, 서로 겹치지도 닿지도 않는 구간 목록)에 아직 덮이지 않은 조각을 돌려주고 covered 에 합칩니다.
    /// 이분 검색으로 겹치는 구간만 보므로 행마다 앞선 범위 전체를 돌지 않습니다.
    // shortcut: 서로 떨어진 구간이 아주 많고 정렬 순서가 거꾸로 오면 삽입마다 목록을 밀어 O(n) 이 든다. 저장 순서가 대체로 오름차순이라 두지 않음, 시험 입력이 이를 넘으면 균형 트리로 바꿀 것.
    private static List<(long Start, long End)> AddUncovered(List<(long Start, long End)> covered, long start, long end)
    {
        int low = 0;
        int high = covered.Count;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (covered[mid].End >= start)
            {
                high = mid;
            }
            else
            {
                low = mid + 1;
            }
        }

        var pieces = new List<(long Start, long End)>();
        long cursor = start;
        long mergedStart = start;
        long mergedEnd = end;
        int next = low;
        while (next < covered.Count && covered[next].Start <= end)
        {
            (long coveredStart, long coveredEnd) = covered[next];
            if (coveredStart > cursor)
            {
                pieces.Add((cursor, Math.Min(coveredStart, end)));
            }

            cursor = Math.Max(cursor, coveredEnd);
            mergedStart = Math.Min(mergedStart, coveredStart);
            mergedEnd = Math.Max(mergedEnd, coveredEnd);
            next++;
        }

        if (cursor < end)
        {
            pieces.Add((cursor, end));
        }

        if (next == low)
        {
            covered.Insert(low, (mergedStart, mergedEnd));
        }
        else
        {
            covered[low] = (mergedStart, mergedEnd);
            covered.RemoveRange(low + 1, next - low - 1);
        }

        return pieces;
    }

    private static long AlignUp(long value) => (value + RangeAlign - 1) / RangeAlign * RangeAlign;

    /// 상한 left 안에 길이 length 를 넣습니다: 잘라야 하면 4,096 의 배수로 내려 자릅니다.
    private static long FitAligned(long length, long left) => length <= left ? length : left / RangeAlign * RangeAlign;

    /// 같은 파일의 겹치거나 닿는 범위를 하나로 합칩니다(파일은 처음 나온 순서).
    private static List<ReadRange> UnionRanges(IEnumerable<ReadRange> ranges)
    {
        var result = new List<ReadRange>();
        foreach (IGrouping<string, ReadRange> group in ranges.GroupBy(range => range.Path, StringComparer.OrdinalIgnoreCase))
        {
            long start = 0;
            long end = -1;
            foreach (ReadRange range in group.OrderBy(range => range.Offset))
            {
                if (end >= 0 && range.Offset <= end)
                {
                    end = Math.Max(end, range.Offset + range.Length);
                    continue;
                }

                if (end >= 0)
                {
                    result.Add(new ReadRange(group.Key, start, end - start));
                }

                start = range.Offset;
                end = range.Offset + range.Length;
            }

            if (end >= 0)
            {
                result.Add(new ReadRange(group.Key, start, end - start));
            }
        }

        return result;
    }

    /// 물리 순서(physical)는 범위를 정하지 않고 순서만 정합니다: 범위(서로 겹치지 않는 4,096 정렬 범위)마다 걸치는 물리 조각 가운데 가장 앞선 자리를 순위로 삼아 놓고,
    /// 이어서 나오는 같은 파일의 이어진 범위는 합칩니다. 클러스터 조각 경계(2 KiB 클러스터면 4,096 의 배수가 아닐 수 있음)에서 자른 조각은 내보내지 않습니다.
    private static List<ReadOp> InPhysicalOrder(IReadOnlyList<ReadRange> ranges, IReadOnlyList<ReadOp> physical)
    {
        var pieces = new Dictionary<string, List<(long Start, long End, int Index)>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < physical.Count; i++)
        {
            if (!pieces.TryGetValue(physical[i].Path, out List<(long Start, long End, int Index)>? list))
            {
                pieces[physical[i].Path] = list = [];
            }

            list.Add((physical[i].Offset, physical[i].Offset + physical[i].Length, i));
        }

        foreach (List<(long Start, long End, int Index)> list in pieces.Values)
        {
            list.Sort();
        }

        var ranked = new List<(int Rank, int Order, ReadRange Range)>(ranges.Count);
        for (int order = 0; order < ranges.Count; order++)
        {
            ReadRange range = ranges[order];
            long end = range.Offset + range.Length;
            int rank = int.MaxValue;
            if (pieces.TryGetValue(range.Path, out List<(long Start, long End, int Index)>? list))
            {
                int low = 0;
                int high = list.Count;
                while (low < high)
                {
                    int mid = (low + high) / 2;
                    if (list[mid].End > range.Offset)
                    {
                        high = mid;
                    }
                    else
                    {
                        low = mid + 1;
                    }
                }

                for (int k = low; k < list.Count && list[k].Start < end; k++)
                {
                    rank = Math.Min(rank, list[k].Index);
                }
            }

            ranked.Add((rank, order, range));
        }

        ranked.Sort((left, right) => left.Rank != right.Rank ? left.Rank.CompareTo(right.Rank) : left.Order.CompareTo(right.Order));
        var result = new List<ReadOp>(ranked.Count);
        foreach ((_, _, ReadRange range) in ranked)
        {
            if (result.Count > 0 && string.Equals(result[^1].Path, range.Path, StringComparison.OrdinalIgnoreCase) && result[^1].Offset + result[^1].Length == range.Offset)
            {
                result[^1] = result[^1] with { Length = result[^1].Length + range.Length };
            }
            else
            {
                result.Add(new ReadOp(range.Path, range.Offset, range.Length));
            }
        }

        return result;
    }

    private static JObject BuildSetDocument(string source, long builtAt, long plays, long capBytes, long bytes, IReadOnlyList<ReadOp> ordered,
        IReadOnlyDictionary<string, ResidentPlanFileInfo> metadata)
    {
        string[] files = [.. ordered.Select(op => op.Path).Distinct(StringComparer.OrdinalIgnoreCase)];
        Dictionary<string, int> indexes = files.Select((path, index) => (path, index)).ToDictionary(x => x.path, x => x.index, StringComparer.OrdinalIgnoreCase);
        var fileRows = files.Select(path =>
        {
            ResidentPlanFileInfo info = metadata[path];
            string reference = "0x" + info.FileReference.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
            return (object?)new JObject
            {
                { "path", path },
                { "file_ref", reference },
                { "length", info.Length },
                { "mtime_filetime", info.MTimeFileTime },
            };
        }).ToList();
        List<object?> rangeRows = ordered.Select(op => (object?)new List<object?> { (long)indexes[op.Path], op.Offset, op.Length }).ToList();
        return new JObject
        {
            { "source", source },
            { "built_at_filetime", builtAt },
            { "plays", plays },
            { "cap_bytes", capBytes },
            { "bytes", bytes },
            { "files", fileRows },
            { "ranges", rangeRows },
        };
    }

    private static bool IsAllowed(ResidentPlanGameInput game, string path, Func<ResidentPlanGameInput, string, bool>? fileAllowed) =>
        fileAllowed?.Invoke(game, path) ?? true;

    private static CapabilityDecision DecideBoth(CapabilityFeature feature, string? registered, string? detected)
    {
        CapabilityDecision first = Capabilities.Decide(feature, registered);
        if (first.Outcome != CapabilityOutcome.Allow)
        {
            return first;
        }

        CapabilityDecision second = Capabilities.Decide(feature, detected);
        return second.Outcome == CapabilityOutcome.Allow ? first : second;
    }
}
