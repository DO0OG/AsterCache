using System.Globalization;
using AsterCache.Core.Json;

namespace AsterCache.Core.Trace;

/// 구간 키 하나의 범위 목록: 블록은 (경로, 블록 번호, 점수, 구간 시작 뒤 처음 읽히는 초의 중앙값), Gaps 는 같은 키의 앞선 구간들에서 관측한 틈 (초, 오래된 순, 최근 GapObservations 개), Phases 는 배운 구간 수입니다.
/// WindowS: 이 키의 구간 창 (구간 시작부터 끝까지, 배운 구간의 중앙값, 실행 중 구간을 열어 두는 시간), MaxWsMib: 구간 안 게임 작업 집합 최댓값의 중앙값 (예산식의 게임이 더 가져갈 양, 모르면 null).
/// ResidentBlocks: 계획 파일 전용 블록 (LoadPhaseSetRule.FillByFrequency 로 고른 것: 한 번만 나온 블록과 스파스 파일의 블록도 들어 있음, 없으면 null). 기존 소비자는 Blocks 만 봅니다.
public sealed record LoadPhaseKeySet(string Key, IReadOnlyList<(string Path, long Block, double Score, double TauS)> Blocks, IReadOnlyList<double> Gaps, int Phases, double? WindowS = null, double? MaxWsMib = null,
    IReadOnlyList<(string Path, long Block, double Score, double TauS)>? ResidentBlocks = null)
{
    /// "순서:실행 파일" 키의 순서 (읽을 수 없으면 큰 값).
    public int Order => int.TryParse(Key.AsSpan(0, Math.Max(0, Key.IndexOf(':', StringComparison.Ordinal))), NumberStyles.None, CultureInfo.InvariantCulture, out int order) ? order : int.MaxValue;

    public string Exe => Key[(Key.IndexOf(':', StringComparison.Ordinal) + 1)..];
}

/// 계획 파일의 후보 블록 하나: Score 는 범위 목록 파일에 저장된 점수입니다.
public readonly record struct LoadPhaseCandidate(string Path, long Block, double Score);

