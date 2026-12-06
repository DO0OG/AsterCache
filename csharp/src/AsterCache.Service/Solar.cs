using AsterCache.Core.Logging;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Windows;

namespace AsterCache.Service;

/// SOLAR (설정 memory.standby_ladder): 예열한 게임 데이터를 대기 목록에서 중요한 것이 마지막에 밀려나는 순서로 두고, 밀려나기 전에 디스크 읽기 없이 다시 만져 유지합니다.
/// 예열은 중요한 것을 먼저 읽고 대기 목록은 먼저 들어온 것부터 재사용하므로, 그대로 두면 가장 중요한 데이터가 가장 먼저 밀려납니다.
/// 이 클래스는 표식 (게임별 마지막 역순 다시 읽기) 과 접근하는 일만 맡고, 언제 어떤 게임에 접근해도 되는지는 호출하는 쪽 (예열 스트림, 재예열 유지) 이 정합니다.
/// 접근은 캐시에 없는 페이지에서는 디스크 읽기가 되므로 호출하는 쪽이 디스크 대여 안에서 부릅니다. 게임이 실행 중이 아닐 때만 부르는 것이 원칙이고, 실행 중에는 그 게임이 방금 시작했을 때와 (게임 시작 시 접근) 실행되는 동안 일정 주기마다 (TouchFront 의 keeping) 그 게임 자신의 목록을 메모리 안에서만 접근하고 캐시에 없는 곳에서 멈춥니다.
internal sealed class Solar(PrewarmEnv env, ILog log, Func<DateTimeOffset> now)
{
    private readonly object _lock = new();
    private readonly Dictionary<string, LadderMark> _marks = new(StringComparer.OrdinalIgnoreCase); // 마지막으로 만든 역순 다시 읽기의 표식, 메모리에만 둠 (서비스를 다시 시작하면 없음), _lock 으로 보호
    private readonly HashSet<string> _missing = new(StringComparer.OrdinalIgnoreCase); // 역순 다시 읽기가 목록의 일부가 캐시에 없음을 발견한 게임 (재예열 점검이 다시 채울 때까지), 메모리에만 둠, _lock 으로 보호
    private readonly HashSet<string> _untouchable = new(StringComparer.OrdinalIgnoreCase); // 목록이 전부 스파스 파일이라 접근할 것이 없었던 게임 (다음 예열 스트림 뒤 역순 다시 읽기가 다시 판정할 때까지 재예열 점검이 역순 다시 읽기를 다시 시도하지 않음), 메모리에만 둠, _lock 으로 보호
    private readonly Dictionary<string, DroppedMark> _dropped = new(StringComparer.OrdinalIgnoreCase); // 식거나 빠졌다고 보아 지운 표식의 시각·그때의 재사용 양·앞에 있는 양 (재예열 점검의 식음 로그가 한 번 쓰면 버리고, 새 표식이 서도 버림), 메모리에만 둠, _lock 으로 보호
    private readonly HashSet<string> _overlooked = new(StringComparer.OrdinalIgnoreCase); // 드라이브가 바쁠 때 표본이 캐시에서 밀려난 것으로 나온 것을 이 표식에서 이미 한 번 봐 준 게임 (표식이 사라지거나 새로 서거나 warm 표본이 나오면 비움), 메모리에만 둠, _lock 으로 보호
    private DateTimeOffset? _groupAt; // 마지막으로 묶음을 새로 고친 (표식을 같은 기준으로 다시 쓴) 시각, 메모리에만 둠, _lock 으로 보호
    private DateTimeOffset _idleTouchBlockedUntil; // 게임이 실행 중이 아닐 때 접근하는 데 쓴 시간이 경과 시간의 IdleTouchShare 를 넘지 않도록 이 시각까지는 묶음 재예열을 하지 않음, 메모리에만 둠, _lock 으로 보호
    private bool _idleTouchDeferredNoted; // 위 상한 때문에 미룬 것을 이미 로그에 남겼는가 (상한이 해제되면 비움), _lock 으로 보호
    private DateTimeOffset _atRiskTouchBase; // 위험할 때의 상한 (AtRiskTouchShare): 이 시각 뒤 지난 시간의 AtRiskTouchShare 만큼이 쓸 수 있는 접근 시간 (최대 AtRiskBurstSeconds), 접근할 때마다 쓴 시간을 그 비율로 나눈 만큼 뒤로 감, 메모리에만 둠, _lock 으로 보호
    private readonly Dictionary<string, double> _touchSeconds = new(StringComparer.OrdinalIgnoreCase); // 게임마다 가장 최근에 재예열하거나 역순 다시 읽기를 만드는 데 걸린 시간 (초): 위험할 때 5% 안에 들어가는지 어림하는 데만 씀, 메모리에만 둠, _lock 으로 보호
    private bool _atRiskDeferredNoted; // 5% 상한도 다 써서 미룬 것을 이미 로그에 남겼는가 (2% 막힘이 해제되거나 위험이 없어지면 비움), _lock 으로 보호
    private readonly Dictionary<string, DateTimeOffset> _atRiskRun = new(StringComparer.OrdinalIgnoreCase); // 5% 경로로 재예열하기로 고른 게임과 고른 시각: 그 게임의 접근 시간은 5% 할당량에만 세고 2% 막힘 시간을 늘리지 않음, _lock 으로 보호

    private readonly record struct DroppedMark(DateTimeOffset At, long? RepurposedBytes, long AheadBytes);

    public bool Enabled => env.StandbyLadderEnabled();

    /// 역순 다시 읽기 (묶음 재예열·첫 역순 다시 읽기) 의 접근이 실제로 디스크에서 읽은 바이트를 알림 (읽기 집계용, 하루 읽기 상한이 셈).
    public Action<GameSettings, long>? DiskRead { get; init; }

    public bool HasMark(string game)
    {
        lock (_lock)
        {
            return _marks.ContainsKey(game);
        }
    }

