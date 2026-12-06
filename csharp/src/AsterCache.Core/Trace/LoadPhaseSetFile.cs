using System.Globalization;
using AsterCache.Core.Json;

namespace AsterCache.Core.Trace;

/// 구간 열쇠 하나의 집합: 블록은 (경로, 블록 번호, 점수, 구간 시작 뒤 처음 읽히는 초의 중앙값), Gaps 는 같은 열쇠의 앞선 구간들에서 관측한 틈 (초, 오래된 순, 최근 GapObservations 개), Phases 는 배운 구간 수입니다.
/// WindowS: 이 열쇠의 구간 창 (구간 시작부터 끝까지, 배운 구간의 중앙값, 실행 중 구간을 열어 두는 시간), MaxWsMib: 구간 안 게임 작업 집합 최댓값의 중앙값 (예산식의 게임이 더 가져갈 양, 모르면 null).
/// ResidentBlocks: 지시 파일 전용 블록 (LoadPhaseSetRule.FillByFrequency 로 고른 것: 한 번만 나온 블록과 스파스 파일의 블록도 들어 있음, 없으면 null). 기존 소비자는 Blocks 만 봅니다.
public sealed record LoadPhaseKeySet(string Key, IReadOnlyList<(string Path, long Block, double Score, double TauS)> Blocks, IReadOnlyList<double> Gaps, int Phases, double? WindowS = null, double? MaxWsMib = null,
    IReadOnlyList<(string Path, long Block, double Score, double TauS)>? ResidentBlocks = null)
{
    /// "순서:실행 파일" 열쇠의 순서 (읽을 수 없으면 큰 값).
    public int Order => int.TryParse(Key.AsSpan(0, Math.Max(0, Key.IndexOf(':', StringComparison.Ordinal))), NumberStyles.None, CultureInfo.InvariantCulture, out int order) ? order : int.MaxValue;

    public string Exe => Key[(Key.IndexOf(':', StringComparison.Ordinal) + 1)..];
}

/// 지시 파일의 후보 블록 하나: Score 는 집합 파일에 저장된 점수입니다.
public readonly record struct LoadPhaseCandidate(string Path, long Block, double Score);

/// 게임 하나의 구간별 집합 파일의 내용. Files 는 집합을 만들 때의 파일 크기·수정 시각입니다 (지금 파일과 다르면 그 파일의 블록은 읽을 때 빠짐).
/// FileReferences 는 집합을 만들 때 채택한 파일 세대의 ID 입니다 (ID 를 적지 않은 옛 파일이나 조회하지 못한 파일은 없음: 그 파일은 크기·수정 시각으로만 거름).
public sealed record LoadPhaseSetFile(
    DateTimeOffset BuiltAtUtc,
    IReadOnlyDictionary<string, LoadRefillFileStat> Files,
    IReadOnlyList<LoadPhaseKeySet> Keys,
    int Plays,
    int MatchPlays = 0,
    IReadOnlyList<LoadPhaseMatchBlock>? MatchBlocks = null,
    IReadOnlyDictionary<string, ulong>? FileReferences = null)
{
    /// 집합을 만들 때 그 파일의 ID (없으면 null).
    public ulong? SavedFileReference(string path) => FileReferences is not null && FileReferences.TryGetValue(path, out ulong id) ? id : null;

    /// 구간 순서대로 이어 붙인 읽기 목록의 행: 열쇠마다 처음 읽히는 순서 (연속한 블록은 한 행) 로 놓습니다. 지금 파일의 크기·수정 시각이 저장한 값과 다르거나 (current 가 null) 파일이 없으면 그 파일의 블록은 뺍니다.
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

    /// 지시 파일의 후보 블록: 구간별 전용 블록 (ResidentBlocks, 없는 옛 파일은 Blocks) 가운데 중복은 가장 높은 점수로 한 번만 내보냅니다. 파일의 지금 상태 대조는 부르는 쪽이 합니다.
    public IEnumerable<LoadPhaseCandidate> Candidates()
    {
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

    /// 경기 범위만 갱신한 결과를 합치며 첫 로딩 열쇠와 기존 파일 세대 표시는 그대로 둡니다.
    public LoadPhaseSetFile WithMatchRangesFrom(LoadPhaseSetFile update)
    {
        var files = Files.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var references = FileReferences is null
            ? new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase)
            : FileReferences.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var matchBlocks = new List<LoadPhaseMatchBlock>();
        foreach (LoadPhaseMatchBlock block in update.MatchBlocks ?? [])
        {
            if (!update.Files.TryGetValue(block.Path, out LoadRefillFileStat stat))
            {
                continue;
            }

            if (Files.TryGetValue(block.Path, out LoadRefillFileStat saved))
            {
                ulong? savedReference = SavedFileReference(block.Path);
                ulong? updateReference = update.SavedFileReference(block.Path);
                if (saved != stat || savedReference is null || updateReference is null || savedReference != updateReference)
                {
                    continue;
                }
            }
            else
            {
                files[block.Path] = stat;
                if (update.SavedFileReference(block.Path) is { } reference)
                {
                    references[block.Path] = reference;
                }
            }

            matchBlocks.Add(block);
        }

        return this with
        {
            Files = files,
            MatchPlays = update.MatchPlays,
            MatchBlocks = matchBlocks,
            FileReferences = references.Count == 0 ? null : references,
        };
    }

    /// 실행 파일이 뜬 구간의 열쇠: 정확히 같은 (순서, 실행 파일) 이 있으면 그것, 없으면 같은 순서에서 실행 파일을 모르는 ("?") 구간.
    public LoadPhaseKeySet? ForKey(int order, string exe) =>
        Keys.FirstOrDefault(k => k.Order == order && string.Equals(k.Exe, exe, StringComparison.OrdinalIgnoreCase)) ?? Keys.FirstOrDefault(k => k.Order == order && k.Exe == "?");
}

