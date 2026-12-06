namespace AsterCache.Core.Trace;

/// 로딩 구간 예열을 가늠하는 고정 수치. 근거는 Call of Duty 일곱 플레이의 기록 하나뿐이라 다른 게임에도 잠정으로 같은 값을 씁니다 (기록이 쌓이면 평가 명령으로 다시 봄).
public static class LoadPhaseRules
{
    /// 범위 목록을 배우는 최근 플레이 수와 나이별 가중 (가장 최근이 1, 한 플레이 오래될 때마다 곱함).
    public const int HistoryPlays = 5;
    public const double AgeWeight = 0.8;

    /// 범위 목록에 드는 조건: 가중 점수가 이 이상이고 나온 플레이가 이 수 이상 (플레이 기록이 이보다 적으면 그 수만큼).
    public const double MinScore = 0.35;
    public const int MinAppearances = 2;

    /// 범위 목록을 배우려고 읽는 최근 회차 수 (평가 명령의 기본값과 서비스의 재계산이 같이 씀).
    public const int ReadPlays = 8;

    /// 경기 중 로딩 구간에서 둘 이상의 플레이에 반복된 블록을 담는 최대 크기.
    public const long MatchCapBytes = 512L << 20;

    /// 게임이 실행 중이 아닐 때만 예열하는 범위 (게임이 제자리에서 고쳐 쓰는 캐시 파일의 블록) 의 최대 크기와, 그 블록이 반복돼야 하는 최소 플레이 수 (최근 ReadPlays 번 가운데).
    public const long IdleCapBytes = 1024L << 20;
    public const int IdleMinPlays = 2;

    /// 범위 목록 상한은 min(2,560 MiB, 물리 메모리의 8%).
    public const long SetCapBytes = 2560L << 20;
    public const double SetRamShare = 0.08;

    /// 실행 파일이 실행된 뒤 구간의 창: 이 시간 안에 시작된 로딩이 모두 끝날 때까지.
    public const double PhaseSeconds = 180;

    /// 큰 읽기 시작: 게임 읽기 전송이 최근 5초에 80 MiB 이상이 된 첫 초 (로딩 판정의 드라이브 읽기 문턱과 같은 값). 틈은 120초까지만 봅니다.
    public const double BulkBytes = 80d * 1024 * 1024;
    public const int BulkWindowSeconds = 5;
    public const double MaxGapSeconds = 120;

    /// 실행 파일이 실행된 뒤 이 시간 안에 시작되는 로딩도 그 구간의 로딩으로 봅니다.
    public const double LaunchSlackSeconds = 90;

    /// 필요 블록의 첫 논리 읽기 시각 a 에 대응하는 디스크 읽기: 그 블록의 첫 디스크 읽기가 a - 1초 ~ a + 10초 안에 있으면 게임이 그 읽기를 디스크에서 기다린 것으로 봅니다.
    /// 근거 (Call of Duty 일곱 플레이 가운데 집계가 있는 네 플레이): 디스크 읽기가 있는 필요 블록의 93.3~99.0% 가 이 안이고 (중앙값 0.07~0.15초, 95% 지점 0.62~1.86초),
    /// 이보다 앞선 읽기 (최대 62초 앞, 서비스 예열 등) 는 게임이 읽을 때 이미 메모리에 있던 것이고, 이보다 뒤의 읽기 (0.1~0.2%) 는 첫 읽기가 아닌 다시 읽기입니다.
    public const double MatchLeadSeconds = 1;
    public const double MatchLagSeconds = 10;

    /// 틈 예산은 같은 열쇠의 앞선 틈 관측 가운데 최근 이만큼의 아래 사분위이고, 관측이 MinGapObservations 개 미만이면 판정을 보류합니다.
    public const int GapObservations = 8;
    public const int MinGapObservations = 3;

    /// 이웃 블록 사이 빈 곳이 이 이하이면 이어서 한 덩어리로 읽습니다 (빈 곳도 함께 읽음).
    public const long ChunkMergeBytes = 1L << 20;

    /// 틈 읽기 시작 전 감지 지연과 상주 표본 (4 KiB 읽기) 수.
    public const double DetectDelaySeconds = 1;
    public const int ProbeSamples = 64;

