using AsterCache.Core.Logging;
using AsterCache.Windows;

namespace AsterCache.Service;

/// 우선순위를 적용한 수의 집계 (로그 한 줄과 판단용 기록을 만드는 데만 씁니다). 적용·복원·비우기 어디서든 쓰기에 실패한 것은 사유별로 같은 칸에 셉니다.
internal sealed class YieldTally
{
    public int Seen; // 빠른 경로가 확인한 새 프로세스
    public int Excluded; // 그 가운데 제외 규칙이나 조회 실패로 대상이 되지 않은 수
    public int Memory; // 메모리 우선순위를 매우 낮음으로 낮춘 수
    public int InUse; // 쓰고 있는 프로세스의 메모리 우선순위를 보통보다 낮음으로 낮춘 수
    public int Io;
    public int Cpu;
    public int CpuKept; // CPU 등급이 보통이라 낮출 대상이었지만 실시간 스레드가 보여 낮추지 않은 수
    public int Switched; // 쓰고 있다가 쉬게 됐거나 그 반대라 메모리 우선순위 값을 바꾼 수
    public int Denied; // 쓰기 실패 사유: 접근 거부
    public int Ended; // 그 사이 끝났거나 번호를 다른 프로세스가 이어받아 쓰지 않은 것
    public int Other; // 그 밖의 쓰기 실패 (상태 파일을 쓰지 못해 낮추지 않은 것 포함)
    public int Pending; // 되돌리지 못하고 기록에 남겨 다시 시도할 항목 (조회 불명·접근 거부 등)
    public int Changed; // 되돌릴 때 현재 값이 서비스가 적용한 값이 아니라 (프로그램이 스스로 바꿈) 건드리지 않은 수

    public int Failed => Denied + Ended + Other;

    public bool Any => Seen + Excluded + Memory + InUse + Io + Cpu + Switched + CpuKept + Failed + Pending + Changed > 0;

    private readonly SortedSet<string> _otherCodes = []; // "그 밖" 실패의 오류 번호 (같은 번호는 한 번만)

    public string FailureText => $"{Failed} failed ({Denied} access denied, {Ended} ended, {Other} other{(_otherCodes.Count == 0 ? string.Empty : ": " + string.Join(", ", _otherCodes))})";

    /// 되돌리기 한 줄에 덧붙일 말 (할 말이 없으면 빈 문자열).
    public string RestoreText => Failed + Pending + Changed == 0 ? string.Empty : $", {Pending} left pending for a retry, {Changed} left alone because the program changed them, {FailureText}";

    public void Count(ProcessWriteOutcome outcome)
    {
        Count(outcome.Result);
        if (outcome.Result == WriteResult.Failed && outcome.Error.CodeText.Length > 0)
        {
            _ = _otherCodes.Add(outcome.Error.CodeText);
        }
    }

    public void Count(WriteResult result)
    {
        switch (result)
        {
            case WriteResult.Denied:
                Denied++;
                break;
            case WriteResult.Ended:
                Ended++;
                break;
            case WriteResult.Failed:
                Other++;
                break;
            case WriteResult.Changed:
                Changed++;
                break;
        }
    }

    public void Add(YieldTally other)
    {
        Seen += other.Seen;
        Excluded += other.Excluded;
        Memory += other.Memory;
        InUse += other.InUse;
        Io += other.Io;
        Cpu += other.Cpu;
        CpuKept += other.CpuKept;
        Switched += other.Switched;
        Denied += other.Denied;
        Ended += other.Ended;
        Other += other.Other;
        Pending += other.Pending;
        Changed += other.Changed;
        _otherCodes.UnionWith(other._otherCodes);
    }