    /// 역순 다시 읽기가 목록의 일부가 캐시에 없는 것을 발견해 다시 채워야 하는 게임인가.
    public bool HasMissing(string game)
    {
        lock (_lock)
        {
            return _missing.Contains(game);
        }
    }

    /// 역순 다시 읽기가 접근할 것이 하나도 없었던 (목록 전체가 스파스 파일인) 게임인가.
    public bool HasNothingToTouch(string game)
    {
        lock (_lock)
        {
            return _untouchable.Contains(game);
        }
    }

    /// 다시 채워야 한다는 표시를 지우고 있었는지 돌려줍니다 (재예열을 시도하는 시점에 부름: 읽기 전에 건너뛰면 호출한 쪽이 RestoreMissing 으로 되돌리고, 빈도는 호출한 쪽의 대기 조건이 정함).
    public bool TakeMissing(string game)
    {
        lock (_lock)
        {
            return _missing.Remove(game);
        }
    }

    /// 설정에서 제외된 게임의 표식과 다시 채움 표시를 버립니다.
    public void Prune(IReadOnlySet<string> live)
    {
        lock (_lock)
        {
            foreach (string gone in _marks.Keys.Where(k => !live.Contains(k)).ToList())
            {
                _ = _marks.Remove(gone);
            }

            _ = _missing.RemoveWhere(k => !live.Contains(k));
            _ = _untouchable.RemoveWhere(k => !live.Contains(k));
            foreach (string gone in _dropped.Keys.Where(k => !live.Contains(k)).ToList())
            {
                _ = _dropped.Remove(gone);
            }

            _ = _overlooked.RemoveWhere(k => !live.Contains(k));
        }
    }

    /// 중요도 순서 (가장 중요한 것이 앞): 순위 목록 (플레이 전체 기록의 블록 순위) 에 든 블록은 순위 순, 그 밖의 예열 블록은 읽은 순서로 그 뒤에. 순위 목록이 없으면 읽은 순서 그대로입니다.
    /// 역순 다시 읽기·재예열 (표식의 역순 다시 읽기)·게임 시작 시 접근·실행 중 유지가 모두 이 순서의 역순 (덜 중요한 것부터) 으로 접근해, 게임이 메모리를 가져가 대기 목록의 오래된 쪽부터 밀려날 때 덜 중요한 블록이 먼저 나가고 가장 중요한 블록이 가장 늦게 나가게 합니다.
    public IReadOnlyList<ReadOp> ImportanceOrder(GameSettings game, IReadOnlyList<ReadOp> reads) => env.RankedRows(game) is { } ranked ? PlayRanking.Reorder(reads, ranked) : reads;

    /// 읽은 목록을 중요도 순서의 역순으로 접근하고 표식을 남깁니다 (예열 직후, 표식 없는 게임의 첫 역순 다시 읽기). 꺼져 있거나 접근할 것이 없으면 null.
    /// made: 표식을 남겼을 때 접근한 바이트를 알림 (서비스 시작 직후 여러 게임의 역순 다시 읽기가 Regroup 에 넘길 값).
    /// protectedFirst: null 이면 스트림 끝의 역순 다시 읽기가 아님 (기존 규칙). 비어 있으면 스트림 끝의 역순 다시 읽기인데 직전에 보호한 게임이 없음: 이전 표식이 없는 게임이 접근한 전체를 다른 게임의 앞에 있는 양에서 줄임.
    /// 비어 있지 않으면 스트림 끝이고 직전에 보호로 만진 다른 게임 (만진 순서, 바이트): 이 게임과 함께 한 묶음으로 다시 표식합니다.
    /// startExe: 주면 게임 실행 파일이 시작할 때 메모리 안에서 다시 접근하는 호출 (로그 문구만 다르고 표식·묶음 계산은 같음).
    public TouchEnd? Order(GameSettings game, IReadOnlyList<ReadOp> reads, CancellationToken ct, Action<long>? made = null, IReadOnlyList<(string Game, long Bytes)>? protectedFirst = null, string? startExe = null)
    {
        if (!Enabled)
        {
            return null;
        }

        List<ReadOp> ladder = LadderOrder.Reverse(ImportanceOrder(game, reads));
        if (ladder.Count == 0)
        {
            return null;
        }

        string what = startExe is null ? "ladder" : $"cache touch at game start ({startExe})"; // 로그 줄의 주어
        LadderMark? earlier = MarkOf(game.Name); // 이 줄이 캐시 미스를 알릴 때 붙일 값을 위해 지우기 전에 잡아 둠
        long? grown = earlier is null ? null : SolarPolicy.Repurposed(earlier, env.Lists());
        TouchResult r = env.TouchRanges(ladder, ct);
        DiskRead?.Invoke(game, r.DiskBytes);
        if (startExe is null)
        {
            NoteIdleTouch(r.Seconds, game.Name); // 게임 시작 시 접근은 상한과 무관
        }

        switch (r.End)
        {
            case TouchEnd.Completed:
                if (Untouched(r))
                {
                    if (NoteNothingToTouch(game.Name))
                    {
                        log.Info($"{game.Name}: {what} has nothing to touch ({r.SkippedBytes >> 20} MiB in sparse files not touched)"); // 처음 한 번만
                    }

                    break;
                }

                LadderMark? previous = MarkOf(game.Name); // SetMark 가 덮어쓰기 전의 표식
                SetMark(game.Name, ladder, r);
                made?.Invoke(r.Bytes);
                if (protectedFirst is { Count: > 0 })
                {
                    // 보호한 게임들은 이미 접근한 만큼 다른 표식에서 줄였으므로 (alreadyReduced) 이 게임의 양만 더 줄임. 접근한 순서 그대로 한 묶음으로 A 를 실제 순서에 맞게 다시 계산
                    Regroup([.. protectedFirst.Select(p => (p.Game, p.Bytes, (LadderMark?)null)), (game.Name, r.Bytes, previous)], alreadyReduced: protectedFirst.Count, reduceWithoutPrevious: true);
                }
                else
                {
                    ReduceOthers([game.Name], [(previous, r.Bytes)], protectedFirst is not null); // 이 게임이 만진 페이지가 다른 게임의 뒤로 감
                }

                log.Info(startExe is null
                    ? $"{game.Name}: ladder ordered {r.Bytes >> 20} MiB in {r.Seconds:F1} s{Errors(r)}{Sparse(r)}"
                    : $"{game.Name}: cache touched at game start ({startExe}): {r.Bytes >> 20} MiB in {r.Seconds:F1} s (cpu {r.CpuSeconds:F1} s, {r.Maps} views, {r.Checks} checks), {r.DiskBytes >> 20} MiB read from disk{ErrorCount(r)}{Sparse(r)}");
                break;
            case TouchEnd.Canceled:
                Forget(game.Name); // 순서가 반쯤만 만들어짐: 표식 없이 둠
                log.Info($"{game.Name}: {what} stopped after {r.Bytes >> 20} MiB{Errors(r)}{Sparse(r)}");
                break;
            default:
                string since = Since(game.Name, earlier, grown);
                if (!NoteIncomplete(game.Name, r))
                {
                    log.Info($"{game.Name}: {what} was too slow without disk reads seen ({r.SlowPieces} slow pieces{Errors(r)}), skipped");
                    break;
                }

                log.Info($"{game.Name}: {what} found data missing from memory {Missing(r, ladder)}, left to the rewarm check{Sparse(r)}{since}");
                break;
        }

        return r.End;
    }

