using System.Globalization;
using AsterCache.Core;
using AsterCache.Core.Json;
using AsterCache.Core.Logging;

namespace AsterCache.Service;

/// 자동 모드의 게임별 단계 이름 (auto_status.json 의 stage).
public static class AutoStage
{
    public const string Discovered = "discovered";
    public const string Tracing = "tracing";
    public const string WaitingIdle = "waiting_idle";
    public const string Relocating = "relocating";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
    public const string Learning = "learning";
}

public sealed record AutoGameEntry(
    string Source, string? Launcher, string Stage, string? Detail, DateTimeOffset At, DateTimeOffset? LastPlayed, DateTimeOffset? RelocatedAt, int? HitPercent = null, DateTimeOffset? HitAt = null, AutoBootProbe? BootProbe = null, IReadOnlyList<DateTimeOffset>? Plays = null, int? LoadBoundaryMs = null, DateTimeOffset? LoadBoundaryAt = null, int? CoveragePercent = null, string? DisplayName = null, OrbitShadowRecord? OrbitShadow = null, OrbitRuntimeRecord? OrbitRuntime = null, QuickExitRecord? QuickExit = null);

/// 실행 직후 종료 알림 (auto_status.json 의 quick_exit): 연속 횟수, 최근 실행 길이 (초), 마지막 짧은 종료 시각, 물러난 실행의 결과 (BackedOffResult),
/// 마지막 정상 실행 뒤 새로 올라온 커널 드라이버 이름 (null 은 알 수 없음, 키도 만들지 않음).
public sealed record QuickExitRecord(int Count, IReadOnlyList<int> RunSeconds, DateTimeOffset At, string BackedOff, IReadOnlyList<string>? NewDrivers);

/// ORBIT-3 결정 한 건의 요약 (shadow_orbit 의 새 키로만 기록하고 ORBIT-2R-R 그림자 필드는 건드리지 않음).
public sealed record OrbitRuntimeRecord(string Mode, bool Applied, string Reason, int? DeviceN, int? ValueRuns, double? Lambda, double? DLow, string? Fingerprint);

/// 부팅 뒤 첫 서비스 시작에서 잰 메타데이터 콜드 비용 (auto_status.json 의 boot_probe): 측정 시각, 연 파일 수, 파일당 평균 열기 시간 (ms).
public sealed record AutoBootProbe(DateTimeOffset At, int Files, double OpenMsPerFile);

/// 쓰기 뒤 회복 추적 한 건 (auto_status.json 의 drive_recovery): 드라이브, 시작·상한 시각, 쓰기 직전 기준 (없으면 고정 대기), 마지막 판정 ("pass"/"unknown"/"bad", 아직 없으면 null).
public sealed record DriveRecoveryRecord(string Drive, DateTimeOffset Started, DateTimeOffset Until, ProbeSpot? Zone, ProbeSpot? Ref, string? Verdict, DateTimeOffset? HardUntil = null, DateTimeOffset? PausedSince = null);

/// 게임별 점유 충돌 복구 시도 (auto_status.json 의 replan_attempts): 마지막 계획 SHA, 거절된 LCN, 이번 주기에 쓴 잔여 재계획 수, 다음 시도를 허용하는 시각 (보류 중일 때만).
/// 계획 SHA 가 바뀌어도 이 기록은 지우지 않습니다 (재시작·새 계획이 횟수 제한을 풀지 못하게). 완료하면 지움.
public sealed record RecoveryAttempt(string? PlanSha, long? RejectedLcn, int Replans, DateTimeOffset? NextAllowed, string? Reason = null, string? Stamp = null, int OccupiedStreak = 0);

/// 원본과 배치 방식이 그대로인 재적용 회차의 시각. SourceKey 가 빈 문자열이면 다음에 보는 계획의 지문 목록을 기준으로 삼음 (원본이 그대로인 채 계획만 다시 만든 경우).
/// HandoffPending: 다음 자동 재배치의 첫 이동을 한 회차로 셈. SplitPending: 직전 회차가 회당 쓰기 상한·취소로 나뉘어 남은 양이 있음 (그 이어 옮기기는 세지 않음).
/// SplitRemaining: 나뉜 회차가 멈춘 때 남은 바이트. 다음 회차가 시작할 때 옮길 것이 이보다 늘었으면 이미 끝낸 조각이 제자리를 잃은 것이라 새 회차로 셈.
public sealed record ReapplyLimitRecord(string SourceKey, string Layout, IReadOnlyList<DateTimeOffset> Rounds, bool HandoffPending = false, bool SplitPending = false, long SplitRemaining = 0);

public sealed record AutoEvent(DateTimeOffset At, string Game, string Kind);

/// 자동 모드 상태 (<데이터 폴더>\auto_status.json). 서비스만 쓰고 트레이가 읽습니다. 파일이 없거나 깨졌으면 빈 상태로 시작합니다.
/// path 가 null 이면 (데이터 폴더를 믿을 수 없을 때) 메모리에만 둡니다. 쓰기는 임시 파일 → 이동으로 원자적입니다.
public sealed class AutoStatus
{
    public const int MaxEvents = 20;
    public const int PartialBelowPercent = 30;
    public static readonly TimeSpan RelocationKeep = TimeSpan.FromHours(48);
    public const int MaxPlays = 30;
    public static readonly TimeSpan RelocationHold = TimeSpan.FromHours(24);
    public const int MoveRetries = 5;
    public static readonly TimeSpan MoveRetryDelay = TimeSpan.FromMilliseconds(100);

