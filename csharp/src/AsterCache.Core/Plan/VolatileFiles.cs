namespace AsterCache.Core.Plan;

/// 게임이 플레이 중 다시 쓰는 파일 (캐시·설정·로그·세이브): 계획에서 빼고 지문 비교에서도 무시합니다. 이름만으로 정하는 규칙 (추적 기록에서 알게 된 것은 AutoTracer 의 표시 파일).
public static class VolatileFiles
{
    /// 계획 stats 에 제외한 파일과 사유를 남기는 키.
    public const string StatsKey = "excluded_files";

    public const string NameRule = "volatile file name";

    public const string BrowserCacheRule = "embedded browser cache";

    /// 이 규칙 버전보다 낮은 (또는 표지가 없는) 계획이 새 규칙에 걸리는 파일을 들고 있으면 한 번 다시 계획합니다 (계획 stats 의 표지 키).
    public const string RuleKey = "volatile_rule";

    public const long RuleVersion = 2;

    // 내장 브라우저 (Chromium 계열) 의 캐시·프로필 폴더 이름: 경로 조각이 이 이름이면 그 아래 전부가 가변 파일입니다. 게임 데이터 폴더 이름 (셰이더 캐시 등) 은 넣지 않습니다.
    private static readonly HashSet<string> BrowserFolders = new(StringComparer.OrdinalIgnoreCase) { "webcache", "gpucache", "code cache" };

