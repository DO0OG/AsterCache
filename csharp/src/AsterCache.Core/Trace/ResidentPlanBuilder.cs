using AsterCache.Core.Discovery;
using AsterCache.Core.Json;
using AsterCache.Core.Prefetch;

namespace AsterCache.Core.Trace;

public sealed record ResidentPlanConfigStamp(long Length, long MTimeFileTime);

/// ChangeTimeFileTime: 속성 전용 핸들에서 읽은 ChangeTime (FILETIME, 읽지 못했으면 null). 게임이 실행 중이 아닐 때만 예열하는 파일의 확인 값으로만 내보냅니다.
public sealed record ResidentPlanFileInfo(ulong FileReference, long Length, long MTimeTicks, long MTimeFileTime, uint Attributes, long? ChangeTimeFileTime = null);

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
    IReadOnlyDictionary<string, string?> HoldExclusions,
    long CapBytes,
    long TotalCapBytes,
    IReadOnlyList<TraceEvent>? PriorRows = null,
    long? PriorBuiltAtFileTime = null,
    string? PriorProblem = null,
    IReadOnlySet<string>? LiftOnlyPaths = null,
    IReadOnlyDictionary<string, string?>? IdleLiftExclusions = null,
    Action<LoadPhaseWaitFinal>? OnWaitFinal = null,
    IReadOnlyDictionary<string, string?>? WaitRankedExclusions = null,
    IReadOnlySet<string>? StaleMarkedPaths = null,
    RepeatCachedList? RepeatReads = null,
    IReadOnlyDictionary<string, string?>? RepeatExclusions = null);

public sealed record ResidentPlanInput(
    long Generation,
    string ServiceVersion,
    long StampedAtFileTime,
    long BuiltAtFileTime,
    ResidentPlanConfigStamp ConfigStamp,
    IReadOnlyList<ResidentPlanGameInput> Games,
    long MinFileBytes,
    int HoldFloorMib);

/// <summary>resident_plan.json의 순수 계산. 파일 정보와 앞 2바이트, 물리 배치는 호출자가 제공한다.
/// HoldExclusions 는 경로 → 뺄 사유 (null 이면 뺄 사유 없음, 목록에 없으면 뺌), LiftOnlyPaths 는 빼지 않고 예열 전용 (hold: false) 으로만 넣을 경로 (매핑 유지 판정을 만들 수 없거나 매핑을 유지하면 손해인 파일)입니다.
/// CapBytes 는 매핑을 유지하는 부분 (hold: true 파일의 범위) 의 상한, TotalCapBytes 는 예열 전용 부분까지 합친 전체 상한입니다.
/// WaitRankedExclusions 는 대기 시간 순위 후보에만 쓰는 HoldExclusions 입니다 (같은 모양, 없으면 HoldExclusions 를 그대로 씀): 낡은 변경 표시만으로는 후보를 제외하지 않습니다.
/// StaleMarkedPaths 는 낡은 변경 표시만 있어 이 예외로 후보가 된 경로입니다: 범위 목록 파일에 저장된 파일 ID 와 ChangeTime 이 둘 다 있고 지금 파일에서 새로 조회한 값과 같아야 쓰며, 하나라도 없거나 다르면 뺍니다.
/// IdleLiftExclusions 는 게임이 실행 중이 아닐 때만 예열하는 범위 (게임이 쓰는 파일을 게임이 실행 중이 아닐 때만 예열함, 계획 파일 set.idle_only) 에 넣을 수 있는 경로 → 뺄 사유 (null 이면 넣을 수 있음, 목록에 없으면 뺌) 이고, null 이면 그 범위를 만들지 않습니다.</summary>
public static partial class ResidentPlanBuilder
{
    /// 상주 서비스가 받는 범위 오프셋의 정렬 단위 (rust/resident/src/plan.rs RANGE_ALIGN).
    private const long RangeAlign = 4096;

    /// 긴 목록을 처리하는 동안 등록 게임이 실행됐는지 확인하는 행 간격.
    private const int CancelCheckRows = 4096;

    /// 등급이 다른 이웃 범위는 합치지 않으므로 범위 수가 늘 수 있어, 이를 넘으면 등급을 매기는 단위 (블록 수) 를 두 배씩 키웁니다 (한 파일 안의 같은 단위 묶음은 가장 높은 등급 하나로).
    private const int MaxGradedRanges = 16384;

    /// 등급 단위의 최대 (블록 수): 64 KiB × 16 = 1 MiB.
    private const int MaxGradeUnitBlocks = 16;

    private const int PlanVersion = 3;

    private readonly record struct GradedOp(ReadOp Op, int Grade);

    private readonly record struct PlannedMatchRange(string Path, long Offset, long Length, int Grade);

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
            { "version", (long)PlanVersion },
            { "generation", input.Generation },
            { "service_version", input.ServiceVersion },
            { "stamped_at_filetime", input.StampedAtFileTime },
            { "built_at_filetime", input.BuiltAtFileTime },
            { "config_stamp", new JObject { { "length", input.ConfigStamp.Length }, { "mtime_filetime", input.ConfigStamp.MTimeFileTime } } },
            { "limits", new JObject { { "hold_floor_mib", (long)input.HoldFloorMib } } },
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
        (JObject? set, string? noSetReason) = BuildSet(plan, game, trace.Outcome == CapabilityOutcome.Allow, fileInfo, headBytes, layout, fileAllowed, cancelled);
        if (set is not null && trace.Outcome == CapabilityOutcome.Allow && hold.Outcome == CapabilityOutcome.Allow && BuildRepeatOnly(game, fileInfo, fileAllowed, cancelled) is { } repeatOnly)
        {
            set.Add("repeat_only", repeatOnly);
        }