    /// 게임 실행 파일이 시작할 때 목록의 일부가 이미 메모리에 없는 게임 (역순 다시 읽기 순서로 접근하면 덜 중요한 쪽의 빈 곳에서 먼저 멈추므로 가장 중요한 앞부분에 접근하지 못함): 중요도 순서 (ImportanceOrder) 로 먼저 접근해 메모리에 남은 앞부분의 끝을 찾고 (이 프로세스의 디스크 읽기 수로 경계를 찾는 판정과 디스크 읽기 한도는 Order 와 같음),
    /// 그 앞부분만 역순 다시 읽기 순서로 다시 접근해 남은 것 가운데 가장 중요한 블록이 가장 늦게 밀려나게 합니다. 전체가 메모리에 있다는 표식은 남기지 않고 다시 채움 표시를 그대로 둬 게임이 끝난 뒤 재예열 점검이 나머지를 읽게 합니다.
    /// 다른 게임의 앞에 있는 양은 앞부분이 메모리에 있던 만큼 줄입니다 (이 게임은 표식이 없어 스트림 끝의 역순 다시 읽기와 같이 접근한 전체를 줄이는 규칙: ReduceOthers 의 withoutPreviousAll). 자기 표식은 만들지 않으므로 앞에 있는 양을 따로 셀 일이 없습니다.
    /// touch: 범위를 만드는 함수 (기본은 env.TouchRanges). keeping: 게임이 실행되는 동안 앞부분을 유지하는 호출 (호출한 쪽이 reads 를 한 번에 접근할 상한까지 잘라 줌): 전부 메모리에 있어도 표식을 새로 만들지 않고 (Order 를 부르지 않음) 앞부분을 역순 다시 읽기 순서로 접근하며, 로그 문구만 다릅니다. noneInMemory: 취소가 아니라 메모리에 하나도 남아 있지 않아 멈췄을 때 부름 (유지가 그 회차에서 끝나게).
    public TouchEnd? TouchFront(GameSettings game, IReadOnlyList<ReadOp> reads, CancellationToken ct, string startExe, Func<IReadOnlyList<ReadOp>, CancellationToken, TouchResult>? touch = null, bool keeping = false, Action? noneInMemory = null, int skippedBefore = 0)
    {
        if (!Enabled || reads.Count == 0)
        {
            return null;
        }

        if (!keeping)
        {
            reads = ImportanceOrder(game, reads); // 게임 시작 때의 호출은 읽은 순서의 목록을 넘기므로 여기서 중요도 순서로 (유지는 이미 그 순서의 목록을 넘김: 두 번 정렬하지 않음)
        }

        touch ??= env.TouchRanges;
        string what = keeping ? $"cache keeping while playing ({startExe})" : $"cache touch at game start ({startExe})";
        TouchResult find = touch(reads, ct);
        if (find.End == TouchEnd.Completed && !keeping)
        {
            return Order(game, reads, ct, startExe: startExe); // 전부 메모리에 있음 (다시 채움 표시가 낡았거나 앞의 판정이 잡음으로 멈춤): 처음부터 역순 다시 읽기 한 번
        }

        long total = reads.Sum(o => o.Length);
        long inMemory = Math.Max(0, find.Bytes - find.DiskBytes);
        if (find.End == TouchEnd.Canceled || inMemory <= 0)
        {
            if (find.End != TouchEnd.Canceled)
            {
                noneInMemory?.Invoke();
            }

            log.Info(find.End == TouchEnd.Canceled
                ? $"{game.Name}: {what} stopped after {find.Bytes >> 20} MiB{Errors(find)}{Sparse(find)}"
                : $"{game.Name}: {what} found none of the {total >> 20} MiB list in memory ({find.SlowPieces} slow pieces, {find.DiskBytes >> 20} MiB read from disk{ErrorCount(find)}), left to the rewarm check{ProbeText(find, reads, total, ct)}");
            return find.End;
        }

        // 멈춘 곳까지가 앞부분 (건너뛴 스파스 범위의 길이는 목록 위치에 들어감). 멈춘 조각 근처에서 디스크로 읽힌 만큼도 이제 메모리에 있으므로 함께 만짐
        TouchResult r = touch(LadderOrder.Reverse(PrefetchStreamer.Head(reads, find.Bytes + find.SkippedBytes)), ct);
        ReduceOthers([game.Name], [(null, inMemory)], withoutPreviousAll: true);
        string kept = $"{inMemory >> 20} MiB of {total >> 20} MiB still in memory{Stopped(find)}, in {find.Seconds + r.Seconds:F1} s (cpu {find.CpuSeconds + r.CpuSeconds:F1} s, {find.Maps + r.Maps} views, {find.Checks + r.Checks} checks), {(find.DiskBytes + r.DiskBytes) >> 20} MiB read from disk ({find.HardFaults + r.HardFaults} hard faults){ErrorCount(find)}{Sparse(find)}{(skippedBefore > 0 ? $", {skippedBefore} rounds skipped before" : string.Empty)}{(r.End == TouchEnd.Canceled ? string.Empty : ProbeText(find, reads, total, ct))}";
        log.Info(r.End == TouchEnd.Canceled
            ? $"{game.Name}: {what} stopped after {r.Bytes >> 20} MiB{Errors(r)}{Sparse(r)}"
            : keeping ? $"{game.Name}: cache kept while playing ({startExe}): {kept}" : $"{game.Name}: cache touched at game start ({startExe}): {kept}, left to the rewarm check");
        return r.End;
    }