/// 구간별 집합 파일 (계획 폴더, 원시 트레이스 옆). 임시 파일에 쓴 뒤 바꿔 끼웁니다.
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

        string temp = path + ".tmp";
        string text = PyJson.Dumps(root, ensureAscii: false) + "\n";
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
            row.Add("resident_blocks", BlockRows(resident, index)); // 지시 파일 전용 블록이 있을 때만 (없으면 기존 파일과 같은 모양)
        }

        return row;
    }

    private static List<object?> BlockRows(IReadOnlyList<(string Path, long Block, double Score, double TauS)> blocks, Dictionary<string, long> index) =>
        blocks.Select(b => (object?)new List<object?> { index[b.Path], b.Block, (long)Math.Round(b.Score * 1000), (long)Math.Round(b.TauS * 10) }).ToList();

    /// 없거나 읽을 수 없거나 형식이 다르면 null (집합은 부가 정보라 없으면 지금 동작 그대로).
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

            // 경기 부분 (선택 필드) 이 깨져도 기존 열쇠는 그대로 돌려줍니다: 경기 부분만 버림.
            (List<LoadPhaseMatchBlock>? matchBlocks, int matchPlays) = ReadMatchBlocks(root, paths, files);

            return new LoadPhaseSetFile(builtAt, files, keys, (int)Math.Clamp(plays, 0, int.MaxValue), matchPlays, matchBlocks, references.Count == 0 ? null : references);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException or OverflowException or FormatException or ArgumentException)
        {
            return null;
        }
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

/// 플레이 기록에서 구간별 집합 파일의 내용을 만드는 순수 계산. 같은 열쇠의 구간이 minPhases 개 이상 (논리 기록이 구간을 덮는 플레이 둘 이상) 인 열쇠만 집합을 가집니다.
public static class LoadPhaseSetBuilder
{
    public const int MinPhases = 2;

    /// 한 열쇠의 집합 후보: 앞선 구간들의 필요 블록으로 점수·횟수·정렬·상한을 정합니다. 평가 명령 (LoadPhaseEval) 과 서비스의 집합 계산이 이 한 함수를 씁니다.
    public static List<LoadPhaseSetBlock> SelectKey(IReadOnlyList<IReadOnlyDictionary<long, float>> history, long capBlocks, LoadPhaseSetRule rule) =>
        LoadPhaseSet.Select(history, capBlocks, rule);

    private static double Median(double[] values)
    {
        double[] sorted = [.. values.Order()];
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
    }

