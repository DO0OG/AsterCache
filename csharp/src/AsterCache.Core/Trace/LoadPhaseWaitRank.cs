namespace AsterCache.Core.Trace;

/// 범위 목록 고르기 결과 요약: 쓴 기록 수, 점수가 있는 후보 블록 수, 고른 블록 수와 점수 합, 후보 전체의 점수 합 (마이크로초).
public readonly record struct LoadPhaseWaitSummary(int Plays, long CandidateBlocks, long SelectedBlocks, double SelectedScoreUs, double TotalScoreUs);

/// 계획 파일을 만들 때 검사를 거친 뒤의 결과: 저장된 후보 수 (StoredBlocks), 채운 블록 수와 바이트, 점수 합과 후보 전체의 점수 합 (마이크로초).
/// FellBack 이 참이면 검사를 통과한 후보가 하나도 없어 이 방식을 쓰지 않고 이전 방식의 범위로 내보낸 것입니다.
public readonly record struct LoadPhaseWaitFinal(long StoredBlocks, long Blocks, long Bytes, double ScoreUs, double TotalScoreUs, bool FellBack);

/// 고른 블록 (순위순), 그 파일들의 지금 크기·수정 시각, 요약.
public sealed record LoadPhaseWaitSelection(List<LoadPhaseCandidate> Ranked, Dictionary<string, LoadRefillFileStat> Files, LoadPhaseWaitSummary Summary);

/// 플레이 전체 읽기 기록의 디스크 대기 시간으로 예열 범위를 고르는 순수 계산입니다 (입출력 없음).
/// 블록 (64 KiB) 의 점수는 그 블록에 겹친, 캐시를 거치는 읽기의 지연 합입니다. 같은 블록을 여러 번 읽었으면 모두 더하므로 캐시에서 자주 밀려나 다시 디스크로 가는 블록의 점수가 큽니다.
public static class LoadPhaseWaitRank
{
    /// 계획 파일 범위의 등급 경계: 점수순으로 채운 누적 바이트가 TopTierBytes 까지는 TopGrade, TopTierBytes 와 MidTierBytes 사이는 MidGrade, 그 뒤는 LowGrade 입니다.
    /// 상주 서비스는 게임 실행 중 다시 읽기에서 한 회차에 읽을 범위를 고를 때만 등급을 씁니다 (rust/resident/src/reread_rules.rs 의 choose_ranges 가 높은 등급부터 회차 상한까지 고르고 같은 등급은 파일·오프셋 순으로).
    /// 게임을 실행하기 전의 예열은 등급과 관계없이 계획 파일에 적은 물리 위치 순서로 읽습니다. 점수가 높은 범위가 다시 읽기에서 먼저 고르면 되므로 등급 수는 세 개면 충분하고, 등급이 적을수록 이웃 블록이 같은 등급으로 합쳐져 범위 수 (16,384개 상한) 가 덜 늘어납니다.
    public const long TopTierBytes = 512L << 20;
    public const long MidTierBytes = 2048L << 20;
    public const int TopGrade = 7;
    public const int MidGrade = 4;
    public const int LowGrade = 1;

    /// 앞에서 before 바이트를 채운 뒤 들어가는 블록의 등급.
    public static int GradeOf(long before) => before < TopTierBytes ? TopGrade : before < MidTierBytes ? MidGrade : LowGrade;

    /// 계획 파일을 만들 때 검사에서 빠지는 후보를 채울 수 있게, 상한의 이 배수까지 범위 목록 파일에 저장합니다 (계획 파일이 상한까지 다시 채움).
    public const int StoreFactor = 2;

    /// 읽기 하나의 지연을 그 읽기가 걸친 블록에 겹친 바이트 비율로 나눠 더합니다. 블록 번호가 32비트에 담기지 않거나 범위가 넘치는 읽기는 건너뜁니다.
    internal static void Spread(Dictionary<long, double> scores, int fileId, long offset, long length, long latencyUs)
    {
        if (offset < 0 || length <= 0 || offset > long.MaxValue - length || (offset + length - 1) / LoadBoundaries.Block > uint.MaxValue)
        {
            return;
        }

        long end = offset + length;
        for (long block = offset / LoadBoundaries.Block; block <= (end - 1) / LoadBoundaries.Block; block++)
        {
            long from = Math.Max(offset, block * LoadBoundaries.Block);
            long to = Math.Min(end, (block + 1) * LoadBoundaries.Block);
            long key = LoadPhaseSet.KeyOf(fileId, block);
            scores[key] = scores.GetValueOrDefault(key) + ((double)latencyUs * (to - from) / length);
        }
    }