        bool idle = set is not null && baseline.Outcome == CapabilityOutcome.Allow && game.LegacyPrewarmEnabled;
        // 옛 예열 범위로 만든 범위 목록은 매핑 유지용 제외 판정(캐시 없는 읽기, 순위 뒤 수정)을 거치지 않으므로 게임이 실행된 뒤에는 매핑하지 않습니다.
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
        Func<string, ResidentPlanFileInfo?> fileInfo,
        Func<string, byte[]?> headBytes,
        Func<string, FileLayoutInfo?> layout,
        Func<ResidentPlanGameInput, string, bool>? fileAllowed,
        Func<bool>? cancelled)
    {
        // 첫 로딩 키도 플레이 전체 기록으로 고른 블록 (WaitRanked) 도 없으면 경기 블록이 있어도 기존 예열 후보 (prior_ranges) 를 그대로 둡니다: 경기 범위는 첫 로딩 범위가 있는 범위 목록에만 붙고, 없는 범위 목록이 기존 예열을 지우지 않게.
        if (traceAllowed && game.SetFile is { HasPlanCandidates: true } source)
        {
            bool useWait = source.WaitRanked is { Count: > 0 };
            (JObject? Set, string? Reason) built = BuildLoadPhaseSet(plan, game, source, useWait, fileInfo, headBytes, layout, fileAllowed, cancelled);
            if (built.Set is not null || !useWait)
            {
                return built;
            }

            // 대기 시간 순위의 후보가 검사에서 모두 빠졌으면 이전 방식의 범위 (첫 로딩 키가 있으면 그 범위, 없으면 기존 예열 범위) 로 내보냅니다.
            game.OnWaitFinal?.Invoke(new LoadPhaseWaitFinal(source.WaitRanked!.Count, 0, 0, 0, source.WaitSummary?.TotalScoreUs ?? 0, true));
            if (source.Keys.Count > 0)
            {
                return BuildLoadPhaseSet(plan, game, source, false, fileInfo, headBytes, layout, fileAllowed, cancelled);
            }
        }

        return game.PriorRows is { } priorRows
            ? BuildPriorRangeSet(plan, game, priorRows, fileInfo, headBytes, layout, fileAllowed, cancelled)
            : (null, game.PriorProblem ?? "no set");
    }

    /// 파일 하나의 판정: Path 는 같은 파일 (file_ref 가 같은 다른 경로 포함) 을 대표하는 경로, Info 는 지금 파일 정보, Hold 는 게임이 실행된 뒤 매핑을 유지해도 되는 파일인가 (거짓이면 예열 전용).
    private sealed record FileVerdict(string Path, ResidentPlanFileInfo Info, bool Hold);

    private static (JObject? Set, string? Reason) BuildLoadPhaseSet(
        ResidentPlanInput plan,
        ResidentPlanGameInput game,
        LoadPhaseSetFile source,
        bool waitRanked,
        Func<string, ResidentPlanFileInfo?> fileInfo,
        Func<string, byte[]?> headBytes,
        Func<string, FileLayoutInfo?> layout,
        Func<ResidentPlanGameInput, string, bool>? fileAllowed,
        Func<bool>? cancelled)
    {
        long totalCap = Math.Min(game.TotalCapBytes, LoadPhaseRules.TotalCapBytes);
        long holdCap = Math.Min(Math.Min(game.CapBytes, LoadPhaseRules.SetCapBytes), totalCap);
        if (totalCap <= 0)
        {
            return (null, "no eligible ranges");
        }

        // 1 단계: 가벼운 파일 정보만으로 파일을 가립니다. 뺄 것: 허용 뿌리·볼륨 밖, 범위 목록을 만든 때와 달라진 파일 (크기·수정 시각·범위 목록이 적은 파일 ID), 가변 파일, 압축 파일, 안티치트 구성요소.
        // 스파스·작은 파일·매핑을 유지하면 손해인 파일·매핑 유지 판정이 없는 파일은 빼지 않고 예열 전용 (hold: false) 으로 둡니다.
        var verdicts = new Dictionary<string, FileVerdict?>(StringComparer.OrdinalIgnoreCase);
        var byReference = new Dictionary<ulong, FileVerdict>();
        var holdOf = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase); // 대표 경로별 매핑 유지 여부: 같은 파일의 어느 경로든 예열 전용이면 예열 전용
        FileVerdict? Verdict(string path)
        {
            if (verdicts.TryGetValue(path, out FileVerdict? known))
            {
                return known;
            }

            FileVerdict? verdict = null;
            if (IsAllowed(game, path, fileAllowed)
                && source.Files.TryGetValue(path, out LoadRefillFileStat saved)
                && (waitRanked && game.WaitRankedExclusions is { } waitExclusions ? waitExclusions : game.HoldExclusions).TryGetValue(path, out string? excluded) && excluded is null
                && !AntiCheat.IsProcessName(Path.GetFileName(path))
                && fileInfo(path) is { FileReference: not 0 } info
                && info.Length == saved.Size && info.MTimeTicks == saved.MTimeTicks
                && (source.SavedFileReference(path) is not { } savedReference || savedReference == info.FileReference) // 범위 목록이 채택한 파일 세대의 ID 와 같은 파일만
                && (!(waitRanked && game.StaleMarkedPaths?.Contains(path) == true) || SameSavedGeneration(source, path, info)) // 낡은 표시만 있는 파일은 ID 와 ChangeTime 이 모두 저장돼 있고 같아야 함
                && !FileHoldRules.IsCompressed(info.Attributes)
                && IsAllowed(game, path, fileAllowed))
            {
                bool liftOnly = FileHoldRules.IsSmall(info.Length, plan.MinFileBytes) || FileHoldRules.IsSparse(info.Attributes) || game.LiftOnlyPaths?.Contains(path) == true;
                verdict = new FileVerdict(path, info, !liftOnly);
                // 같은 파일 (하드 링크 등 file_ref 가 같은 다른 경로) 은 처음 본 경로 하나로 합쳐 계획 파일의 files[] 에 한 번만 싣습니다.
                if (byReference.TryGetValue(info.FileReference, out FileVerdict? first))
                {
                    holdOf[first.Path] &= verdict.Hold;
                    verdict = first;
                }
                else
                {
                    byReference[info.FileReference] = verdict;
                    holdOf[path] = verdict.Hold;
                }
            }

            verdicts[path] = verdict;
            return verdict;
        }

        var candidates = new List<(string Path, long Block, double Score, FileVerdict File)>();
        var candidateBlocks = new HashSet<(string Path, long Block)>();
        int seen = 0;
        foreach (LoadPhaseCandidate candidate in source.Candidates(waitRanked))
        {
            if (++seen % CancelCheckRows == 0 && cancelled?.Invoke() == true)
            {
                throw new OperationCanceledException();
            }

            if (Verdict(candidate.Path) is { } file && candidate.Block >= 0 && candidate.Block * LoadBoundaries.Block < file.Info.Length
                && candidateBlocks.Add((file.Path, candidate.Block)))
            {
                candidates.Add((file.Path, candidate.Block, candidate.Score, file));
            }
        }

        // 2 단계: 점수 순 (같으면 구간·저장 순서) 으로 채웁니다. 매핑을 유지하는 부분이 먼저 차면 남은 자리는 예열 전용으로만 채웁니다.
        // 앞 2 바이트와 물리 배치는 담을 블록이 있는 파일에서만 한 번씩 읽습니다 (실행 이미지와 배치를 모르는 파일은 뺌).
        var metadata = new Dictionary<string, ResidentPlanFileInfo>(StringComparer.OrdinalIgnoreCase);
        var layouts = new Dictionary<string, FileLayoutInfo>(StringComparer.OrdinalIgnoreCase);
        var vetted = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Vetted(string path, FileVerdict file)
        {
            if (vetted.TryGetValue(path, out bool known))
            {
                return known;
            }

            bool ok = false;
            if (IsAllowed(game, path, fileAllowed) && headBytes(path) is { Length: 2 } head && !FileHoldRules.IsExecutableImage(head)
                && IsAllowed(game, path, fileAllowed) && layout(path) is { ClusterBytes: > 0, Extents.Count: > 0 } placement)
            {
                metadata[path] = file.Info;
                layouts[path] = placement;
                ok = true;
            }

            vetted[path] = ok;
            return ok;
        }

        var selected = new List<(string Path, long Block, long Length, double Score)>();
        long bytes = 0;
        long holdBytes = 0;
        foreach ((string path, long block, double score, FileVerdict file) in candidates.OrderByDescending(c => c.Score))
        {
            if (bytes >= totalCap)
            {
                break;
            }

            long length = Math.Min(LoadBoundaries.Block, file.Info.Length - (block * LoadBoundaries.Block));
            bool holdable = holdOf[file.Path];
            if (bytes + length > totalCap || (holdable && holdBytes + length > holdCap) || !Vetted(path, file))
            {
                continue;
            }

            selected.Add((path, block, length, score));
            bytes += length;
            holdBytes += holdable ? length : 0;
        }

        // 3 단계: 채운 순서의 바이트 8분위로 등급을 매기고 (앞이 7), 같은 파일·같은 등급의 이어진 블록만 범위로 합칩니다.
        // 범위가 너무 많아지면 등급 단위를 키워 (한 파일의 같은 단위 묶음은 가장 높은 등급 하나) 범위 수를 제한합니다.
        // 플레이 전체 기록의 대기 시간 순위 (WaitRanked) 로 고른 후보는 점수순으로 채운 누적 바이트의 세 구간으로 등급을 매깁니다 (LoadPhaseWaitRank.GradeOf).
        // 저장된 후보는 상한보다 많아서 (LoadPhaseWaitRank.StoreFactor) 위의 검사에서 빠진 만큼은 뒤의 후보가 채웁니다.
        int[] grades = new int[selected.Count];
        long before = 0;
        for (int i = 0; i < selected.Count; i++)
        {
            grades[i] = waitRanked ? LoadPhaseWaitRank.GradeOf(before) : GradeOf(before, bytes);
            before += selected[i].Length;
        }

        // 대기 시간 순위의 후보는 범위 수가 상한을 넘을 때 등급 단위 키우기 대신, 이어진 블록을 범위로 묶고 틈이 작은 이웃부터 틈을 메워 합칩니다 (WaitRankedRangeFit).
        // 틈의 블록도 읽을 범위라서 합친 뒤 바이트 상한이나 매핑 유지 상한을 넘으면 점수가 낮은 범위부터 빼고, 남은 범위에 등급을 다시 매깁니다. 상한 안이면 아무것도 바꾸지 않습니다.
        List<(ReadRange Range, int Grade, double Score)> graded = [];
        if (waitRanked)
        {
            ThrowIfCancelled(cancelled);
            graded = GradedRanges(selected, grades, 1);
            ThrowIfCancelled(cancelled);
            if (graded.Count > MaxGradedRanges)
            {
                graded = WaitRankedRangeFit.Merge(selected, MaxGradedRanges, WaitRankedRangeFit.MaxGapBytes, cancelled);
                graded = DropLowestRanges(graded, MaxGradedRanges, totalCap, holdCap, path => holdOf.GetValueOrDefault(path), cancelled);
                graded = WaitRankedRangeFit.Regrade(graded, cancelled);
            }
        }
        else
        {
            for (int unit = 1; unit <= MaxGradeUnitBlocks; unit *= 2)
            {
                graded = GradedRanges(selected, grades, unit);
                if (graded.Count <= MaxGradedRanges)
                {
                    break;
                }
            }

            graded = DropLowestRanges(graded, MaxGradedRanges, long.MaxValue, long.MaxValue, _ => false, cancelled);
        }

        bytes = graded.Sum(range => range.Range.Length);

        List<ReadRange> ranges = [.. graded.Select(g => g.Range)];
        if (ranges.Count == 0)
        {
            return (null, "no eligible ranges"); // 경기 범위만으로는 범위 목록을 만들지 않음 (첫 로딩 범위가 없는 범위 목록이 기존 예열을 대신하지 않게)
        }

        if (waitRanked)
        {
            // 범위를 합치거나 뺀 뒤의 최종 목록에 실제로 남은 후보 블록의 수·점수와 메운 틈의 바이트를 다시 셈
            (long keptBlocks, _, double keptScore, long filledGapBytes) = WaitRankedRangeFit.Covered(selected, graded, cancelled);
            game.OnWaitFinal?.Invoke(new LoadPhaseWaitFinal(source.WaitRanked!.Count, keptBlocks, bytes, keptScore, source.WaitSummary?.TotalScoreUs ?? 0, false, filledGapBytes));
        }

        Dictionary<string, List<ReadRange>> rangesByPath = ranges.GroupBy(range => range.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.OrderBy(range => range.Offset).ToList(), StringComparer.OrdinalIgnoreCase);
        int matchEntryCap = Math.Max(0, MaxGradedRanges - graded.Count);
        long matchByteCap = Math.Min(LoadPhaseRules.MatchCapBytes, Math.Max(0, totalCap - bytes));
        var matchSelections = new List<List<(string Path, long Offset, long Length)>>();
        long matchBytes = 0;
        int matchPieceCount = 0;
        // 대기 시간 순위로 고른 후보는 경기 중 읽기까지 이미 점수에 포함하므로 경기 범위를 따로 더하지 않습니다.
        if (!waitRanked && source.MatchBlocks is { Count: > 0 } matchCandidates && matchEntryCap > 0 && matchByteCap > 0)
        {
            int checkedMatch = 0;
            var seenMatchBlocks = new HashSet<(string Path, long Block)>();
            foreach (LoadPhaseMatchBlock candidate in matchCandidates)
            {
                if (++checkedMatch % CancelCheckRows == 0 && cancelled?.Invoke() == true)
                {
                    throw new OperationCanceledException();
                }

                if (Verdict(candidate.Path) is not { } file || candidate.Block < 0 || file.Info.Length <= 0
                    || candidate.Block > (file.Info.Length - 1) / LoadBoundaries.Block
                    || !Vetted(file.Path, file)
                    || !seenMatchBlocks.Add((file.Path, candidate.Block)))
                {
                    continue;
                }

                long offset = candidate.Block * LoadBoundaries.Block;
                long length = Math.Min(LoadBoundaries.Block, file.Info.Length - offset);
                List<(long Offset, long Length)> pieces = SubtractMatchOverlaps(offset, length, rangesByPath.GetValueOrDefault(file.Path));
                long candidateBytes = pieces.Sum(piece => piece.Length);
                if (pieces.Count == 0 || matchPieceCount + pieces.Count > matchEntryCap || matchBytes + candidateBytes > matchByteCap)
                {
                    continue;
                }

                matchSelections.Add([.. pieces.Select(piece => (file.Path, piece.Offset, piece.Length))]);
                matchBytes += candidateBytes;
                matchPieceCount += pieces.Count;
                metadata[file.Path] = file.Info;
            }
        }

        var matchRanges = new List<PlannedMatchRange>();
        long matchBefore = 0;
        foreach (List<(string Path, long Offset, long Length)> selection in matchSelections)
        {
            int grade = GradeOf(matchBefore, matchBytes);
            foreach ((string path, long offset, long length) in selection)
            {
                matchRanges.Add(new PlannedMatchRange(path, offset, length, grade));
                matchBefore += length;
            }
        }

        matchRanges = MergeMatchRanges(matchRanges);
        (List<ReadOp> physical, _) = Scheduler.Schedule(ranges, "physical", gapBytes: 0, layoutFn: path => layouts.GetValueOrDefault(path), fullFileRatio: 2);
        HashSet<string> holdPaths = new(graded.Select(g => g.Range.Path).Where(path => holdOf[path]), StringComparer.OrdinalIgnoreCase);
        // idle_only 의 중복 판정은 최종 일반·경기 범위에 남은 파일만 씀: 합친 뒤 빠진 파일이 검사 때 등록한 정보 때문에 제외되지 않게
        var finalPaths = new HashSet<string>(graded.Select(g => g.Range.Path).Concat(matchRanges.Select(range => range.Path)), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ResidentPlanFileInfo> keptMetadata = metadata.Where(item => finalPaths.Contains(item.Key)).ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
        // 게임이 실행 중이 아닐 때만 예열하는 범위: 첫 로딩·경기 중 로딩 구간 범위를 채우고 남는 양 안에서만 (범위 목록 전체 상한과 범위 수 상한을 같이 지킴). 기존 범위 목록의 파일과 겹치는 파일은 넣지 않음.
        JObject? idleOnly = BuildIdleOnly(game, source, Math.Min(LoadPhaseRules.IdleCapBytes, Math.Max(0, totalCap - bytes - matchBytes)), Math.Max(0, MaxGradedRanges - graded.Count - matchRanges.Count),
            keptMetadata, fileInfo, layout, fileAllowed, cancelled);
        return (BuildSetDocument("load_phases", source.BuiltAtUtc.UtcDateTime.ToFileTimeUtc(), (long)source.Plays, totalCap, bytes,
            InPhysicalOrder(ranges, physical, [.. graded.Select(g => g.Grade)]), metadata, holdPaths, matchRanges, idleOnly), null);
    }

    /// 계획 파일 set.idle_only: 게임이 제자리에서 고쳐 쓰는 파일의 반복된 블록을 우선순위 (플레이 수 → 읽기 지연 합) 순으로 byteCap·entryCap 까지 고르고, 파일 배치 순으로 정렬해 [파일 번호, 오프셋, 길이] 로 냅니다.
    /// 파일 확인 값 (ID·길이·수정 시각·ChangeTime) 은 속성 전용 핸들로 지금 파일에서 찍으며, 범위 목록을 만든 때의 파일 ID 와 다르거나 (새로 만들어진 파일) 기존 범위 목록에 든 파일, 압축·스파스 파일은 그 파일의 후보를 버립니다.
    /// 파일의 데이터는 읽지 않습니다: 후보는 학습 때 기록에서 이미 게임의 쓰기가 관측되고 캐시를 거치지 않는 읽기가 없는 파일로 한정했습니다 (실행 이미지는 쓰기가 관측되지 않아 들어오지 않음). 등록 게임이 실행 중이면 (cancelled) 파일을 조회하지 않고 이 항목을 비웁니다. 고를 블록이 없으면 null.
    private static JObject? BuildIdleOnly(
        ResidentPlanGameInput game,
        LoadPhaseSetFile source,
        long byteCap,
        int entryCap,
        IReadOnlyDictionary<string, ResidentPlanFileInfo> setFiles,
        Func<string, ResidentPlanFileInfo?> fileInfo,
        Func<string, FileLayoutInfo?> layout,
        Func<ResidentPlanGameInput, string, bool>? fileAllowed,
        Func<bool>? cancelled)
    {
        if (game.IdleLiftExclusions is not { } exclusions || source.IdleBlocks is not { Count: > 0 } blocks || source.IdleFileReferences is not { } savedReferences
            || byteCap < LoadBoundaries.Block || entryCap <= 0 || cancelled?.Invoke() == true)
        {
            return null;
        }

        var usedReferences = new HashSet<ulong>(setFiles.Values.Select(info => info.FileReference));
        var usable = new Dictionary<string, (ResidentPlanFileInfo Info, FileLayoutInfo Layout)?>(StringComparer.OrdinalIgnoreCase);
        (ResidentPlanFileInfo Info, FileLayoutInfo Layout)? Usable(string path)
        {
            if (usable.TryGetValue(path, out (ResidentPlanFileInfo Info, FileLayoutInfo Layout)? known))
            {
                return known;
            }

            (ResidentPlanFileInfo Info, FileLayoutInfo Layout)? verdict = null;
            if (exclusions.TryGetValue(path, out string? excluded) && excluded is null && !setFiles.ContainsKey(path)
                && savedReferences.TryGetValue(path, out ulong savedReference)
                && IsAllowed(game, path, fileAllowed) && !AntiCheat.IsProcessName(Path.GetFileName(path))
                && fileInfo(path) is { FileReference: not 0, Length: > 0 } info && info.FileReference == savedReference && usedReferences.Add(info.FileReference)
                && !FileHoldRules.IsCompressed(info.Attributes) && !FileHoldRules.IsSparse(info.Attributes)
                && IsAllowed(game, path, fileAllowed) && layout(path) is { ClusterBytes: > 0, Extents.Count: > 0 } placement)
            {
                verdict = (info, placement);
            }

            usable[path] = verdict;
            return verdict;
        }

        var selected = new List<(string Path, long Block, long Length)>();
        var chosen = new HashSet<(string Path, long Block)>(new BlockKeyComparer());
        long bytes = 0;
        int runs = 0; // 이어진 블록을 한 범위로 합친 뒤의 범위 수: 이웃 블록이 이미 골라져 있으면 늘지 않음
        foreach (LoadPhaseIdleBlock block in blocks.OrderByDescending(block => block.Plays).ThenByDescending(block => block.LatencyUs))
        {
            if (bytes >= byteCap)
            {
                break;
            }

            if (Usable(block.Path) is not { } file || block.Block * LoadBoundaries.Block >= file.Info.Length)
            {
                continue;
            }

            long length = Math.Min(LoadBoundaries.Block, file.Info.Length - (block.Block * LoadBoundaries.Block));
            int joined = (chosen.Contains((block.Path, block.Block - 1)) ? 1 : 0) + (chosen.Contains((block.Path, block.Block + 1)) ? 1 : 0);
            if (bytes + length > byteCap || runs + 1 - joined > entryCap || !chosen.Add((block.Path, block.Block)))
            {
                continue;
            }

            runs += 1 - joined;
            selected.Add((block.Path, block.Block, length));
            bytes += length;
        }

        if (selected.Count == 0)
        {
            return null;
        }

        // 같은 파일의 이어진 블록을 한 범위로 합친 뒤 물리 순서로 놓습니다 (등급은 쓰지 않아 모두 같음).
        var merged = new List<ReadRange>();
        foreach ((string path, long blockNumber, long length) in selected.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Block))
        {
            long offset = blockNumber * LoadBoundaries.Block;
            if (merged.Count > 0 && string.Equals(merged[^1].Path, path, StringComparison.OrdinalIgnoreCase) && merged[^1].Offset + merged[^1].Length == offset)
            {
                merged[^1] = merged[^1] with { Length = merged[^1].Length + length };
            }
            else
            {
                merged.Add(new ReadRange(path, offset, length));
            }
        }

        (List<ReadOp> physical, _) = Scheduler.Schedule(merged, "physical", gapBytes: 0, layoutFn: path => usable[path]!.Value.Layout, fullFileRatio: 2);
        List<GradedOp> ordered = InPhysicalOrder(merged, physical, new int[merged.Count]);
        string[] files = [.. ordered.Select(op => op.Op.Path).Distinct(StringComparer.OrdinalIgnoreCase)];
        Dictionary<string, int> indexes = files.Select((path, index) => (path, index)).ToDictionary(x => x.path, x => x.index, StringComparer.OrdinalIgnoreCase);
        return new JObject
        {
            {
                "files", files.Select(path =>
                {
                    ResidentPlanFileInfo info = usable[path]!.Value.Info;
                    var row = new JObject
                    {
                        { "path", path },
                        { "file_ref", "0x" + info.FileReference.ToString("x16", System.Globalization.CultureInfo.InvariantCulture) },
                        { "length", info.Length },
                        { "mtime_filetime", info.MTimeFileTime },
                        { "hold", false },
                    };
                    if (info.ChangeTimeFileTime is { } changeTime)
                    {
                        row.Add("change_time_filetime", changeTime); // 선택 필드: 상주 서비스가 열린 핸들의 ChangeTime 과 대조
                    }

                    return (object?)row;
                }).ToList()
            },
            { "ranges", ordered.Select(op => (object?)new List<object?> { (long)indexes[op.Op.Path], op.Op.Offset, op.Op.Length }).ToList() },
        };
    }

    private static List<(long Offset, long Length)> SubtractMatchOverlaps(long offset, long length, IReadOnlyList<ReadRange>? ranges)
    {
        var pieces = new List<(long Offset, long Length)> { (offset, length) };
        if (ranges is null || ranges.Count == 0)
        {
            return pieces;
        }

        long end = offset + length;
        int low = 0;
        int high = ranges.Count;
        while (low < high)
        {
            int middle = low + ((high - low) / 2);
            if (ranges[middle].Offset + ranges[middle].Length <= offset)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        for (int i = low; i < ranges.Count && ranges[i].Offset < end; i++)
        {
            ReadRange overlap = ranges[i];
            long overlapStart = Math.Max(offset, overlap.Offset);
            long overlapEnd = Math.Min(end, overlap.Offset + overlap.Length);
            var next = new List<(long Offset, long Length)>(pieces.Count + 1);
            foreach ((long start, long pieceLength) in pieces)
            {
                long pieceEnd = start + pieceLength;
                if (overlapStart >= pieceEnd || overlapEnd <= start)
                {
                    next.Add((start, pieceLength));
                    continue;
                }

                if (start < overlapStart)
                {
                    next.Add((start, overlapStart - start));
                }

                if (overlapEnd < pieceEnd)
                {
                    next.Add((overlapEnd, pieceEnd - overlapEnd));
                }
            }

            pieces = next;
            if (pieces.Count == 0)
            {
                break;
            }
        }

        return pieces;
    }

    private static List<PlannedMatchRange> MergeMatchRanges(IReadOnlyList<PlannedMatchRange> ranges)
    {
        var merged = new List<PlannedMatchRange>();
        foreach (PlannedMatchRange range in ranges.OrderBy(range => range.Path, StringComparer.OrdinalIgnoreCase).ThenBy(range => range.Offset))
        {
            if (merged.Count > 0 && merged[^1].Grade == range.Grade
                && string.Equals(merged[^1].Path, range.Path, StringComparison.OrdinalIgnoreCase)
                && merged[^1].Offset + merged[^1].Length == range.Offset)
            {
                merged[^1] = merged[^1] with { Length = merged[^1].Length + range.Length };
            }
            else
            {
                merged.Add(range);
            }
        }

        return merged;
    }

    /// 범위 수가 maxCount 를, 전체 바이트가 maxBytes 를, 매핑을 유지하는 파일 (holdable) 의 바이트가 maxHoldBytes 를 넘는 동안 점수가 낮은 범위부터 뺍니다 (점수가 같으면 등급이 낮은 것, 그다음 뒤에 있는 것).
    /// 넘은 제한을 줄이지 못하는 범위 (매핑 유지 바이트만 넘었는데 매핑을 유지하지 않는 파일의 범위) 는 빼지 않습니다. 모두 안에 들면 그대로 돌려줍니다.
    private static List<(ReadRange Range, int Grade, double Score)> DropLowestRanges(List<(ReadRange Range, int Grade, double Score)> graded, int maxCount,
        long maxBytes, long maxHoldBytes, Func<string, bool> holdable, Func<bool>? cancelled)
    {
        long bytes = graded.Sum(range => range.Range.Length);
        long holdBytes = graded.Where(range => holdable(range.Range.Path)).Sum(range => range.Range.Length);
        int count = graded.Count;
        if (count <= maxCount && bytes <= maxBytes && holdBytes <= maxHoldBytes)
        {
            return graded;
        }

        ThrowIfCancelled(cancelled);

        var removed = new HashSet<int>();
        int checkedRanges = 0;
        foreach (int index in Enumerable.Range(0, graded.Count).OrderBy(i => graded[i].Score).ThenBy(i => graded[i].Grade).ThenByDescending(i => i))
        {
            if (++checkedRanges % CancelCheckRows == 0)
            {
                ThrowIfCancelled(cancelled);
            }

            (ReadRange range, _, _) = graded[index];
            bool hold = holdable(range.Path);
            bool helps = count > maxCount || bytes > maxBytes || (holdBytes > maxHoldBytes && hold);
            if (!helps)
            {
                if (count <= maxCount && bytes <= maxBytes && holdBytes <= maxHoldBytes)
                {
                    break;
                }

                continue;
            }

            removed.Add(index);
            count--;
            bytes -= range.Length;
            holdBytes -= hold ? range.Length : 0;
        }

        ThrowIfCancelled(cancelled);
        return [.. graded.Where((_, index) => !removed.Contains(index))];
    }

    // FILETIME 으로 바꿀 수 있는 가장 이른 시각 (1601-01-01) 의 DateTime 틱
    private static readonly long FileTimeEpochTicks = DateTime.FromFileTimeUtc(0).Ticks;

    private static void ThrowIfCancelled(Func<bool>? cancelled)
    {
        if (cancelled?.Invoke() == true)
        {
            throw new OperationCanceledException();
        }
    }

    /// 범위 목록 파일에 저장된 파일 ID 와 ChangeTime 이 둘 다 있고 지금 파일에서 새로 조회한 값과 같은가 (ChangeTime 은 저장은 UTC 틱, 조회는 FILETIME).
    private static bool SameSavedGeneration(LoadPhaseSetFile source, string path, ResidentPlanFileInfo info) =>
        source.SavedFileReference(path) is { } savedReference && savedReference == info.FileReference
        && source.SavedChangeTime(path) is { } savedTicks && savedTicks >= FileTimeEpochTicks && savedTicks <= DateTime.MaxValue.Ticks
        && info.ChangeTimeFileTime is { } current && new DateTime(savedTicks, DateTimeKind.Utc).ToFileTimeUtc() == current;

    /// 앞에서 before 바이트를 채운 뒤 들어가는 블록의 등급: 전체 total 바이트를 8등분해 앞 8분의 1 이 7, 마지막 8분의 1 이 0 입니다.
    private static int GradeOf(long before, long total) =>
        LoadPhaseRules.GradeCount - 1 - (int)Math.Min(LoadPhaseRules.GradeCount - 1, before * LoadPhaseRules.GradeCount / total);

    /// 블록을 파일별로 모아 같은 파일·같은 등급의 이어진 블록을 한 범위로 합칩니다. unit 이 1 보다 크면 같은 단위 (unit 블록) 묶음 안의 블록은 가장 높은 등급 하나를 함께 씁니다.
    private static List<(ReadRange Range, int Grade, double Score)> GradedRanges(IReadOnlyList<(string Path, long Block, long Length, double Score)> selected, int[] grades, int unit)
    {
        var result = new List<(ReadRange Range, int Grade, double Score)>();
        foreach (IGrouping<string, int> file in Enumerable.Range(0, selected.Count).GroupBy(i => selected[i].Path, StringComparer.OrdinalIgnoreCase))
        {
            int[] order = [.. file.OrderBy(i => selected[i].Block)];
            Dictionary<long, int>? best = unit > 1
                ? order.GroupBy(i => selected[i].Block / unit).ToDictionary(g => g.Key, g => g.Max(i => grades[i]))
                : null;
            long start = 0;
            long length = 0;
            long lastBlock = -2;
            int grade = 0;
            double score = double.PositiveInfinity;
            foreach (int i in order)
            {
                int blockGrade = best is null ? grades[i] : best[selected[i].Block / unit];
                if (length > 0 && selected[i].Block == lastBlock + 1 && blockGrade == grade)
                {
                    length += selected[i].Length;
                    score = Math.Min(score, selected[i].Score);
                }
                else
                {
                    if (length > 0)
                    {
                        result.Add((new ReadRange(file.Key, start, length), grade, score));
                    }

                    (start, length, grade, score) = (selected[i].Block * LoadBoundaries.Block, selected[i].Length, blockGrade, selected[i].Score);
                }

                lastBlock = selected[i].Block;
            }

            if (length > 0)
            {
                result.Add((new ReadRange(file.Key, start, length), grade, score));
            }
        }

        return result;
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

        // 모든 파일이 예열 전용이라 매핑을 유지하는 부분이 없고 전체 상한만 씁니다.
        long capBytes = Math.Min(game.TotalCapBytes, LoadPhaseRules.TotalCapBytes);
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

        // 메타데이터만으로 되는 제외를 먼저 하고, 헤더와 배치는 그 파일의 범위가 상한 안에 들 때 한 번만 읽습니다.
        bool Eligible(string path)
        {
            if (eligible.TryGetValue(path, out bool result))
            {
                return result;
            }

            // 매핑을 유지하지 않는 출처라 작은 파일과 매핑 유지 판정(없으면 탈락)은 보지 않고, 제외 목록에 사유가 있는 가변 파일만 뺍니다.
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
        bool cannotFitNextRange = false;
        int seen = 0;
        foreach (TraceEvent row in rows)
        {
            if (bytes >= capBytes || cannotFitNextRange)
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

            // 끝을 4,096 의 배수로 올림해(파일 끝은 그대로) 겹침을 뺀 조각의 시작도 4,096 의 배수가 되게 합니다.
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
                    cannotFitNextRange = true;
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

        // 등급은 저장 순서의 바이트 8분위 (앞이 7): 8분위 경계에 걸친 범위는 4,096 정렬 자리에서 나눕니다.
        (List<ReadRange> split, int[] grades) = GradeByStorageOrder(selected, bytes);
        List<GradedOp> final;
        while (true)
        {
            (List<ReadOp> ordered, _) = Scheduler.Schedule(split, "physical", gapBytes: 0, layoutFn: path => layouts.GetValueOrDefault(path), fullFileRatio: 2);
            final = InPhysicalOrder(split, ordered, grades);
            if (final.Count <= MaxGradedRanges || split.Count <= 1)
            {
                break;
            }

            // 이웃을 합친 뒤에도 범위가 상한을 넘으면 저장 순서의 꼬리 (등급이 가장 낮은 쪽) 를 넘친 비율만큼 덜어 내고 다시 합칩니다.
            int keep = Math.Clamp((int)((long)split.Count * MaxGradedRanges / final.Count), 1, split.Count - 1);
            split = split.GetRange(0, keep);
            grades = grades[..keep];
            bytes = split.Sum(range => range.Length);
        }

        return (BuildSetDocument("prior_ranges", builtAt, 0L, capBytes, bytes, final, metadata, new HashSet<string>()), null);
    }

    /// 저장 순서로 놓인 범위를 8분위 경계 (전체 바이트의 k/8, 범위 안에서는 4,096 의 배수로 내림) 에서 나누고 조각마다 등급을 돌려줍니다.
    private static (List<ReadRange> Split, int[] Grades) GradeByStorageOrder(IReadOnlyList<ReadRange> selected, long total)
    {
        var split = new List<ReadRange>(selected.Count);
        var grades = new List<int>(selected.Count);
        long before = 0;
        foreach (ReadRange range in selected)
        {
            long start = 0;
            while (start < range.Length)
            {
                int grade = GradeOf(before + start, total);
                long next = range.Length;
                if (grade > 0)
                {
                    // 이 등급이 끝나는 바이트 위치 (등급 g 는 전체의 (7 - g + 1)/8 지점까지): 4,096 의 배수로 내림
                    long edge = total * (LoadPhaseRules.GradeCount - grade) / LoadPhaseRules.GradeCount;
                    next = Math.Min(range.Length, Math.Max((edge - before) / RangeAlign * RangeAlign, start + RangeAlign)); // 범위 안의 자름 자리도 4,096 의 배수
                }

                split.Add(new ReadRange(range.Path, range.Offset + start, next - start));
                grades.Add(grade);
                start = next;
            }

            before += range.Length;
        }

        return (split, [.. grades]);
    }

    /// [start, end) 가운데 covered(파일 하나의 시작 순으로 정렬된, 서로 겹치지도 닿지도 않는 구간 목록)에 아직 포함되지 않은 조각을 돌려주고 covered 에 합칩니다.
    /// 이분 검색으로 겹치는 구간만 보므로 행마다 앞선 범위 전체를 돌지 않습니다.
    // shortcut: 서로 떨어진 구간이 아주 많고 정렬 순서가 거꾸로 오면 삽입마다 목록을 밀어 O(n) 이 든다. 저장 순서가 대체로 오름차순이라 두지 않음, 테스트 입력이 이를 넘으면 균형 트리로 바꿀 것.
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

    /// 물리 순서(physical)는 범위를 정하지 않고 순서만 정합니다: 범위(서로 겹치지 않는 4,096 정렬 범위)마다 걸치는 물리 조각 가운데 가장 앞선 자리를 순위로 삼아 놓고,
    /// 이어서 나오는 같은 파일·같은 등급의 이어진 범위는 합칩니다 (등급이 다른 이웃은 합치지 않음). 클러스터 조각 경계(2 KiB 클러스터면 4,096 의 배수가 아닐 수 있음)에서 자른 조각은 내보내지 않습니다.
    private static List<GradedOp> InPhysicalOrder(IReadOnlyList<ReadRange> ranges, IReadOnlyList<ReadOp> physical, IReadOnlyList<int> grades)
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

        var ranked = new List<(int Rank, int Order, ReadRange Range, int Grade)>(ranges.Count);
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

            ranked.Add((rank, order, range, grades[order]));
        }

        // 같은 물리 조각에 걸친 범위는 같은 파일의 이어진 자리이므로 파일 오프셋 순으로 놓습니다 (저장 순서가 거꾸로여도 이어진 범위가 합쳐지게).
        ranked.Sort((left, right) => left.Rank != right.Rank ? left.Rank.CompareTo(right.Rank)
            : string.Equals(left.Range.Path, right.Range.Path, StringComparison.OrdinalIgnoreCase) && left.Range.Offset != right.Range.Offset ? left.Range.Offset.CompareTo(right.Range.Offset)
            : left.Order.CompareTo(right.Order));
        var result = new List<GradedOp>(ranked.Count);
        foreach ((_, _, ReadRange range, int grade) in ranked)
        {
            if (result.Count > 0 && result[^1].Grade == grade && string.Equals(result[^1].Op.Path, range.Path, StringComparison.OrdinalIgnoreCase) && result[^1].Op.Offset + result[^1].Op.Length == range.Offset)
            {
                result[^1] = result[^1] with { Op = result[^1].Op with { Length = result[^1].Op.Length + range.Length } };
            }
            else
            {
                result.Add(new GradedOp(new ReadOp(range.Path, range.Offset, range.Length), grade));
            }
        }

        return result;
    }

    private static JObject BuildSetDocument(string source, long builtAt, long plays, long capBytes, long bytes, IReadOnlyList<GradedOp> ordered,
        IReadOnlyDictionary<string, ResidentPlanFileInfo> metadata, IReadOnlySet<string> holdPaths, IReadOnlyList<PlannedMatchRange>? matchRanges = null, JObject? idleOnly = null)
    {
        string[] rangeFiles = [.. ordered.Select(op => op.Op.Path).Distinct(StringComparer.OrdinalIgnoreCase)];
        var rangeFileSet = new HashSet<string>(rangeFiles, StringComparer.OrdinalIgnoreCase);
        string[] matchOnlyFiles = [.. (matchRanges ?? []).Select(range => range.Path).Where(path => !rangeFileSet.Contains(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
        string[] files = [.. rangeFiles, .. matchOnlyFiles];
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
                { "hold", holdPaths.Contains(path) },
            };
        }).ToList();
        List<object?> rangeRows = ordered.Select(op => (object?)new List<object?> { (long)indexes[op.Op.Path], op.Op.Offset, op.Op.Length, (long)op.Grade }).ToList();
        var set = new JObject
        {
            { "source", source },
            { "built_at_filetime", builtAt },
            { "plays", plays },
            { "cap_bytes", capBytes },
            { "bytes", bytes },
            { "files", fileRows },
            { "ranges", rangeRows },
        };
        if (matchRanges is { Count: > 0 })
        {
            List<object?> matchRows = matchRanges.OrderBy(range => indexes[range.Path]).ThenBy(range => range.Offset)
                .Select(range => (object?)new List<object?> { (long)indexes[range.Path], range.Offset, range.Length, (long)range.Grade }).ToList();
            set.Add("match_ranges", matchRows);
        }

        if (idleOnly is not null)
        {
            set.Add("idle_only", idleOnly);
        }

        return set;
    }

    private sealed class BlockKeyComparer : IEqualityComparer<(string Path, long Block)>
    {
        public bool Equals((string Path, long Block) left, (string Path, long Block) right) =>
            left.Block == right.Block && string.Equals(left.Path, right.Path, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Path, long Block) value) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(value.Path), value.Block);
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