    /// stat: 지금 있고 허용 루트 안인 파일의 크기·수정 시각 (아니면 null → 그 파일의 블록 뺌). excluded: 집합에서 뺄 파일 (캐시 없이 읽힌 적이 있거나 스파스인 파일 등).
    /// 열쇠마다 최근 HistoryPlays 개 구간으로 후보를 고르고, 같은 블록은 가장 높은 점수를 남긴 뒤 전체 후보를 점수순으로 capBlocks 까지 담습니다.
    /// residentRule 이 있으면 같은 구간 기록에서 지시 파일 전용 블록 (ResidentBlocks) 도 따로 고릅니다: 그 규칙의 점수·횟수·플레이 수로 residentCapBlocks 까지, residentExcluded 인 파일만 빼고
    /// (스파스 파일도 담음), 파일의 수정 시각이 그 플레이를 관찰하기 시작한 때보다 뒤이면 (업데이트 전의 낡은 기록) 그 플레이에서 나온 것으로 세지 않습니다. MatchBlocks 도 같은 제외 규칙을 씁니다.
    /// 추적 당시 파일 세대 (ID·크기·수정 시각) 를 남긴 플레이는 읽기 목록·지시 파일 전용 블록·경기 블록 모두 순위를 세기 전에 지금 파일과 대조해 세대가 다른 파일의 블록을 그 플레이에서 뺍니다
    /// (fileReference 는 지금 파일 ID 조회: ID 를 남긴 플레이의 파일은 조회하지 못하면 뺌). 표지가 없는 옛 플레이는 읽기 목록은 지금 그대로, 지시 파일 전용·경기 블록은 수정 시각만 봅니다.
    /// 채택한 파일의 지금 ID 는 집합 파일에 남겨 (FileReferences) 쓸 때·내보낼 때 다시 대조하게 합니다. diskLogPlays 는 디스크 읽기 기록에서 만든 경기 구간 전용 기록으로, 경기 블록에만 쓰고 읽기 목록·플레이 수에는 넣지 않습니다.
    /// matchBase 가 있으면 그 집합의 파일과 겹치는 경기 범위는 현재 크기·수정 시각이 같고, 저장한 ID 가 있으면 현재 ID 도 같은 경우에만 채택합니다.
    public static LoadPhaseSetFile Build(IReadOnlyList<LoadPhasePlayRecord> plays, LoadPhasePaths table, Func<string, LoadRefillFileStat?> stat, Func<string, bool> excluded, long capBlocks, LoadPhaseSetRule rule, DateTimeOffset now,
        LoadPhaseSetRule? residentRule = null, long residentCapBlocks = 0, Func<string, bool>? residentExcluded = null, Func<string, ulong?>? fileReference = null,
        IReadOnlyList<LoadPhasePlayRecord>? diskLogPlays = null, LoadPhaseSetFile? matchBase = null)
    {
        Func<string, ulong?>? reference = LoadPhaseSet.Memoized(fileReference);
        var files = new Dictionary<string, LoadRefillFileStat>(StringComparer.OrdinalIgnoreCase);
        var verdict = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase);
        LoadRefillFileStat? Usable(string path)
        {
            if (!verdict.TryGetValue(path, out LoadRefillFileStat? v))
            {
                verdict[path] = v = excluded(path) ? null : stat(path);
            }

            return v;
        }