/// 게임 하나의 구간별 범위 목록 파일의 내용. Files 는 범위 목록을 만들 때의 파일 크기·수정 시각이고 ChangeTimes 는 ChangeTime 입니다 (지금 파일과 다르면 그 파일의 블록은 읽을 때 제외됨).
/// FileReferences 는 범위 목록을 만들 때 채택한 파일 세대의 ID 입니다 (ID 나 ChangeTime 을 적지 않은 옛 파일은 저장한 표지만 대조합니다).
public sealed record LoadPhaseSetFile(
    DateTimeOffset BuiltAtUtc,
    IReadOnlyDictionary<string, LoadRefillFileStat> Files,
    IReadOnlyList<LoadPhaseKeySet> Keys,
    int Plays,
    int MatchPlays = 0,
    IReadOnlyList<LoadPhaseMatchBlock>? MatchBlocks = null,
    IReadOnlyDictionary<string, ulong>? FileReferences = null,
    IReadOnlyDictionary<string, long>? ChangeTimes = null,
    IReadOnlyList<LoadPhaseIdleBlock>? IdleBlocks = null,
    IReadOnlyDictionary<string, ulong>? IdleFileReferences = null,
    IReadOnlyList<LoadPhaseCandidate>? WaitRanked = null)
{
    /// 플레이 전체 기록의 디스크 대기 시간으로 고른 블록 (WaitRanked, 점수 순) 이 있는가: 있으면 첫 로딩 키가 없어도 계획 파일의 범위 후보가 됩니다.
    public bool HasPlanCandidates => Keys.Count > 0 || WaitRanked is { Count: > 0 };

    /// WaitRanked 를 고른 결과 요약. 범위 목록 파일에는 쓴 기록 수, 후보 블록 수, 후보 전체의 점수 합 (wait_summary) 만 저장하므로, 파일에서 읽은 것의 고른 블록 수와 점수 합은 저장된 목록에서 다시 셉니다.
    public LoadPhaseWaitSummary? WaitSummary { get; init; }

    /// WaitRanked 를 고른 규칙의 버전 (LoadPhaseWaitRank.RuleVersion, 파일의 선택 필드 wait_rule, WaitRanked 가 없거나 필드가 없으면 0).
    public int WaitRuleVersion { get; init; }

    /// 범위 목록을 만들 때 그 파일의 ID (없으면 null).
    public ulong? SavedFileReference(string path) => FileReferences is not null && FileReferences.TryGetValue(path, out ulong id) ? id : null;

    /// 범위 목록을 만들 때 그 파일의 ChangeTime (없으면 옛 범위 목록).
    public long? SavedChangeTime(string path) => ChangeTimes is not null && ChangeTimes.TryGetValue(path, out long ticks) ? ticks : null;

    /// 첫 로딩 키가 실제로 참조하는 파일 경로.
    public HashSet<string> FirstLoadPaths(Func<bool>? cancelled = null)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (LoadPhaseKeySet key in Keys)
        {
            CheckCancelled();
            foreach (var block in key.Blocks.Concat(key.ResidentBlocks ?? []))
            {
                CheckCancelled();
                paths.Add(block.Path);
            }
        }

        return paths;

        void CheckCancelled()
        {
            if (cancelled?.Invoke() == true)
            {
                throw new OperationCanceledException();
            }
        }
    }

    /// 첫 로딩 파일의 세대를 ChangeTime 까지 확인할 수 있는가.
    public bool HasFirstLoadChangeTimes(Func<bool>? cancelled = null)
    {
        foreach (string path in FirstLoadPaths(cancelled))
        {
            if (cancelled?.Invoke() == true)
            {
                throw new OperationCanceledException();
            }

            if (SavedChangeTime(path) is null)
            {
                return false;
            }
        }

        return true;
    }

    /// 구간 순서대로 이어 붙인 읽기 목록의 행: 키마다 처음 읽히는 순서 (연속한 블록은 한 행) 로 놓습니다. 지금 파일의 크기·수정 시각이 저장한 값과 다르거나 (current 가 null) 파일이 없으면 그 파일의 블록은 뺍니다.
    /// 저장한 ID 가 있는 파일은 지금 ID (currentFileReference) 가 같아야 하고, 지금 ID 를 알 수 없으면 뺍니다.
    public List<TraceEvent> Rows(Func<string, LoadRefillFileStat?> current, LoadPhaseKeySet? only = null, Func<string, ulong?>? currentFileReference = null)
    {
        var rows = new List<TraceEvent>();
        var seen = new HashSet<(string Path, long Block)>();
        var valid = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (LoadPhaseKeySet key in Keys.Where(k => only is null || k == only).OrderBy(k => k.Order))
        {
            var runs = new List<(string Path, long First, long Last, double Tau)>();
            foreach (IGrouping<string, (string Path, long Block, double Score, double TauS)> file in key.Blocks.GroupBy(b => b.Path, StringComparer.OrdinalIgnoreCase))
            {
                if (!valid.TryGetValue(file.Key, out bool ok))
                {
                    valid[file.Key] = ok = Files.TryGetValue(file.Key, out LoadRefillFileStat saved) && current(file.Key) is { } now && now == saved
                        && (SavedFileReference(file.Key) is not { } savedId || currentFileReference?.Invoke(file.Key) == savedId);
                }

                if (!ok)
                {
                    continue;
                }

                long size = Files[file.Key].Size;
                foreach ((string path, long block, _, double tau) in file.OrderBy(b => b.Block).Where(b => b.Block * LoadBoundaries.Block < size))
                {
                    if (!seen.Add((path.ToUpperInvariant(), block)))
                    {
                        continue; // 앞선 구간이 이미 담은 블록
                    }

                    if (runs.Count > 0 && runs[^1].Path.Equals(path, StringComparison.OrdinalIgnoreCase) && runs[^1].Last + 1 == block)
                    {
                        runs[^1] = (path, runs[^1].First, block, Math.Min(runs[^1].Tau, tau));
                    }
                    else
                    {
                        runs.Add((path, block, block, tau));
                    }
                }
            }

            foreach ((string path, long first, long last, double tau) in runs.OrderBy(r => r.Tau).ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.First))
            {
                long offset = first * LoadBoundaries.Block;
                rows.Add(new TraceEvent(path, offset, Math.Min((last + 1) * LoadBoundaries.Block, Files[path].Size) - offset, TMs: (long)(tau * 1000)));
            }
        }

        return rows;
    }

    /// 계획 파일의 후보 블록: 플레이 전체 기록으로 고른 블록 (WaitRanked) 이 있고 preferWaitRanked 이면 그것, 아니면 구간별 전용 블록 (ResidentBlocks, 없는 옛 파일은 Blocks) 가운데 중복은 가장 높은 점수로 한 번만 내보냅니다.
    /// 파일의 지금 상태 대조는 부르는 쪽이 합니다.
    public IEnumerable<LoadPhaseCandidate> Candidates(bool preferWaitRanked = true)
    {
        if (preferWaitRanked && WaitRanked is { Count: > 0 })
        {
            return WaitRanked;
        }

        var seen = new Dictionary<(string Path, long Block), int>();
        var candidates = new List<LoadPhaseCandidate>();
        foreach (LoadPhaseKeySet key in Keys.OrderBy(k => k.Order))
        {
            foreach ((string path, long block, double score, _) in key.ResidentBlocks ?? key.Blocks)
            {
                var identity = (path.ToUpperInvariant(), block);
                var candidate = new LoadPhaseCandidate(path, block, score);
                if (!seen.TryGetValue(identity, out int index))
                {
                    seen[identity] = candidates.Count;
                    candidates.Add(candidate);
                }
                else if (score > candidates[index].Score)
                {
                    candidates[index] = candidate;
                }
            }
        }

        return candidates;
    }

    /// 경기 범위만 갱신한 결과를 합치며 첫 로딩 키와 기존 파일 세대 표시는 그대로 둡니다.
    public LoadPhaseSetFile WithMatchRangesFrom(LoadPhaseSetFile update, Func<bool>? cancelled = null)
    {
        CheckCancelled();
        HashSet<string> firstLoadPaths = FirstLoadPaths(cancelled);
        var files = new Dictionary<string, LoadRefillFileStat>(StringComparer.OrdinalIgnoreCase);
        foreach ((string path, LoadRefillFileStat stat) in Files)
        {
            CheckCancelled();
            if (firstLoadPaths.Contains(path))
            {
                files[path] = stat;
            }
        }

        var references = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        if (FileReferences is not null)
        {
            foreach ((string path, ulong reference) in FileReferences)
            {
                CheckCancelled();
                if (firstLoadPaths.Contains(path))
                {
                    references[path] = reference;
                }
            }
        }

        var changeTimes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (ChangeTimes is not null)
        {
            foreach ((string path, long changeTime) in ChangeTimes)
            {
                CheckCancelled();
                if (firstLoadPaths.Contains(path))
                {
                    changeTimes[path] = changeTime;
                }
            }
        }
        // 갱신 결과의 파일을 이 파일에 들일 수 있는가: 첫 로딩 키가 쓰는 파일은 세대가 모두 같아야 하고, 그 밖의 파일은 갱신 결과의 세대 표시와 함께 들입니다.
        bool Adopt(string path)
        {
            if (!update.Files.TryGetValue(path, out LoadRefillFileStat stat))
            {
                return false;
            }

            if (firstLoadPaths.Contains(path))
            {
                if (!Files.TryGetValue(path, out LoadRefillFileStat saved))
                {
                    return false;
                }

                ulong? savedReference = SavedFileReference(path);
                ulong? updateReference = update.SavedFileReference(path);
                long? savedChangeTime = SavedChangeTime(path);
                long? updateChangeTime = update.SavedChangeTime(path);
                return saved == stat && savedReference is not null && updateReference is not null && savedReference == updateReference
                    && savedChangeTime is not null && updateChangeTime is not null && savedChangeTime == updateChangeTime;
            }

            files[path] = stat;
            _ = references.Remove(path);
            _ = changeTimes.Remove(path);
            if (update.SavedFileReference(path) is { } reference)
            {
                references[path] = reference;
            }

            if (update.SavedChangeTime(path) is { } changeTime)
            {
                changeTimes[path] = changeTime;
            }

            return true;
        }

        var matchBlocks = new List<LoadPhaseMatchBlock>();
        foreach (LoadPhaseMatchBlock block in update.MatchBlocks ?? [])
        {
            CheckCancelled();
            if (Adopt(block.Path))
            {
                matchBlocks.Add(block);
            }
        }

        var waitRanked = new List<LoadPhaseCandidate>();
        foreach (LoadPhaseCandidate candidate in update.WaitRanked ?? [])
        {
            CheckCancelled();
            if (Adopt(candidate.Path))
            {
                waitRanked.Add(candidate);
            }
        }

        CheckCancelled();
        return this with
        {
            Files = files,
            MatchPlays = update.MatchPlays,
            MatchBlocks = matchBlocks,
            FileReferences = references.Count == 0 ? null : references,
            ChangeTimes = changeTimes.Count == 0 ? null : changeTimes,
            WaitRanked = waitRanked.Count == 0 ? null : waitRanked,
            WaitSummary = update.WaitSummary is { } updated ? updated with { SelectedBlocks = waitRanked.Count, SelectedScoreUs = waitRanked.Sum(candidate => candidate.Score) } : null, // 들이지 못한 후보를 뺀 뒤의 고른 블록 수와 점수 합
            WaitRuleVersion = waitRanked.Count == 0 ? 0 : update.WaitRuleVersion,
        };

        void CheckCancelled()
        {
            if (cancelled?.Invoke() == true)
            {
                throw new OperationCanceledException();
            }
        }
    }

    /// 실행 파일이 실행된 구간의 키: 정확히 같은 (순서, 실행 파일) 이 있으면 그것, 없으면 같은 순서에서 실행 파일을 모르는 ("?") 구간.
    public LoadPhaseKeySet? ForKey(int order, string exe) =>
        Keys.FirstOrDefault(k => k.Order == order && string.Equals(k.Exe, exe, StringComparison.OrdinalIgnoreCase)) ?? Keys.FirstOrDefault(k => k.Order == order && k.Exe == "?");
}