    /// 메모리 예산: 가용에서 게임이 더 가져갈 양과 이 여유를 뺀 값. 게임 기록이 없으면 게임이 물리 메모리의 이 비율까지 쓴다고 봅니다.
    public const double ReserveMib = 1024;
    public const double GameShareOfRam = 0.40;

    /// 계획 파일 범위 목록의 전체 상한 (매핑을 유지하는 부분 + 예열 전용 부분, 등급 3 포함) 은 min(8,192 MiB, 물리 메모리의 25%). 매핑을 유지하는 부분은 위의 SetCapBytes·SetRamShare 그대로입니다.
    public const long TotalCapBytes = 8192L << 20;
    public const double TotalRamShare = 0.25;

    /// 계획 파일 범위의 등급 수 (0~7, 7 이 가장 값짐).
    public const int GradeCount = 8;

    /// 범위 목록 상한 (블록 수).
    public static long CapBlocks(double ramMib) => (long)Math.Min(SetCapBytes, ramMib * SetRamShare * 1024 * 1024) / LoadBoundaries.Block;

    /// 예열 전용 부분까지 합친 전체 상한 (블록 수).
    public static long TotalCapBlocks(double ramMib) => (long)Math.Min(TotalCapBytes, ramMib * TotalRamShare * 1024 * 1024) / LoadBoundaries.Block;
}

/// 초 단위 기록 한 줄에서 구간 가르기와 메모리 예산이 쓰는 값만 뽑은 것.
public readonly record struct PlaySecond(double T, double GameReadBytes, double AvailMib, double GameWsMib, bool Loading);

/// 실행 파일 뒤 구간: StartS 는 기록 시간축에서 구간이 시작한 초, WindowS 는 그 시작부터 마지막 로딩이 끝난 초까지, GapS 는 시작부터 큰 읽기 시작까지 (없으면 null).
public sealed record LoadPhaseSpan(double StartS, double WindowS, double? GapS);

/// 범위 목록 고르기 규칙. Weighted 가 거짓이면 가중 없이 나온 횟수만 봅니다. Plays 는 쓰는 최근 플레이 수입니다.
public sealed record LoadPhaseSetRule(bool Weighted, double MinScore, int MinAppearances, int Plays = LoadPhaseRules.HistoryPlays)
{
    public static readonly LoadPhaseSetRule Default = new(true, LoadPhaseRules.MinScore, LoadPhaseRules.MinAppearances);

    public static readonly LoadPhaseSetRule Plain2 = new(false, 0, LoadPhaseRules.MinAppearances);

    /// 계획 파일의 범위 목록을 고르는 규칙: 같은 점수·정렬에 최소 점수와 최소 등장 횟수의 문턱을 없애 한 번만 나온 블록도 상한까지 뒤쪽에 채우고, 읽을 수 있는 플레이 (ReadPlays) 를 모두 씁니다.
    /// 높은 점수가 높은 등급을 받으므로 한 번만 나온 블록은 낮은 등급이라 메모리가 모자라면 먼저 해제됩니다. 평가 명령과 기존 읽기 목록은 Default·Plain2 를 그대로 씁니다.
    public static readonly LoadPhaseSetRule FillByFrequency = new(true, 0, 1, LoadPhaseRules.ReadPlays);
}

/// 범위 목록의 블록 하나: Key 는 (파일 번호 &lt;&lt; 32 | 블록 번호), Score 는 가중 점수, TauS 는 구간 시작 뒤 처음 읽힌 시각의 중앙값 (초), Appearances 는 나온 플레이 수 (고를 때만 채움).
public readonly record struct LoadPhaseSetBlock(long Key, double Score, double TauS, int Appearances = 0);

/// 경기 중 로딩 구간에서 둘 이상의 플레이에 반복된 블록과 가장 최근에 관측한 플레이 시각.
public readonly record struct LoadPhaseMatchBlock(string Path, long Block, int Appearances, long LastSeenUtcTicks);

/// 게임이 실행 중이 아닐 때만 예열할 블록: 게임이 쓰는 파일의 블록 가운데 최근 플레이들의 첫 로딩에서 Plays 번의 플레이에 반복됐고, LatencyUs 는 그 플레이들의 디스크 읽기 지연 합 (마이크로초).
public readonly record struct LoadPhaseIdleBlock(string Path, long Block, int Plays, long LatencyUs);

