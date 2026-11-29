using AsterCache.Core.Json;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Prefetch;
using AsterCache.Service;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 보충 예열이 일반 예열과 같은 부분 예산을 쓰고, 끊겨도 읽은 양을 기억해 이어 읽는가 (식었으면 앞부분부터).
public sealed class SupplementResumeTests : IDisposable
{
    private const long Mib = 1L << 20;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aster_supp_resume_" + Guid.NewGuid().ToString("N"));
    private readonly ListLog _log = new();
    private readonly ResumeStreamer _streamer = new();
    private DateTimeOffset _now = new(2026, 11, 6, 12, 0, 0, TimeSpan.Zero);
    private long _avail;
    private ProbeResult? _probe;
    private ProbeResult? _doneProbe; // 이어 읽기 전 끊긴 구간 표본의 결과 (null = 확인 못 함 → 처음부터)
    private int _doneProbeCalls;
    private const long HotMib = 8000;
    private bool _gameRunning;
    private long _listMib = HotMib; // 현재 예열 목록의 크기 (MiB): 처음 부분 예열 뒤 바꿔 기억한 크기와 달라지게 함

    public SupplementResumeTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private string StatusPath => Path.Combine(_dir, "prewarm_status.json");

    private sealed class ResumeStreamer : IGameStreamer
    {
        public List<(int MaxStreamMib, long MaxBytes)> Calls { get; } = [];

        /// 호출마다 받은 건너뛸 바이트.
        public List<long> Skips { get; } = [];

        /// 이번에 실제로 읽었다고 알릴 양 (MiB), 없으면 받은 상한 전부.
        public long? ReadMib { get; set; }

        /// 거짓이면 읽다가 끊긴 것으로 돌려줌.
        public bool Complete { get; set; } = true;

        /// 읽을 목록의 길이 (MiB, 건너뛰기 전), 없으면 받은 MaxStreamMib.
        public long? ScheduleMib { get; set; }

        /// 읽기 통계에 담을 오류 수.
        public long ErrorCount { get; set; }

        /// PVM 힌트가 받아들였다고 알릴 바이트 수. MiB 경계 시험에서는 ReadMib 보다 우선합니다.
        public long? ReadBytes { get; set; }

        /// 계획 뒤 다시 계산하는 최종 읽기 목록 크기.
        public long? ReadSetMib { get; set; }

        /// 읽을 목록의 요청량 (MiB), 없으면 실제 목록 길이.
        public long? RequestedMib { get; set; }

        /// 최종 읽기 목록을 다시 계산하는 순간에 일어나는 일 (가용 메모리 변동 등).
        public Action? OnReadSet { get; set; }

        /// 읽기 목록 크기를 물을 때 넘어온 partial 인자 (틈 메우기 없는 창·이어 읽기 경로인지).
        public List<bool> PartialArgs { get; } = [];

        /// 읽기 통계에 담을 틈 메우기 양 (MiB, 계획 전체의 양).
        public long GapMib { get; set; }

        public long? PrewarmReadBytes(GameSettings game, bool partial)
        {
            PartialArgs.Add(partial);
            OnReadSet?.Invoke();
            return ReadSetMib is { } mib ? mib * Mib : null;
        }

        /// 읽는 도중에 일어나는 일 (게임 시작 등).
        public Action? OnStream { get; set; }

        /// 묶음 점검 (진행 알림) 을 직접 부르는 읽는 도중의 일 (메모리 한도 등).
        public Action<Action<long, long>>? OnProgress { get; set; }

        /// 마지막 스트림에 준 정지 토큰 (읽는 도중 취소됐는지 보려고).
        public CancellationToken LastStop { get; private set; }

        public StreamStats Stream(GameSettings game) => throw new NotSupportedException();

        public (StreamStats Stats, bool Complete) StreamPrewarm(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes)
        {
            return StreamPrewarm(game, stop, progress, maxBytes, 0);
        }

        public (StreamStats Stats, bool Complete) StreamPrewarm(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes, long skipBytes)
        {
            Calls.Add((game.MaxStreamMib, maxBytes));
            Skips.Add(skipBytes);
            LastStop = stop;
            OnStream?.Invoke();
            long total = Math.Max(0, (ScheduleMib ?? RequestedMib ?? game.MaxStreamMib) * Mib - skipBytes);
            progress?.Invoke(0, total);
            if (OnProgress is not null && progress is not null)
            {
                OnProgress(progress);
            }

            long requested = Math.Max(0, (RequestedMib ?? ScheduleMib ?? game.MaxStreamMib) * Mib - skipBytes);
            return (new StreamStats(ReadBytes ?? (ReadMib ?? game.MaxStreamMib) * Mib, 1, ErrorCount, 0.01, RequestedBytes: requested) { GapBytes = GapMib * Mib }, Complete && !stop.IsCancellationRequested);
        }
    }

    private Prewarmer Make(GameSettings game) => new([game], _streamer, new PrewarmEnv
    {
        AvailableRamMib = () => _avail,
        GameRunning = _ => _gameRunning,
        ZoneBytes = g => Math.Min(_listMib, g.StreamCapBytes(_listMib * Mib) / Mib) * Mib,
        TraceExists = _ => true,
        ProbeReadMs = _ => _probe,
        ProbeDone = (_, _) =>
        {
            _doneProbeCalls++;
            return _doneProbe;
        },
    }, _log, StatusPath, () => _now);

    private static GameSettings Game() => Games.Make("g", "g.exe");

    private JObject Status() => (JObject)((JObject)((JObject)JsonRead.ReadFile(StatusPath)!)["games"]!)["g"]!;

    // 가용 6000 MiB 에서 부분 예열 (1904 MiB) 을 한 상태로 만든 뒤 가용 RAM 을 바꿈. 창을 잡을 때 두는 여유 (Prewarmer.FinalShrinkHeadroomMib) 는 가용에 미리 더해 창 크기가 가용 - 예비가 되게 함.
    private Prewarmer PartiallyWarmed(GameSettings g, long laterAvail)
    {
        _avail = 6000 + Prewarmer.FinalShrinkHeadroomMib;
        Prewarmer p = Make(g);
        Assert.True(p.Run(g, "service start").Ran);
        Assert.Equal((1904L, HotMib), p.PartialInfo("g"));
        _streamer.Calls.Clear();
        _streamer.Skips.Clear();
        _avail = laterAvail + Prewarmer.FinalShrinkHeadroomMib;
        return p;
    }

    private Prewarmer PartiallyWarmedAtServiceCap(GameSettings g, long laterAvail)
    {
        _avail = 6000 + Prewarmer.FinalShrinkHeadroomMib;
        Prewarmer p = Make(g);
        p.SetAuto(AutoSettings.Default with { StartupWarmMaxMib = 1024, RewarmMinutes = 5 });
        Assert.True(Assert.Single(p.RunServiceStart()).Ran);
        _streamer.Calls.Clear();
        _streamer.Skips.Clear();
        _avail = laterAvail + Prewarmer.FinalShrinkHeadroomMib;
        return p;
    }

