using AsterCache.Core.Json;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Discovery;

namespace AsterCache.Core.Trace;

public static partial class ResidentPlanBuilder
{
    /// 계획 파일 set.repeat_only 의 범위 수 상한 (상주 서비스 constants.rs REPEAT_MAX_RANGES).
    private const int RepeatMaxRanges = 16384;

    /// 계획 파일 set.repeat_only: 이전 플레이에서 캐시를 거친 읽기로 되풀이해 읽힌 범위 (게임 중 캐시 유지가 가장 먼저 지킴).
    /// 자기 파일 표 (files) 와 [파일 번호, 오프셋, 길이, 등급] 행 (ranges) 을 가집니다. 기존 범위 목록의 파일과 겹쳐도 됩니다 (상주 서비스가 파일 ID 로 겹침을 가림).
    /// 파일은 지금 파일에서 새로 조회한 ID·길이·수정 시각이 학습 때와 같고, 허용 폴더 안이며, 압축·스파스가 아니고, 제외 사유가 없을 때만 씁니다. 파일의 데이터는 읽지 않습니다.
    /// 순위 (목록 순서) 의 앞 7분의 1 구간마다 등급 7 → 1 을 매기고, 같은 파일·같은 등급의 이어진 블록은 한 범위로 합칩니다. 고를 블록이 없으면 null.
    internal static JObject? BuildRepeatOnly(ResidentPlanGameInput game, Func<string, ResidentPlanFileInfo?> fileInfo, Func<ResidentPlanGameInput, string, bool>? fileAllowed, Func<bool>? cancelled)
    {
        if (game.RepeatReads is not { Blocks.Count: > 0 } list || game.RepeatExclusions is not { } exclusions || cancelled?.Invoke() == true)
        {
            return null;
        }

        var usable = new Dictionary<string, ResidentPlanFileInfo?>(StringComparer.OrdinalIgnoreCase);
        ResidentPlanFileInfo? Usable(string path)
        {
            if (usable.TryGetValue(path, out ResidentPlanFileInfo? known))
            {
                return known;
            }

            ResidentPlanFileInfo? verdict = null;
            if (exclusions.TryGetValue(path, out string? excluded) && excluded is null && list.Files.TryGetValue(path, out RepeatCachedFile? saved)
                && IsAllowed(game, path, fileAllowed) && !AntiCheat.IsProcessName(Path.GetFileName(path))
                && fileInfo(path) is { FileReference: not 0, Length: > 0 } info && info.FileReference == saved.FileReference && info.Length == saved.Size && info.MTimeTicks == saved.MTimeTicks
                && !FileHoldRules.IsCompressed(info.Attributes) && !FileHoldRules.IsSparse(info.Attributes))
            {
                verdict = info;
            }

            usable[path] = verdict;
            return verdict;
        }

        var picked = new List<(string Path, long Block, long Length, int Grade)>();
        var usedReferences = new Dictionary<ulong, string>();
        long total = list.Bytes;
        long before = 0;
        foreach (RepeatCachedRanked block in list.Blocks)
        {
            if (Usable(block.Path) is not { } file || block.Block * LoadBoundaries.Block >= file.Length)
            {
                continue;
            }

            if (usedReferences.TryGetValue(file.FileReference, out string? other) && !string.Equals(other, block.Path, StringComparison.OrdinalIgnoreCase))
            {
                continue; // 같은 파일 ID 가 다른 경로 이름으로 또 나오면 첫 이름만 씀
            }

            usedReferences[file.FileReference] = block.Path;
            long length = Math.Min(LoadBoundaries.Block, file.Length - (block.Block * LoadBoundaries.Block));
            int grade = total <= 0 ? 7 : LoadPhaseRules.GradeCount - 1 - (int)Math.Min(LoadPhaseRules.GradeCount - 1, before * LoadPhaseRules.GradeCount / total);
            picked.Add((block.Path, block.Block, length, grade));
            before += length;
        }

        var merged = new List<(string Path, long Offset, long Length, int Grade)>();
        foreach ((string path, long block, long length, int grade) in picked.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Block))
        {
            long offset = block * LoadBoundaries.Block;
            if (merged.Count > 0 && merged[^1].Grade == grade && string.Equals(merged[^1].Path, path, StringComparison.OrdinalIgnoreCase) && merged[^1].Offset + merged[^1].Length == offset)
            {
                merged[^1] = merged[^1] with { Length = merged[^1].Length + length };
            }
            else
            {
                merged.Add((path, offset, length, grade));
            }
        }

        if (merged.Count > RepeatMaxRanges)
        {
            merged = [.. merged.OrderByDescending(item => item.Grade).ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Offset).Take(RepeatMaxRanges)
                .OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Offset)];
        }

        if (merged.Count == 0)
        {
            return null;
        }

        string[] files = [.. merged.Select(item => item.Path).Distinct(StringComparer.OrdinalIgnoreCase)];
        Dictionary<string, int> indexes = files.Select((path, index) => (path, index)).ToDictionary(x => x.path, x => x.index, StringComparer.OrdinalIgnoreCase);
        return new JObject
        {
            {
                "files", files.Select(path =>
                {
                    ResidentPlanFileInfo info = usable[path]!;
                    var row = new JObject
                    {
                        { "path", path },
                        { "file_ref", "0x" + info.FileReference.ToString("x16", System.Globalization.CultureInfo.InvariantCulture) },
                        { "length", info.Length },
                        { "mtime_filetime", info.MTimeFileTime },
                    };
                    if (info.ChangeTimeFileTime is { } changeTime)
                    {
                        row.Add("change_time_filetime", changeTime);
                    }

                    return (object?)row;
                }).ToList()
            },
            { "ranges", merged.Select(item => (object?)new List<object?> { (long)indexes[item.Path], item.Offset, item.Length, (long)item.Grade }).ToList() },
        };
    }
}
