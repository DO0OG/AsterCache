using System.ComponentModel;
using AsterCache.Core;
using AsterCache.Core.Apply;
using AsterCache.Core.Json;
using AsterCache.Core.Logging;
using AsterCache.Core.Model;
using AsterCache.Core.Plan;
using AsterCache.Core.Settings;
using AsterCache.Core.Tier;
using AsterCache.Core.Trace;
using AsterCache.Windows;

namespace AsterCache.Service;

public enum ReapplyVerdict
{
    /// 계획이 한 번도 적용되지 않음 (존 시작 미정). 첫 적용은 사용자가 CLI 로 합니다.
    NotApplied,

    /// 계획 뒤 원본 파일이 바뀜 (지문 불일치). 새 계획이 필요하고 재적용은 거부됩니다.
    PlanChanged,
    Healthy,
    GameRunning,
    DiskBusy,

    /// 관리자가 아니거나 설정·계획 폴더 권한이 안전하지 않음: 상태만 기록.
    ApplyDisabled,
    Reapply,

    /// 재적용 도중 게임이 시작돼 멈춤 (저널에 재개 지점이 남음). 오류가 아니고, 게임이 끝난 뒤 다음 검사에서 이어갑니다.
    Cancelled,
    Failed,

    /// 원본이 그대로인데 다시 놓은 회차가 7일에 3번이라 그 게임의 재배치를 일시 중지함 (AutoRelocator.Repeat).
    ReapplyLimit,

    /// 아래는 자동 모드와 같은 게이트가 미룬 이유 (같은 디스크 게임·다른 게임 실행은 GameRunning, 디스크 바쁨은 DiskBusy 를 씀).
    Recovering,
    OnBattery,
    DailyLimit,
    NotRelocatable,
    PostUpdateDelay,
    NotIdle,

    /// 계획 파일 중 읽을 수 없는 것이 있어 (잠김·권한) 바뀌었는지 모름: 재적용을 보류하고 재계획도 하지 않습니다.
    FilesUnreadable,

    /// 예약 드라이브 최적화 (defrag.exe) 가 도는 중: 한 번의 실행에 30분까지만 미룸 (DriveOptimization).
    DriveOptimizing,
}

/// 재적용 판단 입력. GameRunning·DiskBusy 는 비싸므로 필요할 때만 부르는 지연 값입니다.
/// Contiguous 는 LayoutVerifier 와 같은 판정 (null = 알 수 없음, 건강으로 봄). 존 안 비율이 아니라 이 판정이 기준인 이유: 계획이 이미 연속인 구간을 제자리에 보존하면
/// 존 안 비율이 낮아도 배치는 연속입니다 (실제 게임 계획에서 10.5% 인데 verify 는 contiguous 였음).
public sealed record ReapplyInputs(bool PlanApplied, bool FingerprintsChanged, bool? Contiguous, Func<bool> GameRunning, Func<bool> DiskBusy, bool CanApply, Func<ReapplyVerdict?>? Gate = null, bool FingerprintsUnknown = false);

/// 중단된 이동의 뒤처리 결과 (ReapplyEnv.WrapUpInterrupted): Busy 면 못 했음 (존 잠금).
public sealed record InterruptedWrapUp
{
    public bool Busy { get; init; }

    public int Verified { get; init; }

    public int SourceChanged { get; init; }

    public bool Mismatch { get; init; }

    public long Reverted { get; init; }

    public int RevertSkipped { get; init; }

    /// 계획의 끝난 클러스터와 전체 (계획이 없으면 -1).
    public long DoneClusters { get; init; } = -1;

    public long TotalClusters { get; init; } = -1;
}

public static class ReapplyPolicy
{
    public static ReapplyVerdict Decide(ReapplyInputs i)
    {
        if (!i.PlanApplied)
        {
            return ReapplyVerdict.NotApplied;
        }

        if (i.FingerprintsChanged)
        {
            return ReapplyVerdict.PlanChanged;
        }

        if (i.Contiguous is null or true)
        {
            return ReapplyVerdict.Healthy;
        }

        if (i.FingerprintsUnknown)
        {
            return ReapplyVerdict.FilesUnreadable;
        }

        if (i.Gate?.Invoke() is { } blocked)
        {
            return blocked; // 자동 재배치와 같은 게이트 (같은 디스크 다른 게임·회복·전원·일일 예산·유휴 등)
        }

        if (i.GameRunning())
        {
            return ReapplyVerdict.GameRunning;
        }

        if (i.DiskBusy())
        {
            return ReapplyVerdict.DiskBusy;
        }

        return i.CanApply ? ReapplyVerdict.Reapply : ReapplyVerdict.ApplyDisabled;
    }
}

/// 재적용 검사가 외부 시스템에 닿는 곳 전부. 테스트는 가짜로 바꿉니다.
public sealed class ReapplyEnv
{
    public required bool CanApply { get; init; }

    public required Func<GameSettings, bool> GameRunning { get; init; }

    public required Func<GameSettings, bool> DiskBusy { get; init; }

    public required Func<string, PlanFile> LoadPlan { get; init; }

    public required Func<string, IReadOnlyList<Extent>?> Extents { get; init; }

    /// 적용이 건너뛰는 파일 (스파스·압축·암호화 …): 배치 판정에서 남은 이동으로 세지 않음. 테스트 기본값은 없음.
    public Func<string, bool> Unmovable { get; init; } = _ => false;

    /// 스파스 속성인가: 계획이 할당 기준값을 모르는 스파스 파일은 배치 검사에서 뺌.
    public Func<string, bool> IsSparse { get; init; } = _ => false;

    public required Func<string, Fingerprint> Stat { get; init; }

    public required Func<string, string> RealPath { get; init; }

    public required Func<GameSettings, PlanFile, ApplyOptions?, CancellationToken, ApplyReport> Apply { get; init; }

    /// 이 게임에 SSD 보조 저장 링크가 살아 있는가: 링크가 낀 파일은 배치를 읽을 수 없고 허용 루트 밖으로 해석되므로 그동안 배치 검사를 건너뜁니다 (링크는 재배치 전·업데이트 때 되돌려짐).
    public Func<GameSettings, bool> TierActive { get; init; } = _ => false;