    /// 실행 중 유지나 게임 시작 시 접근이 캐시에 없는 조각을 건너뛰며 메모리에 있던 만큼 (inMemoryBytes) 접근했을 때: 다른 게임의 먼저 재사용될 양을 그만큼 줄입니다 (TouchFront 와 같은 규칙: 이 게임은 표식이 없어 접근한 전체를 줄임).
    public void NoteKept(string game, long inMemoryBytes)
    {
        if (inMemoryBytes > 0)
        {
            ReduceOthers([game], [(null, inMemoryBytes)], withoutPreviousAll: true);
        }
    }

    /// 표식이 있는 게임의 역순 다시 읽기를 다시 만듭니다 (디스크 읽기 없음). 표식이 없거나 꺼져 있으면 null.
    /// 디스크 읽기가 섞이면 표식을 지우고 다시 채움 표시를 남겨 기존 재예열 점검에 맡깁니다: 재예열은 여기서 부르지 않으며, 재예열이 끝나 역순 다시 읽기가 다시 만들어질 때까지 재예열하지 않습니다.
    /// touched: 끝까지 접근했을 때 이전 표식과 접근한 바이트를 알림 (묶음 재예열이 Regroup 에 넘길 값).
    public TouchEnd? Refresh(GameSettings game, CancellationToken ct, Action<LadderMark, long>? touched = null)
    {
        LadderMark? mark;
        lock (_lock)
        {
            _ = _marks.TryGetValue(game.Name, out mark);
        }

        if (mark is null || !Enabled)
        {
            return null;
        }

        long? grown = SolarPolicy.Repurposed(mark, env.Lists());
        long repurposed = grown ?? 0;
        TouchResult r = env.TouchRanges(mark.Ladder, ct);
        DiskRead?.Invoke(game, r.DiskBytes);
        NoteIdleTouch(r.Seconds, game.Name);
        switch (r.End)
        {
            case TouchEnd.Completed:
                if (Untouched(r))
                {
                    _ = NoteNothingToTouch(game.Name); // 표식을 지워 주기마다 반복하지 않음
                }
                else
                {
                    SetMark(game.Name, mark.Ladder, r);
                    touched?.Invoke(mark, r.Bytes);
                }

                log.Info($"{game.Name}: cache refreshed in memory: {r.Bytes >> 20} MiB in {r.Seconds:F1} s ({repurposed >> 20} MiB repurposed of {mark.AheadBytes >> 20} MiB ahead){Errors(r)}{Sparse(r)}");
                break;
            case TouchEnd.Canceled:
                log.Info($"{game.Name}: cache refresh stopped after {r.Bytes >> 20} MiB{Errors(r)}{Sparse(r)}"); // 표식은 그대로 둠: 다음 주기에 다시 시도
                break;
            default:
                string since = Since(game.Name, mark, grown);
                if (!NoteIncomplete(game.Name, r))
                {
                    log.Info($"{game.Name}: cache refresh was too slow without disk reads seen ({r.SlowPieces} slow pieces{Errors(r)}), left to the rewarm check");
                    break;
                }

                log.Info($"{game.Name}: cache refresh found data missing from memory {Missing(r, mark.Ladder)}, left to the rewarm check{Sparse(r)}{since}");
                break;
        }

        return r.End;
    }

    /// 표식이 있는 게임 (입력 순서 그대로).
    public IReadOnlyList<GameSettings> Marked(IEnumerable<GameSettings> games) => [.. MarkedPairs(games).Select(m => m.Game)];

