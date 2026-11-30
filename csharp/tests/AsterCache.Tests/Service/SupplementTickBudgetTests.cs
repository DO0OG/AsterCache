using AsterCache.Core.Settings;
using AsterCache.Prefetch;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 보충 예열 틱이 같은 입력의 예산 계산 (WarmBudget) 을 게임마다 되풀이하지 않고, 결정 (어떤 게임이 얼마를 읽는지) 은 게임마다 따로 계산한 것과 같은가.
public sealed class SupplementTickBudgetTests : IDisposable
{
    private const long Mib = 1L << 20;
    private const int GameCount = 17;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aster_supptick_" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private int _observedCalls;
    private int _readCalls;
    private Func<GameSettings, bool> _running = _ => false;

    public SupplementTickBudgetTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Streamer : IGameStreamer
    {
        public List<(string Game, int MaxStreamMib)> Seen { get; } = [];

        public StreamStats Stream(GameSettings game) => throw new NotSupportedException();

        public (StreamStats Stats, bool Complete) Stream(GameSettings game, CancellationToken stop, Action<long, long>? progress)
        {
            Seen.Add((game.Name, game.MaxStreamMib));
            long mib = Math.Min(100L, game.MaxStreamMib);
            return (new StreamStats(mib * Mib, 1, 0, 0.01, RequestedBytes: mib * Mib), !stop.IsCancellationRequested);
        }
    }

    private static readonly AutoSettings NoRewarm = AutoSettings.Default with { Enabled = false };

    // 핫 집합 100 MiB 중 40 MiB 만 읽은 게임 17개 (상태 파일로 되살린 보충 대기 상태). 물리 RAM 2 GiB 라 캐시 예산 (1 GiB) 에는 열 개 남짓만 들어갑니다.
    private (Prewarmer Prewarmer, Streamer Streamer, GameSettings[] Games) Make(string name)
    {
        GameSettings[] games = [.. Enumerable.Range(0, GameCount).Select(i => Games.Make("g" + i, $"g{i}.exe"))];
        string at = (_now - TimeSpan.FromMinutes(10)).ToString("O");
        string status = "{\"games\":{" + string.Join(",", games.Select(g => $"\"{g.Name}\":{{\"at\":\"{at}\",\"result\":\"ok\",\"last_ok_at\":\"{at}\",\"bytes\":41943040,\"warmed_mib\":40,\"hot_mib\":100,\"sparse_out\":false}}")) + "}}";
        string path = Path.Combine(_dir, name + ".json");
        File.WriteAllText(path, status);
        var streamer = new Streamer();
        var p = new Prewarmer(games, streamer, new PrewarmEnv
        {
            AvailableRamMib = () => 16000,
            GameRunning = g => _running(g),
            GameReadBytes = _ =>
            {
                _readCalls++;
                return null;
            },
            PhysicalRamBytes = () => 2L << 30,
            UptimeMs = () => 3_600_000,
            ZoneBytes = g => Math.Min(100, g.MaxStreamMib) * Mib,
            ObservedBytes = g =>
            {
                _observedCalls++;
                return Math.Min(100, g.MaxStreamMib) * Mib;
            },
            TraceExists = _ => true,
            DiskBytesPerSecond = _ => 0,
        }, new ListLog(), path, () => _now)
        {
            WarmRank = list => list,
        };
        Assert.All(games, g => Assert.True(p.SupplementPending(g.Name)));
        return (p, streamer, games);
    }

    [Fact]
    public void OneTickComputesTheBudgetOnceForAllPendingGames()
    {
        (Prewarmer p, _, _) = Make("once");
        _observedCalls = 0;

        p.Tick(NoRewarm); // 유휴를 막 보기 시작한 틱: 게임 17개가 모두 예산과 유휴 판정까지만 감

        Assert.Equal(GameCount, _observedCalls); // 후보 17개를 한 번씩, 게임마다 계산하면 17 x 17
    }

    [Fact]
    public void ABudgetChecksAnotherRunningGameOnTheDriveOnce()
    {
        (Prewarmer p, _, _) = Make("running");
        _running = g => g.Name == "g16"; // 같은 디스크의 다른 게임 하나가 실행 중
        _readCalls = 0;

        _ = p.WarmBudget();

        Assert.Equal(1, _readCalls); // 후보 16개가 각자 같은 게임의 읽기 카운터를 조회하지 않음
    }

    [Fact]
    public void TickDecisionsMatchComputingTheBudgetPerGame()
    {
        (Prewarmer shared, Streamer sharedStreamer, GameSettings[] games) = Make("shared");
        (Prewarmer single, Streamer singleStreamer, _) = Make("single");
        sharedStreamer.Seen.Clear();
        singleStreamer.Seen.Clear();

        for (int tick = 0; tick < 4; tick++)
        {
            shared.Tick(NoRewarm);
            foreach (GameSettings g in games.Where(x => single.SupplementPending(x.Name)))
            {
                single.SupplementWhenIdle(g, CancellationToken.None); // 게임마다 따로 계산하는 공개 경로
            }

            _now += TimeSpan.FromSeconds(30);
        }

        Assert.NotEmpty(sharedStreamer.Seen); // 읽은 게임이 있고 (60 초 유휴 뒤), 예산 때문에 건너뛴 게임도 있음
        Assert.True(sharedStreamer.Seen.Count < GameCount);
        Assert.Equal([.. singleStreamer.Seen.Order()], [.. sharedStreamer.Seen.Order()]);
        Assert.Equal(games.Select(g => single.SupplementPending(g.Name)), games.Select(g => shared.SupplementPending(g.Name)));
    }
}