/// 여러 구간의 범위 목록을 합칠 때 블록을 소유한 구간과 그 구간에서의 점수를 함께 보존합니다.
internal readonly record struct LoadPhaseSetKeyBlock(int KeyIndex, LoadPhaseSetBlock Block);

/// 구간을 가르는 규칙 (열기·흡수·열쇠 붙이기): 플레이 기록에서 배울 때 (LoadPhaseReader) 와 실행 파일이 실행될 때 (서비스) 가 같은 함수를 씁니다.
public static class LoadPhaseKeys
{
    /// 열린 구간이 있고 (openUntilS 가 시작보다 뒤) 이 시작이 그 안이면 새 구간을 열지 않고 흡수합니다 (시각은 같은 시간축의 초).
    public static bool Absorbed(double? openUntilS, double startS) => openUntilS is { } until && startS < until;

    /// 구간 순서: 새 플레이의 첫 구간이면 1, 아니면 앞 순서 + 1 (흡수한 시작은 순서를 늘리지 않음).
    public static int OrderOf(int previousOrder, bool newPlay) => newPlay ? 1 : previousOrder + 1;

    public static string KeyOf(int order, string exe) => $"{order}:{exe}";
}

/// 구간 가르기와 구간별 대상 범위 목록 고르기: 입출력과 시계 없이 값만으로 정해지는 순수 계산입니다.
public static class LoadPhaseSet
{
    public static long KeyOf(int fileId, long block) => ((long)fileId << 32) | (uint)block;

    /// 게임이 실행 중이 아닐 때만 예열하는 블록: 플레이마다 구간 전체에서 읽힌 후보 파일의 블록 (LoadPhaseRecord.IdleBlocks) 을 한 번씩 세어, 둘 이상의 플레이에서 반복된 블록을 고릅니다.
    /// 그 플레이가 추적한 파일의 ID 가 지금 파일의 ID 와 같을 때만 그 플레이의 읽기로 세므로 (새로 만들어진 파일의 옛 블록은 쓸모 없음) 플레이들 사이에 같은 파일이었던 것만 남습니다.
    /// 반복 횟수가 많은 블록부터, 같으면 읽기 지연 합이 큰 블록부터 capBlocks 개까지 돌려줍니다 (같으면 경로·블록 번호 순).
    public static List<LoadPhaseIdleBlock> SelectIdleBlocks(IReadOnlyList<LoadPhasePlayRecord> plays, Func<string, ulong?> currentFileReference, long capBlocks, Func<string, bool>? eligible = null, Func<bool>? cancelled = null)
    {
        ArgumentNullException.ThrowIfNull(plays);
        ArgumentNullException.ThrowIfNull(currentFileReference);
        var counts = new Dictionary<(string Path, long Block), (string Name, int Plays, long LatencyUs)>(new IdleBlockComparer());
        var sameFile = new Dictionary<(int Run, string Path), bool>();
        foreach (LoadPhasePlayRecord play in plays.TakeLast(LoadPhaseRules.ReadPlays))
        {
            var perPlay = new Dictionary<(string Path, long Block), (string Name, long LatencyUs)>(new IdleBlockComparer());
            foreach (LoadPhaseRecord phase in play.Phases)
            {
                CheckCancelled();
                foreach ((string path, Dictionary<long, long> blocks) in phase.IdleBlocks)
                {
                    if (!sameFile.TryGetValue((play.Run, path.ToUpperInvariant()), out bool same))
                    {
                        sameFile[(play.Run, path.ToUpperInvariant())] = same = eligible?.Invoke(path) != false && play.TraceFiles.TryGetValue(path, out IoSummaryFile? traced)
                            && traced.FileReference != 0 && currentFileReference(path) == traced.FileReference;
                    }

                    if (!same)
                    {
                        continue;
                    }

                    foreach ((long block, long latencyUs) in blocks)
                    {
                        perPlay[(path, block)] = (path, perPlay.TryGetValue((path, block), out var seen) ? Math.Max(seen.LatencyUs, latencyUs) : latencyUs);
                    }
                }
            }

            foreach (((string path, long block), (string name, long latencyUs)) in perPlay)
            {
                (string Name, int Plays, long LatencyUs) total = counts.TryGetValue((path, block), out var known) ? known : (name, 0, 0);
                counts[(path, block)] = (total.Name, total.Plays + 1, total.LatencyUs + latencyUs);
            }
        }

        CheckCancelled();
        return [.. counts
            .Where(entry => entry.Value.Plays >= LoadPhaseRules.IdleMinPlays)
            .OrderByDescending(entry => entry.Value.Plays)
            .ThenByDescending(entry => entry.Value.LatencyUs)
            .ThenBy(entry => entry.Key.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Key.Block)
            .Take((int)Math.Min(Math.Max(0, capBlocks), int.MaxValue))
            .Select(entry => new LoadPhaseIdleBlock(entry.Value.Name, entry.Key.Block, entry.Value.Plays, entry.Value.LatencyUs))];

        void CheckCancelled()
        {
            if (cancelled?.Invoke() == true)
            {
                throw new OperationCanceledException();
            }
        }
    }