    /// 묶음 재예열 대상: 표식이 있는 게임 전체 (입력 순서 그대로). 그중 지금 접근할 수 있는 (usable, 없으면 모두) 게임 하나라도 재예열할 때가 됐고 직전 묶음 재예열 뒤 GroupEvery 가 지났을 때만, 아니면 빈 목록.
    /// 게이트에 막힌 게임은 때가 됐어도 시작 판정에 쓰지 않습니다: 계속 막힌 게임 하나 때문에 다른 게임에 반복해 접근하지 않게. 대기 목록은 표식이 하나라도 있을 때만 한 번 읽습니다.
    /// atRiskAllowed: 2% 상한에 막힌 중에 위험한 게임을 5% 경로로 새로 고쳐도 되는가 (등록된 게임이 하나도 실행 중이 아닐 때만 참, 없으면 허용).
    public IReadOnlyList<GameSettings> DueGroup(IEnumerable<GameSettings> games, DateTimeOffset at, Func<GameSettings, bool>? usable = null, bool capped = true, Func<bool>? atRiskAllowed = null)
    {
        List<(GameSettings Game, LadderMark Mark)> marked = MarkedPairs(games);
        DateTimeOffset? last;
        lock (_lock)
        {
            last = _groupAt;
        }

        if (marked.Count == 0 || (last is { } groupAt && at - groupAt < SolarPolicy.GroupEvery))
        {
            return [];
        }

        MemoryLists? lists = env.Lists();
        if (capped && IdleTouchBlocked(at, out DateTimeOffset until)) // 스트림 도중의 보호는 상한에 막히지 않음 (capped: false)
        {
            if (AtRiskGroup(marked, lists, at, usable, atRiskAllowed) is { } rushed)
            {
                return rushed; // 밀려날 위험이 가까워 평소의 2% 대신 5% 상한 안에서 재예열
            }

            // 상한 때문에 미룸: 때가 된 게임이 있어도 접근하지 않고 (게이트 판정도 건너뜀), 미루기 시작할 때만 한 줄 남김
            if (marked.Any(m => SolarPolicy.RefreshDue(m.Mark, lists, at)) && NoteIdleTouchDeferred())
            {
                log.Info($"cache refresh deferred: touching time is capped at {SolarPolicy.IdleTouchShare * 100:F0}% of wall time, next in {Math.Max(0, (long)(until - at).TotalSeconds)} s");
            }

            return [];
        }

        return marked.Any(m => SolarPolicy.RefreshDue(m.Mark, lists, at) && (usable?.Invoke(m.Game) ?? true)) ? [.. marked.Select(m => m.Game)] : [];
    }

    /// 표식이 있는 게임 (입력 순서 그대로) 중 어느 하나라도 앞으로 readBytes 를 더 읽으면 새로 고칠 때가 되는 경우에만 그 전체를, 아니면 빈 목록: 작은 재예열이 다른 게임의 캐시를 밀어낼 수 없을 때 스트림 앞의 보호 (와 같은 스트림 끝의 보호) 를 건너뛰는 데 씁니다.
    /// 묶음은 순서를 지켜야 하므로 하나라도 닿으면 전체를 돌려줍니다 (DueGroup 과 같음). GroupEvery·상한은 보지 않음: 이 보호는 스트림 한 번에 한 번 필요한 순서 맞추기입니다.
    public IReadOnlyList<GameSettings> MarkedAtRisk(IEnumerable<GameSettings> games, long readBytes, DateTimeOffset at)
    {
        List<(GameSettings Game, LadderMark Mark)> marked = MarkedPairs(games);
        if (marked.Count == 0)
        {
            return [];
        }

        MemoryLists? lists = env.Lists();
        return marked.Any(m => SolarPolicy.ReadReaches(m.Mark, lists, readBytes, at)) ? [.. marked.Select(m => m.Game)] : [];
    }

    /// 평소의 2% 상한에 막혔는데 위험한 (SolarPolicy.AtRisk) 게임이 있고 지금 만질 수 있으면 (usable) 새로 고칠 위험한 게임들 (입력 순서 그대로), 아니면 null (그러면 평소처럼 미룸).
    /// 5% 경로에서는 위험한 게임만 순위대로 (입력의 끝이 1순위) 고릅니다: 위험하지 않은 게임은 5% 할당량을 쓰지 않고 평소의 2% 경로에서만 재예열합니다. 쓸 수 있는 시간은 5% 상한 (AtRiskTouchShare) 의 할당량이고,
    /// 게임이 걸리는 시간은 가장 최근의 재예열로 어림하며 (모르면 역순 다시 읽기 크기 / AssumedTouchBytesPerSecond), 쌓이는 최대 (AtRiskBurstSeconds) 를 넘지 않게 잘라 한 게임은 반드시 할당량이 쌓이면 들어갑니다.
    /// 할당량에 들어가지 않는 위험한 게임을 만나면 그 아래 게임에 할당량을 쓰지 않고 다음 주기에 할당량이 쌓이길 기다립니다. 재예열 자체 (표본, 미상주에서 멈춤, 게이트) 는 평소와 같고, 고른 게임의 접근 시간은 2% 막힘 시간에 더하지 않습니다.
    /// 건너뛴 게임의 기준 기록은 (다른 게임이 접근한 만큼 먼저 재사용될 양이 줄어드는 것 말고는) 바뀌지 않습니다. allowed: 등록된 게임이 실행 중이면 거짓 (게임이 도는 동안의 CPU 사용은 평소와 같게).
    private List<GameSettings>? AtRiskGroup(List<(GameSettings Game, LadderMark Mark)> marked, MemoryLists? lists, DateTimeOffset at, Func<GameSettings, bool>? usable, Func<bool>? allowed)
    {
        List<int> atRisk = [.. Enumerable.Range(0, marked.Count).Where(i => SolarPolicy.AtRisk(marked[i].Mark, lists))];
        if (atRisk.Count == 0 || !(allowed?.Invoke() ?? true))
        {
            lock (_lock)
            {
                _atRiskDeferredNoted = false; // 위험이 없어졌으면 다음 미룸은 다시 한 번 남김
            }

            return null;
        }

        double allowance;
        lock (_lock)
        {
            allowance = Math.Min(SolarPolicy.AtRiskBurstSeconds, Math.Max(0, SolarPolicy.AtRiskTouchShare * (at - _atRiskTouchBase).TotalSeconds));
        }

        List<int> chosen = [];
        bool waiting = false;
        foreach (int i in Enumerable.Reverse(atRisk)) // 순위가 높은 위험한 게임부터
        {
            if (!(usable?.Invoke(marked[i].Game) ?? true))
            {
                continue; // 지금 접근할 수 없는 게임 (게이트): 할당량을 받지 않고 아래로
            }

            double need = Math.Min(SolarPolicy.AtRiskBurstSeconds, TouchSecondsOf(marked[i]));
            if (need > allowance)
            {
                waiting = true;
                break; // 아래 게임에 할당량을 쓰지 않고 할당량이 쌓이길 기다림
            }

            chosen.Add(i);
            allowance -= need;
        }

        string names = string.Join(", ", atRisk.Select(i => marked[i].Game.Name));
        if (chosen.Count == 0)
        {
            lock (_lock)
            {
                if (_atRiskDeferredNoted || !waiting)
                {
                    return null;
                }

                _atRiskDeferredNoted = true;
            }

            log.Info($"cache refresh deferred: the eviction risk of {names} is near but touching time is capped at {SolarPolicy.AtRiskTouchShare * 100:F0}% of wall time too");
            return null;
        }

        chosen.Sort();
        lock (_lock)
        {
            _atRiskDeferredNoted = false;
            foreach (int i in chosen)
            {
                _atRiskRun[marked[i].Game.Name] = at;
            }
        }

        log.Info($"cache refresh brought forward past the {SolarPolicy.IdleTouchShare * 100:F0}% cap, within {SolarPolicy.AtRiskTouchShare * 100:F0}% of wall time: {string.Join("; ", chosen.Select(i => $"{marked[i].Game.Name} {(SolarPolicy.Repurposed(marked[i].Mark, lists) ?? 0) >> 20} MiB repurposed of {marked[i].Mark.AheadBytes >> 20} MiB ahead"))}{(waiting || chosen.Count < atRisk.Count ? ", the others at risk wait for the share to build up" : string.Empty)}");
        return [.. chosen.Select(i => marked[i].Game)];
    }