/// 구간별 범위 목록 파일 (계획 폴더, 원시 추적 기록 옆). 임시 파일에 쓴 뒤 바꿔 끼웁니다.
public static class LoadPhaseSetStore
{
    public const int Version = 1;
    public const string Suffix = ".loadphases.json";

    public static string PathFor(string rawTracePath) => rawTracePath + Suffix;

    public static void Write(string path, LoadPhaseSetFile file, Func<bool>? cancelled = null)
    {
        string[] paths = [.. file.Files.Keys.Order(StringComparer.OrdinalIgnoreCase)];
        Dictionary<string, long> index = paths.Select((p, i) => (p, (long)i)).ToDictionary(x => x.p, x => x.Item2, StringComparer.OrdinalIgnoreCase);
        var root = new JObject
        {
            { "version", (long)Version },
            { "block_size", LoadBoundaries.Block },
            { "built_at_utc", file.BuiltAtUtc.ToString("O", CultureInfo.InvariantCulture) },
            { "plays", (long)file.Plays },
            { "files", paths.Select(p => (object?)FileRow(file, p)).ToList() },
            { "keys", file.Keys.Select(k => (object?)KeyRow(k, index)).ToList() },
        };
        if (file.MatchBlocks is { } matchBlocks)
        {
            root.Add("match_plays", (long)file.MatchPlays);
            root.Add("match_blocks", matchBlocks.Select(block => (object?)new List<object?>
            {
                (long)index[block.Path],
                block.Block,
                (long)block.Appearances,
                block.LastSeenUtcTicks,
            }).ToList());
        }

        if (file.WaitRanked is { Count: > 0 } waitRanked)
        {
            // 플레이 전체 기록의 디스크 대기 시간으로 고른 블록 (점수 순): [파일 번호, 블록 번호, 점수 (마이크로초)]. 있을 때만 적어 없으면 기존 파일과 같은 모양
            root.Add("wait_ranked", waitRanked.Select(candidate => (object?)new List<object?> { index[candidate.Path], candidate.Block, (long)Math.Round(candidate.Score) }).ToList());
            root.Add("wait_rule", (long)file.WaitRuleVersion);
            if (file.WaitSummary is { } summary)
            {
                root.Add("wait_summary", new List<object?> { (long)summary.Plays, summary.CandidateBlocks, (long)Math.Round(summary.TotalScoreUs) });
            }
        }

        if (file.IdleBlocks is { Count: > 0 } idleBlocks && file.IdleFileReferences is { } idleReferences)
        {
            // 게임이 실행 중이 아닐 때만 예열하는 후보 (게임이 쓰는 파일의 블록): 있을 때만 적어 없으면 기존 파일과 같은 모양
            string[] idlePaths = [.. idleBlocks.Select(block => block.Path).Distinct(StringComparer.OrdinalIgnoreCase).Where(idleReferences.ContainsKey)];
            Dictionary<string, long> idleIndex = idlePaths.Select((p, i) => (p, (long)i)).ToDictionary(x => x.p, x => x.Item2, StringComparer.OrdinalIgnoreCase);
            root.Add("idle_files", idlePaths.Select(p => (object?)new JObject { { "path", p }, { "file_ref", "0x" + idleReferences[p].ToString("x16", CultureInfo.InvariantCulture) } }).ToList());
            root.Add("idle_blocks", idleBlocks.Where(block => idleIndex.ContainsKey(block.Path)).Select(block => (object?)new List<object?>
            {
                idleIndex[block.Path],
                block.Block,
                (long)block.Plays,
                block.LatencyUs,
            }).ToList());
        }

        string temp = path + ".tmp";
        string text = PyJson.Dumps(root, ensureAscii: false) + "\n";
        if (cancelled?.Invoke() == true)
        {
            throw new OperationCanceledException();
        }

        DurableFile.WriteAllBytes(temp, PyJson.Utf8.GetBytes(PyJson.ToCrlf(text)));
        if (cancelled?.Invoke() == true)
        {
            File.Delete(temp);
            throw new OperationCanceledException();
        }

        File.Move(temp, path, true);
    }

