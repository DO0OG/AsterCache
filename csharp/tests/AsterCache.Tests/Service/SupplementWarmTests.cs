using AsterCache.Core.Json;
using AsterCache.Core.Settings;
using AsterCache.Prefetch;
using AsterCache.Service;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 시작 예열이 상한으로 일부만 읽은 핫 집합을 유휴 때 한 번 보충하는가 (상태 기록, 취소, 예산, 재예열 점검, 재시작).
public sealed class SupplementWarmTests : IDisposable
{
    private const long Mib = 1L << 20;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aster_supp_" + Guid.NewGuid().ToString("N"));
    private readonly ListLog _log = new();
    private readonly CapStreamer _streamer = new();
    private DateTimeOffset _now = new(2026, 11, 4, 12, 0, 0, TimeSpan.Zero);
    private bool _running;
    private double? _disk = 0;
    private long _avail = 16000;
    private long _zoneMib = 100;
    private ProbeResult? _probe;
    private int _probeCalls;

    public SupplementWarmTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private string StatusPath => Path.Combine(_dir, "prewarm_status.json");

    private sealed class CapStreamer : IGameStreamer
    {
        public List<GameSettings> Seen { get; } = [];

        public Func<GameSettings, bool>? OnStream { get; set; }

        public long? ReadMib { get; set; }

        public long? RequestedMib { get; set; }

        public long ErrorCount { get; set; }

        public StreamStats Stream(GameSettings game) => throw new NotSupportedException();

        public (StreamStats Stats, bool Complete) Stream(GameSettings game, CancellationToken stop, Action<long, long>? progress)
        {
            Seen.Add(game);
            bool go = OnStream?.Invoke(game) ?? true;
            long windowMib = Math.Min(100L, game.MaxStreamMib);
            return (new StreamStats((ReadMib ?? windowMib) * Mib, 1, ErrorCount, 0.01, RequestedBytes: (RequestedMib ?? windowMib) * Mib), go && !stop.IsCancellationRequested);
        }
    }

    // 핫 집합 100 MiB, 실제 환경처럼 max_stream_mib 로 자른 값을 돌려줌.
    private Prewarmer Make(GameSettings game, string? statusPath = null)
    {
        var p = new Prewarmer([game], _streamer, new PrewarmEnv
        {
            AvailableRamMib = () => _avail,
            GameRunning = g => _running,
            ZoneBytes = g => Math.Min(_zoneMib, g.MaxStreamMib) * Mib,
            TraceExists = _ => true,
            DiskBytesPerSecond = _ => _disk,
            ProbeReadMs = _ =>
            {
                _probeCalls++;
                return _probe;
            },
        }, _log, statusPath ?? StatusPath, () => _now);
        p.SetAuto(AutoSettings.Default with { StartupWarmMaxMib = 40 });
        return p;
    }

    private static GameSettings Game() => Games.Make("g", "g.exe");

    private static readonly AutoSettings NoRewarm = AutoSettings.Default with { Enabled = false };

    // 30 초 간격 틱 n 번.
    private void Ticks(Prewarmer p, int n, AutoSettings? auto = null)
    {
        for (int i = 0; i < n; i++)
        {
            p.Tick(auto ?? NoRewarm);
            _now += TimeSpan.FromSeconds(30);
        }
    }

    private JObject Status(string game) => (JObject)((JObject)((JObject)JsonRead.ReadFile(StatusPath)!)["games"]!)[game]!;

    [Fact]
    public void StartupCapLeavesTheRestPendingAndTheStatusRecordsWarmedAndHot()
    {
        Prewarmer p = Make(Game());

        PrewarmResult r = Assert.Single(p.RunServiceStart());

        Assert.True(r.Ran);
        Assert.Equal(40, _streamer.Seen[0].MaxStreamMib); // 시작 상한으로 줄인 사본
        Assert.True(p.SupplementPending("g"));
        JObject s = Status("g");
        Assert.Equal((40L, 100L), ((long)s["warmed_mib"]!, (long)s["hot_mib"]!));
    }

    [Fact]
    public void WithoutATruncationNothingIsPending()
    {
        Prewarmer p = Make(Game());
        p.SetAuto(AutoSettings.Default with { StartupWarmMaxMib = 1024 });

        Assert.True(Assert.Single(p.RunServiceStart()).Ran);

        Assert.False(p.SupplementPending("g"));
        Assert.False(Status("g").ContainsKey("warmed_mib"));
    }