    // 이 게임의 재예열이 걸리는 시간 (초): 가장 최근에 잰 값, 없으면 (게임 시작 시 접근으로만 기준 기록이 섬) 역순 다시 읽기 크기를 가정한 속도로 나눈 값.
    private double TouchSecondsOf((GameSettings Game, LadderMark Mark) m)
    {
        lock (_lock)
        {
            return _touchSeconds.TryGetValue(m.Game.Name, out double seconds) ? seconds : m.Mark.Ladder.Sum(o => o.Length) / SolarPolicy.AssumedTouchBytesPerSecond;
        }
    }

    /// 게임이 실행 중이 아닐 때 접근하는 데 seconds 초를 썼음을 알립니다 (게임 시작·실행 중의 접근은 알리지 않음): 다음 묶음 재예열은 그 시간의 1/IdleTouchShare 뒤로 미룹니다. 상한 안에서 막지 않고 쓴 접근 (스트림 앞·뒤의 보호, 역순 다시 읽기) 도 이 계산에는 들어갑니다. 스트림이 읽는 묶음을 곧바로 다시 만드는 시간은 읽는 일의 일부라 넣지 않습니다 (넣으면 묶음마다 50 배씩 쌓여 도중의 보호가 영영 막힘).
    /// game: 주면 그 게임이 걸린 시간을 기억해 위험할 때 5% 안에 들어가는지 어림하는 데 씁니다.
    public void NoteIdleTouch(double seconds, string? game = null)
    {
        if (seconds <= 0)
        {
            return;
        }

        DateTimeOffset end = now();
        lock (_lock)
        {
            bool atRiskPath = game is not null && _atRiskRun.Remove(game, out DateTimeOffset chosenAt) && end - chosenAt <= SolarPolicy.AtRiskAttributionWindow;
            if (!atRiskPath)
            {
                _idleTouchBlockedUntil = (end > _idleTouchBlockedUntil ? end : _idleTouchBlockedUntil) + SolarPolicy.IdleTouchWait(seconds); // 5% 경로로 고른 게임의 접근은 2% 막힘 시간을 늘리지 않음
            }

            DateTimeOffset floor = end - SolarPolicy.AtRiskTouchWait(SolarPolicy.AtRiskBurstSeconds); // 대기하는 동안 쌓이는 할당량은 AtRiskBurstSeconds 까지
            _atRiskTouchBase = (_atRiskTouchBase > floor ? _atRiskTouchBase : floor) + SolarPolicy.AtRiskTouchWait(seconds); // 실제로 걸린 시간만큼 갚음
            if (game is not null)
            {
                _touchSeconds[game] = seconds;
            }
        }
    }

    private bool IdleTouchBlocked(DateTimeOffset at, out DateTimeOffset until)
    {
        lock (_lock)
        {
            until = _idleTouchBlockedUntil;
            if (at >= until)
            {
                _idleTouchDeferredNoted = false;
                _atRiskDeferredNoted = false;
                return false;
            }

            return true;
        }
    }

    // 상한 때문에 미룬 것을 처음 알릴 때만 true.
    private bool NoteIdleTouchDeferred()
    {
        lock (_lock)
        {
            bool first = !_idleTouchDeferredNoted;
            _idleTouchDeferredNoted = true;
            return first;
        }
    }

    /// 묶음에 접근한 순서대로 (touched: 게임, 접근한 바이트, 접근 전의 표식, 가장 오래된 것이 먼저) 표식을 같은 기준 시점 (재사용 누계·대기 바이트) 으로 다시 쓰고,
    /// 이번에 접근하지 않은 표식은 앞에 있는 양을 SolarPolicy.AheadAfterOthersTouched 로 줄입니다. 대기 목록을 못 읽으면 표식은 그대로 두고 (시간 기준) 줄이기만 합니다.
    /// aheadLess: 진행 중인 스트림이 이미 읽은 양 중 끝의 역순 다시 읽기가 줄여 주지 않을 양 (스트림 도중의 보호), 캐시 대기 바이트에서 빼고 계산합니다.
    /// alreadyReduced: touched 의 앞 몇 개는 이미 다른 표식에서 줄였음 (스트림 끝의 묶음: 보호가 먼저 줄임). reduceWithoutPrevious: SolarPolicy.AheadAfterOthersTouched 의 withoutPreviousAll.
    public void Regroup(IReadOnlyList<(string Game, long Bytes, LadderMark? Previous)> touched, long aheadLess = 0, int alreadyReduced = 0, bool reduceWithoutPrevious = false)
    {
        if (touched.Count == 0)
        {
            return;
        }

        MemoryLists? lists = env.Lists();
        long[] ahead = lists is { } l ? SolarPolicy.GroupAhead(SolarPolicy.Ahead(l.CacheStandbyBytes, aheadLess), [.. touched.Select(t => t.Bytes)]) : [];
        DateTimeOffset at = now();
        lock (_lock)
        {
            for (int i = 0; lists is { } current && i < touched.Count; i++)
            {
                if (_marks.TryGetValue(touched[i].Game, out LadderMark? mark))
                {
                    _marks[touched[i].Game] = new LadderMark(at.AddTicks(i), current.CacheRepurposedBytes, ahead[i], touched[i].Bytes, mark.Ladder); // 만진 순서대로 시각을 늘려 (가장 오래된 게임이 가장 이름) 같은 묶음 안에서도 AheadAfterOthersTouched 가 앞뒤를 가림
                }
            }

            ReduceOthersLocked([.. touched.Select(t => t.Game)], [.. touched.Skip(alreadyReduced).Select(t => (t.Previous, t.Bytes))], reduceWithoutPrevious);
            _groupAt = at;
        }
    }

