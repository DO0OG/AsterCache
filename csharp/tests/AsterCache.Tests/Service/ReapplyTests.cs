using AsterCache.Core;
using AsterCache.Core.Apply;
using AsterCache.Core.Model;
using AsterCache.Core.Plan;
using AsterCache.Core.Settings;
using AsterCache.Service;
using AsterCache.Tests.Core;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 재적용 판단 표: 배치 연속 여부, 게임 실행, 디스크 바쁨, 지문 변경, 권한의 조합.
[Collection("LoadPhaseStatics")] // Worker 생성자가 구간별 범위 목록 연결의 정적 값을 덮어쓰므로 범위 목록 계획 테스트와 차례로 실행함
public sealed class ReapplyTests
{
    private const bool Hit = true;
    private const bool Miss = false;

    private static ReapplyVerdict Decide(bool applied, bool changed, bool? contiguous, bool game, bool disk, bool can) =>
        ReapplyPolicy.Decide(new ReapplyInputs(applied, changed, contiguous, () => game, () => disk, can));

    public static TheoryData<bool, bool, bool?, bool, bool, bool, ReapplyVerdict> Table => new()
    {
        // applied, changed, contiguous, game, disk, canApply, expected
        { false, false, Miss, false, false, true, ReapplyVerdict.NotApplied },
        { false, true, Miss, false, false, true, ReapplyVerdict.NotApplied },
        { true, true, Miss, false, false, true, ReapplyVerdict.PlanChanged },
        { true, true, Hit, false, false, true, ReapplyVerdict.PlanChanged },
        { true, false, Hit, true, true, false, ReapplyVerdict.Healthy },
        { true, false, null, true, true, false, ReapplyVerdict.Healthy },
        { true, false, Miss, true, false, true, ReapplyVerdict.GameRunning },
        { true, false, Miss, true, true, true, ReapplyVerdict.GameRunning },
        { true, false, Miss, true, false, false, ReapplyVerdict.GameRunning },
        { true, false, Miss, false, true, true, ReapplyVerdict.DiskBusy },
        { true, false, Miss, false, true, false, ReapplyVerdict.DiskBusy },
        { true, false, Miss, false, false, false, ReapplyVerdict.ApplyDisabled },
        { true, false, Miss, false, false, true, ReapplyVerdict.Reapply },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void DecisionTable(bool applied, bool changed, bool? contiguous, bool game, bool disk, bool can, ReapplyVerdict expected)
    {
        Assert.Equal(expected, Decide(applied, changed, contiguous, game, disk, can));
    }

    [Fact]
    public void GameAndDiskAreNotProbedWhenNothingNeedsReapplying()
    {
        static bool Boom() => throw new InvalidOperationException("probed");

        Assert.Equal(ReapplyVerdict.Healthy, ReapplyPolicy.Decide(new ReapplyInputs(true, false, true, Boom, Boom, true)));
        Assert.Equal(ReapplyVerdict.PlanChanged, ReapplyPolicy.Decide(new ReapplyInputs(true, true, false, Boom, Boom, true)));
        Assert.Equal(ReapplyVerdict.GameRunning, ReapplyPolicy.Decide(new ReapplyInputs(true, false, false, () => true, Boom, true)));
    }

    // ---- 실제 계획(e3 픽스처: 1048 구간, 존 시작 있음)으로 검사기 전체를 돌립니다 ----

    private static readonly GameSettings Bench = new("bench", ["bench.exe"], @"C:\p\t.json", @"C:\p\plan.json", @"D:\AsterBench", [@"D:\AsterBench"], "BENCH", 60);

    [Theory]
    [InlineData("auto", "target")]
    [InlineData("target", "target")]
    [InlineData("source", "source")]
    public void ReapplyFollowsTheRelocateOrderSetting(string setting, string expected)
    {
        var g = new GameSettings("g", ["g.exe"], "t.json", "p.json", @"D:\g", [@"D:\g"], "GAMES", 1440);

        ApplyOptions o = ReapplyEnv.OptionsFor(g, setting);

        Assert.Equal((true, "p.json", expected), (o.Execute, o.SaveTo, o.Order));
    }

    internal static ReapplyEnv NoIoEnv() => new()
    {
        CanApply = false,
        GameRunning = _ => throw new InvalidOperationException(),
        DiskBusy = _ => throw new InvalidOperationException(),
        LoadPlan = _ => throw new InvalidOperationException(),
        Extents = _ => throw new InvalidOperationException(),
        Stat = _ => throw new InvalidOperationException(),
        RealPath = Path.GetFullPath,
        Apply = (_, _, _, _) => throw new InvalidOperationException(),
    };

    private sealed class Rig
    {
        public Rig(string planFixture = "e3/plan.json")
        {
            Plan = PlanFile.Load(PlanFixtures.PathOf(planFixture));
        }

        public PlanFile Plan { get; set; }

        /// 바뀐 것으로 보이는 파일 (비어 있으면 SourceChanged 만 따름).
        public HashSet<string> ChangedPaths { get; } = new(StringComparer.Ordinal);

        /// 읽을 때 잠김 오류가 나는 파일.
        public string? LockedPath { get; set; }

        public bool Moved { get; set; } = true;

        /// 계획이 약속한 순서대로 이어 붙은 연속 배치지만 존 밖에 있음 (이미 연속인 구간을 제자리에 보존한 계획): 존 적중률은 0% 인데 배치는 건강합니다.
        public bool PreservedInPlace { get; set; }

        public bool SourceChanged { get; set; }

        public bool SourceMissing { get; set; }

        public bool GameRunning { get; set; }

        public bool DiskBusy { get; set; }

        public bool CanApply { get; set; } = true;

        public Exception? ApplyThrows { get; set; }

        public bool ApplyCancelled { get; set; }

        public string? ApplyStopped { get; set; }

        public bool PlanMissing { get; set; }

        public ReapplyVerdict? GateBlock { get; set; }

        public bool ZoneBlockedResult { get; set; }

        public int ZoneBlockedCalls { get; private set; }

        public List<long> Spent { get; } = [];

        public List<long> Started { get; } = [];

        public List<(long Bytes, bool Split)> Reapplied { get; } = [];

        public int HealthyCalls { get; private set; }

        /// Started·Apply·Spent 가 불린 순서.
        public List<string> Calls { get; } = [];

        public ApplyOptions? Options { get; set; }

        public Func<ApplyOptions?>? OptionsFn { get; set; }

        public Action<long>? OnStarted { get; set; }

        public ApplyOptions? AppliedOptions { get; private set; }

        public bool WarnAllowed { get; set; } = true;

        public DateTimeOffset? OptimizationEnded { get; set; }

        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public CancellationToken LastToken { get; private set; }

        public int ApplyCalls { get; private set; }

        public int ExtentCalls { get; private set; }

        /// 저널에 검증하지 못한 항목이 남은 (중단된) 이동이 있음.
        public bool InterruptedMove { get; set; }

        public InterruptedWrapUp WrapUpResult { get; set; } = new() { Verified = 2 };

        public int WrapUpCalls { get; private set; }

        /// 있으면 Apply 가 들어오면 알리고 취소될 때까지 (최대 5초) 기다림.
        public ManualResetEventSlim? ApplyEntered { get; set; }

        public ListLog Log { get; } = new();

        private ReapplyChecker? _checker;

        // 존 밖 (LCN 1,000,000 부터) 에 order 순서대로 이어 붙인 extent: LayoutVerifier 가 연속 (실행 구간 1 = 약속한 1) 으로 봅니다.
        private List<Extent> PreservedExtents(string path)
        {
            long cursor = 1_000_000;
            var mine = new List<Extent>();
            foreach (PlanRange o in Plan.Order)
            {
                if (o.Path == path)
                {
                    mine.Add(new Extent(o.Vcn, cursor, o.Clusters));
                }

                cursor += o.Clusters;
            }

            return mine.OrderBy(e => e.Vcn).ToList();
        }

        private ReapplyEnv CreateEnv()
        {
            ILookup<string, PlanTask> byPath = Plan.Tasks.ToLookup(t => t.Path, StringComparer.Ordinal);
            Dictionary<string, Fingerprint> fps = Plan.Fingerprints.ToDictionary(f => f.Path, StringComparer.Ordinal);
            return new ReapplyEnv
            {
                CanApply = CanApply,
                GameRunning = _ => GameRunning,
                DiskBusy = _ => DiskBusy,
                LoadPlan = _ => PlanMissing ? throw new FileNotFoundException() : Plan,
                Extents = p =>
                {
                    ExtentCalls++;
                    if (PreservedInPlace)
                    {
                        return PreservedExtents(p);
                    }

                    return Moved
                        ? byPath[p].OrderBy(t => t.Vcn).Select(t => new Extent(t.Vcn, t.TargetLcn, t.Clusters)).ToList()
                        : [new Extent(0, 1000, 1_000_000)];
                },
                Stat = p => SourceMissing ? throw new FileNotFoundException() : p == LockedPath ? throw new IOException("locked") : SourceChanged || ChangedPaths.Contains(p) ? fps[p] with { Size = fps[p].Size + 1 } : fps[p],
                RealPath = Path.GetFullPath,
                Gate = _ => GateBlock,
                Started = (_, bytes) =>
                {
                    Started.Add(bytes);
                    OnStarted?.Invoke(bytes);
                    Calls.Add("started");
                },
                Spent = (_, bytes) =>
                {
                    Spent.Add(bytes);
                    Calls.Add("spent");
                },
                Reapplied = (_, bytes, _, split) => Reapplied.Add((bytes, split)),
                LayoutHealthy = _ => HealthyCalls++,
                ZoneBlocked = _ =>
                {
                    ZoneBlockedCalls++;
                    return ZoneBlockedResult;
                },
                Options = _ => OptionsFn is { } f ? f() : Options,
                WarnDegraded = _ => WarnAllowed,
                OptimizationEnded = () => OptimizationEnded,
                HasInterruptedMove = _ => InterruptedMove,
                WrapUpInterrupted = (_, _) =>
                {
                    WrapUpCalls++;
                    return WrapUpResult;
                },
                Now = () => Now,
                Apply = (_, _, opts, token) =>
                {
                    Calls.Add("apply");
                    AppliedOptions = opts;
                    ApplyCalls++;
                    LastToken = token;
                    if (ApplyEntered is not null)
                    {
                        ApplyEntered.Set();
                        _ = token.WaitHandle.WaitOne(5000);
                    }

                    return ApplyThrows is null ? new ApplyReport { MovedBytes = 4096, Stopped = ApplyCancelled ? "cancelled" : ApplyStopped } : throw ApplyThrows;
                },
            };
        }

        public ReapplyChecker Checker => _checker ??= new ReapplyChecker(CreateEnv(), Log);

        public ReapplyVerdict Check(GameSettings game, CancellationToken ct = default) => Checker.Check(game, ct);
    }

    [Fact]
    public void MovedLayoutIsHealthyAndNothingIsApplied()
    {
        var rig = new Rig();

        Assert.Equal(ReapplyVerdict.Healthy, rig.Check(Bench));
        Assert.Equal(0, rig.ApplyCalls);
        Assert.Contains(rig.Log.Lines, l => l.Contains("contiguous, zone hit 100.0%", StringComparison.Ordinal));
    }

    // 계획 뒤 할당 구간이 달라진 스파스 파일 하나 (기준값이 지금 배치와 다름) 를 가진 계획.
    private static Rig RigWithAChangedSparseFile(bool moved)
    {
        var rig = new Rig { Moved = moved };
        string path = rig.Plan.Tasks[0].Path;
        rig.Plan = rig.Plan with { SparseAllocations = new Dictionary<string, IReadOnlyList<AllocatedRange>> { [path] = [new AllocatedRange(0, 1)] } };
        return rig;
    }

    [Fact]
    public void ASparseFileWhoseAllocationChangedIsHeldOutOfTheCheckAndDoesNotStopTheReapply()
    {
        Rig rig = RigWithAChangedSparseFile(moved: true);

        Assert.Equal(ReapplyVerdict.Healthy, rig.Check(Bench)); // 그 파일은 검사에서 빠지고 나머지는 건강
        Assert.Equal(0, rig.ApplyCalls);
        Assert.Contains(rig.Log.Lines, l => l.Contains("1 sparse file(s) changed allocation since the plan, held out of the layout check and reapply", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Log.Lines, l => l.Contains("planning again", StringComparison.Ordinal));
    }

    [Fact]
    public void WhenTheOtherFilesLayoutIsLostTheReapplyRunsAsUsualWhileTheChangedSparseFileStaysHeld()
    {
        Rig rig = RigWithAChangedSparseFile(moved: false);

        Assert.Equal(ReapplyVerdict.Reapply, rig.Check(Bench));
        Assert.Equal(1, rig.ApplyCalls);
    }

    [Fact]
    public void TheHeldSparseFileIsLoggedOnlyWhenTheirNumberChanges()
    {
        Rig rig = RigWithAChangedSparseFile(moved: true);

        for (int cycle = 0; cycle < 4; cycle++)
        {
            Assert.Equal(ReapplyVerdict.Healthy, rig.Check(Bench));
        }

        Assert.Single(rig.Log.Lines, l => l.Contains("sparse file(s) changed allocation", StringComparison.Ordinal));
    }

    [Fact]
    public void ContiguousLayoutOutsideTheZoneIsHealthyAndNeverReappliedEvenRepeatedly()
    {
        var rig = new Rig { PreservedInPlace = true };

        for (int cycle = 0; cycle < 3; cycle++)
        {
            Assert.Equal(ReapplyVerdict.Healthy, rig.Check(Bench));
        }

        Assert.Equal(0, rig.ApplyCalls); // 매 주기 "reapplied, moved 0 bytes" 가 반복되지 않음
        Assert.Contains(rig.Log.Lines, l => l.Contains("contiguous, zone hit 0.0%", StringComparison.Ordinal)); // 적중률은 참고 로그일 뿐
        Assert.DoesNotContain(rig.Log.Lines, l => l.StartsWith("Warn", StringComparison.Ordinal));
    }

    [Fact]
    public void UnmovedLayoutWithIdleDiskAndNoGameIsReappliedAndOptimizationIsOnlyLogged()
    {
        var rig = new Rig { Moved = false };

        Assert.Equal(ReapplyVerdict.Reapply, rig.Check(Bench));
        Assert.Equal(1, rig.ApplyCalls);
        Assert.Contains(rig.Log.Lines, l => l.Contains("optimization", StringComparison.Ordinal) && l.StartsWith("Warn", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, false, true, ReapplyVerdict.GameRunning)]
    [InlineData(false, true, true, ReapplyVerdict.DiskBusy)]
    [InlineData(true, true, true, ReapplyVerdict.GameRunning)]
    [InlineData(false, false, false, ReapplyVerdict.ApplyDisabled)]
    public void DegradedLayoutIsNotAppliedWhenGameBusyDiskOrNoPermission(bool game, bool disk, bool can, ReapplyVerdict expected)
    {
        var rig = new Rig { Moved = false, GameRunning = game, DiskBusy = disk, CanApply = can };

        Assert.Equal(expected, rig.Check(Bench));
        Assert.Equal(0, rig.ApplyCalls);
    }

    [Theory]
    [InlineData(ReapplyVerdict.Recovering)]
    [InlineData(ReapplyVerdict.DailyLimit)]
    [InlineData(ReapplyVerdict.GameRunning)]
    [InlineData(ReapplyVerdict.OnBattery)]
    [InlineData(ReapplyVerdict.NotRelocatable)]
    [InlineData(ReapplyVerdict.PostUpdateDelay)]
    [InlineData(ReapplyVerdict.NotIdle)]
    [InlineData(ReapplyVerdict.DriveOptimizing)]
    public void DegradedLayoutIsDeferredWhenTheAutoGateBlocks(ReapplyVerdict block)
    {
        var rig = new Rig { Moved = false, GateBlock = block };

        Assert.Equal(block, rig.Check(Bench));
        Assert.Equal(0, rig.ApplyCalls);
        Assert.Empty(rig.Spent);
    }

    [Theory]
    [InlineData(ReapplyVerdict.Recovering, true)]
    [InlineData(ReapplyVerdict.NotIdle, true)]
    [InlineData(ReapplyVerdict.DiskBusy, true)]
    [InlineData(ReapplyVerdict.GameRunning, true)]
    [InlineData(ReapplyVerdict.PostUpdateDelay, true)]
    [InlineData(ReapplyVerdict.OnBattery, true)]
    [InlineData(ReapplyVerdict.DriveOptimizing, true)]
    [InlineData(ReapplyVerdict.DailyLimit, false)]
    [InlineData(ReapplyVerdict.NotApplied, false)]
    [InlineData(ReapplyVerdict.NotRelocatable, false)]
    [InlineData(ReapplyVerdict.ApplyDisabled, false)]
    public void OnlyIncompleteLayoutsBlockedByRetryableHoldsRequestAShortRetry(ReapplyVerdict block, bool expected)
    {
        var rig = new Rig { Moved = false, GateBlock = block };

        Assert.Equal(block, rig.Check(Bench));
        Assert.Equal(expected, rig.Checker.ShouldRetrySoon(Bench.Name));
    }

    [Fact]
    public void RepeatedShortHoldSuppressesTheSameLayoutCheckAndWarning()
    {
        var rig = new Rig { Moved = false, GateBlock = ReapplyVerdict.Recovering };

        Assert.Equal(ReapplyVerdict.Recovering, rig.Check(Bench));
        Assert.Equal(ReapplyVerdict.Recovering, rig.Check(Bench));

        Assert.Single(rig.Log.Lines, line => line.Contains("layout check Recovering", StringComparison.Ordinal));
        Assert.Single(rig.Log.Lines, line => line.StartsWith("Warn", StringComparison.Ordinal));
        Assert.Contains(rig.Log.Lines, line => line.Contains("retry automatically when safety checks allow it", StringComparison.Ordinal));

        rig.GateBlock = ReapplyVerdict.NotIdle;
        Assert.Equal(ReapplyVerdict.NotIdle, rig.Check(Bench));
        Assert.Equal(2, rig.Log.Lines.Count(line => line.Contains("layout check ", StringComparison.Ordinal)));
    }

    [Fact]
    public void WorkerUsesTheShortRetryForAnIncompleteTransientHoldAndReappliesWhenItClears()
    {
        var rig = new Rig { Moved = false, GateBlock = ReapplyVerdict.Recovering };
        GameSettings serviceGame = Bench with { OriginRoot = Path.GetTempPath() };
        var coordinator = new DiskReadCoordinator(new VolumeDisks(_ => new HashSet<uint> { 1 }, () => 0), rig.Log, () => 0);
        var quiet = new BootQuiet(() => 6 * 60_000, () => true, rig.Log, () => DateTimeOffset.UtcNow, () => 6 * 60_000);
        var worker = new Worker(new AsterSettings(50, [serviceGame]) { Auto = AutoSettings.Default with { Relocate = true } }, rig.Log, new SilentWatcher(), null, new FakeStreamer(), rig.Checker,
            quiet: quiet, coordinator: coordinator);
        var due = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var resuming = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset start = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2);

        worker.ReapplyTick(start, due, resuming, CancellationToken.None);

        Assert.Contains(Bench.Name, resuming);
        Assert.InRange((due[Bench.Name] - DateTimeOffset.UtcNow).TotalSeconds, 0, Worker.ResumeRetry.TotalSeconds);
        Assert.Equal(0, rig.ApplyCalls);

        rig.GateBlock = null;
        due[Bench.Name] = DateTimeOffset.MinValue;
        worker.ReapplyTick(start, due, resuming, CancellationToken.None);

        Assert.DoesNotContain(Bench.Name, resuming);
        Assert.Equal(1, rig.ApplyCalls);
        Assert.InRange((due[Bench.Name] - DateTimeOffset.UtcNow).TotalMinutes, 59, 60);
    }

    private static Worker WorkerOn(Rig rig, bool relocate, out GameSettings serviceGame)
    {
        serviceGame = Bench with { OriginRoot = Path.GetTempPath() };
        var coordinator = new DiskReadCoordinator(new VolumeDisks(_ => new HashSet<uint> { 1 }, () => 0), rig.Log, () => 0);
        var quiet = new BootQuiet(() => 6 * 60_000, () => true, rig.Log, () => DateTimeOffset.UtcNow, () => 6 * 60_000);
        return new Worker(new AsterSettings(50, [serviceGame]) { Auto = AutoSettings.Default with { Relocate = relocate } }, rig.Log, new SilentWatcher(), null, new FakeStreamer(), rig.Checker, quiet: quiet, coordinator: coordinator);
    }

    private static void Tick(Worker worker, Dictionary<string, DateTimeOffset> due) =>
        worker.ReapplyTick(DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2), due, new HashSet<string>(StringComparer.Ordinal), CancellationToken.None);

    [Fact]
    public void WithAutoRelocateOffAPlacedGameWhoseLayoutDegradedIsNeitherReadNorReappliedAndTheReasonIsLoggedOnce()
    {
        var rig = new Rig { Moved = false };
        Worker worker = WorkerOn(rig, relocate: false, out GameSettings game);
        var due = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

        Tick(worker, due);
        due[game.Name] = DateTimeOffset.MinValue;
        Tick(worker, due);

        Assert.Equal((0, 0, 0), (rig.ExtentCalls, rig.ApplyCalls, rig.WrapUpCalls)); // 실제 배치 계획이 있어도 배치를 조회하지 않고 다시 놓지 않음
        Assert.Single(rig.Log.Lines, l => l.Contains($"{game.Name}: layout check and reapply skipped (auto.relocate off)", StringComparison.Ordinal));

        worker.Apply(new AsterSettings(50, [game]) { Auto = AutoSettings.Default with { Relocate = true } });
        due[game.Name] = DateTimeOffset.MinValue;
        Tick(worker, due);
        Assert.Equal(1, rig.ApplyCalls); // 켜면 지금까지와 같음
    }

    [Fact]
    public void WithAutoRelocateOffAnInterruptedMoveIsWrappedUpWithoutAnyNewMoveAndOnlyOnce()
    {
        var rig = new Rig { Moved = false, InterruptedMove = true };
        Worker worker = WorkerOn(rig, relocate: false, out GameSettings game);
        var due = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

        Tick(worker, due);

        Assert.Equal((1, 0, 0), (rig.WrapUpCalls, rig.ApplyCalls, rig.ExtentCalls)); // 미검증 항목 처리, 새 이동 0건
        Assert.Contains(rig.Log.Lines, l => l.Contains($"{game.Name}: interrupted move wrapped up with auto.relocate off: verified 2 unverified item(s), 0 held because the source changed, no new move made", StringComparison.Ordinal));
        Assert.Contains(rig.Log.Lines, l => l.Contains("layout check and reapply skipped (auto.relocate off)", StringComparison.Ordinal));
        Assert.InRange((due[game.Name] - DateTimeOffset.UtcNow).TotalMinutes, 59, 60);

        rig.InterruptedMove = false; // 뒤처리가 끝나 저널에 미검증 항목이 없음
        due[game.Name] = DateTimeOffset.MinValue;
        Tick(worker, due);
        Assert.Equal(1, rig.WrapUpCalls);
    }

    [Fact]
    public void TheWrapUpOfAnInterruptedMoveWaitsForTheGameAndTheZoneLockAndReportsAMismatch()
    {
        var rig = new Rig { InterruptedMove = true, GameRunning = true };

        Assert.Equal(ReapplyVerdict.GameRunning, rig.Checker.FinishInterrupted(Bench));
        Assert.Equal(0, rig.WrapUpCalls); // 게임이 돌면 아무것도 읽지 않음

        rig.GameRunning = false;
        rig.WrapUpResult = new InterruptedWrapUp { Busy = true };
        Assert.Equal(ReapplyVerdict.DiskBusy, rig.Checker.FinishInterrupted(Bench));

        rig.WrapUpResult = new InterruptedWrapUp { Mismatch = true, Reverted = 3, DoneClusters = 10, TotalClusters = 40 };
        Assert.Equal(ReapplyVerdict.Failed, rig.Checker.FinishInterrupted(Bench));
        Assert.Contains(rig.Log.Lines, l => l.Contains("DATA CHECK FAILED while wrapping up an interrupted move", StringComparison.Ordinal) && l.Contains("reverted 3 piece(s)", StringComparison.Ordinal) && l.Contains("layout is partial (10 of 40 clusters placed)", StringComparison.Ordinal));

        rig.WrapUpResult = new InterruptedWrapUp { Verified = 1, DoneClusters = 10, TotalClusters = 40 };
        Assert.Equal(ReapplyVerdict.Healthy, rig.Checker.FinishInterrupted(Bench));
        Assert.Contains(rig.Log.Lines, l => l.Contains("interrupted move wrapped up with auto.relocate off: verified 1", StringComparison.Ordinal) && l.Contains("layout is partial (10 of 40 clusters placed)", StringComparison.Ordinal));
        Assert.Equal(0, rig.ApplyCalls);
    }

    [Fact]
    public void AfterADriveOptimizationWithAutoRelocateOffNoPlanIsOpenedAndOnlyAnInterruptedMoveAdvancesTheCheck()
    {
        var rig = new Rig();
        Worker worker = WorkerOn(rig, relocate: false, out GameSettings game);
        int planReads = 0;
        bool Whole(GameSettings _)
        {
            planReads++;
            return true;
        }

        Assert.False(worker.AdvancesAfterOptimization(game, Whole));
        rig.InterruptedMove = true;
        Assert.True(worker.AdvancesAfterOptimization(game, Whole));
        Assert.Equal(0, planReads); // 꺼져 있으면 계획 파일을 열지 않음

        worker.Apply(new AsterSettings(50, [game]) { Auto = AutoSettings.Default with { Relocate = true } });
        Assert.True(worker.AdvancesAfterOptimization(game, Whole));
        Assert.Equal(1, planReads); // 켜면 지금까지와 같음
    }

    [Fact]
    public async Task TurningAutoRelocateOffWhileAMoveRunsCancelsItAtTheSafePointAndTheNextTickMakesNoNewMove()
    {
        using var entered = new ManualResetEventSlim();
        var rig = new Rig { Moved = false, ApplyEntered = entered };
        Worker worker = WorkerOn(rig, relocate: true, out GameSettings game);
        var due = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

        Task tick = Task.Run(() => Tick(worker, due));
        Assert.True(entered.Wait(5000)); // 재적용이 이동을 시작함

        worker.Apply(new AsterSettings(50, [game]) { Auto = AutoSettings.Default }); // 실행 중 전역 auto.relocate 를 끔
        await tick.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(rig.LastToken.IsCancellationRequested); // 게임별 정책 변경 때와 같이 안전 지점에서 취소
        entered.Reset();
        due[game.Name] = DateTimeOffset.MinValue;
        Tick(worker, due);
        Assert.Equal(1, rig.ApplyCalls); // 새 이동 없음
    }

    [Fact]
    public void WorkerKeepsPermanentHoldsOnTheConfiguredInterval()
    {
        var rig = new Rig { Moved = false, GateBlock = ReapplyVerdict.NotRelocatable };
        GameSettings serviceGame = Bench with { OriginRoot = Path.GetTempPath() };
        var coordinator = new DiskReadCoordinator(new VolumeDisks(_ => new HashSet<uint> { 1 }, () => 0), rig.Log, () => 0);
        var quiet = new BootQuiet(() => 6 * 60_000, () => true, rig.Log, () => DateTimeOffset.UtcNow, () => 6 * 60_000);
        var worker = new Worker(new AsterSettings(50, [serviceGame]) { Auto = AutoSettings.Default with { Relocate = true } }, rig.Log, new SilentWatcher(), null, new FakeStreamer(), rig.Checker,
            quiet: quiet, coordinator: coordinator);
        var due = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var resuming = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset start = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2);

        worker.ReapplyTick(start, due, resuming, CancellationToken.None);

        Assert.DoesNotContain(Bench.Name, resuming);
        Assert.InRange((due[Bench.Name] - DateTimeOffset.UtcNow).TotalMinutes, 59, 60);
        Assert.Equal(0, rig.ApplyCalls);
    }