    private static JObject FileRow(LoadPhaseSetFile file, string path)
    {
        var row = new JObject { { "path", path }, { "size", file.Files[path].Size }, { "mtime_ticks", file.Files[path].MTimeTicks } };
        if (file.SavedFileReference(path) is { } reference)
        {
            row.Add("file_ref", "0x" + reference.ToString("x16", CultureInfo.InvariantCulture)); // 없으면 기존 파일과 같은 모양
        }

        if (file.SavedChangeTime(path) is { } changeTime)
        {
            row.Add("change_time_ticks", changeTime);
        }

        return row;
    }

    private static JObject KeyRow(LoadPhaseKeySet k, Dictionary<string, long> index)
    {
        var row = new JObject
        {
            { "key", k.Key },
            { "phases", (long)k.Phases },
            { "window_s", k.WindowS },
            { "max_ws_mib", k.MaxWsMib },
            { "gaps", k.Gaps.Select(g => (object?)g).ToList() },
            { "blocks", BlockRows(k.Blocks, index) },
        };
        if (k.ResidentBlocks is { } resident)
        {
            row.Add("resident_blocks", BlockRows(resident, index)); // 계획 파일 전용 블록이 있을 때만 (없으면 기존 파일과 같은 모양)
        }

        return row;
    }

    private static List<object?> BlockRows(IReadOnlyList<(string Path, long Block, double Score, double TauS)> blocks, Dictionary<string, long> index) =>
        blocks.Select(b => (object?)new List<object?> { index[b.Path], b.Block, (long)Math.Round(b.Score * 1000), (long)Math.Round(b.TauS * 10) }).ToList();