    /// 자동 모드와 같은 재적용 게이트 (서비스가 자동 모드를 만든 뒤 연결): 막는 이유 또는 null. 연결 전·테스트 기본값은 막지 않음.
    public Func<GameSettings, ReapplyVerdict?> Gate { get; set; } = _ => null;

    /// 재배치 영역 점유(zone_not_free)로 재적용이 거절됐을 때 자동 재배치의 잔여 재계획에 넘길 수 있는가 (넘겼으면 true; 연결 전·테스트 기본값은 넘기지 않음).
    public Func<GameSettings, bool> ZoneBlocked { get; set; } = _ => false;

    /// 재적용을 시작하기 전에 예정 바이트를 일일 상한·예산 집계에 알림 (자동 재배치와 같이 실행 전에 셈).
    public Action<GameSettings, long> Started { get; set; } = (_, _) => { };

    /// 재적용이 끝난 뒤 (예외로 끝나도) 실제로 쓴 바이트를 일일 예산·회복 추적에 알림.
    public Action<GameSettings, long> Spent { get; set; } = (_, _) => { };

    /// 성공적으로 돌아온 재적용 회차의 실제 이동량, 회차 시작 때 옮길 것이 남은 양, 회당 쓰기 상한·취소로 멈춰 남은 양이 있는지 (나뉜 회차) 를 알림.
    public Action<GameSettings, long, long, bool> Reapplied { get; set; } = (_, _, _, _) => { };

    /// 배치 검사가 연속으로 나옴: 나뉜 회차의 이어 옮기기 표시를 내리는 데 씀.
    public Action<GameSettings> LayoutHealthy { get; set; } = _ => { };

    /// 서비스가 정한 재적용 옵션 (회당 쓰기 상한·하루 잔여 예산 반영, 서비스가 자동 모드를 만든 뒤 연결): null 이면 OptionsFor 의 기본.
    public Func<GameSettings, ApplyOptions?> Options { get; set; } = _ => null;

    /// 배치 해제 경고를 낼 만한 때인가 (연결 전·테스트 기본값은 허용).
    public Func<GameSettings, bool> WarnDegraded { get; set; } = _ => true;

    /// 서비스가 본 가장 최근 드라이브 최적화 실행이 끝난 시각 (본 적 없으면 null, 배치 풀림 경고에 덧붙임).
    public Func<DateTimeOffset?> OptimizationEnded { get; set; } = () => null;

    /// 저널에 검증하지 못한 항목이 남은 (이미 시작했다가 중단된) 이동이 있는가. auto.relocate 가 꺼져 있어도 이 뒤처리는 끝냄.
    public Func<GameSettings, bool> HasInterruptedMove { get; set; } = _ => false;

    /// 중단된 이동의 뒤처리: 새 이동 없이 저널의 미검증 항목만 검증하고, 불일치면 그 실행이 쓴 줄만 되돌립니다.
    public Func<GameSettings, CancellationToken, InterruptedWrapUp> WrapUpInterrupted { get; set; } = (_, _) => new InterruptedWrapUp();

    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    /// 실제 구현. 재적용은 관리자이고 폴더 권한이 안전할 때만 (canApply). 저널은 게임마다 journalDir\이름.jsonl 하나를 계속 씁니다 (같은 저널 규칙: 이어하기·되돌리기).
    public static ReapplyEnv Create(bool canApply, string journalDir, ILog? log = null, Func<string>? relocateOrder = null, Func<GameSettings, int>? relocateParallel = null)
    {
        ReapplyEnv env = null!;
        env = new()
        {
            CanApply = canApply,
            GameRunning = DispatchEnv.IsGameRunning,
            DiskBusy = g => DiskActivity.IsBusy(PlanFile.SplitDrive(g.OriginRoot)),
            LoadPlan = PlanFile.Load,
            Extents = FileLayout.RelocationExtents,
            Unmovable = FileGuards.RelocationUnmovable,
            IsSparse = p => FileGuards.IsSparse(p),
            Stat = PlanFile.FingerprintOf,
            RealPath = RealPaths.Real,
            Apply = (g, plan, injected, ct) => RunLocked(journalDir, g, plan, ChooseOptions(g, injected, relocateOrder?.Invoke() ?? RelocateOrder.Target, relocateParallel?.Invoke(g) ?? 1), ct, log), // 존을 다시 정하면 계획에 남김
            TierActive = g => TierEngine.HasActive(Path.Combine(Path.GetDirectoryName(journalDir) ?? journalDir, "tier"), g.Name),
            OptimizationEnded = () => DriveOptimization.Current?.LastEnded,
            HasInterruptedMove = g => HasPendingVerification(journalDir, g),
            WrapUpInterrupted = (g, ct) => WrapUp(journalDir, g, ct),
        };
        return env;
    }

    /// 중단된 이동의 뒤처리 (새 이동 없음): 미검증 항목을 검증하고, 일치하지 않으면 마지막으로 끝난 실행 뒤의 줄만 되돌립니다 (앞선 완료된 실행은 그대로).
    /// DataLock 안에서만 하고, 못 잡으면 Busy. 부분 배치 표시용으로 계획의 끝난 클러스터 수도 함께 돌려줍니다.
    public static InterruptedWrapUp WrapUp(string journalDir, GameSettings g, CancellationToken ct)
    {
        using DataLock? gate = Lock(journalDir, g);
        if (gate is null)
        {
            return new InterruptedWrapUp { Busy = true };
        }

        string journal = JournalPath(journalDir, g);
        long done = -1;
        long total = -1;
        if (File.Exists(g.Plan))
        {
            PlanFile plan = PlanFile.Load(g.Plan);
            done = JournalDoneClusters(journal, plan);
            total = plan.Tasks.Sum(t => t.Clusters);
        }

        try
        {
            Applier.PendingVerification r = Applier.VerifyPendingDetailed(journal, Hooks(null));
            return new InterruptedWrapUp { Verified = r.Verified, SourceChanged = r.SourceChanged.Count, DoneClusters = done, TotalClusters = total };
        }
        catch (ShaMismatchException)
        {
            int skip;
            using (var jr = new Journal(journal))
            {
                List<JObject> rows = jr.Rows.ToList();
                skip = rows.Count - Applier.UnsettledRows(rows).Count;
            }

            RevertReport? rv = Revert(journalDir, g, skip, ct);
            return new InterruptedWrapUp { Mismatch = true, Reverted = rv?.Restored ?? 0, RevertSkipped = rv?.Skipped.Count ?? 0, DoneClusters = done, TotalClusters = total };
        }
    }