    private readonly object _lock = new();
    private readonly string? _path;
    private readonly ILog _log;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<long> _ticks;
    private readonly Action<TimeSpan> _sleep;
    private readonly Dictionary<string, AutoGameEntry> _games = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _replanSeq = new(StringComparer.Ordinal); // 게임마다 ResetForReplan 때 올라가는 재계획 세대 번호: 그림자 계산이 시작한 뒤 그 게임이 재계획됐는지 가립니다
    private readonly List<(DateTimeOffset At, long Bytes, long? Ticks)> _relocations = []; // Ticks: 이번 실행에서 시작한 기록의 Stopwatch 시작값 (파일에서 읽은 기록은 null)
    private DateTimeOffset? _holdUntil; // 상태 파일을 못 읽었을 때 재배치를 막는 시스템 시계 시각 (relocation_hold_until)
    private readonly List<AutoEvent> _events = [];
    private readonly Dictionary<string, DriveRecoveryRecord> _driveRecovery = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RecoveryAttempt> _attempts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ReapplyLimitRecord> _reapplyLimits = new(StringComparer.Ordinal);
    private const long SplitGrowthSlackBytes = 1 << 20; // 이어 옮기기 판정에서 옮긴 양 계산의 오차로 보는 크기

    /// sleep 은 파일 교체를 다시 시도하기 전의 대기 (테스트가 바꿈, 기본은 MoveRetryDelay 만큼 실제로 잠). ticks 는 세션 안 경과 판정용 Stopwatch 틱 (테스트가 바꿈).
    public AutoStatus(string? path, ILog log, Func<DateTimeOffset>? now = null, Action<TimeSpan>? sleep = null, Func<long>? ticks = null)
    {
        _path = path;
        _log = log;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _ticks = ticks ?? System.Diagnostics.Stopwatch.GetTimestamp;
        _sleep = sleep ?? Thread.Sleep;
        Load();
    }

    public AutoGameEntry? Get(string name)
    {
        lock (_lock)
        {
            return _games.GetValueOrDefault(name);
        }
    }

    public IReadOnlyList<AutoEvent> Events
    {
        get
        {
            lock (_lock)
            {
                return [.. _events];
            }
        }
    }

    /// 단계를 바꿉니다 (launcher 가 null 이면 기존 값 유지). 바뀐 것이 있으면 true. 단계가 같으면 at 은 그대로입니다.
    public bool Set(string name, string source, string? launcher, string stage, string? detail)
    {
        lock (_lock)
        {
            DateTimeOffset now = _now();
            AutoGameEntry next;
            if (_games.TryGetValue(name, out AutoGameEntry? old))
            {
                next = old with { Source = source, Launcher = launcher ?? old.Launcher, Stage = stage, Detail = detail, At = stage == old.Stage ? old.At : now };
                if (next == old)
                {
                    return false;
                }
            }
            else
            {
                next = new AutoGameEntry(source, launcher, stage, detail, now, null, null);
            }

            _games[name] = next;
            Save();
            return true;
        }
    }

    /// 런처가 준 표시 이름 (화면용). 항목이 없거나 같은 값이면 아무것도 하지 않습니다. 옛 판은 이 키를 무시하고 읽습니다.
    public void SetDisplayName(string name, string display)
    {
        lock (_lock)
        {
            if (_games.TryGetValue(name, out AutoGameEntry? old) && old.DisplayName != display)
            {
                _games[name] = old with { DisplayName = display };
                Save();
            }
        }
    }

    /// 게임 exe 가 실행됨: last_played 를 기록합니다. 항목이 없으면 initialStage 로 만듭니다.
    public void MarkPlayed(string name, string source, string initialStage, DateTimeOffset at)
    {
        lock (_lock)
        {
            _games[name] = _games.TryGetValue(name, out AutoGameEntry? old)
                ? old with { LastPlayed = at, Plays = [.. (old.Plays ?? (old.LastPlayed is { } l ? [l] : [])).Append(at).TakeLast(MaxPlays)] }
                : new AutoGameEntry(source, null, initialStage, null, at, at, null, Plays: [at]);
            Save();
        }
    }

    /// 자동 적용을 시작함 (이어하기 포함): 일일 상한 목록 (relocations) 에 시작 시각과 이동 예정 바이트 (relocation_bytes) 를 남깁니다. 끝났을 때 다시 남기지 않습니다.
    public void BeginRelocation(DateTimeOffset at, long bytes = 0)
    {
        lock (_lock)
        {
            _relocations.Add((at, bytes, _ticks() - (long)(Math.Max(0, (_now() - at).Ticks) * (decimal)System.Diagnostics.Stopwatch.Frequency / TimeSpan.TicksPerSecond))); // 시작값은 at 이 지금보다 앞이면 그만큼 거슬러 잡음
            Save();
        }
    }

    /// 끝난 자동 적용의 실제 이동 바이트로 마지막 시작 기록의 예정 바이트를 바꿉니다 (하루 예산 집계가 실제 쓴 양을 따르게). 0 바이트면 기록을 지워 일일 횟수에 세지 않습니다.
    public void SetLastRelocationBytes(long moved)
    {
        lock (_lock)
        {
            if (_relocations.Count == 0)
            {
                return;
            }

            (DateTimeOffset At, long Bytes, long? Ticks) last = _relocations[^1];
            if (moved <= 0)
            {
                _relocations.RemoveAt(_relocations.Count - 1);
            }
            else
            {
                _relocations[^1] = last with { Bytes = moved };
            }

            Save();
        }
    }

    /// 이번 회차가 되돌리기로 쓴 바이트를 마지막 시작 기록에 더합니다 (이동 뒤 예외로 되돌려도 하루 예산 집계가 이동과 되돌리기 쓰기를 모두 셈).
    public void AddToLastRelocationBytes(long extra)
    {
        lock (_lock)
        {
            if (extra <= 0 || _relocations.Count == 0)
            {
                return;
            }

            _relocations[^1] = _relocations[^1] with { Bytes = _relocations[^1].Bytes + extra };
            Save();
        }
    }