    public void Clear()
    {
        (Seen, Excluded, Memory, InUse, Io, Cpu, CpuKept, Switched, Denied, Ended, Other, Pending, Changed) = (0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        _otherCodes.Clear();
    }
}

/// BackgroundYield 의 빠른 경로: 등록 게임이 도는 동안 새로 뜬 프로세스를 약 3 초 안에 알아채 기존 Select·Lower 를 그 프로세스들에만 돌립니다 (설정 memory.background_yield_fast).
/// 새 프로세스는 프로세스 번호 목록 (열지 않음, 한 번에 약 0.05 ms) 의 차이로만 알아채고, 연속 두 번 보인 번호만 (1.5 초 간격, 최대 3 초) 이름·경로를 확인합니다: 한 번만 보이고 다음 점검 전에 끝난 프로세스는 열지도 상태 파일에 쓰지도 않습니다.
/// 대상에서 빼는 규칙과 판정 순서, 열기 권한은 2 분 주기의 유지와 같습니다 (같은 Select·Lower). 작업 집합 비우기는 하지 않고, 복원은 기존 상태 파일 경로를 그대로 씁니다.
/// shortcut: 두 점검 사이에 끝났다가 같은 번호를 다른 프로세스가 이어받으면 알아채지 못합니다 (쓰기 전의 같은 프로세스 확인이 거르며, 2 분 유지가 이름이 다를 때만 다시 고름), 필요하면 번호 대신 생성 시각을 비교하도록 올림.
public sealed partial class BackgroundYield
{
    public static readonly TimeSpan FastEvery = TimeSpan.FromMilliseconds(1500);

    /// 실제 점검 간격 (시험이 짧게 바꿈).
    internal TimeSpan FastInterval { get; set; } = FastEvery;

    private HashSet<int> _seen = []; // 이미 처리했거나 세션 시작 때 떠 있던 프로세스 번호
    private readonly List<ProcessUsage> _scan = []; // 점검 한 번에 한 번 읽는 시스템 조회 결과 (부모 번호와 생성 시각 포함, 프로세스를 열지 않음): 처음 보인 번호의 부모 확인과 물려받은 자식 판정이 함께 씀
    private Dictionary<int, ProcessUsage>? _scanByPid;
    private bool _scanRead;
    private bool _scanOk; // 읽은 조회가 성공했는가
    private readonly HashSet<int> _runningIds = []; // 점검마다 읽는 실행 중 번호 (집합을 재사용)
    private readonly Dictionary<int, YieldTarget> _undecided = []; // 부모 확인을 하지 못해 (조회 실패, 생성 시각 모름) 물려받았는지 정하지 못한 대상: 유지·세션 끝·재시도가 다시 판정
    private const int MaxUndecided = 256;
    private HashSet<int> _pending = []; // 직전 점검에서 처음 보인 번호 (이번에도 있으면 처리)
    private readonly YieldTally _fastTally = new(); // 다음 유지 로그에 실을 집계: 빠른 경로와 그 밖의 곳 (작업 집합 비우기, 세션 중 되돌리기) 이 모은 것
    private bool _gameRunning; // 마지막으로 본 등록 게임 실행 여부 (세션 시작과 30 초 틱에서 갱신)
    private volatile bool _fastOn;
    private volatile TaskCompletionSource _fastSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _fastWarned;
    private readonly Dictionary<int, long> _deferred = []; // 빠른 경로가 골랐지만 그때 쓰고 있는 것으로 보여 메모리 쪽을 건너뛴 프로세스 (번호와 생성 시각), 2분 유지에서 쉬는 것으로 판정되면 낮춤
    private long _appliedTotal;

    /// 서비스가 시작된 뒤 새로 우선순위를 적용한 프로세스 수의 누계 (초 단위 기록이 초마다 읽어 차이를 남김, 다른 스레드에서 읽음).
    public long AppliedTotal => Interlocked.Read(ref _appliedTotal);

    private bool FastEnabled => Enabled && settings().Memory.BackgroundYieldFast;

    /// 서비스가 도는 동안 1.5 초마다 FastTick 을 부릅니다. 세션이 없으면 신호를 기다리며 깨지 않습니다.
    public async Task RunFastAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                if (_fastOn)
                {
                    await Task.Delay(FastInterval, ct).ConfigureAwait(false);
                    FastTick();
                }
                else
                {
                    await _fastSignal.Task.WaitAsync(ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 서비스 종료
        }
    }

    private void StartFast(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        _seen = [.. processes.Select(p => p.Pid)];
        _pending = [];
        _deferred.Clear();
        _gameRunning = GameRunning(processes);
        _fastOn = true;
        _ = _fastSignal.TrySetResult();
    }

