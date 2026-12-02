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
    long CapBytes);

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
    public static JObject Build(
        ResidentPlanInput input,
        Func<string, ResidentPlanFileInfo?> fileInfo,
        Func<string, byte[]?> headBytes,
        Func<string, FileLayoutInfo?> layout)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(fileInfo);
        ArgumentNullException.ThrowIfNull(headBytes);
        ArgumentNullException.ThrowIfNull(layout);

        return new JObject
        {
            { "format", "astercache-resident-plan" },
            { "version", 1L },
            { "generation", input.Generation },
            { "service_version", input.ServiceVersion },
            { "stamped_at_filetime", input.StampedAtFileTime },
            { "built_at_filetime", input.BuiltAtFileTime },
            { "config_stamp", new JObject { { "length", input.ConfigStamp.Length }, { "mtime_filetime", input.ConfigStamp.MTimeFileTime } } },
            { "games", input.Games.Select(game => (object?)BuildGame(input, game, fileInfo, headBytes, layout)).ToList() },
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
        Func<string, FileLayoutInfo?> layout)
    {
        CapabilityDecision trace = DecideBoth(CapabilityFeature.Trace, game.RegisteredAntiCheat, game.DetectedAntiCheat);
        CapabilityDecision baseline = DecideBoth(CapabilityFeature.BaselineRead, game.RegisteredAntiCheat, game.DetectedAntiCheat);
        CapabilityDecision hold = DecideBoth(CapabilityFeature.Hold, game.RegisteredAntiCheat, game.DetectedAntiCheat);
        List<TraceEvent>? rows = trace.Outcome == CapabilityOutcome.Allow && game.Rows is { Count: > 0 } ? [.. game.Rows] : null;
        (JObject? set, string? noSetReason) = BuildSet(plan, game, rows, fileInfo, headBytes, layout);

        bool idle = set is not null && trace.Outcome == CapabilityOutcome.Allow && baseline.Outcome == CapabilityOutcome.Allow && game.LegacyPrewarmEnabled;
        bool start = idle;
        bool canHold = start && hold.Outcome == CapabilityOutcome.Allow;
        string idleReason = set is null ? noSetReason ?? "no set"
            : trace.Outcome != CapabilityOutcome.Allow ? trace.Reason
            : baseline.Outcome != CapabilityOutcome.Allow ? baseline.Reason
            : !game.LegacyPrewarmEnabled ? "game settings disable prewarm"
            : trace.Reason;
        string holdReason = hold.Outcome != CapabilityOutcome.Allow ? hold.Reason : idleReason;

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
            { "start_touch", idleReason },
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
        };
    }

    private static (JObject? Set, string? Reason) BuildSet(
        ResidentPlanInput plan,
        ResidentPlanGameInput game,
        IReadOnlyList<TraceEvent>? rows,
        Func<string, ResidentPlanFileInfo?> fileInfo,
        Func<string, byte[]?> headBytes,
        Func<string, FileLayoutInfo?> layout)
    {
        if (game.SetFile is not { Keys.Count: > 0 } source || rows is null)
        {
            return (null, "no set");
        }

        var metadata = new Dictionary<string, ResidentPlanFileInfo>(StringComparer.OrdinalIgnoreCase);
        var layouts = new Dictionary<string, FileLayoutInfo>(StringComparer.OrdinalIgnoreCase);
        var ranges = new List<ReadRange>();
        foreach (IGrouping<string, TraceEvent> group in rows.GroupBy(row => row.Path, StringComparer.OrdinalIgnoreCase))
        {
            string path = group.Key;
            if (!source.Files.TryGetValue(path, out LoadRefillFileStat saved)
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

            byte[]? head = headBytes(path);
            if (head is not { Length: 2 } || FileHoldRules.IsExecutableImage(head))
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

        (List<ReadOp> ordered, _) = Scheduler.Schedule(ranges, "physical", gapBytes: 0, layoutFn: path => layouts.GetValueOrDefault(path), fullFileRatio: 2);
        var selected = new List<ReadOp>();
        long bytes = 0;
        foreach (ReadOp op in ordered)
        {
            long left = capBytes - bytes;
            if (left <= 0)
            {
                break;
            }

            long length = Math.Min(left, op.Length);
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

        string[] files = [.. selected.Select(op => op.Path).Distinct(StringComparer.OrdinalIgnoreCase)];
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
        List<object?> rangeRows = selected.Select(op => (object?)new List<object?> { (long)indexes[op.Path], op.Offset, op.Length }).ToList();
        return (new JObject
        {
            { "built_at_filetime", source.BuiltAtUtc.UtcDateTime.ToFileTimeUtc() },
            { "plays", (long)source.Plays },
            { "cap_bytes", capBytes },
            { "bytes", bytes },
            { "files", fileRows },
            { "ranges", rangeRows },
        }, null);
    }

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