    [Fact]
    public void ColdSamplesWhileSupplementPendingRewarmOnlyThePartAlreadyRead()
    {
        Prewarmer p = Make(Game());
        p.RunServiceStart();
        _probe = new ProbeResult(8, 8, 120.0); // 표본은 cold
        AutoSettings on = AutoSettings.Default with { Enabled = true, RewarmMinutes = 10 };

        _disk = 50 << 20;
        Ticks(p, 1, on);
        _now += TimeSpan.FromMinutes(11);
        _disk = 0; // 유휴가 막 시작됨: 전체 재예열 대신 보충 대기
        Ticks(p, 1, on);

        Assert.Equal(2, _streamer.Seen.Count);
        Assert.Equal(40, _streamer.Seen[1].MaxStreamMib);
        Assert.True(p.SupplementPending("g"));
    }

    [Fact]
    public void AColdPartialIsRewarmedWhenTheNewMemoryBudgetIsTooSmallAndTheSamePartWaitsForTheRewarmInterval()
    {
        _zoneMib = 1000;
        GameSettings g = Game();
        Prewarmer p = Make(g);
        p.SetAuto(AutoSettings.Default with { StartupWarmMaxMib = 40, RewarmMinutes = 10 });
        Assert.True(Assert.Single(p.RunServiceStart()).Ran);
        _avail = 4096 + 40 + 255 + Prewarmer.FinalShrinkHeadroomMib; // 읽은 양보다 255 MiB 만 더 들어가 최소 보충 여유에 못 미칩니다.
        _probe = new ProbeResult(8, 8, 120.0);
        AutoSettings on = AutoSettings.Default with { Enabled = true, RewarmMinutes = 10 };

        _disk = 0;
        Ticks(p, 1, on);
        _now += TimeSpan.FromMinutes(11);
        Ticks(p, 1, on);

        Assert.Equal(2, _streamer.Seen.Count);
        Assert.Equal(40, _streamer.Seen[1].MaxStreamMib);

        _probe = new ProbeResult(8, 0, 0.3);
        Ticks(p, 8, on); // 재예열 간격 안에는 같은 앞부분을 다시 읽지 않습니다.
        Assert.Equal(2, _streamer.Seen.Count);
    }

    private Prewarmer StartWithColdPartial(GameSettings g)
    {
        _zoneMib = 1000;
        Prewarmer p = Make(g);
        p.SetAuto(AutoSettings.Default with { StartupWarmMaxMib = 40, RewarmMinutes = 10 });
        Assert.True(Assert.Single(p.RunServiceStart()).Ran);
        _avail = 4096 + 40 + 255 + Prewarmer.FinalShrinkHeadroomMib; // 보충은 메모리를 기다려 읽지 않음
        _probe = new ProbeResult(8, 8, 120.0);
        return p;
    }

    private static readonly AutoSettings On = AutoSettings.Default with { Enabled = true, RewarmMinutes = 10 };

    [Fact]
    public void AColdPartialIsRewarmedAtMostTwiceADayAndTheCountSurvivesAServiceRestart()
    {
        GameSettings g = Game();
        Prewarmer p = StartWithColdPartial(g);
        Ticks(p, 1, On);
        for (int i = 0; i < 2; i++)
        {
            _now += TimeSpan.FromHours(2); // 서로 2 시간 떨어져 있어 곧 다시 식는 경우가 아님
            Ticks(p, 1, On);
        }

        Assert.Equal(3, _streamer.Seen.Count);
        _now += TimeSpan.FromHours(2);
        int probesBefore = _probeCalls;
        Ticks(p, 1, On);
        Assert.Equal(3, _streamer.Seen.Count);
        Assert.Equal(probesBefore, _probeCalls); // 쉬는 동안 식은 구간의 표본도 읽지 않음
        Assert.Contains(_log.Lines, line => line.Contains("already read again 2 times in the last 24 h", StringComparison.Ordinal));

        Prewarmer second = Make(g); // 서비스를 다시 시작해도 횟수가 이어짐
        Assert.True(second.SupplementPending("g"));
        Ticks(second, 1, On);
        _now += TimeSpan.FromHours(2);
        Ticks(second, 1, On);
        Assert.Equal(3, _streamer.Seen.Count);

        _now += TimeSpan.FromHours(24); // 하루가 지나면 다시 읽음
        Ticks(second, 1, On);
        Assert.Equal(4, _streamer.Seen.Count);
    }