    /// 없거나 읽을 수 없거나 형식이 다르면 null (범위 목록은 부가 정보라 없으면 지금 동작 그대로).
    public static LoadPhaseSetFile? Read(string path)
    {
        try
        {
            if (!File.Exists(path)
                || JsonRead.ReadFile(path) is not JObject root
                || !Long(root, "version", out long version) || version != Version
                || !Long(root, "block_size", out long blockSize) || blockSize != LoadBoundaries.Block
                || !Long(root, "plays", out long plays)
                || !root.TryGetValue("built_at_utc", out object? builtText) || builtText is not string built
                || !DateTimeOffset.TryParse(built, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset builtAt)
                || !root.TryGetValue("files", out object? filesValue) || filesValue is not List<object?> fileRows
                || !root.TryGetValue("keys", out object? keysValue) || keysValue is not List<object?> keyRows)
            {
                return null;
            }

            var paths = new List<string>();
            var files = new Dictionary<string, LoadRefillFileStat>(StringComparer.OrdinalIgnoreCase);
            var references = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
            var changeTimes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (object? row in fileRows)
            {
                if (row is not JObject f || !f.TryGetValue("path", out object? name) || name is not string text || text.Length == 0
                    || !Long(f, "size", out long size) || size < 0 || !Long(f, "mtime_ticks", out long ticks))
                {
                    return null;
                }

                paths.Add(text);
                files[text] = new LoadRefillFileStat(size, ticks);

                // 파일 ID 는 선택 필드: 없거나 깨졌으면 ID 없이 만든 옛 파일과 같게 모름으로 둡니다.
                if (f.TryGetValue("file_ref", out object? referenceValue) && referenceValue is string referenceText && referenceText.StartsWith("0x", StringComparison.Ordinal)
                    && ulong.TryParse(referenceText.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong reference))
                {
                    references[text] = reference;
                }

                if (Long(f, "change_time_ticks", out long changeTime) && changeTime >= 0)
                {
                    changeTimes[text] = changeTime;
                }
            }

            var keys = new List<LoadPhaseKeySet>();
            foreach (object? row in keyRows)
            {
                if (row is not JObject k || !k.TryGetValue("key", out object? keyName) || keyName is not string key || !Long(k, "phases", out long phases)
                    || !k.TryGetValue("gaps", out object? gapsValue) || gapsValue is not List<object?> gapRows
                    || !k.TryGetValue("blocks", out object? blocksValue) || blocksValue is not List<object?> blockRows)
                {
                    return null;
                }

                var gaps = new List<double>();
                foreach (object? gap in gapRows)
                {
                    if (gap is long whole)
                    {
                        gaps.Add(whole);
                    }
                    else if (gap is double real && double.IsFinite(real))
                    {
                        gaps.Add(real);
                    }
                    else
                    {
                        return null;
                    }
                }

                List<(string, long, double, double)>? blocks = ParseBlocks(blockRows, paths);
                bool hasResident = k.TryGetValue("resident_blocks", out object? residentValue);
                List<(string, long, double, double)>? resident = residentValue is List<object?> residentRows ? ParseBlocks(residentRows, paths) : null;
                if (blocks is null || (hasResident && resident is null))
                {
                    return null;
                }

                keys.Add(new LoadPhaseKeySet(key, blocks, gaps, (int)Math.Clamp(phases, 0, int.MaxValue), Real(k, "window_s"), Real(k, "max_ws_mib"), resident));
            }

            // 경기 부분 (선택 필드) 이 깨져도 기존 키는 그대로 돌려줍니다: 경기 부분만 버림.
            (List<LoadPhaseMatchBlock>? matchBlocks, int matchPlays) = ReadMatchBlocks(root, paths, files);

            (List<LoadPhaseIdleBlock>? idleBlocks, Dictionary<string, ulong>? idleReferences) = ReadIdleBlocks(root);
            List<LoadPhaseCandidate>? waitRanked = ReadWaitRanked(root, paths, files);
            return new LoadPhaseSetFile(builtAt, files, keys, (int)Math.Clamp(plays, 0, int.MaxValue), matchPlays, matchBlocks,
                references.Count == 0 ? null : references, changeTimes.Count == 0 ? null : changeTimes, idleBlocks, idleReferences, waitRanked)
            {
                WaitSummary = waitRanked is null ? null : ReadWaitSummary(root, waitRanked),
                WaitRuleVersion = waitRanked is not null && root.TryGetValue("wait_rule", out object? rule) && rule is long ruleVersion && ruleVersion is >= 0 and <= int.MaxValue ? (int)ruleVersion : 0,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException or OverflowException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    /// 게임이 실행 중이 아닐 때만 예열하는 후보 (선택 필드): 없거나 깨졌으면 둘 다 null (그 부분만 버리고 범위 목록은 그대로).
    private static (List<LoadPhaseIdleBlock>? Blocks, Dictionary<string, ulong>? References) ReadIdleBlocks(JObject root)
    {
        if (!root.TryGetValue("idle_files", out object? filesValue) || filesValue is not List<object?> fileRows
            || !root.TryGetValue("idle_blocks", out object? blocksValue) || blocksValue is not List<object?> blockRows)
        {
            return (null, null);
        }

        var paths = new List<string>();
        var references = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        foreach (object? row in fileRows)
        {
            if (row is not JObject f || !f.TryGetValue("path", out object? name) || name is not string text || text.Length == 0
                || !f.TryGetValue("file_ref", out object? referenceValue) || referenceValue is not string referenceText || !referenceText.StartsWith("0x", StringComparison.Ordinal)
                || !ulong.TryParse(referenceText.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong reference))
            {
                return (null, null);
            }

            paths.Add(text);
            references[text] = reference;
        }

        var blocks = new List<LoadPhaseIdleBlock>(blockRows.Count);
        var seen = new HashSet<(long File, long Block)>();
        foreach (object? row in blockRows)
        {
            if (row is not List<object?> { Count: 4 } cells
                || cells[0] is not long file || file < 0 || file >= paths.Count
                || cells[1] is not long block || block < 0 || block > long.MaxValue / LoadBoundaries.Block // 바이트 오프셋으로 곱할 때 넘치지 않게
                || !seen.Add((file, block)) // 같은 블록이 두 번 나오면 깨진 것
                || cells[2] is not long plays || plays < LoadPhaseRules.IdleMinPlays
                || cells[3] is not long latencyUs || latencyUs < 0)
            {
                return (null, null);
            }

            blocks.Add(new LoadPhaseIdleBlock(paths[(int)file], block, (int)Math.Min(plays, int.MaxValue), latencyUs));
        }

        return (blocks, references);
    }

    /// 플레이 전체 기록으로 고른 블록 (선택 필드): 없거나 깨졌으면 null (그 부분만 버리고 범위 목록은 그대로).
    private static List<LoadPhaseCandidate>? ReadWaitRanked(JObject root, List<string> paths, Dictionary<string, LoadRefillFileStat> files)
    {
        if (!root.TryGetValue("wait_ranked", out object? value) || value is not List<object?> rows)
        {
            return null;
        }

        var blocks = new List<LoadPhaseCandidate>(rows.Count);
        var seen = new HashSet<(string Path, long Block)>(new MatchBlockComparer());
        foreach (object? row in rows)
        {
            if (row is not List<object?> { Count: 3 } cells
                || cells[0] is not long file || file < 0 || file >= paths.Count
                || cells[1] is not long block || block < 0
                || cells[2] is not long score || score < 0)
            {
                return null;
            }

            string path = paths[(int)file];
            if (!files.TryGetValue(path, out LoadRefillFileStat stat) || stat.Size <= 0 || block > (stat.Size - 1) / LoadBoundaries.Block || !seen.Add((path, block)))
            {
                return null;
            }

            blocks.Add(new LoadPhaseCandidate(path, block, score));
        }

        return blocks.Count == 0 ? null : blocks;
    }

    /// 고른 결과 요약 (선택 필드 wait_summary): 없거나 깨졌으면 저장된 목록만으로 센 값 (후보 전체의 점수 합을 몰라 점수 비율은 계산할 수 없음).
    private static LoadPhaseWaitSummary ReadWaitSummary(JObject root, List<LoadPhaseCandidate> ranked)
    {
        double selectedScore = ranked.Sum(candidate => candidate.Score);
        return root.TryGetValue("wait_summary", out object? value) && value is List<object?> { Count: 3 } cells
            && cells[0] is long plays && plays >= 0 && cells[1] is long candidates && candidates >= 0 && cells[2] is long total && total >= 0
            ? new LoadPhaseWaitSummary((int)Math.Min(plays, int.MaxValue), candidates, ranked.Count, selectedScore, total)
            : new LoadPhaseWaitSummary(0, ranked.Count, ranked.Count, selectedScore, 0);
    }

    private static (List<LoadPhaseMatchBlock>? Blocks, int Plays) ReadMatchBlocks(JObject root, List<string> paths, Dictionary<string, LoadRefillFileStat> files)
    {
        if (!root.TryGetValue("match_blocks", out object? matchValue))
        {
            return (null, 0);
        }

        int matchPlays = 0;
        if (matchValue is not List<object?> matchRows)
        {
            return (null, 0);
        }

        if (root.TryGetValue("match_plays", out object? matchPlaysValue))
        {
            if (matchPlaysValue is not long matchCount || matchCount < 0)
            {
                return (null, 0);
            }

            matchPlays = (int)Math.Clamp(matchCount, 0, int.MaxValue);
        }

        var matchBlocks = new List<LoadPhaseMatchBlock>();
        var seenMatch = new HashSet<(string Path, long Block)>(new MatchBlockComparer());
        foreach (object? row in matchRows)
        {
            if (row is not List<object?> { Count: 4 } cells
                || cells[0] is not long file || file < 0 || file >= paths.Count
                || cells[1] is not long block || block < 0
                || cells[2] is not long appearances || appearances < 2
                || cells[3] is not long lastSeen)
            {
                return (null, 0);
            }

            string matchPath = paths[(int)file];
            if (!files.TryGetValue(matchPath, out LoadRefillFileStat stat)
                || stat.Size <= 0 || block > (stat.Size - 1) / LoadBoundaries.Block
                || !seenMatch.Add((matchPath, block)))
            {
                return (null, 0);
            }

            matchBlocks.Add(new LoadPhaseMatchBlock(matchPath, block, (int)Math.Min(appearances, int.MaxValue), lastSeen));
        }

        return (matchBlocks, matchPlays);
    }

    private static List<(string, long, double, double)>? ParseBlocks(List<object?> rows, List<string> paths)
    {
        var blocks = new List<(string, long, double, double)>(rows.Count);
        foreach (object? b in rows)
        {
            if (b is not List<object?> { Count: 4 } cells || cells[0] is not long file || file < 0 || file >= paths.Count
                || cells[1] is not long block || block < 0 || cells[2] is not long score || cells[3] is not long tau)
            {
                return null;
            }

            blocks.Add((paths[(int)file], block, score / 1000d, tau / 10d));
        }

        return blocks;
    }

    private static double? Real(JObject o, string key) => o.TryGetValue(key, out object? raw) ? raw switch { long l => l, double d when double.IsFinite(d) => d, _ => null } : null;

    private sealed class MatchBlockComparer : IEqualityComparer<(string Path, long Block)>
    {
        public bool Equals((string Path, long Block) left, (string Path, long Block) right) =>
            left.Block == right.Block && string.Equals(left.Path, right.Path, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Path, long Block) value) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(value.Path), value.Block);
    }

    private static bool Long(JObject o, string key, out long value)
    {
        value = 0;
        if (o.TryGetValue(key, out object? raw) && raw is long number)
        {
            value = number;
            return true;
        }

        return false;
    }
}

/// 플레이 기록에서 구간별 범위 목록 파일의 내용을 만드는 순수 계산. 같은 키의 구간이 minPhases 개 이상 (논리 기록이 구간을 포함하는 플레이 둘 이상) 인 키만 범위 목록을 가집니다.
public static class LoadPhaseSetBuilder
{
    public const int MinPhases = 2;