    [Fact]
    public void ASupplementWhoseHotSetDoesNotFitReadsTheFrontThatFitsInsteadOfWaiting()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000); // 핫 집합 8000 은 전체가 안 들어감: 가용 8000 - 예비 4096 = 3904

        Assert.True(p.Supplement(g, CancellationToken.None));

        (int maxMib, long maxBytes) = Assert.Single(_streamer.Calls);
        Assert.Equal((3904, 0L), (maxMib, maxBytes)); // 앞쪽부터 들어가는 만큼만, 틈 메우기 없음
        Assert.True(p.SupplementPending("g")); // 나머지는 남음
        Assert.Equal((3904L, HotMib), p.PartialInfo("g"));
        JObject s = Status();
        Assert.Equal((3904L, HotMib), ((long)s["warmed_mib"]!, (long)s["hot_mib"]!)); // 상태 표시가 진행을 반영
    }

    [Fact]
    public void FinalSupplementPlanShrinksWithHeadroomAndKeepsTheOldWindowOffsetWhileLimitingTheTotal()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000);
        _doneProbe = new ProbeResult(8, 0, 0.3);
        (_streamer.ReadMib, _streamer.Complete) = (2000, false);
        Assert.False(p.Supplement(g, CancellationToken.None)); // 창 3904, 이어 읽기 위치 2000

        _streamer.ReadMib = null;
        _streamer.Complete = true;
        _streamer.ReadSetMib = 4100; // 다시 계산한 목록이 최초 예산보다 큼
        _streamer.OnReadSet = () => _avail = 8000; // 계획 뒤 가용이 줄어 최종 재산정이 창을 3648 로 줄임

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal(3904, _streamer.Calls[^1].MaxStreamMib); // 이어 읽는 윈도는 그대로 (줄이면 뒤쪽 물리 순서가 달라져 읽은 위치를 못 씀): 읽을 총량만 8000 - 4096 예비 - 256 최종 여유 = 3648 로 막음
        Assert.Equal(2000 * Mib, _streamer.Skips[^1]); // 읽은 곳 다음부터 이어 읽음 (앞부분을 다시 읽지 않음)
    }

    [Fact]
    public void AFinalLowMemorySkipDefersTheRetryInsteadOfRepeatingTheSampleReadEveryIdle()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000);
        _doneProbe = new ProbeResult(8, 0, 0.3);
        (_streamer.ReadMib, _streamer.Complete) = (2000, false);
        Assert.False(p.Supplement(g, CancellationToken.None)); // 이어 읽기 위치 2000 MiB 가 남음
        int calls = _streamer.Calls.Count;
        _streamer.ReadMib = null;
        _streamer.Complete = true;
        _streamer.ReadSetMib = 4100;
        _streamer.OnReadSet = () => _avail = 4096 + 256 + 100; // 표본 읽기 뒤 가용 메모리가 줄어 최종 재산정에서 256 MiB 미만만 들어감
        int before = _doneProbeCalls;

        Assert.False(p.Supplement(g, CancellationToken.None));
        Assert.Equal(before + 1, _doneProbeCalls); // 첫 건너뜀은 표본을 한 번 읽음
        Assert.Contains(_log.Lines, l => l.Contains("supplement prewarm deferred (low memory", StringComparison.Ordinal));

        Assert.False(p.Supplement(g, CancellationToken.None));
        Assert.False(p.Supplement(g, CancellationToken.None));

        Assert.Equal(before + 1, _doneProbeCalls); // 재시도 기한 전에는 표본을 다시 읽지 않음
        Assert.Equal(calls, _streamer.Calls.Count);
    }

    [Fact]
    public void AFinalCapAtOrBelowWhatIsAlreadyReadReturnsWithoutReReadingTheFront()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 8000); // 시작 상한으로 1024 MiB 읽은 부분 상태
        _streamer.ReadSetMib = 4100;
        _streamer.OnReadSet = () => _avail = 5200; // 최종 재산정의 상한 848 MiB <= 이미 읽은 1024 MiB

        Assert.False(p.Supplement(g, CancellationToken.None));

        Assert.Empty(_streamer.Calls);
        Assert.Contains(_log.Lines, l => l.Contains("supplement prewarm skipped (the 848 MiB that fits is already read", StringComparison.Ordinal));
    }

    [Fact]
    public void AFullPathSupplementThatHitsTheMemoryLimitFinishesAtTheRoomKeepsWhatItReadAndTheNextOneContinuesFromThere()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 20000); // 시작 상한으로 1024 MiB 만 읽음 (메모리 부분 예열 표시 없음), 전체 8000 이 들어가는 경로
        _streamer.ReadSetMib = HotMib;
        _streamer.ScheduleMib = HotMib;
        bool cancelledMidRead = true;
        _streamer.OnProgress = progress =>
        {
            _avail = 8000; // 읽는 도중 가용이 줄어 들어가는 범위가 3904
            progress(1000 * Mib, HotMib * Mib); // 읽은 1000 < 3904: 줄여서 계속 (취소하지 않음)
            cancelledMidRead = _streamer.LastStop.IsCancellationRequested;
            _streamer.ReadMib = 3904;
            progress(3904 * Mib, HotMib * Mib); // 들어가는 범위까지 읽음: 마무리
        };

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.False(cancelledMidRead);
        Assert.Single(_streamer.Calls); // 취소 뒤 창으로 되돌려 처음부터 다시 읽지 않음
        Assert.Equal(g.MaxStreamMib, _streamer.Calls[0].MaxStreamMib); // 전체 경로 (창으로 줄이지 않음)
        Assert.True(_streamer.Calls[0].MaxBytes > 0); // 틈 메우기 예산은 main 과 같이 그대로 (한도 마무리가 틈 메우기를 없애지 않음)
        Assert.False(_streamer.PartialArgs[^1]); // 읽을 목록도 틈 포함 계획 (partial 아님)
        Assert.Equal((3904L, HotMib), p.PartialInfo("g")); // 읽은 데까지 기록
        Assert.DoesNotContain(_log.Lines, l => l.Contains("before the full list was read", StringComparison.Ordinal) || l.Contains("supplement prewarm cancelled", StringComparison.Ordinal));
        _streamer.OnProgress = null;
        _streamer.ReadMib = null;
        _doneProbe = new ProbeResult(8, 0, 0.3);
        _avail = 20000; // 메모리가 회복됨

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal(3904 * Mib, _streamer.Skips[^1]); // 읽은 곳 다음부터 이어 읽음 (앞부분을 다시 읽지 않음)
        Assert.Equal(HotMib, _streamer.Calls[^1].MaxStreamMib);
        Assert.False(p.SupplementPending("g")); // 끝까지 읽어 부분 상태를 지움
    }

    [Fact]
    public void AWindowThatFinishedAtTheLimitIsContinuedByTheFullPathOnceMemoryGrowsWithoutReadingTheFrontAgain()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000); // 창 3904 (읽은 1904)
        _streamer.ReadMib = 3000;
        _streamer.OnProgress = progress =>
        {
            _avail = 4096 + 3000;
            progress(3000 * Mib, 3904 * Mib);
        };
        Assert.True(p.Supplement(g, CancellationToken.None)); // 창 안에서 3000 MiB 에서 마무리
        _streamer.OnProgress = null;
        _streamer.ReadMib = null;
        _doneProbe = new ProbeResult(8, 0, 0.3);
        _avail = 20000; // 전체 8000 이 들어가게 회복

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal((3904, 3000 * Mib), (_streamer.Calls[^1].MaxStreamMib, _streamer.Skips[^1])); // 기억한 창을 버리지 않고 읽은 곳부터 이어 읽음
    }

    [Fact]
    public void AFinishAtTheLimitThatDidNotGrowTheReadRangeDefersTheNextAttempt()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000); // 읽은 1904
        _streamer.ReadMib = 1000; // 처음부터 읽다가 들어가는 범위 (1000) 에서 마무리: 읽은 범위가 늘지 않음
        _streamer.OnProgress = progress =>
        {
            _avail = 4096 + 1000;
            progress(1000 * Mib, 3904 * Mib);
        };
        Assert.True(p.Supplement(g, CancellationToken.None));
        Assert.Contains(_log.Lines, l => l.Contains("supplement prewarm deferred (no progress", StringComparison.Ordinal));
        int calls = _streamer.Calls.Count;
        _streamer.OnProgress = null;
        _avail = 8000 + Prewarmer.FinalShrinkHeadroomMib; // 같은 범위가 다시 들어감

        Assert.False(p.Supplement(g, CancellationToken.None)); // 진전 없음 지연: 바로 다시 읽지 않음

        Assert.Equal(calls, _streamer.Calls.Count);
    }

    [Fact]
    public void AStartupCappedGameFinishedAtTheLimitDoesNotReadTheFrontAgainWhenTheRangeIsNotLargerEvenIfItWentCold()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 8000); // 시작 상한으로 1024 MiB (메모리 부분 예열이 아님)
        _streamer.ReadMib = 2000;
        _streamer.OnProgress = progress =>
        {
            _avail = 4096 + 2000;
            progress(2000 * Mib, 3904 * Mib); // 보충이 메모리 한도로 2000 에서 마무리
        };
        Assert.True(p.Supplement(g, CancellationToken.None));
        _streamer.OnProgress = null;
        _streamer.Calls.Clear();
        _probe = new ProbeResult(8, 8, 5.0); // 앞부분 표본은 식은 것으로 나옴
        _avail = 4096 + 1500 + Prewarmer.FinalShrinkHeadroomMib; // 들어가는 범위 1500 <= 읽은 2000

        Assert.False(p.Supplement(g, CancellationToken.None));

        Assert.Empty(_streamer.Calls); // 표본이 식어도 처음부터 다시 읽지 않음 (그 판단은 재예열 점검 몫)
    }

    [Fact]
    public void ASupplementStoppedByAGameStartingIsNeverReadAgain()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 20000);
        _streamer.ReadSetMib = HotMib;
        _streamer.OnStream = () => (_gameRunning, _avail, _streamer.ScheduleMib, _streamer.ReadMib) = (true, 8000, HotMib, 0); // 가용도 줄었지만 먼저 걸리는 사유는 게임 시작

        Assert.False(p.Supplement(g, CancellationToken.None));

        Assert.Single(_streamer.Calls);
        Assert.DoesNotContain(_log.Lines, l => l.Contains("before the full list was read", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(10500L, 2)] // 새 창 6148 이 이번 회에 읽은 6000 보다 큼: 다시 읽음 (이어 읽기 위치 없이 처음부터)
    [InlineData(9500L, 1)] // 새 창 5148 이 이번 회에 읽은 6000 이하: 다시 읽지 않고 진행을 남김
    public void AResumedFullPathStoppedByMemoryIsReadAgainOnlyWhenTheWindowExceedsWhatThisRoundRead(long availAfterStop, int expectedCalls)
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 20000);
        _doneProbe = new ProbeResult(8, 0, 0.3);
        _streamer.ReadSetMib = HotMib;
        (_streamer.ScheduleMib, _streamer.ReadMib, _streamer.Complete) = (HotMib, 2000, false);
        Assert.False(p.Supplement(g, CancellationToken.None)); // 2000 MiB 에서 끊겨 이어 읽을 위치가 남음
        _streamer.Calls.Clear();
        _streamer.Skips.Clear();
        _streamer.Complete = true;
        long window = availAfterStop - 4096 - Prewarmer.FinalShrinkHeadroomMib;
        p.StreamEnded += (_, _) => _avail = availAfterStop; // 멈춘 뒤 다시 읽기 직전의 가용
        _streamer.OnStream = () =>
        {
            bool first = _streamer.Calls.Count == 1;
            (_streamer.ScheduleMib, _streamer.ReadMib) = (first ? HotMib : window, first ? 4000 : null);
            if (first)
            {
                _avail = 4000; // 2000 에서 이어 4000 MiB 를 읽은 뒤 (합 6000) 메모리 압박
            }
        };

        p.Supplement(g, CancellationToken.None);

        Assert.Equal(expectedCalls, _streamer.Calls.Count);
        Assert.Equal(2000 * Mib, _streamer.Skips[0]); // 첫 읽기는 이어 읽기
        if (expectedCalls == 2)
        {
            Assert.Equal((window, 0L), (_streamer.Calls[1].MaxStreamMib, _streamer.Skips[1]));
        }
        else
        {
            Assert.Equal((6000L, HotMib), p.PartialInfo("g")); // 이번 회의 진행을 버리지 않음
        }
    }

    [Fact]
    public void ARememberedHotSetSizeGrowsToTheCurrentListAndTheWindowCapFollowsItButItNeverShrinks()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000);
        _listMib = 8100; // 목록이 기억한 8000 보다 커짐
        _avail = 8050 + 4096 + Prewarmer.FinalShrinkHeadroomMib;
        _streamer.ReadSetMib = 8100;

        p.Supplement(g, CancellationToken.None);

        Assert.Equal(8050, _streamer.Calls[0].MaxStreamMib); // 낡은 8000 이 아니라 새 크기가 상한
        Assert.Equal((8050L, 8100L), p.PartialInfo("g"));
        Assert.Equal(8100, (long)Status()["hot_mib"]!);

        _listMib = 7000; // 줄어든 목록은 기억한 크기를 낮추지 않음
        p.Supplement(g, CancellationToken.None);

        Assert.Equal(8100, p.PartialInfo("g")!.Value.HotMib);
    }

    [Fact]
    public void TheNothingNewLogIsWrittenOnceWhileOnlyTheFluctuatingCapChanges()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 4096 + 256 + 1500); // 들어가는 양 1500 은 이미 읽은 양 (1648) 이하

        Assert.False(p.Supplement(g, CancellationToken.None));
        _avail = 4096 + 256 + 1400; // 가용이 흔들려 cap 만 바뀜
        Assert.False(p.Supplement(g, CancellationToken.None));
        _avail = 4096 + 256 + 1600;
        Assert.False(p.Supplement(g, CancellationToken.None));

        Assert.Empty(_streamer.Calls);
        Assert.Single(_log.Lines, l => l.Contains("is already read", StringComparison.Ordinal));
    }

    [Fact]
    public void ThePausedPolicyStopsTheSupplementWithoutDroppingThePartialStateAndResumingReadsAgain()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000);

        p.SetGames([g with { Paused = true }]);
        Assert.False(p.Supplement(g, CancellationToken.None));
        Assert.Empty(_streamer.Calls);
        Assert.True(p.SupplementPending("g")); // 이력 (부분 상태) 은 보존

        p.SetGames([g]);
        Assert.True(p.Supplement(g, CancellationToken.None));
        Assert.Single(_streamer.Calls);
    }

    [Fact]
    public void ASupplementWhoseBudgetIsBelowTheMinimumPartialSizeIsSkipped()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 4096 + 255);

        Assert.False(p.Supplement(g, CancellationToken.None));

        Assert.Empty(_streamer.Calls);
        Assert.Contains(_log.Lines, l => l.Contains("supplement prewarm skipped (hot set", StringComparison.Ordinal));
    }

    [Fact]
    public void AShortCompletedRequestListIsNotReadAgainAfterTheDelayUnlessTheWindowGrows()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 8000); // 계획 상한 3904 MiB, 실제 요청 목록은 1305 MiB
        (_streamer.ReadMib, _streamer.RequestedMib, _streamer.ErrorCount) = (1305, 1305, 0);

        Assert.True(p.Supplement(g, CancellationToken.None));
        Assert.True(p.SupplementPending("g"));
        Assert.Equal((1305L, HotMib), ((long)Status()["warmed_mib"]!, (long)Status()["hot_mib"]!)); // 상태는 실제 수락량을 기록합니다.
        Assert.Equal(3904L, (long)Status()["window_mib"]!); // 목록 소진으로 재시도를 막는 창 크기는 따로 기록합니다.

        _avail = 8255; // 255 MiB 증가는 조기 재시도 기준보다 작음
        Assert.False(p.Supplement(g, CancellationToken.None));
        Assert.Single(_streamer.Calls);

        _now += TimeSpan.FromMinutes(5);
        Assert.False(p.Supplement(g, CancellationToken.None)); // 기한이 지나도 같은 창을 진전 없이 다시 읽지 않음
        Assert.Single(_streamer.Calls);

        _avail = 8000 + Prewarmer.FinalShrinkHeadroomMib + 512; // 창이 512 MiB 커지면 다시 읽음
        Assert.True(p.Supplement(g, CancellationToken.None));
        Assert.Equal(2, _streamer.Calls.Count);
        Assert.True(p.SupplementPending("g"));
    }

    [Fact]
    public void AShorterAcceptedListDoesNotResetTheProgressUsedByItsRetry()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000); // 이전 진전 1904 MiB, 이번 계획 상한 3904 MiB
        (_streamer.ReadMib, _streamer.ScheduleMib, _streamer.RequestedMib, _streamer.ErrorCount) = (1305, 1305, 1305, 0);

        Assert.True(p.Supplement(g, CancellationToken.None)); // 받아들인 양은 이전 진전보다 작음
        Assert.True(p.SupplementPending("g"));
        Assert.False(p.Supplement(g, CancellationToken.None)); // 같은 목록을 바로 다시 읽지 않음
        Assert.Single(_streamer.Calls);
    }

    [Fact]
    public void ACancelledSupplementWithoutProgressIsNotReadAgainBeforeItsRetry()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000); // 이전 진전 1904 MiB
        (_streamer.ReadMib, _streamer.Complete) = (1305, false); // 메모리 재판정으로 이전 진전에 못 미쳐 끊김

        Assert.False(p.Supplement(g, CancellationToken.None));
        Assert.True(p.SupplementPending("g"));
        Assert.False(p.Supplement(g, CancellationToken.None)); // 다음 유휴에 같은 앞부분을 다시 읽지 않음
        Assert.Single(_streamer.Calls);
    }

    [Fact]
    public void ASupplementCancelledByAGameStartIsNotHeldByTheNoProgressDelay()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000); // 이전 진전 1904 MiB
        (_streamer.ReadMib, _streamer.Complete) = (1305, false);
        _streamer.OnStream = () => p.NoteGameStart(g.Name); // 보충 도중 게임이 시작돼 끊김
        Assert.False(p.Supplement(g, CancellationToken.None));
        _streamer.OnStream = null;
        (_streamer.ReadMib, _streamer.Complete) = (null, true);

        p.Supplement(g, CancellationToken.None); // 게임이 끝난 뒤의 보충은 재시도 기한에 묶이지 않음

        Assert.Equal(2, _streamer.Calls.Count);
    }

    // 읽을 창 (3904 MiB) 보다 예열 목록 (3500 MiB) 이 짧은 게임 (창 계획 뒤에 캐시 없이 읽는 파일을 빼서 생김) 이 창을 끝까지 읽은 상태
    private Prewarmer ReadWholeShortListOfTheWindow(GameSettings g)
    {
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 8000);
        (_streamer.ReadMib, _streamer.ScheduleMib, _streamer.RequestedMib, _streamer.ErrorCount) = (3500, 3500, 3500, 0);
        Assert.True(p.Supplement(g, CancellationToken.None)); // 창 3904 의 목록은 3500 MiB 에서 끝남
        Assert.Single(_streamer.Calls);
        return p;
    }

    [Fact]
    public void ASupplementThatReadAListShorterThanItsWindowIsNotReadAgainWhileTheFrontIsWarm()
    {
        GameSettings g = Game();
        Prewarmer p = ReadWholeShortListOfTheWindow(g);

        Assert.Equal(3500L, (long)Status()["warmed_mib"]!); // 실제 수락량을 기록합니다.
        Assert.Equal(3904L, (long)Status()["window_mib"]!);
        _probe = new ProbeResult(8, 0, 0.3); // 앞부분이 따뜻함
        for (int i = 0; i < 3; i++)
        {
            _now += TimeSpan.FromMinutes(15); // 재시도 기한이 지나도
            Assert.False(p.Supplement(g, CancellationToken.None)); // 같은 창을 진전 없이 다시 읽지 않음
        }

        Assert.Single(_streamer.Calls);
    }

    [Fact]
    public void AGrownWindowIsReadAgainAfterAShortListWasRead()
    {
        GameSettings g = Game();
        Prewarmer p = ReadWholeShortListOfTheWindow(g);
        _probe = new ProbeResult(8, 0, 0.3);

        _avail = 12000 + Prewarmer.FinalShrinkHeadroomMib; // 배정이 늘어 창이 3904 에서 7904 MiB 로 커짐
        (_streamer.ReadMib, _streamer.ScheduleMib, _streamer.RequestedMib) = (null, null, null);
        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal(2, _streamer.Calls.Count);
        Assert.True(_streamer.Calls[1].MaxStreamMib > 3904); // 더 큰 창을 읽음
    }

    [Fact]
    public void AColdFrontIsReadAgainAfterAShortListWasRead()
    {
        GameSettings g = Game();
        Prewarmer p = ReadWholeShortListOfTheWindow(g);

        _probe = new ProbeResult(8, 8, 5.0); // 앞부분이 식음
        _now += TimeSpan.FromMinutes(15);
        (_streamer.ReadMib, _streamer.ScheduleMib, _streamer.RequestedMib) = (3500, 3500, 3500);
        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal(2, _streamer.Calls.Count);
        Assert.Equal(_streamer.Calls[0].MaxStreamMib, _streamer.Calls[1].MaxStreamMib); // 같은 창을 다시 읽음 (식은 앞부분을 채움)
    }

    [Fact]
    public void AShortPartialListIsRecheckedWhenMemoryAllowsTheFullPath()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 8000);
        (_streamer.ReadMib, _streamer.ScheduleMib, _streamer.RequestedMib, _streamer.ErrorCount) = (1305, 1305, 1305, 0);
        Assert.True(p.Supplement(g, CancellationToken.None)); // 부분 경로의 목록은 1305 MiB 에서 끝남

        _avail = 20000;
        (_streamer.ReadBytes, _streamer.ScheduleMib, _streamer.RequestedMib, _streamer.ErrorCount) = (1158 * Mib + 62 * Mib / 100, 2464, 2464, 0);
        Assert.True(p.Supplement(g, CancellationToken.None)); // 기한 전이라도 전체 경로를 한 번 재판정

        Assert.Equal(2, _streamer.Calls.Count);
        Assert.False(p.SupplementPending("g"));
        Assert.Equal((HotMib, HotMib), ((long)Status()["warmed_mib"]!, (long)Status()["hot_mib"]!));
    }

    [Fact]
    public void AFluctuatingCapAllowsOnlyOneEarlyRetryBeforeTheDeadline()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 8000);
        (_streamer.ReadMib, _streamer.RequestedMib, _streamer.ErrorCount) = (1305, 2464, 1);
        Assert.True(p.Supplement(g, CancellationToken.None)); // 1024 -> 1305 MiB 진전

        _avail = 7000; // cap 2904 MiB: 같은 바이트에서 기한 시작
        Assert.True(p.Supplement(g, CancellationToken.None));
        Assert.Equal(2, _streamer.Calls.Count);

        _now += TimeSpan.FromSeconds(30);
        _avail = 7256; // cap 3160 MiB: 조기 재시도 한 번
        Assert.True(p.Supplement(g, CancellationToken.None));
        Assert.Equal(3, _streamer.Calls.Count);

        _avail = 7512; // cap 이 다시 256 MiB 증가해도 같은 기한에는 반복하지 않음
        Assert.False(p.Supplement(g, CancellationToken.None));
        _avail = 8000; // 큰 폭의 흔들림도 조기 재시도를 추가하지 않음
        Assert.False(p.Supplement(g, CancellationToken.None));
        Assert.Equal(3, _streamer.Calls.Count);

        _now += TimeSpan.FromMinutes(5);
        Assert.True(p.Supplement(g, CancellationToken.None)); // 원래 기한에 한 번 재시도
        Assert.Equal(4, _streamer.Calls.Count);
    }

    [Fact]
    public void ChangingCapsAndOneMibRoundingDoNotResetTheNoProgressDelay()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 8000);
        _streamer.ReadBytes = 1305 * Mib + 100;
        _streamer.ErrorCount = 1;
        Assert.True(p.Supplement(g, CancellationToken.None)); // 1024 MiB 에서 진전

        _avail = 7000; // 계획 상한은 3904 에서 2904 MiB 로 달라짐
        _streamer.ReadBytes = 1305 * Mib; // 내림/올림 표시가 1305/1306 MiB 로 달라도 바이트는 늘지 않음
        Assert.True(p.Supplement(g, CancellationToken.None));
        Assert.Equal(2, _streamer.Calls.Count);

        _now += TimeSpan.FromSeconds(30);
        Assert.False(p.Supplement(g, CancellationToken.None));
        _now += TimeSpan.FromSeconds(30);
        Assert.False(p.Supplement(g, CancellationToken.None));
        Assert.Equal(2, _streamer.Calls.Count);
        Assert.Single(_log.Lines, line => line.Contains("supplement prewarm deferred (no progress", StringComparison.Ordinal));

        _now += TimeSpan.FromMinutes(4);
        Assert.True(p.Supplement(g, CancellationToken.None)); // 기한이 지나면 한 번 다시 시도
        Assert.Equal(3, _streamer.Calls.Count);
        Assert.Single(_log.Lines, line => line.Contains("supplement prewarm deferred (no progress", StringComparison.Ordinal));
    }

    [Fact]
    public void LargerMemoryCanRetryEarlyAndRealByteProgressClearsTheDelay()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 8000);
        _streamer.ReadMib = 1305;
        _streamer.ErrorCount = 1;
        Assert.True(p.Supplement(g, CancellationToken.None));

        _avail = 7000;
        Assert.True(p.Supplement(g, CancellationToken.None)); // no progress: cool-down starts
        Assert.Equal(2, _streamer.Calls.Count);

        _avail = 7256; // cap 2904 -> 3160 MiB: MinPartialMib 만큼 늘어남
        _streamer.ReadMib = 1500;
        Assert.True(p.Supplement(g, CancellationToken.None));
        Assert.Equal(3, _streamer.Calls.Count);

        Assert.True(p.Supplement(g, CancellationToken.None)); // 실제 증가가 기한도 해제함
        Assert.Equal(4, _streamer.Calls.Count);
    }

    [Fact]
    public void ChangedGameSettingsReleaseTheNoProgressDelay()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 8000);
        _streamer.ReadMib = 1305;
        _streamer.ErrorCount = 1;
        Assert.True(p.Supplement(g, CancellationToken.None));
        _avail = 7000;
        Assert.True(p.Supplement(g, CancellationToken.None)); // 같은 수락량으로 지연 등록

        GameSettings changed = g with { Prewarm = g.Prewarm with { MinFreeRamMib = g.Prewarm.MinFreeRamMib + 1 } };
        p.SetGames([changed]);

        Assert.True(p.Supplement(changed, CancellationToken.None));
        Assert.Equal(3, _streamer.Calls.Count);
    }

    [Fact]
    public void RemovingAndReaddingAGameReleasesItsNoProgressDelay()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 8000);
        _streamer.ReadMib = 1305;
        _streamer.ErrorCount = 1;
        Assert.True(p.Supplement(g, CancellationToken.None));
        _avail = 7000;
        Assert.True(p.Supplement(g, CancellationToken.None)); // 같은 수락량으로 지연 등록
        p.SetGames([]);
        p.SetGames([g]);

        Assert.True(p.Supplement(g, CancellationToken.None));
        Assert.Equal(3, _streamer.Calls.Count);
    }

    [Fact]
    public void GameStartReleasesTheNoProgressDelayForRewarmAfterExit()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 8000);
        _streamer.ReadMib = 1305;
        _streamer.ErrorCount = 1;
        Assert.True(p.Supplement(g, CancellationToken.None));
        _avail = 7000;
        Assert.True(p.Supplement(g, CancellationToken.None)); // 같은 수락량으로 지연 등록

        p.NoteGameStart(g.Name);

        Assert.True(p.Supplement(g, CancellationToken.None));
        Assert.Equal(3, _streamer.Calls.Count);
    }

    [Fact]
    public void RepeatedNothingNewSkipsLogOnlyWhenItsStateChanges()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 6000);

        Assert.False(p.Supplement(g, CancellationToken.None));
        Assert.False(p.Supplement(g, CancellationToken.None));
        Assert.Single(_log.Lines, line => line.Contains("supplement prewarm skipped (the", StringComparison.Ordinal));

        _avail = 8000 + Prewarmer.FinalShrinkHeadroomMib;
        Assert.True(p.Supplement(g, CancellationToken.None)); // 보충 진행으로 같은 상태 기억을 지움
        Assert.False(p.Supplement(g, CancellationToken.None)); // 읽은 양이 바뀐 새 상태

        Assert.Equal(2, _log.Lines.Count(line => line.Contains("supplement prewarm skipped (the", StringComparison.Ordinal)));
    }

    [Fact]
    public void AYieldedDiskDoesNotIssueTheResumeSampleOfASupplement()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000);
        (_streamer.ReadMib, _streamer.Complete) = (2500, false);
        Assert.False(p.Supplement(g, CancellationToken.None)); // 끊긴 위치를 기억함
        var coordinator = new DiskReadCoordinator(new VolumeDisks(_ => new HashSet<uint> { 1 }, () => 0), _log);
        p.SetDiskReadCoordinator(coordinator);
        coordinator.Yield(@"C:\Games\other", "game started", "other");
        (_streamer.ReadMib, _streamer.Complete) = (null, true);
        _streamer.Calls.Clear();

        Assert.False(p.Supplement(g, CancellationToken.None));

        Assert.Equal(0, _doneProbeCalls); // 같은 디스크에서 다른 게임이 도는 동안은 표본도 읽지 않음
        Assert.Empty(_streamer.Calls);
    }

    [Fact]
    public void ADeniedResumeSampleKeepsTheResumePositionForTheNextSupplement()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000);
        _doneProbe = new ProbeResult(8, 0, 0.3);
        (_streamer.ReadMib, _streamer.Complete) = (2500, false);
        Assert.False(p.Supplement(g, CancellationToken.None)); // 끊긴 위치를 기억함
        var coordinator = new DiskReadCoordinator(new VolumeDisks(_ => new HashSet<uint> { 1 }, () => 0), _log);
        p.SetDiskReadCoordinator(coordinator);
        coordinator.Yield(@"C:\Games\other", "game started", "other");
        (_streamer.ReadMib, _streamer.Complete) = (null, true);
        _streamer.Calls.Clear();
        _streamer.Skips.Clear();

        Assert.False(p.Supplement(g, CancellationToken.None)); // 표본이 거절됨: 기억을 버리지 않고 조용히 멈춤
        coordinator.Resume(@"C:\Games\other", "other");
        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal([2500 * Mib], _streamer.Skips); // 처음부터가 아니라 끊긴 위치에서 이어 읽음
    }

    [Fact]
    public void ADeniedFrontSampleStopsQuietlyInsteadOfReportingNothingNew()
    {
        GameSettings g = Game();
        _avail = 6000;
        Prewarmer p = Make(g);
        p.SetAuto(AutoSettings.Default with { StartupWarmMaxMib = 1000 });
        Assert.True(Assert.Single(p.RunServiceStart()).Ran);
        _avail = 8000 + Prewarmer.FinalShrinkHeadroomMib;
        Assert.True(p.Supplement(g, CancellationToken.None));
        _streamer.Calls.Clear();
        var coordinator = new DiskReadCoordinator(new VolumeDisks(_ => new HashSet<uint> { 1 }, () => 0), _log);
        p.SetDiskReadCoordinator(coordinator);
        coordinator.Yield(@"C:\Games\other", "game started", "other");

        Assert.False(p.Supplement(g, CancellationToken.None));

        Assert.DoesNotContain(_log.Lines, l => l.Contains("supplement prewarm skipped (the", StringComparison.Ordinal)); // 읽지 못했을 뿐 새로 읽을 것이 없다는 뜻이 아님
        coordinator.Resume(@"C:\Games\other", "other");
        _probe = new ProbeResult(8, 8, 5.0); // 읽은 앞부분이 식음
        Assert.True(p.Supplement(g, CancellationToken.None));
        Assert.Equal(3904, Assert.Single(_streamer.Calls).MaxStreamMib);
    }

    [Fact]
    public void ACancelledSupplementKeepsWhatItReadAndTheNextOneContinuesFromThere()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000);
        (_streamer.ReadMib, _streamer.Complete) = (2500, false); // 3904 중 2500 읽고 끊김

        Assert.False(p.Supplement(g, CancellationToken.None));

        Assert.Equal((2500L, HotMib), p.PartialInfo("g")); // 처음(1904)이 아니라 읽은 만큼 앞당겨짐
        Assert.Equal(2500L, (long)Status()["warmed_mib"]!);
        (_streamer.ReadMib, _streamer.Complete) = (null, true);
        _streamer.Calls.Clear();

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal(3904, Assert.Single(_streamer.Calls).MaxStreamMib); // 같은 예산의 앞부분을 이어서 채움 (읽은 앞부분은 캐시에 있어 다시 읽지 않음)
        Assert.Contains(_log.Lines, l => l.Contains("(2500 of 8000 MiB read, reading the first 3904 MiB)", StringComparison.Ordinal));
        Assert.Equal((3904L, HotMib), p.PartialInfo("g"));
    }

    [Fact]
    public void RepeatedCancelsMakeProgressEachNextRequestStartsWhereTheLastOneStopped()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000); // 창 3904 MiB
        _doneProbe = new ProbeResult(8, 0, 0.3); // 읽은 앞부분은 따뜻함
        _streamer.Complete = false;

        _streamer.ReadMib = 2000;
        Assert.False(p.Supplement(g, CancellationToken.None)); // 취소 1
        _streamer.ReadMib = 500;
        Assert.False(p.Supplement(g, CancellationToken.None)); // 취소 2
        Assert.Equal((2500L, HotMib), p.PartialInfo("g")); // 건너뛴 2000 + 새로 읽은 500
        (_streamer.ReadMib, _streamer.Complete) = (1404, true);
        Assert.True(p.Supplement(g, CancellationToken.None)); // 세 번째

        Assert.Equal([0L, 2000 * Mib, 2500 * Mib], _streamer.Skips); // 시작 위치가 앞선 진행량
        Assert.All(_streamer.Calls, c => Assert.Equal(3904, c.MaxStreamMib)); // 같은 창을 끝냄
        Assert.Equal((3904L, HotMib), p.PartialInfo("g"));
    }

    [Fact]
    public void ACancelledWindowIsReadFromTheStartWhenItsReadFrontWentColdOrCannotBeChecked()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000);
        (_streamer.ReadMib, _streamer.Complete) = (2000, false);
        _doneProbe = new ProbeResult(8, 8, 5.0); // 식음
        Assert.False(p.Supplement(g, CancellationToken.None));
        Assert.False(p.Supplement(g, CancellationToken.None));

        _doneProbe = null; // 확인할 수 없음
        _now += TimeSpan.FromMinutes(10); // 진전 없이 끊긴 두 번째 시도는 재시도 기한까지 다시 읽지 않음
        Assert.False(p.Supplement(g, CancellationToken.None));

        Assert.Equal([0L, 0L, 0L], _streamer.Skips); // 매번 처음부터 (진행을 거짓으로 세지 않음)
    }

    [Fact]
    public void AWindowThatNoLongerFitsTheBudgetIsStillContinuedFromWhereItStoppedAndOnlyTheTotalIsLimited()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000); // 창 3904
        _doneProbe = new ProbeResult(8, 0, 0.3);
        (_streamer.ReadMib, _streamer.Complete) = (2000, false);
        Assert.False(p.Supplement(g, CancellationToken.None));
        _avail = 4096 + 3000 + Prewarmer.FinalShrinkHeadroomMib; // 예산이 3000 으로 줄어 옛 창을 끝낼 수 없음: 읽은 2000 다음부터 3000 까지만
        (_streamer.ReadMib, _streamer.Complete) = (null, true);

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal([0L, 2000 * Mib], _streamer.Skips);
        Assert.Equal(3904, _streamer.Calls[^1].MaxStreamMib);
    }

    [Fact]
    public void ACancelledFullHotSetReadContinuesWithoutGapFillingAndEndsLikeANormalSupplement()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 20000); // 핫 집합 8000 이 통째로 들어감
        (_doneProbe, _streamer.ScheduleMib) = (new ProbeResult(8, 0, 0.3), HotMib);
        (_streamer.ReadMib, _streamer.Complete) = (3000, false);
        Assert.False(p.Supplement(g, CancellationToken.None)); // 3000 읽고 끊김
        (_streamer.ReadMib, _streamer.Complete) = (5000, true);

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal([0L, 3000 * Mib], _streamer.Skips); // 끊긴 위치에서 이어 읽음
        Assert.Equal((HotMib, 0L), ((long)_streamer.Calls[1].MaxStreamMib, _streamer.Calls[1].MaxBytes)); // 이어 읽을 때는 틈 메우기 없이 전체 크기의 같은 스케줄
        Assert.False(p.SupplementPending("g")); // 끝나면 평소처럼 부분 상태를 지움
    }

    [Fact]
    public void AFullHotSetCancelledAfterTheWholeListWasReadIsFinishedInsteadOfKeptForAnEmptyTail()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 20000);
        (_doneProbe, _streamer.ScheduleMib) = (new ProbeResult(8, 0, 0.3), HotMib);
        (_streamer.ReadMib, _streamer.Complete) = (HotMib, false); // 목록 끝까지 읽은 뒤 (갱신 읽기 도중) 취소

        Assert.False(p.Supplement(g, CancellationToken.None));

        Assert.False(p.SupplementPending("g"));
    }

    [Fact]
    public void ACancelAfterTheWholeWindowWasReadFinishesTheWindowSoALargerBudgetStartsAFreshOne()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000); // 창 3904
        _doneProbe = new ProbeResult(8, 0, 0.3);
        (_streamer.ReadMib, _streamer.Complete) = (3904, false); // 창 끝까지 읽은 뒤 취소
        Assert.False(p.Supplement(g, CancellationToken.None));
        Assert.Equal((3904L, HotMib), p.PartialInfo("g"));
        _avail = 4096 + 5000 + Prewarmer.FinalShrinkHeadroomMib; // 예산이 커짐
        (_streamer.ReadMib, _streamer.Complete) = (null, true);

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal([0L, 0L], _streamer.Skips); // 옛 창의 빈 꼬리를 이어 읽지 않음
        Assert.Equal(5000, _streamer.Calls[^1].MaxStreamMib);
    }

    [Fact]
    public void AResumedWindowWithNoProgressWaitsThenStartsFresh()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000);
        p.SetAuto(AutoSettings.Default with { RewarmMinutes = 1 });
        _doneProbe = new ProbeResult(8, 0, 0.3);
        (_streamer.ReadMib, _streamer.Complete) = (2000, false);
        Assert.False(p.Supplement(g, CancellationToken.None)); // 위치 2000 저장
        (_streamer.ReadMib, _streamer.Complete) = (0, true); // 남은 구간이 없어 0 바이트

        Assert.True(p.Supplement(g, CancellationToken.None)); // 수락 바이트가 늘지 않아 재시도 기한을 둠
        Assert.True(p.SupplementPending("g"));
        _now += TimeSpan.FromMinutes(1);
        _streamer.ReadMib = null;
        Assert.True(p.Supplement(g, CancellationToken.None)); // 기한 뒤에는 저장한 이어 읽기 위치를 버리고 처음부터

        Assert.Equal([0L, 2000 * Mib, 0L], _streamer.Skips); // 위치 기억은 지워짐
    }

    [Fact]
    public void AReadWithErrorsDoesNotKeepAResumePosition()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000);
        _doneProbe = new ProbeResult(8, 0, 0.3); // 앞부분이 따뜻해도
        (_streamer.ReadMib, _streamer.Complete, _streamer.ErrorCount) = (2000, false, 2);
        Assert.False(p.Supplement(g, CancellationToken.None));
        (_streamer.ErrorCount, _streamer.ReadMib, _streamer.Complete) = (0, null, true);

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal([0L, 0L], _streamer.Skips); // 연속 완료를 보장 못 하므로 처음부터
    }

    [Fact]
    public void SetGamesDropsTheResumePositionOfARemovedOrChangedGameButKeepsAnUnchangedOne()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000);
        _doneProbe = new ProbeResult(8, 0, 0.3);
        (_streamer.ReadMib, _streamer.Complete) = (2000, false);
        Assert.False(p.Supplement(g, CancellationToken.None)); // 위치 2000

        p.SetGames([g]); // 같은 설정
        _streamer.ReadMib = 500;
        Assert.False(p.Supplement(g, CancellationToken.None)); // 2000 에서 이어 읽고 위치 2500

        GameSettings changed = g with { MaxStreamMib = 2048 };
        p.SetGames([changed]); // 설정이 바뀜
        Assert.False(p.Supplement(changed, CancellationToken.None)); // 처음부터, 위치 500

        p.SetGames([]); // 게임이 빠짐
        p.SetGames([changed]);
        Assert.False(p.Supplement(changed, CancellationToken.None));

        Assert.Equal([0L, 2000 * Mib, 0L, 0L], _streamer.Skips);
    }

    [Fact]
    public void ANormalPrewarmThatReplacesThePartialStateClearsTheResumePosition()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000);
        _doneProbe = new ProbeResult(8, 0, 0.3);
        (_streamer.ReadMib, _streamer.Complete) = (2000, false);
        Assert.False(p.Supplement(g, CancellationToken.None)); // 위치 2000
        (_streamer.ReadMib, _streamer.Complete) = (null, true);
        Assert.True(p.Run(g, "test", ignoreCooldown: true).Ran); // 일반 예열이 부분 상태를 새로 정함
        _avail = 4096 + 5000 + Prewarmer.FinalShrinkHeadroomMib; // 다음 보충이 읽을 구간이 생김
        (_streamer.ReadMib, _streamer.Complete) = (500, false);
        _streamer.Skips.Clear();

        Assert.False(p.Supplement(g, CancellationToken.None));

        Assert.Equal([0L], _streamer.Skips); // 옛 위치 (2000) 를 쓰지 않음
    }

    [Fact]
    public void TailDropsTheLeadingBytesAndCutsTheOpThatStraddlesThem()
    {
        List<ReadOp> ops = [new("a", 0, 100), new("b", 10, 50)];

        Assert.Equal(ops, PrefetchStreamer.Tail(ops, 0));
        Assert.Equal([new ReadOp("a", 30, 70), new ReadOp("b", 10, 50)], PrefetchStreamer.Tail(ops, 30));
        Assert.Equal([new ReadOp("b", 30, 30)], PrefetchStreamer.Tail(ops, 120));
        Assert.Empty(PrefetchStreamer.Tail(ops, 150));
    }

    [Fact]
    public void WithNothingNewToReadItWaitsAndTheMemoryPartialsColdFrontIsLeftToTheRewarmCheck()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000);
        Assert.True(p.Supplement(g, CancellationToken.None)); // 3904 까지 읽음
        _streamer.Calls.Clear();
        _probe = new ProbeResult(8, 8, 5.0); // 식었어도

        Assert.False(p.Supplement(g, CancellationToken.None)); // 더 들어갈 구간이 없음

        Assert.Empty(_streamer.Calls);
    }

    [Fact]
    public void AReadFrontThatWentColdIsReadAgainFromTheFrontEvenWithNothingNew()
    {
        GameSettings g = Game();
        _avail = 6000;
        Prewarmer p = Make(g);
        p.SetAuto(AutoSettings.Default with { StartupWarmMaxMib = 1000 });
        Assert.True(Assert.Single(p.RunServiceStart()).Ran); // 시작 상한으로 1000 MiB 만 읽음
        _avail = 8000 + Prewarmer.FinalShrinkHeadroomMib;
        Assert.True(p.Supplement(g, CancellationToken.None)); // 3904 까지 읽음
        _streamer.Calls.Clear();

        Assert.False(p.Supplement(g, CancellationToken.None)); // 새로 들어갈 구간이 없고 앞부분은 따뜻함
        Assert.Empty(_streamer.Calls);

        _probe = new ProbeResult(8, 8, 5.0); // 읽은 앞부분이 식음
        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal(3904, Assert.Single(_streamer.Calls).MaxStreamMib); // 앞부분부터 다시
    }

    [Fact]
    public void AHotSetThatFitsIsStillReadWholeAndClearsThePartialState()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 20000);
        (_streamer.ReadMib, _streamer.ScheduleMib, _streamer.RequestedMib) = (HotMib, HotMib, HotMib);

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal(g.MaxStreamMib, Assert.Single(_streamer.Calls).MaxStreamMib); // 줄이지 않은 설정 그대로
        Assert.False(p.SupplementPending("g"));
    }

    [Fact]
    public void AFullReadWithAShortRequestListCompletesAndClearsThePartialState()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 20000);
        (_streamer.ReadBytes, _streamer.ScheduleMib, _streamer.RequestedMib, _streamer.ErrorCount) = (1158 * Mib + 62 * Mib / 100, 2464, 2464, 0);

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal(g.MaxStreamMib, Assert.Single(_streamer.Calls).MaxStreamMib);
        Assert.False(p.SupplementPending("g"));
        Assert.Equal((HotMib, HotMib), ((long)Status()["warmed_mib"]!, (long)Status()["hot_mib"]!));
    }

    [Fact]
    public void ASupplementThatHitsTheMemoryLimitFinishesAtTheRoomRecordsItAndTheNextOneContinuesFromThere()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000); // 창 3904 (읽은 1904)
        _streamer.ReadMib = 3000;
        _streamer.OnProgress = progress =>
        {
            _avail = 4096 + 3000; // 읽는 도중 가용이 줄어 들어가는 범위가 3000
            progress(3000 * Mib, 3904 * Mib); // 읽은 양이 이미 들어가는 범위 이상: 취소하지 않고 마무리
        };

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal((3000L, HotMib), p.PartialInfo("g")); // 읽은 데까지 기록
        Assert.Equal((3000L, HotMib), ((long)Status()["warmed_mib"]!, (long)Status()["hot_mib"]!));
        Assert.Contains(_log.Lines, l => l.Contains("g: supplement prewarm read the first 3000.00 MiB of 8000 MiB, the rest does not fit in memory (available 7096 MiB, reserve 4096 MiB)", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("supplement prewarm cancelled", StringComparison.Ordinal) || l.Contains("supplement prewarm deferred", StringComparison.Ordinal));
        _streamer.OnProgress = null;
        _streamer.ReadMib = null;
        _doneProbe = new ProbeResult(8, 0, 0.3);
        _avail = 4096 + 3904 + Prewarmer.FinalShrinkHeadroomMib; // 메모리가 회복됨

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal(3000 * Mib, _streamer.Skips[^1]); // 읽은 곳 다음부터 이어 읽음 (앞부분을 다시 읽지 않음)
        Assert.Equal(3904, _streamer.Calls[^1].MaxStreamMib);
    }

    [Fact]
    public void ASupplementWhoseRangeIsNotLargerThanWhatWasReadDoesNotReadTheDisk()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 1500); // 읽은 1904 보다 들어가는 범위 (1500) 가 작음
        int probes = _doneProbeCalls;

        Assert.False(p.Supplement(g, CancellationToken.None));

        Assert.Empty(_streamer.Calls); // 읽기 호출 0 회
        Assert.Equal(probes, _doneProbeCalls); // 표본 읽기도 하지 않음
        Assert.Equal((1904L, HotMib), p.PartialInfo("g")); // 기록은 그대로
    }

    [Fact]
    public void AResumedWindowLargerThanTheBudgetStopsAtTheBudgetWithoutReadingTheFrontAgain()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmed(g, 8000); // 창 3904
        _doneProbe = new ProbeResult(8, 0, 0.3);
        (_streamer.ReadMib, _streamer.Complete) = (2000, false);
        Assert.False(p.Supplement(g, CancellationToken.None)); // 이어 읽기 위치 (3904, 2000)
        _avail = 4096 + 3000 + Prewarmer.FinalShrinkHeadroomMib; // 예산이 3000 으로 줄어 창 (3904) 보다 작아짐
        (_streamer.ReadMib, _streamer.Complete) = (1000, true);
        _streamer.OnProgress = progress => progress(1000 * Mib, 1904 * Mib); // 읽은 곳 (2000) + 1000 = 예산 3000 에서 마무리해야 함 (메모리는 넉넉)

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal(2000 * Mib, _streamer.Skips[^1]);
        Assert.Equal((3000L, HotMib), p.PartialInfo("g"));
        Assert.Contains(_log.Lines, l => l.Contains("supplement prewarm read the first 3000.00 MiB of 8000 MiB, the rest is left for later, the budget was reached", StringComparison.Ordinal));
    }

    [Fact]
    public void AGapFillingFullPathSupplementThatHitsTheLimitKeepsOnlyWhatIsCertainAndLeavesNoResumePoint()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 20000); // 시작 상한 1024 MiB, 전체가 들어가는 경로
        _streamer.ReadSetMib = HotMib;
        _streamer.ScheduleMib = HotMib;
        _streamer.GapMib = 200; // 이 계획은 틈을 200 MiB 메움: 읽은 곳이 목록 앞쪽과 같다고 보장할 수 없음
        _streamer.ReadMib = 3904;
        _streamer.OnProgress = progress =>
        {
            _avail = 8000;
            progress(3904 * Mib, HotMib * Mib);
        };

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Single(_streamer.Calls); // 취소하지 않고 버리지도 않음
        Assert.True(_streamer.Calls[0].MaxBytes > 0); // main 과 같이 틈을 메우는 계획으로 읽음
        Assert.Equal((3704L, HotMib), p.PartialInfo("g")); // 읽은 3904 에서 틈 200 을 뺀 만큼만 확실하다고 기록
        Assert.DoesNotContain(_log.Lines, l => l.Contains("supplement prewarm cancelled", StringComparison.Ordinal));
        _streamer.OnProgress = null;
        (_streamer.ReadMib, _streamer.GapMib) = (null, 0);
        _doneProbe = new ProbeResult(8, 0, 0.3);
        _avail = 20000;

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal(0, _streamer.Skips[^1]); // 이어 읽을 위치는 남기지 않았으므로 처음부터 (앞부분은 캐시에 있어 빠르게 지나감)
    }

    [Fact]
    public void ASupplementReadsTheSamePlanAsBeforeWhenNothingHitsTheLimit()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 20000);
        _streamer.ReadSetMib = HotMib;
        _streamer.ScheduleMib = HotMib;
        _streamer.GapMib = 150; // 틈을 메우는 계획

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.True(_streamer.Calls[0].MaxBytes > 0); // 틈 메우기 예산
        Assert.Equal(g.MaxStreamMib, _streamer.Calls[0].MaxStreamMib); // 같은 범위
        Assert.False(_streamer.PartialArgs[^1]);
        Assert.Equal(0, _streamer.Skips[0]);
        Assert.False(p.SupplementPending("g")); // 끝까지 읽어 완료
    }

    [Fact]
    public void AMemoryStopMixedWithErrorsIsStillReadAgainOnceAsAWindowAndNotAThirdTime()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 20000);
        _streamer.ReadSetMib = HotMib;
        _streamer.ScheduleMib = HotMib;
        _streamer.ErrorCount = 1; // 오류가 섞여 읽은 곳을 앞쪽으로 보장할 수 없음: 마무리하지 않고 기존 메모리 취소
        _streamer.ReadMib = 1100;
        p.StreamEnded += (_, _) => _avail = 8000; // 멈춘 뒤 다시 읽기 직전의 가용
        _streamer.OnProgress = progress =>
        {
            if (_streamer.Calls.Count == 1)
            {
                _avail = 4096 + 1000; // 들어가는 범위 1000 <= 읽은 1100: 한도
                progress(1100 * Mib, HotMib * Mib);
            }
            else
            {
                _streamer.ErrorCount = 0;
                _streamer.ReadMib = null; // 다시 읽는 창은 끝까지 읽음
            }
        };

        p.Supplement(g, CancellationToken.None);

        Assert.Equal(2, _streamer.Calls.Count);
        Assert.Single(_log.Lines, l => l.Contains("supplement prewarm stopped by memory before the full list was read; reading the first 3648 MiB of 8000 MiB instead", StringComparison.Ordinal));
        Assert.Equal((3648L, HotMib), ((long)Status()["warmed_mib"]!, (long)Status()["hot_mib"]!)); // 창으로 다시 읽은 양을 기록
    }

    [Theory]
    [InlineData(true, 1)] // 계기 없는 보충은 두 번째 스트림을 시작하지 않음
    [InlineData(false, 2)] // 계기 있는 읽기는 상한과 무관
    public void AnIdleSupplementChecksTheDailyLimitAgainBeforeTheSecondStreamAfterAMemoryStop(bool idle, int streams)
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 20000);
        _streamer.ReadSetMib = HotMib;
        _streamer.ScheduleMib = HotMib;
        _streamer.ErrorCount = 1;
        _streamer.ReadMib = 1100;
        p.StreamEnded += (_, _) =>
        {
            _avail = 8000;
            p.DiskReads.Add(g.OriginRoot, ReadPurpose.Idle, 100L << 30, g.Name); // 첫 스트림이 끝난 뒤 하루 상한을 넘음
        };
        _streamer.OnProgress = progress =>
        {
            if (_streamer.Calls.Count == 1)
            {
                _avail = 4096 + 1000;
                progress(1100 * Mib, HotMib * Mib);
            }
            else
            {
                _streamer.ErrorCount = 0;
                _streamer.ReadMib = null;
            }
        };

        using (idle ? DiskReadLedger.Scope(ReadPurpose.Idle) : null)
        {
            p.Supplement(g, CancellationToken.None);
        }

        Assert.Equal(streams, _streamer.Calls.Count);
    }

    [Fact]
    public void TheSecondWindowOfAnIdleSupplementGetsWhatIsLeftOfTheDailyLimit()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 20000);
        p.SetAuto(AutoSettings.Default with { StartupWarmMaxMib = 1024, RewarmMinutes = 5, IdleReadGibPerDay = 20 });
        _streamer.ReadSetMib = HotMib;
        _streamer.ScheduleMib = HotMib;
        _streamer.ErrorCount = 1;
        _streamer.ReadMib = 1100;
        p.StreamEnded += (_, _) =>
        {
            _avail = 8000;
            p.DiskReads.Add(g.OriginRoot, ReadPurpose.Idle, (20L << 30) - (2000 * Mib), g.Name); // 첫 스트림이 끝난 뒤 하루 상한이 2000 MiB 남음
        };
        _streamer.OnProgress = progress =>
        {
            if (_streamer.Calls.Count == 1)
            {
                _avail = 4096 + 1000;
                progress(1100 * Mib, HotMib * Mib);
            }
            else
            {
                _streamer.ErrorCount = 0;
                _streamer.ReadMib = null;
            }
        };

        using (DiskReadLedger.Scope(ReadPurpose.Idle))
        {
            p.Supplement(g, CancellationToken.None);
        }

        Assert.Equal(2, _streamer.Calls.Count);
        Assert.True(_streamer.Calls[1].MaxStreamMib <= 2000); // 메모리가 허용하는 창 (3648) 이 아니라 남은 양까지만
    }

    [Fact]
    public void AGameStartingRightAfterAnErrorMixedMemoryStopKeepsItFromBeingReadAgain()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 20000);
        _streamer.ReadSetMib = HotMib;
        _streamer.ScheduleMib = HotMib;
        (_streamer.ErrorCount, _streamer.ReadMib) = (1, 1100);
        p.StreamEnded += (_, _) => _gameRunning = true; // 멈춘 직후, 다시 읽기 전에 게임이 뜸
        _streamer.OnProgress = progress =>
        {
            _avail = 4096 + 1000;
            progress(1100 * Mib, HotMib * Mib);
        };

        Assert.False(p.Supplement(g, CancellationToken.None));

        Assert.Single(_streamer.Calls);
        Assert.DoesNotContain(_log.Lines, l => l.Contains("before the full list was read", StringComparison.Ordinal));
    }

    [Fact]
    public void AnErrorMixedMemoryStopHoldsTheSupplementRetryForTwoMinutes()
    {
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 20000);
        _streamer.ReadSetMib = HotMib;
        _streamer.ScheduleMib = HotMib;
        (_streamer.ErrorCount, _streamer.ReadMib) = (1, 1100);
        _streamer.OnProgress = progress =>
        {
            _avail = 4096 + 100; // 들어가는 범위 100 < 256: 되돌릴 창도 없음
            progress(1100 * Mib, HotMib * Mib);
        };
        Assert.False(p.Supplement(g, CancellationToken.None));
        int calls = _streamer.Calls.Count;
        (_streamer.ErrorCount, _streamer.OnProgress, _streamer.ReadMib) = (0, null, null);
        _avail = 20000;
        _now += Prewarmer.MemoryRetryFloor - TimeSpan.FromSeconds(1);

        Assert.False(p.Supplement(g, CancellationToken.None)); // 메모리로 멈춘 지 2 분 안
        Assert.Equal(calls, _streamer.Calls.Count);
        _now += TimeSpan.FromSeconds(2);
        _doneProbe = new ProbeResult(8, 0, 0.3);

        Assert.True(p.Supplement(g, CancellationToken.None)); // 하한이 지나면 다시 읽음
        Assert.True(_streamer.Calls.Count > calls);
    }

    // 실제 로그 (2026-11-29): 몫 12301 MiB, 계획 창 4546 MiB, 창 목록 4136 MiB. 가용 메모리는 줄지 않았는데 재확인이 하한을 한 번 더 적용해 2068 MiB 만 읽었음.
    [Fact]
    public void AFootprintGamesSupplementReadsThePlannedWindowWhenMemoryDidNotFall()
    {
        _listMib = 16339;
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 13188);
        p.Footprint = _ => (12301, 3);
        _streamer.ReadSetMib = 4136; // 창 4546 에서 캐시 없이 읽는 파일을 뺀 목록
        _streamer.ScheduleMib = 4136;
        _streamer.RequestedMib = 4136;

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal(4546, Assert.Single(_streamer.Calls).MaxStreamMib); // 계획이 하한으로 정한 창 그대로
        Assert.DoesNotContain(_log.Lines, l => l.Contains("fell after planning", StringComparison.Ordinal));
    }

    [Fact]
    public void AFootprintGamesSupplementStillShrinksTheWindowWhenMemoryReallyFellAfterPlanning()
    {
        _listMib = 16339;
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 13188);
        p.Footprint = _ => (12301, 3);
        _streamer.ReadSetMib = 4136;
        _streamer.ScheduleMib = 4136;
        _streamer.RequestedMib = 4136;
        _streamer.OnReadSet = () => _avail = 9000 + Prewarmer.FinalShrinkHeadroomMib; // 계획 뒤 가용이 4000 MiB 넘게 줄어듦

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.True(Assert.Single(_streamer.Calls).MaxStreamMib < 4546);
        Assert.Contains(_log.Lines, l => l.Contains("supplement memory budget fell after planning", StringComparison.Ordinal));
    }

    // 가용이 줄었을 때 재확인 상한 (계획의 목록 크기로 구한 몫 하한 적용값) 이 창이 됨: 읽기 목록 크기 (4136) 로 하한을 다시 구하면 그 절반 (2068) 으로 더 줄어듦.
    [Theory]
    [InlineData(9000)]
    [InlineData(12000)]
    public void AFootprintGamesShrunkWindowIsTheRecheckCapNotHalfTheReadList(int windowAvailableMib)
    {
        _listMib = 16339;
        GameSettings g = Game();
        Prewarmer p = PartiallyWarmedAtServiceCap(g, 13188);
        p.Footprint = _ => (12301, 3);
        _streamer.ReadSetMib = 4136;
        _streamer.ScheduleMib = 4136;
        _streamer.RequestedMib = 4136;
        _streamer.OnReadSet = () => _avail = windowAvailableMib + Prewarmer.FinalShrinkHeadroomMib;
        long expected = Prewarmer.PartialCapMib(g, 16339, windowAvailableMib, 99999, long.MaxValue, 12301)!.Value; // 계획과 같은 식 (목록 크기가 아니라 계획의 목록 크기)

        Assert.True(p.Supplement(g, CancellationToken.None));

        Assert.Equal(expected, Assert.Single(_streamer.Calls).MaxStreamMib);
        Assert.True(expected > 4136 / 2);
    }
}