    [Theory]
    [InlineData(ReapplyVerdict.NotApplied)]
    [InlineData(ReapplyVerdict.DailyLimit)]
    public void WorkerKeepsNotAppliedAndDailyLimitOnTheConfiguredInterval(ReapplyVerdict block)
    {
        var rig = new Rig { Moved = false, GateBlock = block };
        GameSettings serviceGame = Bench with { OriginRoot = Path.GetTempPath() };
        var coordinator = new DiskReadCoordinator(new VolumeDisks(_ => new HashSet<uint> { 1 }, () => 0), rig.Log, () => 0);
        var quiet = new BootQuiet(() => 6 * 60_000, () => true, rig.Log, () => DateTimeOffset.UtcNow, () => 6 * 60_000);
        var worker = new Worker(new AsterSettings(50, [serviceGame]) { Auto = AutoSettings.Default with { Relocate = true } }, rig.Log, new SilentWatcher(), null, new FakeStreamer(), rig.Checker,
            quiet: quiet, coordinator: coordinator);
        var due = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var resuming = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset start = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2);

        worker.ReapplyTick(start, due, resuming, CancellationToken.None);

        Assert.DoesNotContain(Bench.Name, resuming);
        Assert.InRange((due[Bench.Name] - DateTimeOffset.UtcNow).TotalMinutes, 59, 60);
        Assert.Equal(0, rig.ApplyCalls);
    }

    [Fact]
    public void WorkerDoesNotShortRetryAHealthyGameWhenItsDiskLeaseIsRefused()
    {
        var rig = new Rig();
        GameSettings serviceGame = Bench with { OriginRoot = Path.GetTempPath() };
        var coordinator = new DiskReadCoordinator(new VolumeDisks(_ => new HashSet<uint> { 1 }, () => 0), rig.Log, () => 0);
        coordinator.Yield(serviceGame.OriginRoot, "game running", serviceGame.Name);
        var quiet = new BootQuiet(() => 6 * 60_000, () => true, rig.Log, () => DateTimeOffset.UtcNow, () => 6 * 60_000);
        var worker = new Worker(new AsterSettings(50, [serviceGame]) { Auto = AutoSettings.Default with { Relocate = true } }, rig.Log, new SilentWatcher(), null, new FakeStreamer(), rig.Checker,
            quiet: quiet, coordinator: coordinator);
        var due = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var resuming = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset start = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2);

        worker.ReapplyTick(start, due, resuming, CancellationToken.None);

        Assert.DoesNotContain(Bench.Name, resuming);
        Assert.InRange((due[Bench.Name] - DateTimeOffset.UtcNow).TotalMinutes, 59, 60);
        Assert.Equal(0, rig.ExtentCalls);
    }

    [Theory]
    [InlineData("write_cap", true)] // 회당 쓰기 상한에서 멈춤: 남은 부분을 짧은 간격으로 이어 옮김
    [InlineData(null, false)] // 끝까지 옮김: 일반 간격
    public void AReapplyStoppedByTheWriteCapKeepsTheShortRecheck(string? stopped, bool expected)
    {
        var rig = new Rig { Moved = false, ApplyStopped = stopped };

        Assert.Equal(ReapplyVerdict.Reapply, rig.Check(Bench));

        Assert.Equal(1, rig.ApplyCalls);
        Assert.Equal(expected, rig.Checker.ShouldRetrySoon(Bench.Name));
    }

    [Fact]
    public void WorkerKeepsShortRetryForAConfirmedIncompleteLayoutWhenItsDiskLeaseIsRefused()
    {
        var rig = new Rig { Moved = false, GateBlock = ReapplyVerdict.Recovering };
        Assert.Equal(ReapplyVerdict.Recovering, rig.Checker.Check(Bench));
        rig.GameRunning = true;
        Assert.Equal(ReapplyVerdict.GameRunning, rig.Checker.Check(Bench));
        Assert.True(rig.Checker.ShouldRetrySoon(Bench.Name));
        rig.GameRunning = false;
        int checkedExtents = rig.ExtentCalls;

        GameSettings serviceGame = Bench with { OriginRoot = Path.GetTempPath() };
        var coordinator = new DiskReadCoordinator(new VolumeDisks(_ => new HashSet<uint> { 1 }, () => 0), rig.Log, () => 0);
        coordinator.Yield(serviceGame.OriginRoot, "game running", serviceGame.Name);
        var quiet = new BootQuiet(() => 6 * 60_000, () => true, rig.Log, () => DateTimeOffset.UtcNow, () => 6 * 60_000);
        var worker = new Worker(new AsterSettings(50, [serviceGame]) { Auto = AutoSettings.Default with { Relocate = true } }, rig.Log, new SilentWatcher(), null, new FakeStreamer(), rig.Checker,
            quiet: quiet, coordinator: coordinator);
        var due = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var resuming = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset start = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2);

        worker.ReapplyTick(start, due, resuming, CancellationToken.None);

        Assert.Contains(Bench.Name, resuming);
        Assert.InRange((due[Bench.Name] - DateTimeOffset.UtcNow).TotalSeconds, 0, Worker.ResumeRetry.TotalSeconds);
        Assert.Equal(checkedExtents, rig.ExtentCalls);
    }

    [Fact]
    public void WorkerRetainsShortRetryAfterCancelledReapplyHitsTheZoneLockThenResumes()
    {
        var rig = new Rig { Moved = false, ApplyCancelled = true };
        GameSettings serviceGame = Bench with { OriginRoot = Path.GetTempPath() };
        var coordinator = new DiskReadCoordinator(new VolumeDisks(_ => new HashSet<uint> { 1 }, () => 0), rig.Log, () => 0);
        var quiet = new BootQuiet(() => 6 * 60_000, () => true, rig.Log, () => DateTimeOffset.UtcNow, () => 6 * 60_000);
        var worker = new Worker(new AsterSettings(50, [serviceGame]) { Auto = AutoSettings.Default with { Relocate = true } }, rig.Log, new SilentWatcher(), null, new FakeStreamer(), rig.Checker,
            quiet: quiet, coordinator: coordinator);
        var due = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var resuming = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset start = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2);

        worker.ReapplyTick(start, due, resuming, CancellationToken.None);

        Assert.Contains(Bench.Name, resuming);
        Assert.Equal(1, rig.ApplyCalls);

        rig.ApplyCancelled = false;
        rig.ApplyThrows = new PlanRejectedException(DataLock.PlanChangedMessage);
        due[Bench.Name] = DateTimeOffset.MinValue;
        worker.ReapplyTick(start, due, resuming, CancellationToken.None);

        Assert.Contains(Bench.Name, resuming);
        Assert.InRange((due[Bench.Name] - DateTimeOffset.UtcNow).TotalSeconds, 0, Worker.ResumeRetry.TotalSeconds);
        Assert.Equal(2, rig.ApplyCalls);
        Assert.Contains(rig.Log.Lines, line => line.Contains("plan changed while waiting for the zone lock", StringComparison.Ordinal));

        rig.ApplyThrows = null;
        due[Bench.Name] = DateTimeOffset.MinValue;
        worker.ReapplyTick(start, due, resuming, CancellationToken.None);

        Assert.DoesNotContain(Bench.Name, resuming);
        Assert.Equal(3, rig.ApplyCalls);
        Assert.InRange((due[Bench.Name] - DateTimeOffset.UtcNow).TotalMinutes, 59, 60);
    }

    [Fact]
    public void WorkerKeepsTheShortRecheckThroughRepeatedZoneLockConflicts()
    {
        var rig = new Rig { Moved = false, ApplyCancelled = true };
        GameSettings serviceGame = Bench with { OriginRoot = Path.GetTempPath() };
        var coordinator = new DiskReadCoordinator(new VolumeDisks(_ => new HashSet<uint> { 1 }, () => 0), rig.Log, () => 0);
        var quiet = new BootQuiet(() => 6 * 60_000, () => true, rig.Log, () => DateTimeOffset.UtcNow, () => 6 * 60_000);
        var worker = new Worker(new AsterSettings(50, [serviceGame]) { Auto = AutoSettings.Default with { Relocate = true } }, rig.Log, new SilentWatcher(), null, new FakeStreamer(), rig.Checker,
            quiet: quiet, coordinator: coordinator);
        var due = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var resuming = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset start = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2);

        worker.ReapplyTick(start, due, resuming, CancellationToken.None);
        Assert.Contains(Bench.Name, resuming);

        rig.ApplyCancelled = false;
        rig.ApplyThrows = new PlanRejectedException(DataLock.PlanChangedMessage);
        due[Bench.Name] = DateTimeOffset.MinValue;
        worker.ReapplyTick(start, due, resuming, CancellationToken.None);
        Assert.Contains(Bench.Name, resuming);
        Assert.InRange((due[Bench.Name] - DateTimeOffset.UtcNow).TotalSeconds, 0, Worker.ResumeRetry.TotalSeconds);

        due[Bench.Name] = DateTimeOffset.MinValue;
        worker.ReapplyTick(start, due, resuming, CancellationToken.None);

        Assert.Contains(Bench.Name, resuming); // 충돌이 되풀이돼도 재개 대상은 짧은 재검사를 유지
        Assert.InRange((due[Bench.Name] - DateTimeOffset.UtcNow).TotalSeconds, 0, Worker.ResumeRetry.TotalSeconds);
        Assert.Equal(3, rig.ApplyCalls);
    }

    [Fact]
    public void CheckerPrunesShortRetryAndSuppressionStateForRemovedGames()
    {
        var rig = new Rig { Moved = false, GateBlock = ReapplyVerdict.Recovering };

        Assert.Equal(ReapplyVerdict.Recovering, rig.Check(Bench));
        Assert.True(rig.Checker.ShouldRetrySoon(Bench.Name));
        rig.Checker.RetainGames([]);
        Assert.False(rig.Checker.ShouldRetrySoon(Bench.Name));
        rig.Checker.RetainGames([Bench.Name]);

        Assert.Equal(ReapplyVerdict.Recovering, rig.Check(Bench));
        Assert.Equal(2, rig.Log.Lines.Count(line => line.Contains("layout check Recovering", StringComparison.Ordinal)));
    }

    private sealed class SilentWatcher : IProcessWatcher
    {
        public Task RunAsync(Action<ProcessStart> onStart, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public void ProductionWorkerFactoryKeepsRecordOnlyAcrossSettingsReloadAndSkipsReapplyReads()
    {
        var log = new ListLog();
        var watcher = new SilentWatcher();
        GameSettings game = Bench with { ExeNames = ["w245-no-running-game.exe"], OriginRoot = Path.GetTempPath() };
        AsterSettings settings = new AsterSettings(50, [game]) { Auto = AutoSettings.Default with { Relocate = true } };
        var reloader = new SettingsReloader(() => null, () => settings, _ => (watcher, null), log, null);
        var coordinator = new DiskReadCoordinator(new VolumeDisks(_ => new HashSet<uint>(), () => 0), log, () => 0);
        var worker = LegacyServiceMode.CreateWorker(settings, log, watcher, null, new FakeStreamer(),
            new ReapplyChecker(NoIoEnv(), log), auto: null, reload: reloader, dispatchEnv: new DispatchEnv(),
            coordinator: coordinator, playRecorder: new PlayRecorder(null, log), backgroundYield: null, quickExit: null, residentPlan: null);

        Assert.True(worker.IsRecordOnly);
        worker.Apply(settings with { PollMs = 250 });
        var due = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal) { [game.Name] = DateTimeOffset.MinValue };
        worker.ReapplyTick(DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2), due, new HashSet<string>(StringComparer.Ordinal), CancellationToken.None);

        Assert.True(worker.IsRecordOnly);
        Assert.Equal(DateTimeOffset.MinValue, due[game.Name]);
    }

    [Fact]
    public void ReapplyReportsTheMovedBytesToTheDailyBudget()
    {
        var rig = new Rig { Moved = false };

        Assert.Equal(ReapplyVerdict.Reapply, rig.Check(Bench));
        Assert.Equal([4096L], rig.Spent);
    }

    [Fact]
    public void AReapplyRoundReportsItsMovedBytesToTheRepeatCountAndAFailedOneDoesNot()
    {
        var rig = new Rig { Moved = false };
        Assert.Equal(ReapplyVerdict.Reapply, rig.Check(Bench));
        Assert.Equal([(4096L, false)], rig.Reapplied);

        var failing = new Rig { Moved = false, ApplyThrows = new IOException("x") };
        Assert.Equal(ReapplyVerdict.Failed, failing.Check(Bench));
        Assert.Empty(failing.Reapplied);
    }

    [Theory]
    [InlineData("write_cap", true)]
    [InlineData("cancelled", true)]
    [InlineData(null, false)]
    public void ARoundStoppedByTheWriteCapOrACancelIsReportedAsSplit(string? stopped, bool split)
    {
        var rig = new Rig { Moved = false, ApplyStopped = stopped };

        _ = rig.Check(Bench);

        Assert.Equal([(4096L, split)], rig.Reapplied);
    }

    [Fact]
    public void AContiguousLayoutTellsTheRepeatCountSoTheNextRoundIsNew()
    {
        var rig = new Rig { Moved = true };

        Assert.Equal(ReapplyVerdict.Healthy, rig.Check(Bench));

        Assert.Equal(1, rig.HealthyCalls);
        Assert.Empty(rig.Reapplied);
    }

    [Fact]
    public void ReapplyThatThrowsKeepsThePlannedBytesInTheBudget()
    {
        var rig = new Rig { Moved = false, ApplyThrows = new IOException("x") };

        Assert.Equal(ReapplyVerdict.Failed, rig.Check(Bench));
        Assert.Single(rig.Started);
        Assert.Equal(rig.Started, rig.Spent);
    }

    [Fact]
    public void ReapplyThatThrowsCallsStartedBeforeApplyThenSpent()
    {
        var rig = new Rig { Moved = false, ApplyThrows = new IOException("x") };

        Assert.Equal(ReapplyVerdict.Failed, rig.Check(Bench));
        Assert.Equal(["started", "apply", "spent"], rig.Calls);
    }

    [Fact]
    public void ReapplyThatThrowsStillCallsSpentWithThePlannedBytesToStartRecovery()
    {
        var rig = new Rig { Moved = false, ApplyThrows = new IOException("x"), Options = new ApplyOptions(WriteCap: 4096) };

        Assert.Equal(ReapplyVerdict.Failed, rig.Check(Bench));
        Assert.Equal([4096L], rig.Spent); // 예정 바이트로 Spent 가 불려야 AutoRelocator 가 회복 대기를 시작함
    }

    [Fact]
    public void PlannedBytesAreCappedByTheServiceWriteCap()
    {
        var rig = new Rig { Moved = false, Options = new ApplyOptions(WriteCap: 4096) };

        Assert.Equal(ReapplyVerdict.Reapply, rig.Check(Bench));
        Assert.Equal([4096L], rig.Started);
    }

    [Fact]
    public void ApplyReceivesTheOptionsComputedBeforeStartedCountedTheBytes()
    {
        var rig = new Rig { Moved = false };
        long used = 0;
        rig.OptionsFn = () => new ApplyOptions(WriteCap: (1L << 30) - used); // 실제 ReapplyOptionsFor 처럼 Started 로 늘어난 사용량만큼 상한이 줄어듦
        rig.OnStarted = b => used += b;

        Assert.Equal(ReapplyVerdict.Reapply, rig.Check(Bench));
        Assert.Equal(1L << 30, rig.AppliedOptions!.WriteCap);
    }

    [Fact]
    public void ServiceOptionsReplaceTheDefaultsButKeepSavingToThePlan()
    {
        var g = new GameSettings("g", ["g.exe"], "t.json", "p.json", @"D:\g", [@"D:\g"], "GAMES", 1440);

        ApplyOptions o = ReapplyEnv.ChooseOptions(g, new ApplyOptions(Execute: true, WriteCap: 123), "target", 1);

        Assert.Equal((123L, "p.json"), (o.WriteCap, o.SaveTo));
        Assert.Equal(2L << 30, ReapplyEnv.ChooseOptions(g, null, "target", 1).WriteCap); // 연결 전에는 기본 옵션
    }

    [Fact]
    public void DegradedLayoutWarningNamesTheEndOfTheLastDriveOptimizationTheServiceSaw()
    {
        var rig = new Rig { Moved = false, CanApply = false, OptimizationEnded = new DateTimeOffset(2025, 12, 31, 3, 11, 40, TimeSpan.Zero) };

        rig.Check(Bench);

        Assert.Single(rig.Log.Lines, l => l.StartsWith("Warn", StringComparison.Ordinal) && l.Contains("the last drive optimization the service saw ended at 2025-12-31 03:11 UTC", StringComparison.Ordinal));
    }

    [Fact]
    public void DegradedLayoutWarningHasNoOptimizationTimeWhenTheServiceSawNoRun()
    {
        var rig = new Rig { Moved = false, CanApply = false };

        rig.Check(Bench);

        Assert.DoesNotContain(rig.Log.Lines, l => l.Contains("the last drive optimization the service saw", StringComparison.Ordinal));
    }

    [Fact]
    public void DegradedLayoutWarnsOncePerDayWhenAllowed()
    {
        var rig = new Rig { Moved = false, CanApply = false };

        rig.Check(Bench);
        rig.Check(Bench);
        Assert.Single(rig.Log.Lines, l => l.StartsWith("Warn", StringComparison.Ordinal));

        rig.Now += TimeSpan.FromHours(25);
        rig.Check(Bench);
        Assert.Equal(2, rig.Log.Lines.Count(l => l.StartsWith("Warn", StringComparison.Ordinal)));
    }

    [Fact]
    public void DegradedLayoutDoesNotWarnWhenTheServiceSaysNo()
    {
        var rig = new Rig { Moved = false, WarnAllowed = false };

        rig.Check(Bench);

        Assert.DoesNotContain(rig.Log.Lines, l => l.StartsWith("Warn", StringComparison.Ordinal));
    }

    [Fact]
    public void DegradedLayoutDoesNotWarnWhenFilesAreUnreadable()
    {
        var rig = new Rig { Moved = false };
        rig.LockedPath = rig.Plan.Fingerprints.First(f => !VolatileFiles.Ignored(f.Path)).Path;

        Assert.Equal(ReapplyVerdict.FilesUnreadable, rig.Check(Bench));
        Assert.DoesNotContain(rig.Log.Lines, l => l.StartsWith("Warn", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangedOrMissingSourceMeansPlanChangedWithoutReadingLayoutOrApplying(bool missing)
    {
        var rig = new Rig { Moved = false, SourceChanged = !missing, SourceMissing = missing };

        Assert.Equal(ReapplyVerdict.PlanChanged, rig.Check(Bench));
        Assert.Equal((0, 0), (rig.ApplyCalls, rig.ExtentCalls));
    }

    private static PlanFile WithFingerprints(PlanFile plan, params string[] paths) =>
        plan with { Fingerprints = [.. plan.Fingerprints, .. paths.Select(p => new Fingerprint(p, 100, 5))] };

    [Fact]
    public void ChangedVolatileFileIsIgnoredSoThePlanStaysHealthyInsteadOfPermanentlyChanged()
    {
        string settings = @"D:\AsterBench\data\settings.json";
        var rig = new Rig { Moved = false };
        rig.Plan = WithFingerprints(rig.Plan, settings, @"D:\AsterBench\data\cache_index.dat");
        rig.ChangedPaths.UnionWith([settings, @"D:\AsterBench\data\cache_index.dat"]);

        Assert.Equal(ReapplyVerdict.Reapply, rig.Check(Bench)); // PlanChanged 가 아니라 배치 판정으로 넘어감
        Assert.Equal(1, rig.ApplyCalls);
    }

    [Fact]
    public void ChangedEmbeddedBrowserCacheFilesAreIgnoredButARealGameFileStillMeansPlanChanged()
    {
        string[] web = [@"D:\AsterBench\Saved\webcache\data_0", @"D:\AsterBench\Saved\webcache\Cookies", @"D:\AsterBench\Saved\webcache\Network Persistent State"];
        var rig = new Rig { Moved = false };
        rig.Plan = WithFingerprints(rig.Plan, web);
        rig.ChangedPaths.UnionWith(web);

        Assert.Equal(ReapplyVerdict.Reapply, rig.Check(Bench));

        var other = new Rig { Moved = false };
        other.Plan = WithFingerprints(other.Plan, [.. web, @"D:\AsterBench\data\extra.pak"]);
        other.ChangedPaths.UnionWith([.. web, @"D:\AsterBench\data\extra.pak"]);

        Assert.Equal(ReapplyVerdict.PlanChanged, other.Check(Bench));
    }

    [Fact]
    public void ChangedNonVolatileFileStillMeansPlanChanged()
    {
        var rig = new Rig { Moved = false };
        rig.Plan = WithFingerprints(rig.Plan, @"D:\AsterBench\data\extra.pak");
        rig.ChangedPaths.Add(@"D:\AsterBench\data\extra.pak");

        Assert.Equal(ReapplyVerdict.PlanChanged, rig.Check(Bench));
    }

    [Fact]
    public void UnreadablePlanFileHoldsTheReapplyWithoutCallingItAChangeAndHealthyLayoutStaysHealthy()
    {
        string locked = @"D:\AsterBench\data\extra.pak";
        var degraded = new Rig { Moved = false, LockedPath = locked };
        degraded.Plan = WithFingerprints(degraded.Plan, locked);

        Assert.Equal(ReapplyVerdict.FilesUnreadable, degraded.Check(Bench)); // 모름: 재적용 보류, PlanChanged (재계획) 아님
        Assert.Equal(0, degraded.ApplyCalls);

        var healthy = new Rig { LockedPath = locked };
        healthy.Plan = WithFingerprints(healthy.Plan, locked);

        Assert.Equal(ReapplyVerdict.Healthy, healthy.Check(Bench));
    }

    [Fact]
    public void MissingPlanFileIsWaitingNotAnError()
    {
        var rig = new Rig { PlanMissing = true };

        Assert.Equal(ReapplyVerdict.NotApplied, rig.Check(Bench));
        Assert.Equal((0, 0), (rig.ApplyCalls, rig.ExtentCalls));
        Assert.DoesNotContain(rig.Log.Lines, l => l.StartsWith("Error", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingPlanIsLoggedOncePerGame()
    {
        var rig = new Rig { PlanMissing = true };

        _ = rig.Check(Bench);
        _ = rig.Check(Bench);

        Assert.Equal(1, rig.Log.Lines.Count(l => l.Contains("no plan file yet", StringComparison.Ordinal)));
    }

    [Fact]
    public void PlanThatWasNeverAppliedIsLeftToTheUser()
    {
        var rig = new Rig("fresh/plan.json") { Moved = false };

        Assert.Equal(ReapplyVerdict.NotApplied, rig.Check(Bench));
        Assert.Equal((0, 0), (rig.ApplyCalls, rig.ExtentCalls));
    }

    [Fact]
    public void PlanPathOutsideAllowedRootsFailsBeforeAnyIo()
    {
        var rig = new Rig { Moved = false };
        GameSettings narrow = Bench with { AllowedRoots = [@"D:\Elsewhere"] };

        Assert.Equal(ReapplyVerdict.Failed, rig.Check(narrow));
        Assert.Equal((0, 0), (rig.ApplyCalls, rig.ExtentCalls));
        Assert.Contains(rig.Log.Lines, l => l.StartsWith("Error: bench", StringComparison.Ordinal));
    }

    [Fact]
    public void ShaMismatchAfterApplyIsLoggedAsFailure()
    {
        var rig = new Rig { Moved = false, ApplyThrows = new ShaMismatchException(["D:\\AsterBench\\data\\f000.bin"]) };

        Assert.Equal(ReapplyVerdict.Failed, rig.Check(Bench));
        Assert.Contains(rig.Log.Lines, l => l.Contains("DATA CHECK FAILED", StringComparison.Ordinal));
    }

    [Fact]
    public void ApplyCancelledByGameStartIsAResumableStateNotAnError()
    {
        var rig = new Rig { Moved = false, ApplyCancelled = true };
        using var cts = new CancellationTokenSource();

        Assert.Equal(ReapplyVerdict.Cancelled, rig.Check(Bench, cts.Token));
        Assert.Equal(cts.Token, rig.LastToken);
        Assert.DoesNotContain(rig.Log.Lines, l => l.StartsWith("Error", StringComparison.Ordinal));

        rig.ApplyCancelled = false; // 게임이 끝난 뒤 다음 검사: 같은 계획·저널로 이어서 적용
        Assert.Equal(ReapplyVerdict.Reapply, rig.Check(Bench));
        Assert.Equal(2, rig.ApplyCalls);
        Assert.Contains(rig.Log.Lines, l => l.Contains("partially applied", StringComparison.Ordinal));
        Assert.Single(rig.Log.Lines, l => l.Contains("optimization", StringComparison.Ordinal)); // 첫 검사의 경고뿐, 재개 검사는 경고 아님
    }

    [Fact]
    public async Task GateCancelsTheRunningReapplyOnlyAndIgnoresStrayCancels()
    {
        var gate = new ReapplyGate();
        gate.Cancel(); // 돌고 있는 재적용이 없으면 무시
        using var started = new ManualResetEventSlim();
        Task<bool> running = Task.Run(() => gate.Run(CancellationToken.None, token =>
        {
            started.Set();
            return token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        }));
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));

        gate.Cancel();

        Assert.True(await running);
        gate.Cancel(); // 끝난 뒤에도 안전
        Assert.False(gate.Run(CancellationToken.None, token => token.IsCancellationRequested)); // 다음 재적용은 취소 상태로 시작하지 않음
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.True(gate.Run(stop.Token, token => token.IsCancellationRequested)); // 서비스 종료도 같은 토큰으로 전해짐
    }

    [Fact]
    public void ZoneNotFreeHandedOverIsNotAppliedWithZeroSpentAndNoError()
    {
        var rig = new Rig { Moved = false, ApplyThrows = new PlanRejectedException("zone_not_free: LCN 60804616 is in use by another file"), ZoneBlockedResult = true, Options = new ApplyOptions(WriteCap: 4096) };

        Assert.Equal(ReapplyVerdict.NotApplied, rig.Check(Bench));
        Assert.Equal(1, rig.ApplyCalls);
        Assert.Equal(1, rig.ZoneBlockedCalls);
        Assert.Single(rig.Started);
        Assert.Equal([0L], rig.Spent); // 이동 전 거절: 일일 횟수·회복 대기에 남기지 않음
        Assert.DoesNotContain(rig.Log.Lines, l => l.StartsWith("Error", StringComparison.Ordinal));
    }

    [Fact]
    public void ZoneNotFreeNotHandedOverFailsWithZeroSpent()
    {
        var rig = new Rig { Moved = false, ApplyThrows = new PlanRejectedException("zone_not_free: LCN 60804616 is in use by another file"), Options = new ApplyOptions(WriteCap: 4096) };

        Assert.Equal(ReapplyVerdict.Failed, rig.Check(Bench));
        Assert.Equal(1, rig.ZoneBlockedCalls);
        Assert.Equal([0L], rig.Spent); // 두 번 부르지 않음
        Assert.Contains(rig.Log.Lines, l => l.StartsWith("Error: bench: layout check failed", StringComparison.Ordinal));
    }

    [Fact]
    public void OtherExceptionsDoNotAskForAHandOverAndKeepThePlannedSpent()
    {
        var rig = new Rig { Moved = false, ApplyThrows = new IOException("x"), ZoneBlockedResult = true, Options = new ApplyOptions(WriteCap: 4096) };

        Assert.Equal(ReapplyVerdict.Failed, rig.Check(Bench));
        Assert.Equal(0, rig.ZoneBlockedCalls);
        Assert.Equal([4096L], rig.Spent);
    }

    [Fact]
    public void PlanRejectedByApplierIsLoggedAsFailure()
    {
        var rig = new Rig { Moved = false, ApplyThrows = new PlanRejectedException("journal belongs to a different plan") };

        Assert.Equal(ReapplyVerdict.Failed, rig.Check(Bench));
        Assert.Equal(1, rig.ApplyCalls);
    }
}