    private sealed class IdleBlockComparer : IEqualityComparer<(string Path, long Block)>
    {
        public bool Equals((string Path, long Block) left, (string Path, long Block) right) =>
            left.Block == right.Block && string.Equals(left.Path, right.Path, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Path, long Block) value) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(value.Path), value.Block);
    }

    /// 경기 창에서 같은 플레이 (플레이 기록 csv 로 이어진 추적들) 가 한 번 이상 읽은 블록만 세고, 서로 다른 두 플레이 이상에서 나온 블록을 빈도·최근성 순으로 고릅니다.
    /// 현재 파일 표지는 호출자가 제공하며, 플레이 뒤 수정된 파일과 지금 파일 끝을 넘는 블록은 해당 플레이에서 제외합니다.
    /// 추적 당시의 파일 세대 (ID·크기·수정 시각·ChangeTime) 가 집계에 있으면 (TraceFiles) 지금 파일과 대조해 교체된 파일을 거르고 (표시된 값 중 하나를 읽지 못하면 제외),
    /// 그 표지가 없는 옛 집계는 지금 수정 시각이 관찰 시작보다 뒤인지로만 거르므로 수정 시각을 보존한 채 같은 크기로 바꾼 파일은 놓칩니다 (옛 집계가 새 집계로 밀려날 때까지 남는 한계).
    public static List<LoadPhaseMatchBlock> SelectMatchRanges(
        IReadOnlyList<LoadPhasePlayRecord> plays,
        IReadOnlyList<string> paths,
        IReadOnlyDictionary<string, LoadRefillFileStat?> currentFiles,
        long capBytes,
        IReadOnlySet<long>? excludedKeys = null,
        Func<string, ulong?>? currentFileReference = null,
        Func<string, long?>? currentChangeTime = null,
        Func<bool>? cancelled = null)
    {
        ArgumentNullException.ThrowIfNull(plays);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(currentFiles);
        long capBlocks = Math.Min(LoadPhaseRules.MatchCapBytes, Math.Max(0, capBytes)) / LoadBoundaries.Block;
        if (capBlocks == 0)
        {
            return [];
        }

        Func<string, ulong?>? reference = Memoized(currentFileReference);
        Func<string, long?>? changeTime = MemoizedTime(currentChangeTime);
        CheckCancelled();
        List<List<LoadPhasePlayRecord>> sessionGroups = MatchSessions(plays);
        CheckCancelled();
        if (sessionGroups.Count < 2)
        {
            return [];
        }

        var counts = new Dictionary<long, int>();
        var lastSeen = new Dictionary<long, long>();
        foreach (List<LoadPhasePlayRecord> session in sessionGroups)
        {
            CheckCancelled();
            var sessionLastSeen = new Dictionary<long, long>();
            foreach (LoadPhasePlayRecord play in session)
            {
                CheckCancelled();
                foreach (long key in play.MatchNeed.Keys)
                {
                    CheckCancelled();
                    if (key < 0 || excludedKeys?.Contains(key) == true || !MatchKeyIsCurrent(play, key, paths, currentFiles, reference, changeTime))
                    {
                        continue;
                    }

                    sessionLastSeen[key] = Math.Max(sessionLastSeen.GetValueOrDefault(key), play.ObservedAtUtc.UtcTicks);
                }
            }

            foreach ((long key, long observedTicks) in sessionLastSeen)
            {
                counts[key] = counts.GetValueOrDefault(key) + 1;
                lastSeen[key] = Math.Max(lastSeen.GetValueOrDefault(key), observedTicks);
            }
        }

        CheckCancelled();
        List<LoadPhaseMatchBlock> result = [.. counts
            .Where(candidate => candidate.Value >= 2)
            .OrderByDescending(candidate => candidate.Value)
            .ThenByDescending(candidate => lastSeen[candidate.Key])
            .ThenBy(candidate => candidate.Key >> 32)
            .ThenBy(candidate => candidate.Key & 0xFFFFFFFFL)
            .Take((int)Math.Min(capBlocks, int.MaxValue))
            .Select(candidate => new LoadPhaseMatchBlock(
                paths[(int)(candidate.Key >> 32)],
                candidate.Key & 0xFFFFFFFFL,
                candidate.Value,
                lastSeen[candidate.Key]))];
        CheckCancelled();
        return result;

        void CheckCancelled()
        {
            if (cancelled?.Invoke() == true)
            {
                throw new OperationCanceledException();
            }
        }
    }

    /// 경기 중 로딩 구간 학습이 쓰는 플레이 묶음: 같은 플레이 (MatchPlayId) 의 기록을 한 묶음으로 하고, 원시 추적 기록이 하나라도 있으면 그 묶음에서 디스크 읽기 기록은 빼 중복으로 세지 않습니다.
    internal static List<List<LoadPhasePlayRecord>> MatchSessions(IReadOnlyList<LoadPhasePlayRecord> plays) =>
        [.. plays
            .Where(play => play.MatchWindowCovered && !string.IsNullOrEmpty(play.MatchPlayId))
            .GroupBy(play => play.MatchPlayId!, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Max(play => play.ObservedAtUtc))
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.Any(play => !play.FromDiskLog) ? group.Where(play => !play.FromDiskLog).ToList() : group.ToList())];

    /// 그 플레이의 경기 블록 key 가 지금 파일에서도 유효한가: 게임이 쓴 파일이 아니고, 지금 파일이 있고 그 블록이 파일 안에 들며, 읽을 때와 같은 세대의 파일이어야 합니다.
    internal static bool MatchKeyIsCurrent(LoadPhasePlayRecord play, long key, IReadOnlyList<string> paths, IReadOnlyDictionary<string, LoadRefillFileStat?> currentFiles,
        Func<string, ulong?>? currentFileReference, Func<string, long?>? currentChangeTime = null)
    {
        int fileId = (int)(key >> 32);
        if ((uint)fileId >= (uint)paths.Count)
        {
            return false;
        }

        string path = paths[fileId];
        return play.WrittenPaths?.Contains(path) != true
            && currentFiles.TryGetValue(path, out LoadRefillFileStat? file)
            && file is { } stat
            && stat.Size > 0
            && (key & 0xFFFFFFFFL) * LoadBoundaries.Block < stat.Size
            && SameGeneration(play, path, stat, currentFileReference, currentChangeTime, timeRule: true);
    }

    /// 플레이가 파일을 읽을 때의 세대가 지금 파일과 같은가. 추적 당시 표지 (TraceFiles) 가 있으면 크기·수정 시각·파일 ID·ChangeTime 을 대조합니다 (저장된 ID 나 ChangeTime 을 지금 알 수 없으면 다른 것으로 봄).
    /// timeRule 이면 표지가 있든 없든 지금 수정 시각이 그 플레이의 관찰 시작보다 뒤인 파일도 다른 것으로 봅니다 (표지가 없는 옛 집계의 호환 경로).
    /// gameWritten 이 참이면 (게임 프로세스 자신이 쓴 파일) 쓸 때마다 바뀌는 크기·수정 시각·ChangeTime 은 보지 않고 파일 ID 만 대조합니다.
    internal static bool SameGeneration(LoadPhasePlayRecord play, string path, LoadRefillFileStat current, Func<string, ulong?>? currentFileReference,
        Func<string, long?>? currentChangeTime, bool timeRule, bool gameWritten = false)
    {
        if (gameWritten)
        {
            return !play.TraceFiles.TryGetValue(path, out IoSummaryFile? writtenTrace) || writtenTrace.FileReference == 0
                || (currentFileReference?.Invoke(path) is { } writtenNow && writtenNow == writtenTrace.FileReference);
        }

        if (play.TraceFiles.TryGetValue(path, out IoSummaryFile? traced))
        {
            if (traced.ChangedDuringSession)
            {
                return false;
            }

            if ((traced.Size >= 0 && traced.Size != current.Size) || (traced.MTimeTicks >= 0 && traced.MTimeTicks != current.MTimeTicks))
            {
                return false;
            }

            if (traced.FileReference != 0 && (currentFileReference?.Invoke(path) is not { } now || now != traced.FileReference))
            {
                return false;
            }

            if (traced.ChangeTimeTicks >= 0 && (currentChangeTime?.Invoke(path) is not { } changeTime || changeTime != traced.ChangeTimeTicks))
            {
                return false;
            }
        }

        return !timeRule || current.MTimeTicks <= play.ObservedAtUtc.UtcTicks;
    }

    /// 파일 ID 조회를 경로마다 한 번만 하게 감쌉니다 (조회는 파일을 여는 일이라 같은 경로를 반복해서 열지 않음).
    internal static Func<string, ulong?>? Memoized(Func<string, ulong?>? lookup)
    {
        if (lookup is null)
        {
            return null;
        }

        var known = new Dictionary<string, ulong?>(StringComparer.OrdinalIgnoreCase);
        return path =>
        {
            if (!known.TryGetValue(path, out ulong? id))
            {
                known[path] = id = lookup(path);
            }

            return id;
        };
    }

    /// ChangeTime 도 파일별로 한 번만 조회하도록 합니다.
    internal static Func<string, long?>? MemoizedTime(Func<string, long?>? lookup)
    {
        if (lookup is null)
        {
            return null;
        }

        var known = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
        return path =>
        {
            if (!known.TryGetValue(path, out long? ticks))
            {
                known[path] = ticks = lookup(path);
            }

            return ticks;
        };
    }

    /// 여러 구간의 후보를 점수순으로 합칩니다. 같은 블록은 가장 높은 점수의 구간에 한 번만 남깁니다.
    internal static List<LoadPhaseSetKeyBlock> SelectAcrossKeys(
        IReadOnlyList<IReadOnlyList<IReadOnlyDictionary<long, float>>> historiesByKey,
        LoadPhaseSetRule rule,
        Func<bool>? cancelled = null)
    {
        var bestByBlock = new Dictionary<long, LoadPhaseSetKeyBlock>();
        for (int keyIndex = 0; keyIndex < historiesByKey.Count; keyIndex++)
        {
            CheckCancelled();
            foreach (LoadPhaseSetBlock block in Select(historiesByKey[keyIndex], long.MaxValue, rule, cancelled))
            {
                CheckCancelled();
                if (!bestByBlock.TryGetValue(block.Key, out LoadPhaseSetKeyBlock previous) || block.Score > previous.Block.Score)
                {
                    bestByBlock[block.Key] = new LoadPhaseSetKeyBlock(keyIndex, block);
                }
            }
        }

        CheckCancelled();
        List<LoadPhaseSetKeyBlock> ordered = [.. bestByBlock.Values
            .OrderByDescending(candidate => candidate.Block.Score)
            .ThenBy(candidate => candidate.KeyIndex)
            .ThenBy(candidate => candidate.Block.TauS)
            .ThenBy(candidate => candidate.Block.Key)];
        CheckCancelled();
        return ordered;

        void CheckCancelled()
        {
            if (cancelled?.Invoke() == true)
            {
                throw new OperationCanceledException();
            }
        }
    }

    /// 초 단위 기록에서 구간을 가릅니다. startS 는 구간을 연 실행 파일이 실행된 시각 (기록 시간축) 이고 구간의 0초입니다.
    /// 구간 끝은 시작 뒤 PhaseSeconds 안에 시작된 로딩 (실행 파일보다 먼저 시작해 이어지는 로딩 포함) 이 모두 끝나는 초로, 로딩 판정의 끝에 정숙 판정의 꼬리가 붙어 있으며 구간을 닫는 데만 씁니다.
    /// 큰 읽기 시작은 실행 파일이 실행된 뒤의 행만 기록된 시각으로 센 5초 창으로 잽니다 (초를 건너뛴 기록도 행 수가 아니라 시각을 따름).
    public static LoadPhaseSpan? Split(IReadOnlyList<PlaySecond> secs, double startS)
    {
        var segments = new List<(int First, int Last)>();
        int from = -1;
        for (int i = 0; i < secs.Count; i++)
        {
            if (secs[i].Loading && from < 0)
            {
                from = i;
            }
            else if (!secs[i].Loading && from >= 0)
            {
                segments.Add((from, i - 1));
                from = -1;
            }
        }

        if (from >= 0)
        {
            segments.Add((from, secs.Count - 1));
        }

        int open = segments.FindIndex(s => secs[s.Last].T >= startS);
        if (open < 0 || secs[segments[open].First].T - startS > LoadPhaseRules.LaunchSlackSeconds)
        {
            return null;
        }

        double end = startS;
        for (int k = open; k < segments.Count && secs[segments[k].First].T < startS + LoadPhaseRules.PhaseSeconds; k++)
        {
            end = Math.Max(end, secs[segments[k].Last].T);
        }

        int firstRow = 0;
        while (firstRow < secs.Count && secs[firstRow].T < startS)
        {
            firstRow++;
        }

        double? gap = null;
        double window = 0;
        int left = firstRow;
        for (int i = firstRow; i < secs.Count && secs[i].T - startS <= LoadPhaseRules.MaxGapSeconds; i++)
        {
            window += secs[i].GameReadBytes;
            while (secs[left].T <= secs[i].T - LoadPhaseRules.BulkWindowSeconds)
            {
                window -= secs[left++].GameReadBytes;
            }

            if (window >= LoadPhaseRules.BulkBytes)
            {
                gap = secs[i].T - startS;
                break;
            }
        }

        return new LoadPhaseSpan(startS, end - startS, gap);
    }

    /// 앞선 플레이들의 필요 블록 (키 → 처음 읽힌 초) 가운데 최근 rule.Plays (기본 HistoryPlays) 개로 범위 목록을 고릅니다: 점수 S = 나온 플레이의 가중 합 ÷ 가중 총합,
    /// 점수와 나온 횟수가 규칙을 넘는 블록만 (S 내림, 처음 읽힌 초 오름, 키 순) 정렬해 capBlocks 개까지.
    public static List<LoadPhaseSetBlock> Select(IReadOnlyList<IReadOnlyDictionary<long, float>> historyOldestFirst, long capBlocks, LoadPhaseSetRule rule,
        Func<bool>? cancelled = null)
    {
        int n = Math.Min(historyOldestFirst.Count, rule.Plays);
        if (n == 0 || capBlocks <= 0)
        {
            return [];
        }

        var weights = new double[n];
        for (int i = 0; i < n; i++)
        {
            CheckCancelled();
            weights[i] = rule.Weighted ? Math.Pow(LoadPhaseRules.AgeWeight, n - 1 - i) : 1;
        }

        double total = weights.Sum();
        int minCount = Math.Min(rule.MinAppearances, n);
        var found = new Dictionary<long, (double Weight, List<float> Times)>();
        for (int i = 0; i < n; i++)
        {
            CheckCancelled();
            foreach ((long key, float t) in historyOldestFirst[historyOldestFirst.Count - n + i])
            {
                CheckCancelled();
                if (!found.TryGetValue(key, out (double Weight, List<float> Times) entry))
                {
                    entry = (0, []);
                }

                entry.Times.Add(t);
                found[key] = (entry.Weight + weights[i], entry.Times);
            }
        }

        var chosen = new List<LoadPhaseSetBlock>();
        foreach ((long key, (double weight, List<float> times)) in found)
        {
            CheckCancelled();
            double score = weight / total;
            if (times.Count >= minCount && score >= rule.MinScore)
            {
                chosen.Add(new LoadPhaseSetBlock(key, score, Median(times), times.Count));
            }
        }

        chosen.Sort((a, b) =>
        {
            int c = b.Score.CompareTo(a.Score);
            c = c != 0 ? c : a.TauS.CompareTo(b.TauS);
            return c != 0 ? c : a.Key.CompareTo(b.Key);
        });
        CheckCancelled();
        return chosen.Count > capBlocks ? chosen.GetRange(0, (int)capBlocks) : chosen;

        void CheckCancelled()
        {
            if (cancelled?.Invoke() == true)
            {
                throw new OperationCanceledException();
            }
        }
    }

    internal static double Median(List<float> values)
    {
        values.Sort();
        int mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + (double)values[mid]) / 2;
    }
}