    /// 적용 (dry-run 포함) 전체를 CLI 와 같은 DataLock 안에서 실행합니다. 잠금을 못 잡으면 아무것도 옮기지 않고 Stopped = DataLock.BusyReason 인 빈 보고서를 돌려줍니다 (오류가 아니라 다음 검사에서 다시).
    /// 잠금을 잡은 뒤 디스크의 활성 계획이 넘겨받은 plan 과 다르면 (기다리는 동안 계획이 바뀜) PlanRejectedException (DataLock.PlanChangedMessage) 으로 거절해 옛 계획을 되살리지 않고,
    /// 존 예약은 잠금 안에서 다시 조회해 options.Reserved 를 덮어씁니다 (잠금 전 스냅샷을 쓰지 않음).
    public static ApplyReport RunLocked(string journalDir, GameSettings g, PlanFile plan, ApplyOptions options, CancellationToken ct, ILog? log = null) =>
        RunLocked(journalDir, g, plan, options, o => Run(journalDir, g, plan, o, ct, log));

    /// 위 RunLocked 의 실행 부분을 바꿔 끼울 수 있는 형태 (run 은 잠금 안에서 예약을 다시 채운 옵션을 받음). 테스트가 씁니다.
    public static ApplyReport RunLocked(string journalDir, GameSettings g, PlanFile plan, ApplyOptions options, Func<ApplyOptions, ApplyReport> run)
    {
        using DataLock? gate = Lock(journalDir, g);
        if (gate is null)
        {
            return new ApplyReport { Stopped = DataLock.BusyReason };
        }

        if (!File.Exists(g.Plan) || PlanFile.Load(g.Plan).Sha() != plan.Sha())
        {
            throw new PlanRejectedException(DataLock.PlanChangedMessage);
        }

        return run(options with { Reserved = ReservedFor(g) });
    }

    /// 서비스가 정한 옵션 (회당 쓰기 상한 포함) 이 있으면 그것, 없으면 OptionsFor 의 기본.
    public static ApplyOptions ChooseOptions(GameSettings g, ApplyOptions? injected, string orderSetting, int parallel) =>
        injected is null ? OptionsFor(g, orderSetting, parallel) : injected with { SaveTo = g.Plan };

    /// 이 게임이 놓인 디스크 종류를 모르거나 USB 버스인가 (실패하면 모름으로 침).
    public static bool IsSlowBus(GameSettings g) => DiskInfo.Query(PlanFile.SplitDrive(g.OriginRoot)) is var d && (d.IncursSeekPenalty is null || d.BusType == DiskInfo.BusTypeUsb);

    /// 이 게임이 놓인 디스크가 SMR 로 보이는 HDD 인가 (자동 재배치와 같은 판정, 실패하면 아님).
    public static bool IsSmr(GameSettings g) => DiskInfo.Query(PlanFile.SplitDrive(g.OriginRoot)) is var d && DiskInfo.Kind(d.IncursSeekPenalty, d.Trim) == "HDD (looks like SMR)";

    /// 재적용의 동시 수: 자동 재배치와 같은 규칙 (명시값, SMR 이면 1, 느린 버스 2, 그 밖에 8). 디스크 질의는 테스트가 바꿔 끼울 수 있음.
    public static int ParallelFor(AutoSettings auto, GameSettings g, Func<GameSettings, bool>? slowBus = null, Func<GameSettings, bool>? smr = null) =>
        auto.ParallelFor((slowBus ?? IsSlowBus)(g), (smr ?? IsSmr)(g));

    /// 재적용의 옵션: 실행 순서는 설정 auto.relocate_order 를 따름 (자동 재배치와 같은 규칙).
    public static ApplyOptions OptionsFor(GameSettings g, string orderSetting, int parallel = 1) =>
        new(Execute: true, SaveTo: g.Plan, Order: RelocateOrder.Resolve(orderSetting), Parallel: parallel);

    /// 레이블 확인 → 볼륨 열기 → Applier. 재적용과 자동 모드의 첫 재배치가 같은 길을 씁니다 (DryRun 은 존 시작만 계획에 저장).
    /// lowIoLog 가 있으면 이동과 SHA 표본 읽기에 낮은 I/O 우선순위 힌트를 붙이고 (서비스의 백그라운드 경로), 힌트가 실패하면 거기에 한 번 남깁니다. null 이면 보통 우선순위.
    public static ApplyReport Run(string journalDir, GameSettings g, PlanFile plan, ApplyOptions options, CancellationToken ct, ILog? lowIoLog = null)
    {
        IoPriorityHint? hint = lowIoLog is null || !options.LowIoPriority ? null : new IoPriorityHint(err => lowIoLog.Warn($"{g.Name}: low I/O priority hint not applied (Win32 error {err}), continuing at normal priority"));
        using NtfsVolume vol = OpenChecked(g);
        if (hint is not null)
        {
            vol.UseLowIoPriority(hint);
        }

        Directory.CreateDirectory(journalDir);
        if (lowIoLog is not null && hint is not null && options.Execute)
        {
            options = WithRest(options, g, lowIoLog, ct); // 서비스의 백그라운드 경로만: 쓰기 조각 사이마다 다른 프로그램의 디스크 활동을 보고 일시 중지함
        }

        return Applier.Apply(plan, vol, g.AllowedRoots, JournalPath(journalDir, g), Hooks(hint), options, ct);
    }

    /// 쓰기 조각을 내기 직전 검사 (CanIssue) 에 RelocationRest 를 덧붙임 (원래 검사가 있으면 그것을 먼저 봄).
    private static ApplyOptions WithRest(ApplyOptions options, GameSettings g, ILog log, CancellationToken ct)
    {
        string letter = PlanFile.SplitDrive(g.OriginRoot);
        var rest = new RelocationRest(g.Name, log,
            () => DiskActivity.MeasureWindow(letter, () => Thread.Sleep(RelocationRest.ObserveDrain), () => Thread.Sleep(RelocationRest.ObserveWindow)),
            (span, stop) => stop.WaitHandle.WaitOne(span), () => DateTimeOffset.UtcNow, () => DriveOptimization.Current?.Blocking == true);
        Func<bool>? inner = options.CanIssue;
        return options with { CanIssue = () => (inner?.Invoke() ?? true) && rest.MayIssue(ct) };
    }