    private List<(GameSettings Game, LadderMark Mark)> MarkedPairs(IEnumerable<GameSettings> games)
    {
        List<(GameSettings Game, LadderMark Mark)> marked = [];
        lock (_lock)
        {
            foreach (GameSettings g in games)
            {
                if (_marks.TryGetValue(g.Name, out LadderMark? mark))
                {
                    marked.Add((g, mark));
                }
            }
        }

        return marked;
    }

    private LadderMark? MarkOf(string game)
    {
        lock (_lock)
        {
            return _marks.GetValueOrDefault(game);
        }
    }

    // except 가 아닌 표식의 A 를 줄입니다 (touched: 그 게임들이 접근하기 전의 표식과 접근한 바이트).
    private void ReduceOthers(IEnumerable<string> except, IReadOnlyList<(LadderMark? Previous, long Bytes)> touched, bool withoutPreviousAll = false)
    {
        lock (_lock)
        {
            ReduceOthersLocked(except, touched, withoutPreviousAll);
        }
    }

    private void ReduceOthersLocked(IEnumerable<string> except, IReadOnlyList<(LadderMark? Previous, long Bytes)> touched, bool withoutPreviousAll = false)
    {
        HashSet<string> skip = new(except, StringComparer.OrdinalIgnoreCase);
        foreach ((string game, LadderMark mark) in _marks.Where(m => !skip.Contains(m.Key)).Select(m => (m.Key, m.Value)).ToList())
        {
            _marks[game] = mark with { AheadBytes = SolarPolicy.AheadAfterOthersTouched(mark, touched.Select(t => (t.Previous, t.Bytes)), withoutPreviousAll) };
        }
    }

    private void SetMark(string game, IReadOnlyList<ReadOp> ladder, TouchResult r)
    {
        MemoryLists? lists = env.Lists();
        var mark = new LadderMark(now(), lists?.CacheRepurposedBytes, lists is { } l ? SolarPolicy.Ahead(l.CacheStandbyBytes, r.Bytes) : 0, r.Bytes, ladder);
        lock (_lock)
        {
            _marks[game] = mark;
            _ = _dropped.Remove(game);
            _ = _overlooked.Remove(game);
            _ = _missing.Remove(game); // 목록 전체가 메모리에 있음
            _ = _untouchable.Remove(game);
        }
    }

    // 목록이 전부 스파스 파일이라 접근한 것이 없음 (건너뛴 것만 있음): 표식도 다시 채움 표시도 세우지 않고 기존 표식은 지우며, 처음 기억할 때만 true.
    private bool NoteNothingToTouch(string game)
    {
        lock (_lock)
        {
            _ = _marks.Remove(game);
            _ = _overlooked.Remove(game);
            _ = _missing.Remove(game);
            return _untouchable.Add(game);
        }
    }

    private static bool Untouched(TouchResult r) => r.Bytes == 0 && r.SkippedBytes > 0;

    // 표식을 지우고, 디스크 읽기를 실제로 본 경우에만 다시 채움 표시를 남깁니다 (표본이 warm 이어도 재예열 점검이 다시 읽게 함). 시간 기준이나 읽기 실패만으로 끝났다면 재예열로 고쳐지지 않으므로 표시 없이 점검의 표본 판정에 맡깁니다. 표시를 세웠으면 true.
    private bool NoteIncomplete(string game, TouchResult r)
    {
        bool diskSeen = r.DiskBytes > 0;
        lock (_lock)
        {
            _ = _marks.Remove(game);
            _ = _overlooked.Remove(game);
            _ = _untouchable.Remove(game); // 디스크 읽기를 만났으면 만질 것이 있음
            if (diskSeen)
            {
                _ = _missing.Add(game);
            }
        }

        return diskSeen;
    }

    /// 재예열이 읽기 전에 건너뛰어 아무것도 채우지 못했을 때 표시를 되돌려 다음 점검에서 다시 시도하게 합니다 (그 사이 표식이 섰다면 되돌리지 않음).
    public void RestoreMissing(string game)
    {
        lock (_lock)
        {
            if (!_marks.ContainsKey(game))
            {
                _ = _missing.Add(game);
            }
        }
    }

    /// 드라이브가 바쁠 때 표본이 캐시에서 밀려난 것으로 나온 것을 이 표식에서 처음 봐 주는가 (표식이 있고 아직 안 봐 줬으면 기억하고 true). 둘째부터는 false: 바쁘지 않을 때와 같게 표식을 지워 재예열 점검에 맡김 (바쁜 상태가 이어져도 표본을 반복해 읽지 않음).
    public bool OverlookBusyCold(string game)
    {
        lock (_lock)
        {
            return _marks.ContainsKey(game) && _overlooked.Add(game);
        }
    }

    /// warm 표본이 나왔으므로 봐 준 기억을 지웁니다.
    public void ClearOverlooked(string game)
    {
        lock (_lock)
        {
            _ = _overlooked.Remove(game);
        }
    }