    /// 한 키의 범위 목록 후보: 앞선 구간들의 필요 블록으로 점수·횟수·정렬·상한을 정합니다. 평가 명령 (LoadPhaseEval) 과 서비스의 범위 목록 계산이 이 한 함수를 씁니다.
    public static List<LoadPhaseSetBlock> SelectKey(IReadOnlyList<IReadOnlyDictionary<long, float>> history, long capBlocks, LoadPhaseSetRule rule) =>
        LoadPhaseSet.Select(history, capBlocks, rule);

    private static double Median(double[] values)
    {
        double[] sorted = [.. values.Order()];
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
    }

    /// stat: 지금 있고 허용 루트 안인 파일의 크기·수정 시각 (아니면 null → 그 파일의 블록 뺌). excluded: 범위 목록에서 뺄 파일 (캐시 없이 읽힌 적이 있거나 스파스인 파일 등).
    /// 키마다 최근 HistoryPlays 개 구간으로 후보를 고르고, 같은 블록은 가장 높은 점수를 남긴 뒤 전체 후보를 점수순으로 capBlocks 까지 담습니다.
    /// residentRule 이 있으면 같은 구간 기록에서 계획 파일 전용 블록 (ResidentBlocks) 도 따로 고릅니다: 그 규칙의 점수·횟수·플레이 수로 residentCapBlocks 까지, residentExcluded 인 파일만 빼고
    /// (스파스 파일도 담음), 파일의 수정 시각이 그 플레이를 관찰하기 시작한 때보다 뒤이면 (업데이트 전의 낡은 기록) 그 플레이에서 나온 것으로 세지 않습니다. MatchBlocks 도 같은 제외 규칙을 씁니다.
    /// 추적 당시 파일 세대 (ID·크기·수정 시각·ChangeTime) 를 남긴 플레이는 읽기 목록·계획 파일 전용 블록·경기 블록 모두 순위를 세기 전에 지금 파일과 대조해 세대가 다른 파일의 블록을 그 플레이에서 뺍니다
    /// (ID 나 ChangeTime 을 남긴 플레이의 파일은 지금 값을 조회하지 못하면 뺌). 표지가 없는 옛 플레이는 예전과 같은 시간·크기 판정만 합니다.
    /// 채택한 파일의 지금 ID 와 ChangeTime 은 범위 목록 파일에 남깁니다. diskLogPlays 는 디스크 읽기 기록에서 만든 경기 중 로딩 구간 전용 기록으로, 경기 블록에만 쓰고 읽기 목록·플레이 수에는 넣지 않습니다.
    /// matchBase 가 있으면 첫 로딩 키가 실제로 참조하는 파일과 겹치는 경기 범위는 크기·수정 시각·ID·ChangeTime 이 모두 같은 경우에만 채택합니다.
    /// waitPlays (LoadPhaseReader.ReadWaitLogs 의 플레이 전체 기록) 가 있으면 그 디스크 대기 시간으로 고른 블록 waitCapBlocks 개까지를 WaitRanked 로 더합니다 (LoadPhaseWaitRank).
    /// 이 선택만 파일 판정을 따로 하려면 waitStat (없으면 stat) 과 waitNote (LoadPhaseWaitRank.Select 의 note) 를 줍니다.
    public static LoadPhaseSetFile Build(IReadOnlyList<LoadPhasePlayRecord> plays, LoadPhasePaths table, Func<string, LoadRefillFileStat?> stat, Func<string, bool> excluded, long capBlocks, LoadPhaseSetRule rule, DateTimeOffset now,
        LoadPhaseSetRule? residentRule = null, long residentCapBlocks = 0, Func<string, bool>? residentExcluded = null, Func<string, ulong?>? fileReference = null,
        IReadOnlyList<LoadPhasePlayRecord>? diskLogPlays = null, LoadPhaseSetFile? matchBase = null, Func<string, long?>? currentChangeTime = null, Func<bool>? cancelled = null,
        Func<string, bool>? idleEligible = null, IReadOnlyList<LoadPhasePlayRecord>? waitPlays = null, long waitCapBlocks = 0,
        Func<string, LoadRefillFileStat?>? waitStat = null, Func<string, LoadPhaseWaitNote>? waitNote = null)
    {
        void CheckCancelled()
        {
            if (cancelled?.Invoke() == true)
            {
                throw new OperationCanceledException();
            }
        }

        Func<string, ulong?>? reference = LoadPhaseSet.Memoized(fileReference);
        Func<string, long?>? changeTime = LoadPhaseSet.MemoizedTime(currentChangeTime);
        ulong? CurrentReference(string path)
        {
            CheckCancelled();
            ulong? value = reference?.Invoke(path);
            CheckCancelled();
            return value;
        }

        long? CurrentChangeTime(string path)
        {
            CheckCancelled();
            long? value = changeTime?.Invoke(path);
            CheckCancelled();
            return value;
        }

        var files = new Dictionary<string, LoadRefillFileStat>(StringComparer.OrdinalIgnoreCase);
        var verdict = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase);
        LoadRefillFileStat? Usable(string path)
        {
            CheckCancelled();
            if (!verdict.TryGetValue(path, out LoadRefillFileStat? v))
            {
                verdict[path] = v = excluded(path) ? null : stat(path);
            }

            CheckCancelled();
            return v;
        }

