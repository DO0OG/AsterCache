using System.Globalization;
using AsterCache.Core.Json;

namespace AsterCache.Core.Trace;

/// 되풀이해 읽힌 범위 목록을 게임별 파일 하나로 보관합니다 (읽기 기록 곁의 원시 추적 기록 이름 + 접미사).
/// 형식 버전이 다르거나 읽지 못하면 없는 것으로 넘어갑니다 (목록은 부가 정보라 없으면 지금 동작 그대로).
public static class RepeatCachedStore
{
    public const int Version = 1;
    public const string Suffix = ".repeatcached.json";

    public static string PathFor(string rawTracePath) => rawTracePath + Suffix;

    /// 블록 행은 [파일 번호, 블록 번호, 되풀이된 플레이 수, 대기 지연 합 (µs), 되풀이로 읽힌 페이지 수] 이고 순위 순입니다.
    public static void Write(string path, RepeatCachedList list, DateTimeOffset builtAtUtc)
    {
        string[] paths = [.. list.Files.Keys.Order(StringComparer.OrdinalIgnoreCase)];
        Dictionary<string, long> index = paths.Select((p, i) => (p, i)).ToDictionary(x => x.p, x => (long)x.i, StringComparer.OrdinalIgnoreCase);
        var root = new JObject
        {
            { "version", (long)Version },
            { "block_size", LoadBoundaries.Block },
            { "built_at_utc", builtAtUtc.ToString("O", CultureInfo.InvariantCulture) },
            { "plays", (long)list.Plays },
            {
                "files", paths.Select(p => (object?)new JObject
                {
                    { "path", p },
                    { "file_ref", "0x" + list.Files[p].FileReference.ToString("x16", CultureInfo.InvariantCulture) },
                    { "size", list.Files[p].Size },
                    { "mtime_ticks", list.Files[p].MTimeTicks },
                    { "change_time_ticks", list.Files[p].ChangeTimeTicks },
                }).ToList()
            },
            { "blocks", list.Blocks.Select(b => (object?)new List<object?> { index[b.Path], b.Block, (long)b.Plays, b.WaitUs, (long)b.RepeatedPages }).ToList() },
        };
        string temp = path + ".tmp";
        string text = PyJson.Dumps(root, ensureAscii: false) + "\n";
        DurableFile.WriteAllBytes(temp, PyJson.Utf8.GetBytes(PyJson.ToCrlf(text)));
        File.Move(temp, path, true);
    }

    /// 없거나 읽을 수 없거나 형식이 다르면 null.
    public static RepeatCachedList? Read(string path)
    {
        try
        {
            if (!File.Exists(path)
                || JsonRead.ReadFile(path) is not JObject root
                || !Long(root, "version", out long version) || version != Version
                || !Long(root, "block_size", out long blockSize) || blockSize != LoadBoundaries.Block
                || !Long(root, "plays", out long plays) || plays < 0 || plays > int.MaxValue
                || !root.TryGetValue("files", out object? filesValue) || filesValue is not List<object?> fileRows
                || !root.TryGetValue("blocks", out object? blocksValue) || blocksValue is not List<object?> blockRows)
            {
                return null;
            }

            var paths = new List<string>(fileRows.Count);
            var files = new Dictionary<string, RepeatCachedFile>(StringComparer.OrdinalIgnoreCase);
            foreach (object? row in fileRows)
            {
                if (row is not JObject file || !file.TryGetValue("path", out object? name) || name is not string text || text.Length == 0
                    || !file.TryGetValue("file_ref", out object? reference) || reference is not string referenceText || !ParseReference(referenceText, out ulong fileReference)
                    || !Long(file, "size", out long size) || size < 0 || !Long(file, "mtime_ticks", out long mtime) || !Long(file, "change_time_ticks", out long change))
                {
                    return null;
                }

                paths.Add(text);
                files[text] = new RepeatCachedFile(fileReference, size, mtime, change);
            }

            var blocks = new List<RepeatCachedRanked>(blockRows.Count);
            foreach (object? row in blockRows)
            {
                if (row is not List<object?> { Count: 5 } cells || cells[0] is not long file || file < 0 || file >= paths.Count
                    || cells[1] is not long block || block < 0 || cells[2] is not long count || count < 1 || count > int.MaxValue
                    || cells[3] is not long wait || wait < 0 || cells[4] is not long pages || pages < 0 || pages > int.MaxValue)
                {
                    return null;
                }

                blocks.Add(new RepeatCachedRanked(paths[(int)file], block, (int)count, wait, (int)pages));
            }

            return new RepeatCachedList(blocks, files, (int)plays);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException or OverflowException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static bool ParseReference(string text, out ulong value)
    {
        value = 0;
        return text.StartsWith("0x", StringComparison.Ordinal) && text.Length == 18 && ulong.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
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