    // 세션 끝: 모아 둔 집계를 로그에 남기고, 시작 신호가 완료된 상태일 때만 새 신호로 바꿔 다음 세션까지 기다리게 함 (EndLocked 가 부름).
    // 세션 밖에서 EndLocked 가 다시 불려도 (되돌리기에 실패한 항목이 남은 경우) 루프가 기다리는 신호를 바꾸지 않아야 다음 시작이 루프를 깨웁니다.
    private void EndFast()
    {
        _fastOn = false;
        if (_fastSignal.Task.IsCompleted)
        {
            _fastSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        (_seen, _pending) = ([], []);
        _deferred.Clear();
        LogTally(new YieldTally(), null);
    }

    /// 새로 확인된 프로세스에 우선순위를 적용합니다. 락을 잡지 못하면 (세션 시작·끝이나 유지가 도는 중) 이번은 건너뜁니다.
    internal void FastTick()
    {
        if (!Monitor.TryEnter(_lock))
        {
            return;
        }

        try
        {
            _scanRead = false;
            if (!_active || !FastEnabled)
            {
                return;
            }

            env.ProcessIds(_runningIds);
            HashSet<int> now = _runningIds;
            foreach (int gone in _seen.Where(pid => !now.Contains(pid)).ToList())
            {
                _ = _targets.Remove(gone); // 끝난 번호는 잊음: 같은 번호를 다른 프로세스가 이어받으면 새 프로세스로 다시 고름 (게임이 사라진 유예 중에도)
                _ = _skipped.Remove(gone);
            }

            HashSet<int> fresh = [.. now.Where(pid => !_seen.Contains(pid))];
            HashSet<int> eager = ChildrenOfRecorded(fresh);
            HashSet<int> ready = _gameRunning ? [.. fresh.Where(_pending.Contains), .. eager] : eager; // 유예 중에는 낮춘 프로세스의 자식만 (아래 inheritOnly), 나머지는 게임이 다시 뜨면 평소처럼 두 번 보인 뒤에
            _pending = _gameRunning ? [.. fresh.Where(pid => !ready.Contains(pid))] : [];
            _seen = [.. _seen.Where(now.Contains), .. ready];
            if (ready.Count == 0)
            {
                return;
            }

            _scanRead = false; // 대상 선택은 열기 직전의 그 자리에서 새로 읽은 조회 하나로 함 (앞의 조회는 바로 판정할 자식을 고르는 데만 씀): 이름을 읽고 여는 사이의 간격이 스냅숏 때보다 길어지지 않게
            IReadOnlyList<(int Pid, string Exe)>? processes = null; // 전체 목록은 대상을 고른 뒤에 만듦: 조회를 읽고 첫 열기까지의 간격에 들어가지 않게
            List<(int Pid, string Exe)> arrivals;
            if (ReadScan())
            {
                arrivals = [.. _scan.Where(u => ready.Contains(u.Pid)).Select(u => (u.Pid, u.Name))];
            }
            else
            {
                processes = env.Processes(); // 조회가 실패했으면 수정 전처럼 스냅숏
                arrivals = [.. processes.Where(p => ready.Contains(p.Pid))];
            }

            int known = arrivals.Count(p => _targets.ContainsKey(p.Pid) || _skipped.Contains(p.Pid)); // 그 사이 2분 유지가 먼저 고른 것
            List<YieldTarget> found = Select(arrivals, pid => _targets.ContainsKey(pid) || _skipped.Contains(pid));
            foreach (YieldTarget t in found)
            {
                _targets[t.Pid] = t;
            }

            _fastTally.Seen += ready.Count;
            _fastTally.Excluded += ready.Count - known - found.Count;
            processes ??= ProcessesFromScan();
            _ = Lower(found, processes!, inheritOnly: !_gameRunning, tally: _fastTally, durable: false); // 유예 중에는 새로 낮추지 않고 물려받은 값만 기록. 잦은 쓰기라 디스크 쓰기 캐시를 비우지 않음 (복구에 지장 없음: WriteStateCached 주석)
            foreach (YieldTarget t in found.Where(t => !t.InheritOnly && !(_lowered.TryGetValue(t.Pid, out LoweredProcess entry) && entry.Created == t.Created && entry.Priority != NotLowered)))
            {
                _deferred[t.Pid] = t.Created; // 메모리 쪽을 아직 안 낮춘 것 (쓰고 있는 것으로 보임): 2분 유지에서 다시 판정
            }

            _fastWarned = false;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (!_fastWarned)
            {
                _fastWarned = true; // 같은 실패가 1.5 초마다 로그를 채우지 않게 처음 한 번만
                log.Error("background yield fast path failed", e);
            }
        }
        finally
        {
            Monitor.Exit(_lock);
        }
    }

    // 이번 점검에서 읽는 시스템 프로세스 조회 (열지 않음, 약 4 ms, 점검당 많아야 두 번: 바로 판정할 자식을 고르는 앞의 조회와 대상 선택 직전의 새 조회): 번호별 부모 번호와 생성 시각. 조회가 실패하면 null (모름).
    private bool ReadScan()
    {
        if (!_scanRead)
        {
            _scanRead = true;
            _scanByPid = null;
            _scanOk = env.Usage(_scan);
        }

        return _scanOk;
    }

    // 번호별 색인은 필요할 때만 만듭니다: 조회를 읽은 뒤 대상을 열기까지의 간격에 색인 만들기가 들어가지 않게.
    private Dictionary<int, ProcessUsage>? ScanByPid()
    {
        if (!ReadScan())
        {
            return null;
        }

        if (_scanByPid is null)
        {
            Dictionary<int, ProcessUsage> byPid = [];
            foreach (ProcessUsage u in _scan)
            {
                _ = byPid.TryAdd(u.Pid, u);
            }

            _scanByPid = byPid;
        }

        return _scanByPid;
    }

    // 방금 새로 읽은 시스템 조회 결과로 (번호, 이름) 목록을 만듭니다: 프로세스 스냅숏을 따로 찍지 않음 (이 PC 의 대조에서 두 조회의 이름은 같았음). 조회가 실패했으면 null: 수정 전처럼 스냅숏을 씁니다.
    private List<(int Pid, string Exe)>? ProcessesFromScan()
    {
        if (!ReadScan())
        {
            return null;
        }

        var processes = new List<(int Pid, string Exe)>(_scan.Count);
        foreach (ProcessUsage u in _scan)
        {
            processes.Add((u.Pid, u.Name));
        }

        return processes;
    }

    // 처음 보인 번호 가운데, 같은 시스템 조회에서 부모가 살아 있고 (부모의 생성 시각이 자식보다 앞서고) 부모가 낮춘 기록의 같은 프로세스 (생성 시각이 같음) 이거나 이번에 같은 방식으로 고른 번호인 것을 돌려줍니다.
    // 이런 프로세스는 두 번 보이기를 기다리지 않고 바로 같은 선택·물려받은 자식 판정 (Select, Lower) 을 받습니다: 잠깐 살다 끝나는 중간 프로세스와 그 자식을 놓치지 않으려는 것입니다. 낮춘 기록이 없거나 새 번호가 없으면 조회하지 않습니다 (점검마다 많아야 한 번).
    private HashSet<int> ChildrenOfRecorded(HashSet<int> fresh)
    {
        HashSet<int> eager = [];
        if (fresh.Count == 0 || _lowered.Count == 0 || ScanByPid() is not { } byPid)
        {
            return eager;
        }

        for (bool grew = true; grew;)
        {
            grew = false;
            foreach (int pid in fresh)
            {
                if (!eager.Contains(pid) && byPid.TryGetValue(pid, out ProcessUsage child)
                    && byPid.TryGetValue(child.ParentPid, out ProcessUsage parent) && parent.CreateTime < child.CreateTime
                    && (eager.Contains(parent.Pid) || (_lowered.TryGetValue(parent.Pid, out LoweredProcess entry) && entry.Created == parent.CreateTime)))
                {
                    _ = eager.Add(pid);
                    grew = true;
                }
            }
        }

        return eager;
    }

    // 값이 있을 때만 한 줄 (빠른 경로가 모아 둔 집계와 이번 회차의 집계를 합침).
    private void LogTally(YieldTally round, TimeSpan? span)
    {
        round.Add(_fastTally);
        _fastTally.Clear();
        if (round.Any)
        {
            string within = span is { } s ? $" in {(int)s.TotalSeconds} s" : string.Empty;
            log.Info($"background yield maintenance{within}: fast path saw {round.Seen} new processes ({round.Excluded} not eligible), memory priority lowered for {round.Memory}, set below normal for {round.InUse} in-use, switched for {round.Switched}, I/O priority lowered for {round.Io}, CPU priority lowered for {round.Cpu}{KeptText(round.CpuKept)}, {round.FailureText}" + (round.Pending + round.Changed > 0 ? $", {round.Pending} restores left pending, {round.Changed} left alone because the program changed them" : string.Empty));
        }
    }
}