        var residentVerdict = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase);
        LoadRefillFileStat? ResidentUsable(string path)
        {
            CheckCancelled();
            if (!residentVerdict.TryGetValue(path, out LoadRefillFileStat? v))
            {
                residentVerdict[path] = v = residentExcluded?.Invoke(path) == true ? null : stat(path);
            }

            CheckCancelled();
            return v;
        }

        // 그 플레이가 읽을 때와 세대가 다른 파일 (또는 지금 쓸 수 없는 파일) 의 블록을 필요 블록에서 뺍니다: 플레이·파일마다 판정은 한 번.
        // 판정할 표지도 수정 시각 규칙도 없는 플레이는 그대로 돌려줍니다.
        CheckCancelled();
        Dictionary<int, LoadPhasePlayRecord> playByRun = plays.ToDictionary(p => p.Run);
        CheckCancelled();
        IReadOnlyDictionary<long, float> NeedOf(LoadPhaseRecord phase, Func<string, LoadRefillFileStat?> usable, bool timeRule, Dictionary<(int Run, int File), bool> sameGeneration)
        {
            if (!playByRun.TryGetValue(phase.Run, out LoadPhasePlayRecord? play) || (play.TraceFiles.Count == 0 && !timeRule))
            {
                return phase.Need;
            }

            var kept = new Dictionary<long, float>();
            foreach ((long key, float firstRead) in phase.Need)
            {
                CheckCancelled();
                int file = (int)(key >> 32);
                if (!sameGeneration.TryGetValue((phase.Run, file), out bool same))
                {
                    string path = table.Paths[file];
                    sameGeneration[(phase.Run, file)] = same = usable(path) is { } current
                        && LoadPhaseSet.SameGeneration(play, path, current, CurrentReference, CurrentChangeTime, timeRule);
                }

                if (same)
                {
                    kept[key] = firstRead;
                }
            }

            return kept;
        }

        var readGeneration = new Dictionary<(int Run, int File), bool>();
        var residentGeneration = new Dictionary<(int Run, int File), bool>();
        CheckCancelled();
        LoadPhaseRecord[][] phaseGroups = [.. plays.SelectMany(p => p.Phases).GroupBy(p => p.Key).OrderBy(g => g.First().Order)
            .Select(group => group.ToArray()).Where(phases => phases.Length >= MinPhases)];
        CheckCancelled();
        var historiesByKey = new List<IReadOnlyList<IReadOnlyDictionary<long, float>>>(phaseGroups.Length);
        foreach (LoadPhaseRecord[] phases in phaseGroups)
        {
            CheckCancelled();
            historiesByKey.Add([.. phases.Select(p => NeedOf(p, Usable, false, readGeneration))]);
        }

        var chosenByKey = Enumerable.Range(0, phaseGroups.Length)
            .Select(_ => new List<(string Path, long Block, double Score, double TauS)>())
            .ToArray();
        long chosenCount = 0;
        if (capBlocks > 0)
        {
            foreach (LoadPhaseSetKeyBlock candidate in LoadPhaseSet.SelectAcrossKeys(historiesByKey, rule, cancelled))
            {
                CheckCancelled();
                if (chosenCount >= capBlocks)
                {
                    break;
                }

                string path = table.Paths[(int)(candidate.Block.Key >> 32)];
                long block = candidate.Block.Key & 0xFFFFFFFFL;
                if (Usable(path) is not { } size || block * LoadBoundaries.Block >= size.Size)
                {
                    continue;
                }

                files[path] = size;
                chosenByKey[candidate.KeyIndex].Add((path, block, candidate.Block.Score, candidate.Block.TauS));
                chosenCount++;
            }
        }

        List<(string Path, long Block, double Score, double TauS)>[]? residentByKey = null;
        if (residentRule is not null)
        {
            residentByKey = Enumerable.Range(0, phaseGroups.Length)
                .Select(_ => new List<(string Path, long Block, double Score, double TauS)>())
                .ToArray();
            if (residentCapBlocks > 0)
            {
                var residentHistoriesByKey = new List<IReadOnlyList<IReadOnlyDictionary<long, float>>>(phaseGroups.Length);
                foreach (LoadPhaseRecord[] phases in phaseGroups)
                {
                    CheckCancelled();
                    residentHistoriesByKey.Add([.. phases.Select(p => NeedOf(p, ResidentUsable, true, residentGeneration))]);
                }

                long residentCount = 0;
                foreach (LoadPhaseSetKeyBlock candidate in LoadPhaseSet.SelectAcrossKeys(residentHistoriesByKey, residentRule, cancelled))
                {
                    CheckCancelled();
                    if (residentCount >= residentCapBlocks)
                    {
                        break;
                    }

                    string path = table.Paths[(int)(candidate.Block.Key >> 32)];
                    long block = candidate.Block.Key & 0xFFFFFFFFL;
                    if (ResidentUsable(path) is not { } size || block * LoadBoundaries.Block >= size.Size)
                    {
                        continue;
                    }

                    files[path] = size;
                    residentByKey[candidate.KeyIndex].Add((path, block, candidate.Block.Score, candidate.Block.TauS));
                    residentCount++;
                }
            }
        }

        CheckCancelled();
        List<LoadPhasePlayRecord> matchPlayRecords = [.. plays, .. diskLogPlays ?? []];
        CheckCancelled();
        var matchFiles = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> firstLoadPaths = matchBase?.FirstLoadPaths(cancelled) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (LoadPhasePlayRecord play in matchPlayRecords.Where(play => play.MatchWindowCovered))
        {
            CheckCancelled();
            foreach (long key in play.MatchNeed.Keys)
            {
                CheckCancelled();
                int fileId = (int)(key >> 32);
                if ((uint)fileId >= (uint)table.Paths.Count)
                {
                    continue;
                }

                string path = table.Paths[fileId];
                if (!matchFiles.ContainsKey(path))
                {
                    CheckCancelled();
                    bool excludedForMatch = residentExcluded?.Invoke(path) ?? excluded(path);
                    CheckCancelled();
                    LoadRefillFileStat? current = excludedForMatch ? null : stat(path);
                    CheckCancelled();
                    if (current is { } currentStat && matchBase is { } firstLoad && firstLoadPaths.Contains(path))
                    {
                        bool sameGeneration = firstLoad.Files.TryGetValue(path, out LoadRefillFileStat saved) && currentStat == saved
                            && firstLoad.SavedFileReference(path) is { } savedReference && CurrentReference(path) == savedReference
                            && firstLoad.SavedChangeTime(path) is { } savedChangeTime && CurrentChangeTime(path) == savedChangeTime;

                        if (!sameGeneration)
                        {
                            current = null;
                        }
                    }

                    matchFiles[path] = current;
                }
            }
        }