    /// 저널대로 되돌립니다 (skipRows 줄 뒤부터만, 게임이 시작되면 조각 사이에서 멈춤). 저널이 없으면 (아무것도 옮기지 않았음) null.
    public static RevertReport? Revert(string journalDir, GameSettings g, int skipRows = 0, CancellationToken ct = default)
    {
        string journal = JournalPath(journalDir, g);
        if (!File.Exists(journal))
        {
            return null;
        }

        using NtfsVolume vol = OpenChecked(g);
        return Reverter.Revert(journal, vol, g.AllowedRoots, Hooks(null), new ApplyOptions(Execute: true), ct, skipRows);
    }

    /// 이 게임의 계획 폴더·저널 폴더 잠금을 잡습니다 (서비스의 게임 단위 변경 구간용, 이미 이 스레드가 잡았으면 재진입). 못 잡으면 null (보류).
    public static DataLock? Lock(string journalDir, GameSettings g) => DataLock.TryAcquire(g.Plan, journalPath: JournalPath(journalDir, g));

    /// 끝난 저널을 <이름>.jsonl.<UTC 시각> 으로 옮겨 둡니다 (Applier 가 존을 옮길 때 보관하는 것과 같은 이름). 저널이 없으면 null.
    /// DataLock 안에서 실행하며 (이미 잡은 구간이면 재진입), 못 잡으면 PlanRejectedException (DataLock.BusyMessage).
    public static string? ArchiveJournal(string journalDir, GameSettings g)
    {
        using DataLock gate = Lock(journalDir, g) ?? throw new PlanRejectedException(DataLock.BusyMessage);
        string journal = JournalPath(journalDir, g);
        if (!File.Exists(journal))
        {
            return null;
        }

        string dest = PlanSwitch.ArchiveName(journal, DateTime.UtcNow); // 같은 초에 두 번 보관해도 이름이 겹치지 않음
        File.Move(journal, dest);
        return dest;
    }

    /// 같은 볼륨의 다른 게임 계획이 아직 쓸 존 범위 (계획 폴더의 활성 계획과 진행 중 교체 기록).
    public static IReadOnlyList<(long Lcn, long Clusters)> ReservedFor(GameSettings g) =>
        ZoneReservations.Collect(Path.GetDirectoryName(Path.GetFullPath(g.Plan)) ?? ".", PlanFile.SplitDrive(g.OriginRoot), g.Plan);

    /// 부분 적용된 이전 목표를 지키는 잔여 재계획 (ResidualReplan) 으로 활성 계획을 바꿉니다. sessions 가 있으면 선읽기 파일도 같이 다시 씁니다.
    /// DataLock 안에서 실행하며, 잠금을 못 잡으면 PlanRejectedException (DataLock.BusyMessage) 으로 알려 호출자의 기존 보류 처리를 탑니다.
    public static PlanFile ReplanResidual(string journalDir, GameSettings g, PlanFile candidate, IReadOnlyList<PlanFile> olds, IReadOnlyList<IReadOnlyList<TraceEvent>>? sessions)
    {
        using DataLock gate = Lock(journalDir, g) ?? throw new PlanRejectedException(DataLock.BusyMessage);
        using NtfsVolume vol = OpenChecked(g);
        Directory.CreateDirectory(journalDir);
        Action<PlanFile, string>? save = sessions is null ? null : (p, path) => PlanOutput.Save(p, sessions, path);
        return ResidualReplan.Run(candidate, g.Plan, JournalPath(journalDir, g), vol, ReservedFor(g), Hooks(null), () => DateTime.UtcNow, save, olds).Plan;
    }

    /// 활성 계획을 candidate 로 바꿉니다 (저널은 보관하고 새 저널을 씀, 교체 기록이 있어 중간에 꺼져도 이어짐). 이전 목표를 지키지 않는 전체 교체라 잔여 재계획과 달리 후보를 그대로 씁니다.
    /// DataLock 안에서 실행하며, 잠금을 못 잡으면 PlanRejectedException (DataLock.BusyMessage).
    public static void SwitchPlan(string journalDir, GameSettings g, PlanFile candidate, IReadOnlyList<PlanFile> olds)
    {
        using DataLock gate = Lock(journalDir, g) ?? throw new PlanRejectedException(DataLock.BusyMessage);
        Directory.CreateDirectory(journalDir);
        _ = PlanSwitch.Commit(candidate, g.Plan, JournalPath(journalDir, g), () => DateTime.UtcNow, hooks: Hooks(null), oldPlans: olds);
    }

    /// 중단된 계획 교체를 끝까지 진행합니다 (없으면 null). DataLock 안에서 실행하고, 못 잡으면 PlanRejectedException (DataLock.BusyMessage).
    /// 활성 계획이나 저널이 기록과 어긋나면 PlanRejectedException 으로 거절하고 기록은 그대로 둡니다.
    public static SwitchResult? ResumeSwitch(string journalDir, GameSettings g)
    {
        using DataLock gate = Lock(journalDir, g) ?? throw new PlanRejectedException(DataLock.BusyMessage);
        return PlanSwitch.Resume(g.Plan, JournalPath(journalDir, g));
    }

    /// 활성 계획 아래 저널에서 done 으로 끝난 작업의 클러스터 합 (저널이 없거나 다른 계획의 것이면 0): 서비스가 이미 놓은 조각의 양. 잔여 재계획이 저널을 보관하기 전에 읽습니다.
    public static long JournalDoneClusters(string journalDir, GameSettings g, PlanFile plan) => JournalDoneClusters(JournalPath(journalDir, g), plan);

    public static long JournalDoneClusters(string journalPath, PlanFile plan)
    {
        if (!File.Exists(journalPath))
        {
            return 0;
        }

        using var jr = new Journal(journalPath);
        if (jr.Rows.FirstOrDefault(r => Equals(r["type"], "header")) is not { } h || !h.TryGetValue("plan_sha", out object? sha) || sha as string != plan.Sha())
        {
            return 0;
        }

        var done = new HashSet<long>();
        foreach (JObject r in jr.Rows)
        {
            if (Equals(r["type"], "step") && r.TryGetValue("state", out object? state) && Equals(state, "done") && r.TryGetValue("idx", out object? idx) && idx is long i && i >= 0 && i < plan.Tasks.Count)
            {
                _ = done.Add(i);
            }
        }

        return done.Sum(i => plan.Tasks[(int)i].Clusters);
    }