    /// 자동 재배치 끝: done, relocated_at 기록. counted 면 events 에도 남깁니다 (이미 제자리인 게임은 세지 않음). 일일 상한은 시작 때 센 BeginRelocation 이 맡습니다.
    public void Complete(string name, string source, DateTimeOffset at, bool counted, string? detail)
    {
        lock (_lock)
        {
            AutoGameEntry old = _games.GetValueOrDefault(name) ?? new AutoGameEntry(source, null, AutoStage.Done, null, at, null, null);
            _games[name] = old with { Source = source, Stage = AutoStage.Done, Detail = detail, At = old.Stage == AutoStage.Done ? old.At : at, RelocatedAt = at };
            if (counted)
            {
                AddEventLocked(at, name, "relocated");
            }

            Save();
        }
    }

    /// 게임 시작 때 잰 핫 범위 목록의 RAM 상주율 (%)과 측정 시각. 항목이 없으면 남기지 않습니다.
    public void RecordHit(string name, int percent, DateTimeOffset at)
    {
        lock (_lock)
        {
            if (_games.TryGetValue(name, out AutoGameEntry? old))
            {
                _games[name] = old with { HitPercent = Math.Clamp(percent, 0, 100), HitAt = at };
                Save();
            }
        }
    }

    /// 게임 시작 때 잰 로딩 경계 도달 시간 (ms)과 측정 시각. 항목이 없으면 남기지 않습니다.
    public void RecordLoadBoundary(string name, int ms, DateTimeOffset at)
    {
        lock (_lock)
        {
            if (_games.TryGetValue(name, out AutoGameEntry? old))
            {
                _games[name] = old with { LoadBoundaryMs = Math.Max(0, ms), LoadBoundaryAt = at };
                Save();
            }
        }
    }

    /// 그 게임 그림자 계획의 재계획 세대 (계산을 시작할 때 잡아 두고, 기록할 때 같은지 봅니다).
    internal string ReplanGeneration(string name)
    {
        lock (_lock)
        {
            return _replanSeq.GetValueOrDefault(name).ToString(CultureInfo.InvariantCulture);
        }
    }

    /// 적용하지 않고 계산만 한 계획 결과 (덮어씀). 항목이 없거나 계산을 시작한 뒤 재계획이 있었으면 남기지 않습니다.
    public void RecordOrbitShadow(string name, OrbitShadowRecord record)
    {
        lock (_lock)
        {
            if (_games.TryGetValue(name, out AutoGameEntry? old) && record.Fingerprint == ReplanGeneration(name))
            {
                _games[name] = old with { OrbitShadow = record };
                Save();
            }
        }
    }

    /// ORBIT-3 결정 요약 (덮어씀, 계산만 한 계획 기록과 따로 둠). 항목이 없거나 재계획이 있었으면 남기지 않습니다.
    public void RecordOrbitRuntime(string name, OrbitRuntimeRecord record)
    {
        lock (_lock)
        {
            if (_games.TryGetValue(name, out AutoGameEntry? old) && record.Fingerprint == ReplanGeneration(name))
            {
                _games[name] = old with { OrbitRuntime = record };
                Save();
            }
        }
    }

    /// 게임 종료 때 잰 재배치 영역 커버리지 (%). 항목이 없으면 남기지 않습니다. 완료 단계에서 PartialBelowPercent 미만이면 detail 에 "partial (N%)", 넘으면 그 표시를 지움.
    public void RecordCoverage(string name, int percent)
    {
        lock (_lock)
        {
            if (_games.TryGetValue(name, out AutoGameEntry? old))
            {
                int clamped = Math.Clamp(percent, 0, 100);
                string? detail = old.Stage != AutoStage.Done ? old.Detail
                    : clamped < PartialBelowPercent ? $"partial ({clamped}%)"
                    : old.Detail?.StartsWith("partial (", StringComparison.Ordinal) == true ? null : old.Detail;
                _games[name] = old with { CoveragePercent = clamped, Detail = detail };
                Save();
            }
        }
    }

    /// 부팅 뒤 캐시가 비어 있을 때의 비용 진단 결과를 남깁니다 (덮어씀). 항목이 없으면 남기지 않습니다.
    public void RecordBootProbe(string name, AutoBootProbe probe)
    {
        lock (_lock)
        {
            if (_games.TryGetValue(name, out AutoGameEntry? old))
            {
                _games[name] = old with { BootProbe = probe };
                Save();
            }
        }
    }

    /// 드라이브별 회복 추적 저장본 (서비스 재시작 뒤 복원용).
    public IReadOnlyList<DriveRecoveryRecord> DriveRecoveries()
    {
        lock (_lock)
        {
            return [.. _driveRecovery.Values];
        }
    }

    public void SetDriveRecovery(DriveRecoveryRecord record)
    {
        lock (_lock)
        {
            if (!_driveRecovery.TryGetValue(record.Drive, out DriveRecoveryRecord? old) || old != record)
            {
                _driveRecovery[record.Drive] = record;
                Save();
            }
        }
    }

    public void ClearDriveRecovery(string drive)
    {
        lock (_lock)
        {
            if (_driveRecovery.Remove(drive))
            {
                Save();
            }
        }
    }

    /// 게임의 점유 충돌 복구 시도 기록 (없으면 null).
    public RecoveryAttempt? Recovery(string name)
    {
        lock (_lock)
        {
            return _attempts.GetValueOrDefault(name);
        }
    }

    public void SetRecovery(string name, RecoveryAttempt attempt)
    {
        lock (_lock)
        {
            if (!_attempts.TryGetValue(name, out RecoveryAttempt? old) || old != attempt)
            {
                _attempts[name] = attempt;
                Save();
            }
        }
    }

    public void ClearRecovery(string name)
    {
        lock (_lock)
        {
            if (_attempts.Remove(name))
            {
                Save();
            }
        }
    }