    // 폴더 이름과 상관없이 내장 브라우저의 프로필 파일로만 쓰이는 이름.
    private static readonly HashSet<string> BrowserFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Network Persistent State", "TransportSecurity", "Visited Links", "the-real-index", "Cookies", "Cookies-journal", "Reporting and NEL", "Reporting and NEL-journal",
    };

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".log", ".yaml", ".yml", ".ini", ".json", ".txt", ".cfg", ".sav" };

    /// 이름 규칙에 걸리면 사유, 아니면 null: cache* / settings* 로 시작하거나 확장자가 log yaml ini json txt cfg sav, 또는 내장 브라우저 캐시 (폴더 조각이 webcache·gpucache·code cache, 또는 브라우저 프로필 파일 이름).
    public static string? NameReason(string path)
    {
        string name = Path.GetFileName(path);
        if (BrowserFiles.Contains(name) || (Path.GetDirectoryName(path) ?? string.Empty).Split('\\', '/').Any(BrowserFolders.Contains))
        {
            return BrowserCacheRule;
        }

        return name.StartsWith("cache", StringComparison.OrdinalIgnoreCase) || name.StartsWith("settings", StringComparison.OrdinalIgnoreCase) || Extensions.Contains(Path.GetExtension(name))
            ? NameRule : null;
    }

    public static bool Ignored(string path) => NameReason(path) is not null;

    /// 게임이 쓰는 파일을 게임이 실행 중이 아닐 때만 예열하는 기능 (게임이 실행 중이 아닐 때만 예열하는 범위) 에서 계속 빼는 파일의 사유, 예열해 볼 수 있으면 null.
    /// 내장 브라우저 캐시, 설정·로그·세이브 (이름과 확장자 규칙), 임시 파일에 써서 바꿔 넣는 파일 (표시 사유 TempReplacedReason·ConfirmedReplacementReason) 은 게임이 제자리에서 고쳐 쓰는 파일이 아니라서 뺍니다.
    public static string? IdleLiftExclusion(string path, IReadOnlyDictionary<string, string> marked)
    {
        if (NameReason(path) == BrowserCacheRule)
        {
            return BrowserCacheRule;
        }

        string name = Path.GetFileName(path);
        if (name.StartsWith("settings", StringComparison.OrdinalIgnoreCase) || Extensions.Contains(Path.GetExtension(name)))
        {
            return NameRule;
        }

        return marked.TryGetValue(path, out string? why) && why is TempReplacedReason or ConfirmedReplacementReason ? why : null;
    }

    /// 계획 stats 에 계획을 만들 때 반영한 추적 기록의 가변 표시 수를 남기는 키: 표시가 이보다 늘면 계획이 새 표시 파일을 들고 있는지 다시 봅니다.
    public const string MarksKey = "volatile_marks";

    /// 게임이 플레이 중에 스스로 쓰는 파일인가: 추적 기록이 가변으로 표시한 파일 (쓰기로 열었거나 플레이 사이에 수정됨, 내장 브라우저 캐시는 제외).
    /// "opened for write" 만으로 가르지 않는 이유: 게임이 한 플레이에서 쓰기를 기록 구간 밖에서 하거나 그 플레이에서 쓰지 않은 파일은 쓰기 표시가 아니라 "changed between runs" 로 남습니다
    /// (2026-11-21 Call of Duty 의 xpak_cache 데이터 파일 8 개 중 6 개). 업데이트로 바뀐 파일도 같은 표시라, 매핑 유지는 이 판정 말고도 크기 기록·업데이트 판정·변경 확인을 따로 요구합니다.
    public static bool IsGameWritten(string path, IReadOnlyDictionary<string, string> marked) => marked.ContainsKey(path) && NameReason(path) != BrowserCacheRule;

    /// 게임이 임시 파일에 쓴 뒤 원래 이름으로 바꿔 넣은 파일의 표시 사유 (예: 셰이더 캐시 .psolib 를 .psolib.tmp 로 쓰고 교체). 플레이 중 쓰기 기록에는 임시 이름만 남아 읽은 파일에 귀속되지 않던 것을 잡습니다.
    public const string TempReplacedReason = "replaced through a temporary file";

    public const string ConfirmedReplacementReason = "file identity changed between plays";

    public const string DirectWriteReason = "opened for write";

    /// 런처의 업데이트가 아닌데 플레이 사이에 크기나 수정 시각이 바뀐 파일의 표시 사유.
    public const string ChangedAloneReason = "changed between plays outside a bulk update";

    /// 임시 이름으로 볼 접미사의 최대 길이 (.tmp .new .part ~ 같은 짧은 꼬리).
    public const int MaxTempSuffixChars = 8;

    /// 업데이트로 보는 기준: 이 시간 안에 이 수 이상의 파일이 함께 바뀌었으면 한꺼번에 바뀐 것 (업데이트 반영).
    public const int BulkChangedFiles = 4;
    public static readonly TimeSpan BulkChangedWindow = TimeSpan.FromSeconds(60);

    public readonly record struct FileChange(string Path, long MTimeTicks, bool Modified, bool FileReferenceChanged = false, bool ChangeTimeChanged = false);

    /// 쓰기·세대 교체·단독 변경을 우선순위에 따라 합쳐 가변 파일과 사유를 돌려줍니다.
    public static Dictionary<string, string> ClassifyChanges(IEnumerable<string> written, IEnumerable<string> known,
        Func<string, bool?> neighborExists, IReadOnlyCollection<FileChange> changes)
    {
        var knownPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in known)
        {
            knownPaths.TryAdd(NormalizePath(path), path);
        }

        var direct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in written)
        {
            string normalized = NormalizePath(path);
            if (knownPaths.ContainsKey(normalized))
            {
                direct.Add(normalized);
                continue;
            }

            if (TryInferredTarget(path, normalized, knownPaths, neighborExists, suppressExistingNeighbor: true, out string target))
            {
                inferred.Add(NormalizePath(target));
            }
        }

        var confirmed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (FileChange change in changes.Where(change => change.FileReferenceChanged))
        {
            string path = NormalizePath(change.Path);
            if (knownPaths.ContainsKey(path))
            {
                confirmed.Add(path);
            }
        }

        var changedAlone = changes.Where(change => change.Modified || change.FileReferenceChanged || change.ChangeTimeChanged)
            .Select(change => (Path: NormalizePath(change.Path), change.MTimeTicks))
            .Where(change => knownPaths.ContainsKey(change.Path))
            .ToArray();
        var changedAlonePaths = new HashSet<string>(ChangedAlone(changedAlone).Select(NormalizePath), StringComparer.OrdinalIgnoreCase);
        var marks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string normalized, string path) in knownPaths)
        {
            bool eligible = direct.Contains(normalized) || inferred.Contains(normalized) || changedAlonePaths.Contains(normalized);
            if (!eligible)
            {
                continue; // 묶음 변경만으로는 표시하지 않지만, 다른 근거의 표시와 사유는 유지
            }

            if (direct.Contains(normalized))
            {
                marks[path] = DirectWriteReason;
            }
            else if (confirmed.Contains(normalized))
            {
                marks[path] = ConfirmedReplacementReason;
            }
            else if (inferred.Contains(normalized))
            {
                marks[path] = TempReplacedReason;
            }
            else if (changedAlonePaths.Contains(normalized))
            {
                marks[path] = ChangedAloneReason;
            }
        }

        return marks;
    }

    /// 쓰기가 잡힌 경로 가운데 알려진 파일 (known) 의 전체 경로에 짧은 접미사가 붙은 꼴이면 그 알려진 파일의 경로 (known 에 저장된 표기) 를 돌려줍니다. 이름·확장자·폴더에는 기대지 않습니다.
    public static IEnumerable<string> TempReplaced(IEnumerable<string> written, HashSet<string> known)
    {
        var knownPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in known)
        {
            knownPaths.TryAdd(NormalizePath(path), path);
        }

        foreach (string path in written)
        {
            if (TryInferredTarget(path, NormalizePath(path), knownPaths, _ => null, suppressExistingNeighbor: false, out string target))
            {
                yield return target;
            }
        }
    }

    private static string NormalizePath(string path) => path.Replace('/', '\\');

    private static bool TryInferredTarget(string path, string normalized, IReadOnlyDictionary<string, string> knownPaths,
        Func<string, bool?> neighborExists, bool suppressExistingNeighbor, out string target)
    {
        for (int suffix = 1; suffix <= MaxTempSuffixChars && suffix < normalized.Length; suffix++)
        {
            if (normalized.AsSpan(normalized.Length - suffix).IndexOf('\\') >= 0)
            {
                break;
            }

            if (!knownPaths.TryGetValue(normalized[..^suffix], out string? known))
            {
                continue;
            }

            target = known;

            if (suppressExistingNeighbor && (knownPaths.ContainsKey(normalized) || neighborExists(path) == true))
            {
                target = string.Empty;
                return false;
            }

            return true;
        }

        target = string.Empty;
        return false;
    }

    /// 크기나 수정 시각이 바뀐 파일 (경로, 새 수정 시각) 가운데 업데이트로 한꺼번에 바뀐 것을 뺀 경로: BulkChangedWindow 안에 BulkChangedFiles 개 이상이 모여 있으면 그 파일들은 업데이트로 봅니다.
    public static IEnumerable<string> ChangedAlone(IReadOnlyCollection<(string Path, long MTimeTicks)> changed)
    {
        (string Path, long MTimeTicks)[] sorted = [.. changed.OrderBy(c => c.MTimeTicks)];
        var bulk = new bool[sorted.Length];
        int end = 0;
        for (int start = 0; start < sorted.Length; start++)
        {
            end = Math.Max(end, start);
            while (end < sorted.Length && sorted[end].MTimeTicks - sorted[start].MTimeTicks <= BulkChangedWindow.Ticks)
            {
                end++;
            }

            if (end - start >= BulkChangedFiles)
            {
                for (int i = start; i < end; i++)
                {
                    bulk[i] = true;
                }
            }
        }

        return sorted.Where((_, i) => !bulk[i]).Select(c => c.Path);
    }

    /// 이름 규칙 또는 추적 기록의 가변 표시 (경로 → 사유) 에 걸리면 사유, 아니면 null: 계획 입력에서 빼는 판정과 업데이트 판정이 같은 기준을 쓰게 하는 하나의 함수.
    public static string? Reason(string path, IReadOnlyDictionary<string, string> marked) => NameReason(path) ?? (marked.TryGetValue(path, out string? why) ? why : null);

    /// 게임 프로세스 자신이 쓴 파일인가: 추적 기록의 표시 사유가 직접 쓰기이거나 임시 파일에 써서 바꿔 넣은 것 (내장 브라우저 캐시는 제외).
    public static bool IsWrittenByGame(string path, IReadOnlyDictionary<string, string> marked) =>
        NameReason(path) != BrowserCacheRule && marked.TryGetValue(path, out string? why) && why is DirectWriteReason or TempReplacedReason;

    /// 계획 파일에서 범위를 빼는 사유: 내장 브라우저 캐시와, 게임이 쓴 파일이 아닌 이유로 표시된 파일 (업데이트·세대 교체). 파일 이름이나 확장자로는 가르지 않고,
    /// 게임이 쓴 파일은 수정 시각이 바뀌어도 범위를 남기므로 (IsWrittenByGame) 빼지 않습니다.
    public static string? PlanReason(string path, IReadOnlyDictionary<string, string> marked) =>
        NameReason(path) == BrowserCacheRule ? BrowserCacheRule
        : IsWrittenByGame(path, marked) ? null
        : marked.TryGetValue(path, out string? why) ? why : null;
}