        var residentVerdict = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase);
        LoadRefillFileStat? ResidentUsable(string path)
        {
            if (!residentVerdict.TryGetValue(path, out LoadRefillFileStat? v))
            {
                residentVerdict[path] = v = residentExcluded?.Invoke(path) == true ? null : stat(path);
            }

            return v;
        }

        // 그 플레이가 읽을 때와 세대가 다른 파일 (또는 지금 쓸 수 없는 파일) 의 블록을 필요 블록에서 뺍니다: 플레이·파일마다 판정은 한 번.
        // 판정할 표지도 수정 시각 규칙도 없는 플레이는 그대로 돌려줍니다.
        Dictionary<int, LoadPhasePlayRecord> playByRun = plays.ToDictionary(p => p.Run);
        IReadOnlyDictionary<long, float> NeedOf(LoadPhaseRecord phase, Func<string, LoadRefillFileStat?> usable, bool timeRule, Dictionary<(int Run, int File), bool> sameGeneration)
        {
            if (!playByRun.TryGetValue(phase.Run, out LoadPhasePlayRecord? play) || (play.TraceFiles.Count == 0 && !timeRule))
            {
                return phase.Need;
            }

            var kept = new Dictionary<long, float>();
            foreach ((long key, float firstRead) in phase.Need)
            {
                int file = (int)(key >> 32);
                if (!sameGeneration.TryGetValue((phase.Run, file), out bool same))
                {
                    string path = table.Paths[file];
                    sameGeneration[(phase.Run, file)] = same = usable(path) is { } current && LoadPhaseSet.SameGeneration(play, path, current, reference, timeRule);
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
        LoadPhaseRecord[][] phaseGroups = [.. plays.SelectMany(p => p.Phases).GroupBy(p => p.Key).OrderBy(g => g.First().Order)
            .Select(group => group.ToArray()).Where(phases => phases.Length >= MinPhases)];
        var historiesByKey = new List<IReadOnlyList<IReadOnlyDictionary<long, float>>>(phaseGroups.Length);
        foreach (LoadPhaseRecord[] phases in phaseGroups)
        {
            historiesByKey.Add([.. phases.Select(p => NeedOf(p, Usable, false, readGeneration))]);
        }

        var chosenByKey = Enumerable.Range(0, phaseGroups.Length)
            .Select(_ => new List<(string Path, long Block, double Score, double TauS)>())
            .ToArray();
        long chosenCount = 0;
        if (capBlocks > 0)
        {
            foreach (LoadPhaseSetKeyBlock candidate in LoadPhaseSet.SelectAcrossKeys(historiesByKey, rule))
            {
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
                    residentHistoriesByKey.Add([.. phases.Select(p => NeedOf(p, ResidentUsable, true, residentGeneration))]);
                }

                long residentCount = 0;
                foreach (LoadPhaseSetKeyBlock candidate in LoadPhaseSet.SelectAcrossKeys(residentHistoriesByKey, residentRule))
                {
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

        List<LoadPhasePlayRecord> matchPlayRecords = [.. plays, .. diskLogPlays ?? []];
        var matchFiles = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase);
        foreach (LoadPhasePlayRecord play in matchPlayRecords.Where(play => play.MatchWindowCovered))
        {
            foreach (long key in play.MatchNeed.Keys)
            {
                int fileId = (int)(key >> 32);
                if ((uint)fileId >= (uint)table.Paths.Count)
                {
                    continue;
                }

                string path = table.Paths[fileId];
                if (!matchFiles.ContainsKey(path))
                {
                    bool excludedForMatch = residentExcluded?.Invoke(path) ?? excluded(path);
                    LoadRefillFileStat? current = excludedForMatch ? null : stat(path);
                    if (current is { } currentStat && matchBase is { } firstLoad && firstLoad.Files.TryGetValue(path, out LoadRefillFileStat saved))
                    {
                        bool sameGeneration = currentStat == saved;
                        if (sameGeneration && firstLoad.SavedFileReference(path) is { } savedReference)
                        {
                            sameGeneration = reference?.Invoke(path) == savedReference;
                        }

                        if (!sameGeneration)
                        {
                            current = null;
                        }
                    }

                    matchFiles[path] = current;
                }
            }
        }

        List<LoadPhaseMatchBlock> matchBlocks = LoadPhaseSet.SelectMatchRanges(matchPlayRecords, table.Paths, matchFiles, LoadPhaseRules.MatchCapBytes, null, reference);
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

        // 기여한 플레이 수도 블록을 고른 것과 같은 검증 (같은 플레이 묶음·원시 우선·세대 대조) 으로 셉니다.
        int matchPlays = LoadPhaseSet.MatchSessions(matchPlayRecords)
            .Count(session => session.Any(play => play.MatchNeed.Keys.Any(key => matchKeys.Contains(key) && LoadPhaseSet.MatchKeyIsCurrent(play, key, table.Paths, matchFiles, reference))));

        var keys = new List<LoadPhaseKeySet>(phaseGroups.Length);
        for (int keyIndex = 0; keyIndex < phaseGroups.Length; keyIndex++)
        {
            LoadPhaseRecord[] phases = phaseGroups[keyIndex];
            double[] gaps = [.. phases.Where(p => p.GapS.HasValue).TakeLast(LoadPhaseRules.GapObservations).Select(p => p.GapS!.Value)];
            double[] maxWs = [.. phases.Where(p => p.Seconds is { Count: > 0 }).Select(p => p.Seconds!.Max(s => s.GameWsMib))];
            keys.Add(new LoadPhaseKeySet(phases[0].Key, chosenByKey[keyIndex], gaps, phases.Length, Median([.. phases.Select(p => p.WindowS)]), maxWs.Length == 0 ? null : Median(maxWs), residentByKey?[keyIndex]));
        }

        Dictionary<string, ulong>? references = null;
        if (reference is not null)
        {
            foreach (string path in files.Keys)
            {
                if (reference(path) is { } id)
                {
                    (references ??= new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase))[path] = id;
                }
            }
        }

        return new LoadPhaseSetFile(now, files, keys, plays.Count, matchPlays, matchBlocks, references);
    }
}