    [Fact]
    public void AColdPartialThatGoesColdAgainSoonAfterTheReadRestsForADayAlsoAfterARestart()
    {
        GameSettings g = Game();
        Prewarmer p = StartWithColdPartial(g);
        Ticks(p, 1, On);
        _now += TimeSpan.FromMinutes(11);
        Ticks(p, 1, On);
        Assert.Equal(2, _streamer.Seen.Count); // 한 번 다시 읽음

        _now += TimeSpan.FromMinutes(11); // 읽은 지 2 × rewarm_minutes (20 분) 안에 또 식음
        Ticks(p, 1, On);
        Assert.Equal(2, _streamer.Seen.Count);
        Assert.Contains(_log.Lines, line => line.Contains("went cold again within 20 min of the last read", StringComparison.Ordinal));
        Assert.NotNull(p.PartialRewarmPause("g"));

        Prewarmer second = Make(g);
        int probesBefore = _probeCalls;
        Ticks(second, 1, On);
        _now += TimeSpan.FromHours(6);
        Ticks(second, 1, On);
        Assert.Equal(2, _streamer.Seen.Count);
        Assert.Equal(probesBefore, _probeCalls);

        _now += TimeSpan.FromHours(24);
        Ticks(second, 1, On);
        Assert.Equal(3, _streamer.Seen.Count);
    }

    [Fact]
    public void ASetBackClockDoesNotReleaseTheDailyLimit()
    {
        GameSettings g = Game();
        Prewarmer p = StartWithColdPartial(g);
        Ticks(p, 1, On);
        for (int i = 0; i < 2; i++)
        {
            _now += TimeSpan.FromHours(2);
            Ticks(p, 1, On);
        }

        Assert.NotNull(p.PartialRewarmPause("g"));
        _now -= TimeSpan.FromHours(10);

        (DateTimeOffset until, _) = p.PartialRewarmPause("g")!.Value;
        Assert.True(until - _now <= TimeSpan.FromHours(24) && until > _now);
    }

    [Theory]
    [InlineData("game")]
    [InlineData("busy")]
    public void ColdPartialRewarmWaitsWhileTheGameRunsOrTheDriveIsBusy(string blocker)
    {
        _zoneMib = 1000;
        Prewarmer p = Make(Game());
        p.SetAuto(AutoSettings.Default with { StartupWarmMaxMib = 40, RewarmMinutes = 10 });
        Assert.True(Assert.Single(p.RunServiceStart()).Ran);
        _probe = new ProbeResult(8, 8, 120.0);
        AutoSettings on = AutoSettings.Default with { Enabled = true, RewarmMinutes = 10 };

        _disk = 50 << 20;
        Ticks(p, 1, on);
        _now += TimeSpan.FromMinutes(11);
        _running = blocker == "game";
        _disk = blocker == "busy" ? 50 << 20 : 0;
        Ticks(p, 1, on);

        Assert.Single(_streamer.Seen);
        Assert.True(p.SupplementPending("g"));
    }

    [Fact]
    public void RestartedServiceKeepsThePendingSupplementFromTheStatusFile()
    {
        Prewarmer first = Make(Game());
        first.RunServiceStart();

        Prewarmer second = Make(Game()); // 같은 상태 파일, 부팅은 하루 전

        Assert.True(second.SupplementPending("g"));
    }

    [Fact]
    public void LostStatusFileIsNotAnErrorAndNothingIsPending()
    {
        Prewarmer first = Make(Game());
        first.RunServiceStart();
        File.Delete(StatusPath);

        Prewarmer second = Make(Game());

        Assert.False(second.SupplementPending("g"));
        Ticks(second, 4);
        Assert.Single(_streamer.Seen);
    }

    [Fact]
    public void AFullRunAtTheConfiguredCapClearsThePendingSupplement()
    {
        GameSettings g = Game();
        Prewarmer p = Make(g);
        p.RunServiceStart();
        Assert.True(p.SupplementPending("g"));

        Assert.True(p.Run(g, "t", ignoreCooldown: true).Ran);

        Assert.False(p.SupplementPending("g"));
    }

}