    /// 게임 저널 header 의 plan_sha (저널이 없거나 행이 없으면 null).
    public static string? JournalPlanSha(string journalDir, GameSettings g)
    {
        string journal = JournalPath(journalDir, g);
        if (!File.Exists(journal))
        {
            return null;
        }

        using var jr = new Journal(journal);
        return jr.Rows.FirstOrDefault(r => Equals(r["type"], "header")) is { } h && h.TryGetValue("plan_sha", out object? sha) ? sha as string : null;
    }

    /// 저널에 검증하지 못한 sha_before 가 남았는가 (저널이 없으면 false).
    public static bool HasPendingVerification(string journalDir, GameSettings g)
    {
        string journal = JournalPath(journalDir, g);
        if (!File.Exists(journal))
        {
            return false;
        }

        using var jr = new Journal(journal);
        return Applier.PendingBefore(jr.Rows.ToList()).Count > 0;
    }

    /// 저널의 현재 줄 수 (없으면 0).
    public static int JournalRows(string journalDir, GameSettings g)
    {
        string journal = JournalPath(journalDir, g);
        if (!File.Exists(journal))
        {
            return 0;
        }

        using var jr = new Journal(journal);
        return jr.Rows.Count;
    }

    private static string JournalPath(string journalDir, GameSettings g) => Path.Combine(journalDir, g.Name + ".jsonl");

    private static ApplyHooks Hooks(IoPriorityHint? hint) => new()
    {
        Extents = FileLayout.RelocationExtents,
        Digest = (p, size, extra) => SampleDigest.Compute(p, size, extra, hint: hint),
        EdgeDigest = (p, size, extra) => SampleDigest.Compute(p, size, extra, span: 0, hint: hint),
        SkipReason = p => FileGuards.RelocationSkipReason(p),
        IsSparse = p => FileGuards.IsSparse(p),
        RealPath = RealPaths.Real,
    };

    private static NtfsVolume OpenChecked(GameSettings g)
    {
        string letter = PlanFile.SplitDrive(g.OriginRoot).ToUpperInvariant();
        if (!string.Equals(VolumeInfo.Label(letter), g.VolumeLabel, StringComparison.OrdinalIgnoreCase))
        {
            throw new PlanRejectedException("volume label mismatch");
        }

        return NtfsVolume.Open(letter);
    }
}

/// 재적용 하나를 감싸는 취소 창. 게임 시작 알림이 Cancel 을 부르면 지금 도는 재적용만 멈추고 (한 조각을 끝낸 뒤), 돌고 있지 않으면 아무 일도 없습니다.
public sealed class ReapplyGate
{
    private readonly object _lock = new();
    private CancellationTokenSource? _current;

    /// gameRunning 판정을 다시 보는 간격 (기본 2 초): 테스트가 줄임.
    public TimeSpan RunningPoll { get; init; } = TimeSpan.FromSeconds(2);

    /// 시작 알림이 놓친 등록 exe 를 잡으려고, gameRunning 을 주면 RunningPoll 마다 불러 참이면 같은 취소를 겁니다 (한 조각을 끝낸 뒤 멈춤, 저널은 그대로).
    /// 시작 전에 이미 gameRunning 이면 (판정 실패도 실행 중으로 봄) onRunning 이 있을 때는 work 를 부르지 않고 그 값을 돌려주고, 없으면 취소된 토큰으로 work 를 부릅니다 (work 가 첫 조각 전에 멈춤).
    public T Run<T>(CancellationToken stop, Func<CancellationToken, T> work, Func<bool>? gameRunning = null, Func<T>? onRunning = null)
    {
        bool running = gameRunning is not null && RunningNow(gameRunning);
        if (running && onRunning is not null)
        {
            return onRunning();
        }

        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        if (running)
        {
            cts.Cancel();
        }

        lock (_lock)
        {
            _current = cts;
        }

        Timer? watch = null;
        try
        {
            watch = gameRunning is null ? null : new Timer(_ => CancelIfRunning(cts, gameRunning), null, RunningPoll, RunningPoll);
            return work(cts.Token);
        }
        finally
        {
            watch?.Dispose();
            lock (_lock)
            {
                _current = null; // Cancel 이 잠금 안에서만 _current 를 건드리므로 이 뒤에 Dispose 해도 안전
            }

            cts.Dispose();
        }
    }

    public void Cancel()
    {
        lock (_lock)
        {
            _current?.Cancel();
        }
    }

    private static bool RunningNow(Func<bool> gameRunning)
    {
        try
        {
            return gameRunning();
        }
        catch (Exception)
        {
            return true; // 판정 실패는 보호 중으로 봄
        }
    }

    private void CancelIfRunning(CancellationTokenSource cts, Func<bool> gameRunning)
    {
        try
        {
            if (gameRunning())
            {
                lock (_lock)
                {
                    if (_current == cts) // 창이 끝나 Dispose 되기 전에만 취소
                    {
                        cts.Cancel();
                    }
                }
            }
        }
        catch (Exception)
        {
            lock (_lock)
            {
                if (_current == cts)
                {
                    cts.Cancel(); // 판정 실패는 보호 중으로 봄: 취소 (타이머 스레드에서 예외가 새면 프로세스가 죽으므로 삼킴)
                }
            }
        }
    }
}

/// 게임 하나의 주기 검사: 지문 비교 → verify_layout (연속 여부, 존 적중률은 참고 로그) → (게임 미실행·디스크 유휴·권한 OK 이면) Applier 재적용.
public sealed class ReapplyChecker
{
    private readonly ReapplyEnv _env;
    private readonly ILog _log;
    private readonly HashSet<string> _noPlanLogged = new(StringComparer.OrdinalIgnoreCase); // "계획 없음"은 게임당 한 번만
    private readonly Dictionary<string, DateTimeOffset> _warnedAt = new(StringComparer.Ordinal); // 배치 풀림 경고를 낸 시각 (게임당 하루 한 번)
    private readonly HashSet<string> _cancelled = new(StringComparer.Ordinal); // 취소로 반쯤 적용된 게임
    private readonly HashSet<string> _shortRetryPending = new(StringComparer.Ordinal); // 짧은 재검사가 필요한 미완료 배치
    private readonly Dictionary<string, ReapplyVerdict> _lastShortRetryLog = new(StringComparer.Ordinal); // 같은 일시 보류의 반복 로그 억제
    private readonly Dictionary<string, long> _sparseHeldLogged = new(StringComparer.Ordinal); // 게임별로 마지막에 로그한 보류 스파스 파일 수 (같은 수의 반복 로그 억제)