    public ReapplyLimitRecord? ReapplyLimit(string name)
    {
        lock (_lock)
        {
            return _reapplyLimits.GetValueOrDefault(name);
        }
    }

    /// 원본 지문이나 배치 방식이 달라지면 이전 회차를 새 기준으로 바꿉니다. 기준이 비어 있으면 (계획만 다시 만든 경우) 이 지문을 기준으로 삼고 회차는 그대로 둡니다.
    public void EnsureReapplyLimit(string name, string sourceKey, string layout)
    {
        lock (_lock)
        {
            if (_reapplyLimits.TryGetValue(name, out ReapplyLimitRecord? old) && old.Layout == layout)
            {
                if (old.SourceKey == sourceKey)
                {
                    return;
                }

                if (old.SourceKey.Length == 0)
                {
                    _reapplyLimits[name] = old with { SourceKey = sourceKey };
                    Save();
                    return;
                }
            }

            _reapplyLimits[name] = new ReapplyLimitRecord(sourceKey, layout, []);
            Save();
        }
    }

    public int ReapplyRoundsWithin(string name, TimeSpan window)
    {
        lock (_lock)
        {
            DateTimeOffset since = _now() - window;
            return _reapplyLimits.TryGetValue(name, out ReapplyLimitRecord? record) ? record.Rounds.Count(at => at > since) : 0;
        }
    }

    public void MarkReapplyHandoff(string name)
    {
        lock (_lock)
        {
            if (_reapplyLimits.TryGetValue(name, out ReapplyLimitRecord? old) && !old.HandoffPending)
            {
                _reapplyLimits[name] = old with { HandoffPending = true };
                Save();
            }
        }
    }

    /// 원본이 그대로인 채 계획만 다시 만들었음 (잔여 재계획·치워 둔 계획의 재계획): 기록은 지우지 않고 다음 계획의 지문 목록을 새 기준으로 삼습니다.
    /// placementLost 면 이미 놓였던 조각이 제자리를 잃은 것이므로 다음 자동 재배치의 첫 이동을 한 회차로 셉니다.
    public void NoteReapplyReplan(string name, bool placementLost)
    {
        lock (_lock)
        {
            if (_reapplyLimits.TryGetValue(name, out ReapplyLimitRecord? old))
            {
                ReapplyLimitRecord next = old with { SourceKey = string.Empty, HandoffPending = old.HandoffPending || placementLost };
                if (next != old)
                {
                    _reapplyLimits[name] = next;
                    Save();
                }
            }
        }
    }

    /// 배치가 다시 연속이 됨: 나뉜 회차의 표시를 내립니다 (다음 흐트러짐은 새 회차).
    public void ClearReapplySplit(string name)
    {
        lock (_lock)
        {
            if (_reapplyLimits.TryGetValue(name, out ReapplyLimitRecord? old) && old.SplitPending)
            {
                _reapplyLimits[name] = old with { SplitPending = false, SplitRemaining = 0 };
                Save();
            }
        }
    }

    /// 한 회차를 셉니다. 옮긴 바이트가 0 이면 세지 않고, 직전 회차가 나뉘어 이어 옮기는 회차 (SplitPending) 도 세지 않습니다.
    /// partial 은 이번 회차가 회당 쓰기 상한·취소로 멈춰 남은 양이 있다는 뜻입니다. 자동 재배치의 첫 이동 (handoffOnly) 은 넘김 표시가 있을 때만 세고, 이어 옮기기 표시는 건드리지 않습니다.
    public (int Count, bool ReachedLimit) RecordReapplyRound(string name, long movedBytes, TimeSpan window, int limit, bool handoffOnly = false, bool partial = false, long todoBytes = 0)
    {
        lock (_lock)
        {
            if (movedBytes <= 0 || !_reapplyLimits.TryGetValue(name, out ReapplyLimitRecord? old))
            {
                return (0, false);
            }

            DateTimeOffset now = _now();
            DateTimeOffset since = now - window;
            if (handoffOnly && !old.HandoffPending)
            {
                return (old.Rounds.Count(at => at > since), false);
            }

            if (!handoffOnly && old.SplitPending && todoBytes <= old.SplitRemaining + SplitGrowthSlackBytes)
            {
                // 나뉜 회차의 이어 옮기기: 세지 않음. 옮길 것이 이전에 남긴 양보다 늘었으면 (아래로 내려가 새 회차) 이미 끝낸 조각이 제자리를 잃은 것
                ReapplyLimitRecord next = old with { SplitPending = partial, SplitRemaining = partial ? Math.Max(0, todoBytes - movedBytes) : 0 };
                if (next != old)
                {
                    _reapplyLimits[name] = next;
                    Save();
                }

                return (old.Rounds.Count(at => at > since), false);
            }

            int prior = old.Rounds.Count(at => at > since);
            List<DateTimeOffset> rounds = [.. old.Rounds.Where(at => at > since), now];
            _reapplyLimits[name] = old with
            {
                Rounds = rounds,
                HandoffPending = handoffOnly ? false : old.HandoffPending,
                SplitPending = handoffOnly ? old.SplitPending : partial,
                SplitRemaining = handoffOnly ? old.SplitRemaining : partial ? Math.Max(0, todoBytes - movedBytes) : 0,
            };
            Save();
            return (rounds.Count, prior < limit && rounds.Count >= limit);
        }
    }

    public void ClearReapplyLimit(string name)
    {
        lock (_lock)
        {
            if (_reapplyLimits.Remove(name))
            {
                Save();
            }
        }
    }