    /// 표식이 있는 게임이 직전에 만든 역순 다시 읽기가 접근한 바이트 (표식이 없으면 0): 스트림 도중의 보호가 스트림의 끝 역순 다시 읽기와 겹쳐 줄이지 않게 하는 데 씀.
    public long PriorTouchedBytes(string game) => MarkOf(game)?.TouchedBytes ?? 0;

    /// 표본이 캐시에서 밀려나 표식을 지웁니다: 지우기 전의 값으로 만든 로그 꼬리 (표식이 없었으면 빈 문자열) 를 돌려주고, 뒤의 재예열 점검 로그가 쓰도록 기억합니다.
    public string ForgetCold(string game)
    {
        LadderMark? mark = MarkOf(game);
        string since = Since(game, mark, mark is null ? null : SolarPolicy.Repurposed(mark, env.Lists()));
        Forget(game);
        return since;
    }

    /// 표식이 있던 게임이 식었다고 볼 때 로그 줄 끝에 붙일 말 (표식도 지우기 전에 기억한 값도 없으면 빈 문자열).
    public string SinceLadder(string game)
    {
        LadderMark? mark = MarkOf(game);
        if (mark is not null)
        {
            return SolarPolicy.SinceLadder(mark.At, now(), SolarPolicy.Repurposed(mark, env.Lists()), mark.AheadBytes);
        }

        lock (_lock)
        {
            return _dropped.Remove(game, out DroppedMark dropped) ? SolarPolicy.SinceLadder(dropped.At, now(), dropped.RepurposedBytes, dropped.AheadBytes) : string.Empty;
        }
    }

    // 지우려는 표식의 로그 꼬리를 만들고 그 값을 기억합니다 (표식이 없었으면 빈 문자열).
    private string Since(string game, LadderMark? mark, long? repurposed)
    {
        if (mark is null)
        {
            return string.Empty;
        }

        lock (_lock)
        {
            _dropped[game] = new DroppedMark(mark.At, repurposed, mark.AheadBytes);
        }

        return SolarPolicy.SinceLadder(mark.At, now(), repurposed, mark.AheadBytes);
    }

    /// 표식을 지웁니다 (재예열을 더 시도하지 않음).
    public void Forget(string game)
    {
        lock (_lock)
        {
            _ = _marks.Remove(game);
            _ = _overlooked.Remove(game);
            _ = _untouchable.Remove(game);
        }
    }

    // 다시 채움 로그의 꼬리: 역순 다시 읽기를 몇 MiB 접근하고 멈췄는지 (접근한 양이 전체에 가까우면 캐시에 없는 것은 가장 중요한 앞쪽), 느린 조각 수와 디스크에서 읽힌 양, 오류 수. N 은 건너뛴 스파스 범위를 포함한 역순 다시 읽기 전체 (건너뛴 양은 줄 끝 꼬리로 따로 보임).
    private static string Missing(TouchResult r, IReadOnlyList<ReadOp> ladder) => $"after {r.Bytes >> 20} of {ladder.Sum(o => o.Length) >> 20} MiB ({r.SlowPieces} slow pieces{(r.DiskBytes > 0 ? $", {r.DiskBytes >> 20} MiB read from disk" : string.Empty)}{(r.HardFaults > 0 ? $", {r.HardFaults} hard faults" : string.Empty)}{(r.Reason == StopReason.SlowTime ? ", stopped by slow time" : string.Empty)}{ErrorCount(r)})";

    // 경계에서 멈춘 접근의 로그 꼬리: 디스크 읽기 수가 허용치를 넘었는지 (경계), 아니면 안전망 (느린 조각의 시간 합) 에 걸렸는지
    // 오류 수와 종류별 서술 (열기 실패와 Win32 오류 번호, 파일 끝 밖, 매핑 실패, 읽기 실패, 가장 많이 실패한 파일의 경로): 종류를 모르면 (테스트의 가짜 접근) 수만.
    private static string ErrorCount(TouchResult r) => r.Errors > 0 ? $", {r.Errors} errors{(r.ErrorKinds?.Describe() is { Length: > 0 } detail ? $" ({detail})" : string.Empty)}" : string.Empty;

    // 경계를 찾은 접근 (find) 에서만 표본 확인을 하고 로그 꼬리 (앞에 쉼표) 를 돌려줍니다: 기록만 하고 판정·순서에는 쓰지 않으며, 실패해도 빈 문자열입니다.
    private string ProbeText(TouchResult find, IReadOnlyList<ReadOp> reads, long total, CancellationToken ct)
    {
        if (find.End != TouchEnd.NeedsDiskReads)
        {
            return string.Empty;
        }

        try
        {
            IReadOnlyList<(ReadOp Op, long Offset)> picks = KeepProbe.Pick(reads);
            return picks.Count > 0 && env.KeepProbeSamples([.. picks.Select(p => p.Op)], ct) is { } faults ? ", " + KeepProbe.Describe(picks, faults, total) : string.Empty;
        }
        catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException))
        {
            return string.Empty;
        }
    }

    private static string Stopped(TouchResult r) => r.End != TouchEnd.NeedsDiskReads ? string.Empty : r.Reason == StopReason.SlowTime ? " (stopped by slow time)" : " (boundary found by hard faults)";

    // 줄 끝에 붙이는 스파스 파일이라 접근하지 않은 양 (MiB 로 0 이면 빈 문자열)
    private static string Sparse(TouchResult r) => r.SkippedBytes >> 20 > 0 ? $", {r.SkippedBytes >> 20} MiB in sparse files not touched" : string.Empty;

    // 줄 끝에 붙이는 오류 수와 디스크에서 읽힌 것으로 본 양
    private static string Errors(TouchResult r) => ErrorCount(r) + (r.DiskBytes > 0 ? $", {r.DiskBytes >> 20} MiB read from disk" : string.Empty);
}