    public ReapplyChecker(ReapplyEnv env, ILog log)
    {
        _env = env;
        _log = log;
    }

    public bool ShouldRetrySoon(string gameName) => _shortRetryPending.Contains(gameName);

    public bool ShouldRetrySoon(string gameName, ReapplyVerdict verdict, bool resuming) =>
        _shortRetryPending.Contains(gameName) || (resuming && IsShortRetryHold(verdict));

    public void RetainGames(IEnumerable<string> gameNames)
    {
        HashSet<string> registered = gameNames.ToHashSet(StringComparer.Ordinal);
        _shortRetryPending.RemoveWhere(name => !registered.Contains(name));
        foreach (string name in _lastShortRetryLog.Keys.Where(name => !registered.Contains(name)).ToArray())
        {
            _lastShortRetryLog.Remove(name);
        }

        foreach (string name in _sparseHeldLogged.Keys.Where(name => !registered.Contains(name)).ToArray())
        {
            _sparseHeldLogged.Remove(name);
        }
    }

    /// 파일 사이에서 게임 실행을 다시 보는 최소 간격 (그 사이는 취소 토큰만): 실행 판정은 프로세스 목록을 읽어 파일마다 부르기엔 비싸고, 1 초면 느린 디스크의 파일 하나 조회 도중에도 놓치지 않음.
    public static readonly TimeSpan GuardInterval = TimeSpan.FromSeconds(1);

    private sealed class GameStartedException : Exception;

    /// 중단된 이동이 남은 게임인가 (auto.relocate 가 꺼져 있어도 뒤처리 대상). 저널을 못 읽으면 아님.
    public bool HasInterruptedMove(GameSettings game)
    {
        try
        {
            return _env.HasInterruptedMove(game);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException)
        {
            return false;
        }
    }