    /// 실행 직후 종료 알림을 남기고 사건 quick_exit 를 더합니다 (트레이가 새 사건마다 한 번 알림). 항목이 없으면 (자동 모드가 추적하지 않는 게임) 남기지 않습니다.
    public void SetQuickExit(string name, QuickExitRecord record)
    {
        lock (_lock)
        {
            if (_games.TryGetValue(name, out AutoGameEntry? old))
            {
                _games[name] = old with { QuickExit = record };
                AddEventLocked(record.At, name, "quick_exit");
                Save();
            }
        }
    }

    public void ClearQuickExit(string name)
    {
        lock (_lock)
        {
            if (_games.TryGetValue(name, out AutoGameEntry? old) && old.QuickExit is not null)
            {
                _games[name] = old with { QuickExit = null };
                Save();
            }
        }
    }

    public void AddEvent(string game, string kind)
    {
        lock (_lock)
        {
            AddEventLocked(_now(), game, kind);
            Save();
        }
    }

    /// 업데이트로 계획이 낡음: relocated_at 을 지우고 discovered 로 되돌려 다음 실행의 추적 → 계획 → 재배치를 다시 타게 합니다. 이미 센 일일 상한 기록은 그대로입니다.
    public void ResetForReplan(string name, string detail, bool preserveReapplyLimit = false)
    {
        lock (_lock)
        {
            _replanSeq[name] = _replanSeq.GetValueOrDefault(name) + 1; // 그 게임의 계산 중이던 그림자 결과는 기록하지 않음
            bool repeatRemoved = !preserveReapplyLimit && _reapplyLimits.Remove(name);
            if (preserveReapplyLimit && _reapplyLimits.TryGetValue(name, out ReapplyLimitRecord? kept) && kept.SourceKey.Length > 0)
            {
                _reapplyLimits[name] = kept with { SourceKey = string.Empty }; // 계획을 다시 만들어도 원본은 그대로: 다음 계획의 지문을 기준으로 삼음
                repeatRemoved = true; // 저장이 필요함
            }

            if (_games.TryGetValue(name, out AutoGameEntry? old))
            {
                _games[name] = old with { Stage = AutoStage.Discovered, Detail = detail, At = _now(), RelocatedAt = null, OrbitShadow = null, OrbitRuntime = null }; // 다시 계획하면 옛 그림자 계획은 폐기
                Save();
            }
            else if (repeatRemoved)
            {
                Save();
            }
        }
    }

    // 창 안인가: 기록의 시스템 시계 시각과 이번 실행의 Stopwatch 경과 중 더 늦게 끝나는 쪽을 따릅니다 (실행 중 시계가 앞으로 튀어도 창이 일찍 끝나지 않음).
    private bool InWindow((DateTimeOffset At, long Bytes, long? Ticks) r, TimeSpan window, DateTimeOffset since) =>
        r.At > since || (r.Ticks is { } t && System.Diagnostics.Stopwatch.GetElapsedTime(t, _ticks()) < window);

    /// 횟수로 세는 최소 바이트. 이보다 작은 회차(손질 회차 등)는 일일 횟수에서 세지 않으며, 바이트 예산 합산에는 그대로 듭니다.
    public const long CountedRelocationMinBytes = 64L << 20;

    /// 최근 window 안에 시작한 자동 적용 수 (CountedRelocationMinBytes 미만 회차는 세지 않음, 0 바이트 기록은 옛 버전이 남긴 것이라 포함되지 않음).
    public int RelocationsWithin(TimeSpan window)
    {
        lock (_lock)
        {
            DateTimeOffset since = _now() - window;
            return _relocations.Count(r => r.Bytes >= CountedRelocationMinBytes && InWindow(r, window, since));
        }
    }

    /// 상태 파일을 못 읽어 재배치를 막고 있으면 그 해제 시각 (시스템 시계 기준), 아니면 null.
    public DateTimeOffset? RelocationHeldUntil()
    {
        lock (_lock)
        {
            return _holdUntil is { } h && h > _now() ? h : null;
        }
    }

    /// 상태 화면·로그에 보이는 막힘 문구.
    public static string HoldDetail(DateTimeOffset until) => $"status file was unreadable; relocation held until {until.ToUniversalTime():u}";

    /// 최근 window 안에 시작한 자동 적용의 이동 예정 바이트 합.
    public long RelocationBytesWithin(TimeSpan window)
    {
        lock (_lock)
        {
            DateTimeOffset since = _now() - window;
            return _relocations.Where(r => InWindow(r, window, since)).Sum(r => r.Bytes);
        }
    }

    public IReadOnlyDictionary<string, DateTimeOffset> LastPlayed()
    {
        lock (_lock)
        {
            return _games.Where(kv => kv.Value.LastPlayed is not null).ToDictionary(kv => kv.Key, kv => kv.Value.LastPlayed!.Value, StringComparer.Ordinal);
        }
    }

    /// 게임별 플레이 이력 (오래된 순, 최대 MaxPlays 개). 이력이 없고 last_played 만 있는 옛 항목은 그 하나가 이력입니다.
    public IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>> Plays()
    {
        lock (_lock)
        {
            return _games.Where(kv => kv.Value.LastPlayed is not null)
                .ToDictionary(kv => kv.Key, kv => kv.Value.Plays is { Count: > 0 } p ? p : [kv.Value.LastPlayed!.Value], StringComparer.Ordinal);
        }
    }

    public void Remove(string name)
    {
        lock (_lock)
        {
            if (_games.Remove(name) | _attempts.Remove(name) | _reapplyLimits.Remove(name)) // 같은 이름으로 다시 등록하면 일시 중지 기록도 새로 시작
            {
                Save();
            }
        }
    }

    private void AddEventLocked(DateTimeOffset at, string game, string kind)
    {
        _events.Add(new AutoEvent(at, game, kind));
        if (_events.Count > MaxEvents)
        {
            _events.RemoveRange(0, _events.Count - MaxEvents);
        }
    }