        List<LoadPhaseMatchBlock> matchBlocks = LoadPhaseSet.SelectMatchRanges(matchPlayRecords, table.Paths, matchFiles, LoadPhaseRules.MatchCapBytes,
            null, CurrentReference, CurrentChangeTime, cancelled);
        var matchKeys = new HashSet<long>();
        foreach (LoadPhaseMatchBlock block in matchBlocks)
        {
            int? fileId = table.Find(block.Path);
            if (fileId is { } id)
            {
                matchKeys.Add(LoadPhaseSet.KeyOf(id, block.Block));
                if (matchFiles.TryGetValue(block.Path, out LoadRefillFileStat? matchStat) && matchStat is { } saved)
                {
                    files[block.Path] = saved;
                }
            }
        }

        // 플레이 전체 기록 (waitPlays) 이 있으면 그 디스크 대기 시간으로 계획 파일의 범위 후보를 따로 고릅니다: 읽기 목록·경기 범위와 달리 구간·창과 파일 단위 제외 없이 블록 점수만 보고, 고른 파일은 파일 세대 표시에 넣습니다.
        List<LoadPhaseCandidate>? waitRanked = null;
        LoadPhaseWaitSummary? waitSummary = null;
        if (waitPlays is { Count: > 0 })
        {
            LoadPhaseWaitSelection selection = LoadPhaseWaitRank.Select(waitPlays, table, path =>
            {
                CheckCancelled();
                return (waitStat ?? stat)(path);
            }, waitCapBlocks, CurrentReference, CurrentChangeTime, cancelled, waitNote);
            waitSummary = selection.Summary;
            waitRanked = selection.Ranked.Count > 0 ? selection.Ranked : null;
            foreach ((string path, LoadRefillFileStat saved) in selection.Files)
            {
                files[path] = saved;
            }
        }

        // 기여한 플레이 수도 블록을 고른 것과 같은 검증 (같은 플레이 묶음·원시 우선·세대 대조) 으로 셉니다.
        int matchPlays = 0;
        CheckCancelled();
        foreach (List<LoadPhasePlayRecord> session in LoadPhaseSet.MatchSessions(matchPlayRecords))
        {
            CheckCancelled();
            bool contributed = false;
            foreach (LoadPhasePlayRecord play in session)
            {
                CheckCancelled();
                foreach (long key in play.MatchNeed.Keys)
                {
                    CheckCancelled();
                    if (matchKeys.Contains(key) && LoadPhaseSet.MatchKeyIsCurrent(play, key, table.Paths, matchFiles, CurrentReference, CurrentChangeTime))
                    {
                        contributed = true;
                        break;
                    }
                }

                if (contributed)
                {
                    break;
                }
            }

            matchPlays += contributed ? 1 : 0;
        }

        var keys = new List<LoadPhaseKeySet>(phaseGroups.Length);
        for (int keyIndex = 0; keyIndex < phaseGroups.Length; keyIndex++)
        {
            CheckCancelled();
            LoadPhaseRecord[] phases = phaseGroups[keyIndex];
            double[] gaps = [.. phases.Where(p => p.GapS.HasValue).TakeLast(LoadPhaseRules.GapObservations).Select(p => p.GapS!.Value)];
            double[] maxWs = [.. phases.Where(p => p.Seconds is { Count: > 0 }).Select(p => p.Seconds!.Max(s => s.GameWsMib))];
            keys.Add(new LoadPhaseKeySet(phases[0].Key, chosenByKey[keyIndex], gaps, phases.Length, Median([.. phases.Select(p => p.WindowS)]), maxWs.Length == 0 ? null : Median(maxWs), residentByKey?[keyIndex]));
        }

        Dictionary<string, ulong>? references = null;
        Dictionary<string, long>? changeTimes = null;
        if (reference is not null)
        {
            foreach (string path in files.Keys)
            {
                CheckCancelled();
                if (CurrentReference(path) is { } id)
                {
                    (references ??= new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase))[path] = id;
                }
            }
        }

        if (changeTime is not null)
        {
            foreach (string path in files.Keys)
            {
                CheckCancelled();
                if (CurrentChangeTime(path) is { } ticks)
                {
                    (changeTimes ??= new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase))[path] = ticks;
                }
            }
        }

        // 게임이 실행 중이 아닐 때만 예열하는 후보: idleEligible 이 있을 때만 (게임이 쓰는 파일 가운데 예열해 볼 수 있는 종류). 읽기 목록·경기 범위·파일 세대 표지에는 들어가지 않음.
        List<LoadPhaseIdleBlock>? idleBlocks = null;
        Dictionary<string, ulong>? idleReferences = null;
        if (idleEligible is not null && reference is not null)
        {
            idleBlocks = LoadPhaseSet.SelectIdleBlocks(plays, p => CurrentReference(p), LoadPhaseRules.IdleCapBytes / LoadBoundaries.Block, idleEligible, cancelled);
            idleReferences = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
            foreach (string idlePath in idleBlocks.Select(block => block.Path).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (CurrentReference(idlePath) is { } id)
                {
                    idleReferences[idlePath] = id;
                }
            }
        }

        CheckCancelled();
        return new LoadPhaseSetFile(now, files, keys, Math.Max(plays.Count, waitSummary?.Plays ?? 0), matchPlays, matchBlocks, references, changeTimes, idleBlocks is { Count: > 0 } ? idleBlocks : null, idleBlocks is { Count: > 0 } ? idleReferences : null,
            waitRanked)
        {
            WaitSummary = waitSummary,
            WaitRuleVersion = waitRanked is null ? 0 : LoadPhaseWaitRank.RuleVersion,
        };
    }
}