    /// auto.relocate 가 꺼진 채 남은 중단된 이동의 뒤처리: 새 이동이나 다시 놓기 없이 저널의 미검증 항목만 검증하고 (불일치면 그 실행이 쓴 줄만 되돌림), 이유와 결과를 로그 한 줄로 남깁니다.
    /// 게임이 돌면 아무것도 읽지 않고 GameRunning (다음 검사에서 다시), 존 잠금이 쥐여 있으면 DiskBusy, 불일치·오류는 Failed, 끝났으면 Healthy.
    public ReapplyVerdict FinishInterrupted(GameSettings game, CancellationToken cancellationToken = default, Func<GameSettings, bool>? diskRunning = null)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested || _env.GameRunning(game) || diskRunning?.Invoke(game) == true)
            {
                return ReapplyVerdict.GameRunning;
            }
        }
        catch (Exception)
        {
            return ReapplyVerdict.GameRunning; // 판정 실패는 보호 중으로 봄
        }

        try
        {
            InterruptedWrapUp r = _env.WrapUpInterrupted(game, cancellationToken);
            if (r.Busy)
            {
                _log.Info($"{game.Name}: interrupted move not wrapped up yet (the zone lock is held), auto.relocate is off so no new move is made");
                return ReapplyVerdict.DiskBusy;
            }

            string partial = r.TotalClusters > 0 && r.DoneClusters >= 0 && r.DoneClusters < r.TotalClusters ? $"; layout is partial ({r.DoneClusters} of {r.TotalClusters} clusters placed), the rest is not moved while auto.relocate is off" : string.Empty;
            if (r.Mismatch)
            {
                _log.Error($"{game.Name}: DATA CHECK FAILED while wrapping up an interrupted move (auto.relocate is off): reverted {r.Reverted} piece(s), {r.RevertSkipped} skipped{partial}");
                return ReapplyVerdict.Failed;
            }

            _log.Info($"{game.Name}: interrupted move wrapped up with auto.relocate off: verified {r.Verified} unverified item(s), {r.SourceChanged} held because the source changed, no new move made{partial}");
            return ReapplyVerdict.Healthy;
        }
        catch (Exception e) when (e is PlanRejectedException or PyValueException or IOException or UnauthorizedAccessException or Win32Exception or ShaMismatchException)
        {
            _log.Error($"{game.Name}: wrapping up an interrupted move failed (auto.relocate is off, no new move made)", e);
            return ReapplyVerdict.Failed;
        }
    }

    /// diskRunning: 서비스가 진입 게이트와 같이 쓰는 같은 물리 디스크 전체의 실행 판정 (자기 게임 포함). 없으면 이 게임만 봄. 어느 쪽이든 조회가 실패하면 실행 중으로 봄.
    public ReapplyVerdict Check(GameSettings game, CancellationToken cancellationToken = default, Func<GameSettings, bool>? diskRunning = null)
    {
        bool Running()
        {
            try
            {
                return _env.GameRunning(game) || diskRunning?.Invoke(game) == true;
            }
            catch (Exception)
            {
                return true; // 판정 실패는 보호 중으로 봄
            }
        }

        // 게임이 돌면 경로 해석·지문·extent 를 게임 디스크에서 읽기 전에 멈춤 (맨 앞과 파일 사이). 자기 게임뿐 아니라 같은 디스크 게임과 게이트가 건 취소 토큰도 봄.
        if (cancellationToken.IsCancellationRequested || Running())
        {
            return ReapplyVerdict.GameRunning;
        }

        DateTimeOffset checkedAt = _env.Now();
        T Guarded<T>(Func<string, T> read, string path)
        {
            DateTimeOffset now = _env.Now();
            bool recheck = now - checkedAt >= GuardInterval;
            checkedAt = recheck ? now : checkedAt;
            if (cancellationToken.IsCancellationRequested || (recheck && Running()))
            {
                throw new GameStartedException();
            }

            return read(path);
        }

        try
        {
            PlanFile plan;
            try
            {
                plan = _env.LoadPlan(game.Plan);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                ClearShortRetry(game.Name);
                if (_noPlanLogged.Add(game.Name))
                {
                    _log.Info($"{game.Name}: no plan file yet, nothing to check"); // 아직 계획을 만들지 않은 게임은 오류가 아님
                }
                return ReapplyVerdict.NotApplied;
            }

            if (_env.TierActive(game))
            {
                ClearShortRetry(game.Name);
                _log.Info($"{game.Name}: layout check skipped, ssd tier links are active");
                return ReapplyVerdict.Healthy;
            }

            CheckPaths(plan, game, p => Guarded(_env.RealPath, p));
            bool applied = plan.Zone.StartLcn is not null;
            List<bool?> stamps = applied ? [.. plan.Fingerprints.Where(f => !VolatileFiles.Ignored(f.Path)).Select(f => Compare(f, p => Guarded(_env.Stat, p)))] : [];
            bool changed = stamps.Contains(true);
            bool unknown = !changed && stamps.Contains(null);
            LayoutReport? layout = applied && !changed ? LayoutVerifier.Verify(plan, p => Guarded(_env.Extents, p), _env.Unmovable, _env.IsSparse, holdChangedSparse: true) : null;
            // 할당 구간이 계획 뒤 바뀐 (조회 실패 포함) 스파스 파일은 검사와 적용에서 제외됨 (적용도 그 파일을 건너뜀): 나머지 파일은 평소대로. 보류 수가 바뀔 때만 로그.
            long heldSparse = layout?.SparseHeldFiles ?? 0;
            if (heldSparse != _sparseHeldLogged.GetValueOrDefault(game.Name))
            {
                _sparseHeldLogged[game.Name] = heldSparse;
                if (heldSparse > 0)
                {
                    _log.Info($"{game.Name}: {heldSparse} sparse file(s) changed allocation since the plan, held out of the layout check and reapply");
                }
            }

            // 파일 배치를 못 읽은 항목이 있으면 (희소 파일 등) 판단할 수 없으므로 건강으로 봅니다: 같은 이유로 매 주기 재적용하며 0 바이트를 옮기는 일을 피함.
            bool? contiguous = layout is null || layout.HotClusters == 0 || layout.MissingFiles > 0 ? null : layout.Contiguous;
            ReapplyVerdict v = ReapplyPolicy.Decide(new ReapplyInputs(applied, changed, contiguous, Running, () => _env.DiskBusy(game), _env.CanApply, () => _env.Gate(game), unknown));
            if (contiguous == true)
            {
                _env.LayoutHealthy(game); // 배치가 다시 연속: 다음 풀림은 새 회차
            }

            bool shortRetry = contiguous == false && IsShortRetryHold(v);
            bool continuingShortRetry = _shortRetryPending.Contains(game.Name) && contiguous == false && v == ReapplyVerdict.Reapply;
            if (shortRetry)
            {
                _shortRetryPending.Add(game.Name);
            }
            else if (v != ReapplyVerdict.Reapply)
            {
                _shortRetryPending.Remove(game.Name);
            }

            bool retryFlow = shortRetry || continuingShortRetry;
            if (!retryFlow || !_lastShortRetryLog.TryGetValue(game.Name, out ReapplyVerdict lastVerdict) || lastVerdict != v)
            {
                _log.Info($"{game.Name}: layout check {v}" + (layout is null ? string.Empty : $" ({LayoutState(layout)}{ZoneHit(layout)})"));
            }

            if (retryFlow)
            {
                _lastShortRetryLog[game.Name] = v;
            }
            else
            {
                _lastShortRetryLog.Remove(game.Name);
            }

            if (contiguous == false && _cancelled.Contains(game.Name))
            {
                _log.Info($"{game.Name}: partially applied (an earlier reapply was cancelled by a game start); resuming");
            }
            else if (contiguous == false)
            {
                // 원본이 그대로인데 배치가 풀렸으면 정기 드라이브 최적화가 되돌렸을 수 있음. 재적용 게이트는 유지하고, 같은 경고는 게임당 하루 한 번만 냅니다.
                DateTimeOffset now = _env.Now();
                if (!unknown && _env.WarnDegraded(game) && (!_warnedAt.TryGetValue(game.Name, out DateTimeOffset last) || now - last >= TimeSpan.FromDays(1)))
                {
                    _warnedAt[game.Name] = now;
                    _log.Warn($"{game.Name}: layout degraded while source files are unchanged (cause unknown; a scheduled drive optimization or another tool may have moved files{OptimizationNote()}; the service will retry automatically when safety checks allow it)");
                }
            }

            if (v == ReapplyVerdict.Reapply)
            {
                ApplyOptions? injected = _env.Options(game); // Started 가 집계를 늘리기 전에 한 번만 계산해 Apply 에도 그대로 넘김
                ApplyOptions limits = injected ?? new ApplyOptions();
                long planned = Applier.EstimateWrite(plan, plan.Tasks.Sum(t => t.Clusters) * plan.ClusterBytes, limits.WriteCap, limits.RaiseLimit);
                _env.Started(game, planned); // 예정 바이트 (근사: 계획 전체, 회당 상한까지, 파일 단위 계획은 큰 첫 파일 크기까지)
                ApplyReport rep;
                try
                {
                    rep = _env.Apply(game, plan, injected, cancellationToken);
                }
                catch (PlanRejectedException e) when (e.Message == DataLock.PlanChangedMessage)
                {
                    _env.Spent(game, 0); // 잠금을 기다리는 동안 계획이 바뀜: 아무것도 옮기지 않았으니 다음 검사에서 새 계획으로 다시
                    _shortRetryPending.Add(game.Name); // 잠금 충돌은 일시적: 풀릴 때까지 짧게 다시 확인
                    _lastShortRetryLog[game.Name] = ReapplyVerdict.Reapply;
                    _log.Info($"{game.Name}: reapply deferred, the plan changed while waiting for the zone lock");
                    return ReapplyVerdict.DiskBusy;
                }
                catch (PlanRejectedException e) when (e.Message.StartsWith("zone_not_free", StringComparison.Ordinal))
                {
                    _env.Spent(game, 0); // 존 점검 단계의 거절은 이동 전: 아무것도 옮기지 않았으니 일일 횟수·회복 대기에 넣지 않음
                    if (!_env.ZoneBlocked(game))
                    {
                        throw; // 넘기지 못함: 기존 실패 경로 (Spent 는 이미 0)
                    }

                    ClearShortRetry(game.Name);
                    return ReapplyVerdict.NotApplied; // 자동 재배치가 잔여 재계획으로 이어받음
                }
                catch
                {
                    _env.Spent(game, planned); // 예외로 끝나도 예정 바이트로 Spent 를 불러 예산에 남기고 SMR 회복 대기를 시작시킴 (과대 집계가 안전)
                    throw;
                }

                _env.Spent(game, rep.MovedBytes);
                _env.Reapplied(game, rep.MovedBytes, rep.BytesTodo, rep.Stopped is "write_cap" or "cancelled"); // 반복 횟수 (이어 옮기는 회차를 거르는 일은 기록이 함)

                if (rep.Stopped == DataLock.BusyReason)
                {
                    _shortRetryPending.Add(game.Name); // 잠금 충돌은 일시적: 풀릴 때까지 짧게 다시 확인
                    _lastShortRetryLog[game.Name] = ReapplyVerdict.Reapply;
                    _log.Info($"{game.Name}: reapply deferred, another apply or plan switch holds the zone lock");
                    return ReapplyVerdict.DiskBusy;
                }

                if (rep.ZoneRetargeted)
                {
                    _log.Info($"{game.Name}: previous zone was taken by another file, zone moved" + (rep.JournalArchivedTo is { } a ? $", earlier journal kept as {a}" : string.Empty));
                }

                _log.Info($"{game.Name}: reapplied, moved {rep.MovedBytes} bytes, {rep.Failed.Count} failed" + (rep.OrderUsed is { } ou ? $", order {ou}" + (rep.OrderFallbackReason is not null ? " (fallback)" : string.Empty) : string.Empty) + (rep.Stopped is { } s ? $", stopped: {s}" : string.Empty) + rep.SparseSummary + rep.DeferredSummary);
                if (rep.Stopped == "cancelled")
                {
                    _shortRetryPending.Add(game.Name);
                    _lastShortRetryLog[game.Name] = ReapplyVerdict.Reapply;
                    _cancelled.Add(game.Name);
                    return ReapplyVerdict.Cancelled;
                }

                _cancelled.Remove(game.Name);
                if (rep.Stopped == "write_cap" && !(rep.DeferredFiles > 0 && rep.MovedBytes == 0)) // 하루 남은 예산이 다음 파일보다 작아 아무것도 못 옮긴 회는 짧게 반복하지 않음
                {
                    _shortRetryPending.Add(game.Name); // 회당 쓰기 상한에서 멈춤: 남은 부분을 하루 뒤가 아니라 회복 대기가 해제되는 대로 이어 옮김
                    _lastShortRetryLog[game.Name] = ReapplyVerdict.Reapply;
                }
                else
                {
                    ClearShortRetry(game.Name);
                }
            }

            return v;
        }
        catch (GameStartedException)
        {
            return ReapplyVerdict.GameRunning; // 조회 중에 게임이 시작됐음: 나머지는 게임이 끝난 뒤 다음 검사에서
        }
        catch (ShaMismatchException e)
        {
            ClearShortRetry(game.Name);
            _log.Error($"{game.Name}: DATA CHECK FAILED after move, journal kept for revert", e);
            return ReapplyVerdict.Failed;
        }
        catch (Exception e) when (e is PlanRejectedException or NotAdminException or PyValueException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            ClearShortRetry(game.Name);
            _log.Error($"{game.Name}: layout check failed", e);
            return ReapplyVerdict.Failed;
        }
    }

    private void ClearShortRetry(string gameName)
    {
        _shortRetryPending.Remove(gameName);
        _lastShortRetryLog.Remove(gameName);
    }

    /// 계획 안의 모든 경로가 (링크를 푼 뒤) 허용 루트 안인가. 서비스는 SYSTEM 이라 계획 파일을 그대로 믿지 않습니다.
    public static void CheckPaths(PlanFile plan, GameSettings game, Func<string, string> realPath)
    {
        foreach (string p in plan.Tasks.Select(t => t.Path).Concat(plan.Order.Select(o => o.Path)).Distinct(StringComparer.Ordinal))
        {
            if (!PlanGuards.Inside(p, game.AllowedRoots, realPath))
            {
                throw new PlanRejectedException("outside_allowed_root in plan");
            }
        }
    }

    /// 계획 뒤 파일이 바뀌었는가 (크기·수정 시각, 없어짐 포함): true 바뀜, false 같음, null 읽을 수 없어 모름 (잠김·권한).
    /// 자동 재배치와 재적용 검사가 같은 기준을 씁니다: 모름은 재적용만 미루고 재계획은 하지 않습니다.
    public static bool? Compare(Fingerprint fp, Func<string, Fingerprint> stat)
    {
        try
        {
            Fingerprint now = stat(fp.Path);
            return now.Size != fp.Size || now.MtimeNs != fp.MtimeNs;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// 모름을 바뀜으로 치는 판정 (핀 해제처럼 확실할 때만 유지하는 곳).
    public static bool Changed(Fingerprint fp, Func<string, Fingerprint> stat) => Compare(fp, stat) != false;

    private static string LayoutState(LayoutReport r) =>
        r.MissingFiles > 0 ? "layout unreadable for some files" : r.Contiguous ? "contiguous" : r.ResumeNeeded ? "resume-needed" : "non-contiguous";

    private static bool IsShortRetryHold(ReapplyVerdict verdict) => verdict is
        ReapplyVerdict.GameRunning or ReapplyVerdict.DiskBusy or ReapplyVerdict.Recovering or
        ReapplyVerdict.OnBattery or ReapplyVerdict.PostUpdateDelay or ReapplyVerdict.NotIdle or ReapplyVerdict.DriveOptimizing;

    // 서비스가 본 직전 최적화 실행이 있으면 그 끝난 시각 (배치 풀림 경고용).
    private string OptimizationNote() => _env.OptimizationEnded() is { } ended ? $"; the last drive optimization the service saw ended at {ended.ToUniversalTime():yyyy-MM-dd HH:mm} UTC" : string.Empty;

    // 참고용: 핫 데이터 중 존 안 클러스터 비율 (보존 구간이 있는 계획에서는 낮아도 정상).
    private static string ZoneHit(LayoutReport r) =>
        r.HotClusters > 0 && r.InZoneClusters is { } z ? $", zone hit {100.0 * z / r.HotClusters:F1}%" : string.Empty;
}