    /// 플레이 기록 (오래된 순, WaitUs 가 있는 것만) 최근 LoadPhaseRules.ReadPlays 개의 점수를 최신순 가중 (1, 0.8, 0.64, …) 으로 더하고 가중치 합으로 나눠, 점수가 큰 블록부터 capBlocks 개까지 고릅니다.
    /// 한 플레이에만 나온 블록도 후보입니다. 플레이가 읽을 때와 세대가 다른 파일 (크기·수정 시각·ID·ChangeTime, 플레이 시작 뒤에 수정된 파일) 과 지금 쓸 수 없는 파일 (stat 이 null) 의 블록은 그 플레이에서 뺍니다.
    public static LoadPhaseWaitSelection Select(IReadOnlyList<LoadPhasePlayRecord> plays, LoadPhasePaths table, Func<string, LoadRefillFileStat?> stat, long capBlocks,
        Func<string, ulong?>? currentFileReference = null, Func<string, long?>? currentChangeTime = null, Func<bool>? cancelled = null)
    {
        ArgumentNullException.ThrowIfNull(plays);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(stat);
        Func<string, ulong?>? reference = LoadPhaseSet.Memoized(currentFileReference);
        Func<string, long?>? changeTime = LoadPhaseSet.MemoizedTime(currentChangeTime);
        LoadPhasePlayRecord[] used = [.. plays.Where(play => play.WaitUs is not null).TakeLast(LoadPhaseRules.ReadPlays)];
        var files = new Dictionary<string, LoadRefillFileStat>(StringComparer.OrdinalIgnoreCase);
        var current = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase);
        var total = new Dictionary<long, double>();
        double weightSum = 0;
        for (int i = 0; i < used.Length; i++)
        {
            CheckCancelled();
            LoadPhasePlayRecord play = used[i];
            double weight = Math.Pow(LoadPhaseRules.AgeWeight, used.Length - 1 - i);
            weightSum += weight;
            var sameGeneration = new Dictionary<int, bool>();
            int seen = 0;
            foreach ((long key, double waitUs) in play.WaitUs!)
            {
                if (++seen % 4096 == 0)
                {
                    CheckCancelled();
                }

                int fileId = (int)(key >> 32);
                if (!sameGeneration.TryGetValue(fileId, out bool same))
                {
                    string path = table.Paths[fileId];
                    if (!current.TryGetValue(path, out LoadRefillFileStat? now))
                    {
                        current[path] = now = stat(path);
                    }

                    sameGeneration[fileId] = same = now is { } fileStat && LoadPhaseSet.SameGeneration(play, path, fileStat, reference, changeTime, timeRule: true);
                }

                if (same && (key & 0xFFFFFFFFL) * LoadBoundaries.Block < current[table.Paths[fileId]]!.Value.Size)
                {
                    total[key] = total.GetValueOrDefault(key) + (weight * waitUs);
                }
            }
        }

        CheckCancelled();
        double totalScore = 0;
        var ranked = new List<KeyValuePair<long, double>>(total.Count);
        foreach ((long key, double sum) in total)
        {
            if (sum > 0)
            {
                ranked.Add(new KeyValuePair<long, double>(key, sum / weightSum));
                totalScore += sum / weightSum;
            }
        }

        CheckCancelled();
        ranked.Sort((a, b) =>
        {
            int c = b.Value.CompareTo(a.Value);
            return c != 0 ? c : a.Key.CompareTo(b.Key);
        });
        int take = (int)Math.Min(Math.Max(0, capBlocks), ranked.Count);
        var chosen = new List<LoadPhaseCandidate>(take);
        double chosenScore = 0;
        for (int i = 0; i < take; i++)
        {
            string path = table.Paths[(int)(ranked[i].Key >> 32)];
            chosen.Add(new LoadPhaseCandidate(path, ranked[i].Key & 0xFFFFFFFFL, ranked[i].Value));
            chosenScore += ranked[i].Value;
            files[path] = current[path]!.Value;
        }

        return new LoadPhaseWaitSelection(chosen, files, new LoadPhaseWaitSummary(used.Length, ranked.Count, take, chosenScore, totalScore));

        void CheckCancelled()
        {
            if (cancelled?.Invoke() == true)
            {
                throw new OperationCanceledException();
            }
        }
    }
}