    // 호출하는 쪽이 잠금을 잡고 있어야 합니다.
    private void Save()
    {
        DateTimeOffset now = _now();
        _relocations.RemoveAll(r => now - r.At > RelocationKeep);
        if (_path is null)
        {
            return;
        }

        var games = new JObject();
        foreach ((string name, AutoGameEntry e) in _games.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var game = new JObject
            {
                { "source", e.Source },
                { "launcher", e.Launcher },
                { "stage", e.Stage },
                { "detail", e.Detail },
                { "at", Iso(e.At) },
                { "last_played", e.LastPlayed is { } p ? Iso(p) : null },
                { "relocated_at", e.RelocatedAt is { } r ? Iso(r) : null },
            };
            if (e.DisplayName is { } displayName)
            {
                game.Add("display_name", displayName);
            }

            if (e.Plays is { Count: > 0 } plays)
            {
                game.Add("plays", plays.Select(t => (object?)Iso(t)).ToList());
            }

            if (e.HitPercent is { } hp)
            {
                game.Add("hit_percent", (long)hp); // 재지 않은 게임의 항목 모양은 그대로
                game.Add("hit_at", e.HitAt is { } ha ? Iso(ha) : null);
            }

            if (e.BootProbe is { } bp)
            {
                game.Add("boot_probe", new JObject { { "at", Iso(bp.At) }, { "files", (long)bp.Files }, { "open_ms_per_file", bp.OpenMsPerFile } });
            }

            if (e.LoadBoundaryMs is { } lb)
            {
                game.Add("tier0_probe_ready_ms", (long)lb); // 재지 않은 게임의 항목 모양은 그대로
                game.Add("tier0_probe_ready_at", e.LoadBoundaryAt is { } la ? Iso(la) : null);
            }

            if (e.CoveragePercent is { } cp)
            {
                game.Add("coverage_percent", (long)cp); // 재지 않은 게임의 항목 모양은 그대로
            }

            if (e.QuickExit is { } qe)
            {
                var quick = new JObject { { "count", (long)qe.Count }, { "run_seconds", qe.RunSeconds.Select(s => (object?)(long)s).ToList() }, { "at", Iso(qe.At) }, { "backed_off", qe.BackedOff } };
                if (qe.NewDrivers is { } drivers)
                {
                    quick.Add("new_drivers", drivers.Select(d => (object?)d).ToList()); // 알 수 없으면 키를 만들지 않음
                }

                game.Add("quick_exit", quick); // 알림이 없으면 키를 만들지 않음 (기존 파일 모양 유지)
            }

            if (e.OrbitShadow is not null || e.OrbitRuntime is not null)
            {
                // ORBIT-2R-R 필드는 그대로 두고, ORBIT-3 결정 요약은 새 키로만 더합니다 (reason 은 겹쳐서 orbit_reason)
                var shadow = e.OrbitShadow is { } os
                    ? new JObject { { "selected", os.Selected }, { "orbit_selected", os.Selected == "orbit" }, { "reason", os.Reason }, { "uncalibrated", os.Uncalibrated }, { "worst_loss_ms", os.WorstLossMs }, { "candidate_ratio", os.CandidateRatio }, { "blocks", (long)os.Blocks }, { "order", (long)os.Order }, { "ms", os.Ms }, { "alloc_bytes", os.AllocatedBytes }, { "fingerprint", os.Fingerprint }, { "at", Iso(os.At) } }
                    : new JObject();
                if (e.OrbitRuntime is { } rt)
                {
                    shadow.Add("mode", rt.Mode);
                    shadow.Add("applied", rt.Applied);
                    shadow.Add("orbit_reason", rt.Reason);
                    if (rt.DeviceN is { } deviceN)
                    {
                        shadow.Add("device_n", (long)deviceN);
                    }

                    if (rt.ValueRuns is { } valueRuns)
                    {
                        shadow.Add("value_runs", (long)valueRuns);
                    }

                    if (rt.Lambda is { } lambda)
                    {
                        shadow.Add("lambda", lambda);
                    }

                    if (rt.DLow is { } dLow)
                    {
                        shadow.Add("d_low", dLow);
                    }
                }

                game.Add("shadow_orbit", shadow);
            }

            games.Add(name, game);
        }

        var root = new JObject
        {
            { "updated", Iso(now) },
            { "relocations", _relocations.Select(r => (object?)Iso(r.At)).ToList() },
            { "relocation_bytes", _relocations.Select(r => (object?)r.Bytes).ToList() },
            { "games", games },
            { "events", _events.Select(e => (object?)new JObject { { "at", Iso(e.At) }, { "game", e.Game }, { "kind", e.Kind } }).ToList() },
        };
        if (_holdUntil is { } hold && hold > now)
        {
            root.Add("relocation_hold_until", Iso(hold)); // 막힘이 없으면 키를 만들지 않음 (기존 파일 모양 유지)
        }

        if (_driveRecovery.Count > 0)
        {
            var recovery = new JObject();
            foreach ((string drive, DriveRecoveryRecord r) in _driveRecovery.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                var o = new JObject { { "started", Iso(r.Started) }, { "until", Iso(r.Until) }, { "verdict", r.Verdict } };
                if (r.HardUntil is { } hard && hard > r.Until)
                {
                    o.Add("hard_until", Iso(hard)); // 상한 뒤에도 보류하는 추적만 (기존 파일 모양 유지)
                }

                if (r.PausedSince is { } paused)
                {
                    o.Add("paused_since", Iso(paused)); // 게임이 실행 중인 동안 경과를 멈춘 추적만: until·hard_until 은 이 시점 기준의 잔여
                }

                if (r.Zone is { } z)
                {
                    o.Add("zone", Spot(z));
                }

                if (r.Ref is { } f)
                {
                    o.Add("ref", Spot(f));
                }

                recovery.Add(drive, o);
            }

            root.Add("drive_recovery", recovery); // 추적이 없으면 키를 만들지 않음 (기존 파일 모양 유지)
        }

        if (_attempts.Count > 0)
        {
            var attempts = new JObject();
            foreach ((string name, RecoveryAttempt a) in _attempts.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                var o = new JObject { { "plan_sha", a.PlanSha }, { "rejected_lcn", a.RejectedLcn }, { "replans", (long)a.Replans } };
                if (a.NextAllowed is { } next)
                {
                    o.Add("next_allowed", Iso(next)); // 보류 중일 때만 (기존 파일 모양 유지)
                }

                if (a.Reason is not null)
                {
                    o.Add("reason", a.Reason); // 마지막 거절 사유와 그때의 입력 표식 (계획·저널·추적 기록): 같은 입력으로 같은 사유가 반복되면 멈추려고
                    o.Add("stamp", a.Stamp);
                }

                if (a.OccupiedStreak > 0)
                {
                    o.Add("occupied_streak", (long)a.OccupiedStreak); // 점유 사유가 연속된 횟수 (보류 시간을 늘리는 기준, 이동이 성공하면 지움)
                }

                attempts.Add(name, o);
            }

            root.Add("replan_attempts", attempts); // 기록이 없으면 키를 만들지 않음
        }

        if (_reapplyLimits.Count > 0)
        {
            var repeats = new JObject();
            foreach ((string name, ReapplyLimitRecord r) in _reapplyLimits.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                repeats.Add(name, new JObject
                {
                    { "source_key", r.SourceKey },
                    { "layout", r.Layout },
                    { "rounds", r.Rounds.Select(at => (object?)Iso(at)).ToList() },
                    { "handoff_pending", r.HandoffPending },
                    { "split_pending", r.SplitPending },
                    { "split_remaining", r.SplitRemaining },
                });
            }

            root.Add("reapply_limits", repeats); // 기록이 없으면 키를 만들지 않음
        }

        try
        {
            string tmp = _path + ".tmp";
            DurableFile.WriteAllBytes(tmp, PyJson.Utf8.GetBytes(PyJson.Dumps(root, indent: 2, ensureAscii: false) + "\n"));
            MoveOver(tmp, _path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn("auto status file not written: " + e.GetType().Name);
        }
    }

    // 트레이나 백신이 파일을 잠깐 열고 있으면 덮어쓰기가 공유 위반 (IOException) 이나 접근 거부 (UnauthorizedAccessException) 로 실패하므로 짧게 다시 시도합니다.
    private void MoveOver(string tmp, string path)
    {
        for (int retry = 0; ; retry++)
        {
            try
            {
                File.Move(tmp, path, true);
                return;
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && retry < MoveRetries)
            {
                _sleep(MoveRetryDelay);
            }
        }
    }

    private void Load()
    {
        if (_path is null || !File.Exists(_path))
        {
            return;
        }

        try
        {
            if (JsonRead.ReadFile(_path) is not JObject root)
            {
                throw new PyValueException("object expected");
            }

            if (root.TryGetValue("relocations", out object? rel) && rel is List<object?> times)
            {
                List<object?> sizes = root.TryGetValue("relocation_bytes", out object? rb) && rb is List<object?> bl ? bl : []; // 옛 파일은 없음: 없는 항목은 0
                _relocations.AddRange(times.Select((v, i) => (At: Time(v), Bytes: i < sizes.Count && sizes[i] is long n && n > 0 ? n : 0L)).Where(r => r.At is not null).Select(r => (r.At!.Value, r.Bytes, (long?)null)));
                _holdUntil = Time(root, "relocation_hold_until");
            }

            if (root.TryGetValue("games", out object? g) && g is JObject games)
            {
                foreach ((string name, object? value) in games)
                {
                    if (value is JObject o && Str(o, "stage") is { } stage)
                    {
                        // shadow_orbit 는 읽지 않습니다: 그림자 계획 기록은 휘발성이라 재시작 뒤 비워지는 것이 의도입니다.
                        bool interrupted = stage == AutoStage.Relocating; // 재배치 도중 꺼짐: 실제로 돌지 않으므로 시작 예열 보류를 풀음
                        _games[name] = new AutoGameEntry(Str(o, "source") ?? "manual", Str(o, "launcher"), interrupted ? AutoStage.WaitingIdle : stage, interrupted ? "relocation interrupted, will resume" : Str(o, "detail"), Time(o, "at") ?? _now(), Time(o, "last_played"), Time(o, "relocated_at"), o.TryGetValue("hit_percent", out object? hp) && hp is long h ? (int)Math.Clamp(h, 0, 100) : null, Time(o, "hit_at"), ReadBootProbe(o), ReadPlays(o), TryGetEither(o, "tier0_probe_ready_ms", "load_boundary_ms", out object? lb) && lb is long l ? (int)Math.Clamp(l, 0, int.MaxValue) : null, Time(o, "tier0_probe_ready_at") ?? Time(o, "load_boundary_at"), o.TryGetValue("coverage_percent", out object? cv) && cv is long cp ? (int)Math.Clamp(cp, 0, 100) : null, Str(o, "display_name"), QuickExit: ReadQuickExit(o));
                    }
                }
            }

            if (root.TryGetValue("drive_recovery", out object? dr) && dr is JObject recoveries)
            {
                foreach ((string drive, object? value) in recoveries)
                {
                    if (value is JObject o && Time(o, "started") is { } started && Time(o, "until") is { } until)
                    {
                        _driveRecovery[drive] = new DriveRecoveryRecord(drive, started, until, ReadSpot(o, "zone"), ReadSpot(o, "ref"), Str(o, "verdict"), Time(o, "hard_until"), Time(o, "paused_since"));
                    }
                }
            }

            if (root.TryGetValue("replan_attempts", out object? ra) && ra is JObject attempts)
            {
                foreach ((string name, object? value) in attempts)
                {
                    if (value is JObject o)
                    {
                        _attempts[name] = new RecoveryAttempt(Str(o, "plan_sha"), o.TryGetValue("rejected_lcn", out object? lcn) && lcn is long l ? l : null,
                            o.TryGetValue("replans", out object? n) && n is long count ? (int)Math.Clamp(count, 0, int.MaxValue) : 0, Time(o, "next_allowed"), Str(o, "reason"), Str(o, "stamp"),
                            o.TryGetValue("occupied_streak", out object? streak) && streak is long sn ? (int)Math.Clamp(sn, 0, int.MaxValue) : 0);
                    }
                }
            }

            if (root.TryGetValue("reapply_limits", out object? rl) && rl is JObject repeats)
            {
                foreach ((string name, object? value) in repeats)
                {
                    if (value is JObject o && Str(o, "source_key") is { } sourceKey && Str(o, "layout") is { } layout)
                    {
                        List<DateTimeOffset> rounds = o.TryGetValue("rounds", out object? rawRounds) && rawRounds is List<object?> roundList
                            ? roundList.Select(Time).Where(at => at is not null).Select(at => at!.Value).ToList()
                            : [];
                        bool handoff = o.TryGetValue("handoff_pending", out object? pending) && pending is bool b && b;
                        bool split = o.TryGetValue("split_pending", out object? splitValue) && splitValue is bool sb && sb;
                        long splitRemaining = o.TryGetValue("split_remaining", out object? remaining) && remaining is long sr ? sr : 0;
                        _reapplyLimits[name] = new ReapplyLimitRecord(sourceKey, layout, rounds, handoff, split, splitRemaining);
                    }
                }
            }

            if (root.TryGetValue("events", out object? ev) && ev is List<object?> list)
            {
                foreach (JObject o in list.OfType<JObject>())
                {
                    if (Time(o, "at") is { } at && Str(o, "game") is { } game && Str(o, "kind") is { } kind)
                    {
                        _events.Add(new AutoEvent(at, game, kind));
                    }
                }

                _events.RemoveRange(0, Math.Max(0, _events.Count - MaxEvents));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException)
        {
            _games.Clear();
            _relocations.Clear();
            _events.Clear();
            _driveRecovery.Clear();
            _attempts.Clear();
            _reapplyLimits.Clear();
            KeepBad();
            // 일일 상한 기록이 사라졌으므로 24 시간 동안 재배치를 막음 (보수). 이동 바이트 집계는 건드리지 않음.
            _holdUntil = _now() + RelocationHold;
            _log.Warn($"auto status file unreadable ({e.GetType().Name}), starting empty; {HoldDetail(_holdUntil.Value)}");
            Save(); // 다시 시작해도 24 시간은 유지되도록 바로 남김
        }
    }

    // 읽을 수 없는 파일은 .bad 로 보관 (조사용), 못 옮기면 그대로 둠: 다음 저장이 덮어씀
    private void KeepBad()
    {
        try
        {
            File.Move(_path!, _path + ".bad", true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn("auto status file not kept as .bad: " + e.GetType().Name);
        }
    }

    private static JObject Spot(ProbeSpot s) => new() { { "lcn", s.Lcn }, { "mbps", s.Mbps } };

    private static ProbeSpot? ReadSpot(JObject o, string key) =>
        o.TryGetValue(key, out object? v) && v is JObject b && b.TryGetValue("lcn", out object? l) && l is long lcn
            && b.TryGetValue("mbps", out object? m) && (m as double? ?? m as long?) is { } mbps ? new ProbeSpot(lcn, mbps) : null;

    private static AutoBootProbe? ReadBootProbe(JObject o) =>
        o.TryGetValue("boot_probe", out object? v) && v is JObject b && Time(b, "at") is { } at && b.TryGetValue("files", out object? f) && f is long files
            && b.TryGetValue("open_ms_per_file", out object? ms) && (ms as double? ?? ms as long?) is { } openMs
            ? new AutoBootProbe(at, (int)Math.Clamp(files, 0, int.MaxValue), openMs) : null;

    private static QuickExitRecord? ReadQuickExit(JObject o) =>
        o.TryGetValue("quick_exit", out object? v) && v is JObject q && q.TryGetValue("count", out object? c) && c is long count && Time(q, "at") is { } at
            ? new QuickExitRecord((int)Math.Clamp(count, 0, int.MaxValue),
                q.TryGetValue("run_seconds", out object? rs) && rs is List<object?> runs ? [.. runs.OfType<long>().Select(s => (int)Math.Clamp(s, 0, int.MaxValue))] : [],
                at, Str(q, "backed_off") ?? BackedOffResult.None,
                q.TryGetValue("new_drivers", out object? nd) && nd is List<object?> names ? [.. names.OfType<string>()] : null)
            : null;

    private static List<DateTimeOffset>? ReadPlays(JObject o) =>
        o.TryGetValue("plays", out object? v) && v is List<object?> list ? [.. list.Select(Time).OfType<DateTimeOffset>().TakeLast(MaxPlays)] : null;

    private static string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static string? Str(JObject o, string key) => o.TryGetValue(key, out object? v) ? v as string : null;

    private static DateTimeOffset? Time(JObject o, string key) => o.TryGetValue(key, out object? v) ? Time(v) : null;

    // 새 키를 먼저 보고, 없으면 옛 키 (tier0_probe_ready 이름 바꾸기 전 파일)를 봅니다.
    private static bool TryGetEither(JObject o, string key, string oldKey, out object? value) => o.TryGetValue(key, out value) || o.TryGetValue(oldKey, out value);

    private static DateTimeOffset? Time(object? v) =>
        v is string s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset t) ? t : null;
}
