using System.Collections;
using System.Reflection;
using AsterCache.Core.Plan.Orbit;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Prefetch;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

public sealed class OrbitRuntimeTests : IDisposable
{
    private const long Segment = 64L << 20;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aster_orbit_runtime_" + Guid.NewGuid().ToString("N"));
    private readonly GameSettings _game;
    private readonly List<ReadOp> _ops;
    private readonly List<ReadOp> _tail;

    public OrbitRuntimeTests()
    {
        Directory.CreateDirectory(_dir);
        _game = new GameSettings("foo", ["foo.exe"], Path.Combine(_dir, "foo.prefetch.json"), Path.Combine(_dir, "foo.plan.json"),
            @"D:\Games\Foo", [@"D:\Games"], "GAMES", 60);
        _ops =
        [
            new ReadOp(@"D:\Games\Foo\head.bin", 0, Segment),
            new ReadOp(@"D:\Games\Foo\a.bin", 0, Segment),
            new ReadOp(@"D:\Games\Foo\b.bin", 0, Segment),
        ];
        _tail = _ops.Skip(1).ToList();
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private string ModePath => Path.Combine(_dir, OrbitRuntime.ModeFileName);

    private static DeviceFit Fit() => new(10, 100, 19, 19, new DeviceEnvelope(0.5, 2, 0.5, 2, OrbitEnvelope.Version));

    private OrbitModelSnapshot Snapshot(double? lambdaLow = 0.01, IReadOnlyList<OrbitEpisode>? episodes = null) =>
        new(episodes ?? [new OrbitEpisode([new OrbitBlock(_tail[0].Path, 0), new OrbitBlock(_tail[1].Path, 0)], 0.4, 0.6, 0.8, 100)],
            lambdaLow, 0.02, 0.03, 5, 0);

    private OrbitRuntime Runtime(string? mode = null, DeviceFit? fit = null, OrbitModelSnapshot? snapshot = null,
        Func<Orbit3Input, CancellationToken, Orbit3Decision>? decide = null,
        Func<GameSettings, CancellationToken, OrbitModelSnapshot>? load = null, bool noDevice = false)
    {
        if (mode is not null)
        {
            OrbitRuntime.WriteMode(ModePath, mode);
        }

        return new OrbitRuntime(_dir, null, device: _ => noDevice ? null : fit ?? Fit(), headBytes: _ => Segment,
            loadModel: load ?? ((_, _) => snapshot ?? Snapshot()), decide: decide ?? ((_, _) => new Orbit3Decision([1, 0], "safe_gain", 1, 1, 2, 1)));
    }

    [Fact]
    public void MissingModeDefaultsToActiveAndMalformedModeUsesShadow()
    {
        OrbitRuntime runtime = Runtime();

        Assert.Equal("active", runtime.Mode);
        File.WriteAllText(ModePath, "{broken");
        Assert.Equal("shadow", runtime.Mode);
    }

    [Fact]
    public void ForcedCandidateUsesTheFixedLambdaOnlyWhenTheHazardIsMissingOrHasNoEvents()
    {
        OrbitRuntime.ForcedCandidate noHazard = Runtime(snapshot: Snapshot(lambdaLow: null)).ForceCandidate(_game, _ops, 2.0);
        OrbitRuntime.ForcedCandidate noEvents = Runtime(snapshot: new OrbitModelSnapshot(Snapshot().Episodes, 0, 0, 0.03, 5, 0)).ForceCandidate(_game, _ops, 2.0);
        OrbitRuntime.ForcedCandidate measured = Runtime(snapshot: Snapshot()).ForceCandidate(_game, _ops, 2.0);

        Assert.NotNull(noHazard.Ops);
        Assert.Equal("bench_override", noHazard.LambdaSource);
        Assert.Equal(2.0, noHazard.LambdaPerMin);
        Assert.NotNull(noEvents.Ops);
        Assert.Equal("bench_override", noEvents.LambdaSource);
        Assert.NotNull(measured.Ops);
        Assert.Equal("model", measured.LambdaSource);
        Assert.Equal(0.02 * 60000, measured.LambdaPerMin!.Value, 6); // 모형 값은 밀리초당 -> 분당으로 환산해 기록
    }

    [Fact]
    public void ForcedCandidateStillReportsMissingDeviceOrEpisodesEvenWithTheFixedLambda()
    {
        Assert.Equal("no_device_calibration", Runtime(noDevice: true).ForceCandidate(_game, _ops, 2.0).Reason);

        OrbitRuntime.ForcedCandidate noEpisode = Runtime(snapshot: Snapshot(episodes: [])).ForceCandidate(_game, _ops, 2.0);

        Assert.Null(noEpisode.Ops);
        Assert.Equal("no_episode_model", noEpisode.Reason);
    }

    [Fact]
    public void ModeWriteDoesNotShareItsTempFileWithAnotherWriter()
    {
        using var other = new FileStream(ModePath + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None); // 다른 쓰기가 같은 이름을 잡고 있는 상태

        OrbitRuntime.WriteMode(ModePath, "off");

        Assert.Equal("off", Runtime().Mode);
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 1)]
    public void BaselineMetadataIsReadForCalibrationOnlyWhenTheHookIsEnabled(bool hook, bool enabled, int expected)
    {
        int antiCheatCalls = 0;
        int hookCalls = 0;
        var prewarmer = new Prewarmer([_game], new CapturingStreamer(), new PrewarmEnv
        {
            AvailableRamMib = () => 16000,
            GameRunning = _ => false,
            ZoneBytes = _ => 2L << 20,
            TraceExists = _ => true,
            AntiCheatOf = _ =>
            {
                antiCheatCalls++;
                return null;
            },
            DeviceCalibration = hook ? (_, _, _, _, _, _) => hookCalls++ : null,
            DeviceCalibrationEnabled = enabled ? null : () => false,
        }, new ListLog());

        _ = prewarmer.Run(_game, "test");

        Assert.Equal(expected, antiCheatCalls);
        Assert.Equal(expected, hookCalls);
    }

    [Fact]
    public void OrbitModelSidecarIsNotEnumeratedAsAPlan()
    {
        string plan = Path.Combine(_dir, "foo.plan.json");
        File.WriteAllText(plan, "{}");
        File.WriteAllText(Path.Combine(_dir, "foo.orbit.json"), "{}");

        Assert.Equal(new[] { plan }, Directory.EnumerateFiles(_dir, "*.plan.json"));
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("memory_partial", false)]
    [InlineData("resume", false)]
    public void PrewarmerAllowsReorderOnlyWithoutPendingPartialState(string state, bool expected)
    {
        var streamer = new CapturingStreamer();
        var prewarmer = MakePrewarmer(streamer);
        if (state == "memory_partial")
        {
            SetDictionary(prewarmer, "_partial", _game.Name, (1L, 2L));
            SetDictionary(prewarmer, "_memoryPartial", _game.Name, (1L, 2L));
        }
        else if (state == "resume")
        {
            SetDictionary(prewarmer, "_resume", _game.Name, (2L, 1L << 20));
        }

        _ = prewarmer.Run(_game, "test");

        Assert.Equal(expected, Assert.Single(streamer.AllowReorder));
    }

    private Prewarmer MakePrewarmer(CapturingStreamer streamer) => new([_game], streamer, new PrewarmEnv
    {
        AvailableRamMib = () => 16000,
        GameRunning = _ => false,
        ZoneBytes = _ => 2L << 20,
        TraceExists = _ => true,
    }, new ListLog());

    private static void SetDictionary(Prewarmer prewarmer, string field, string game, object value) =>
        ReadDictionary(prewarmer, field)[game] = value;

    private static IDictionary ReadDictionary(Prewarmer prewarmer, string field) =>
        (IDictionary)typeof(Prewarmer).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(prewarmer)!;

    private sealed class CapturingStreamer : IGameStreamer
    {
        public List<bool> AllowReorder { get; } = [];
        public List<long> SkipBytes { get; } = [];
        public bool Complete { get; set; } = true;
        public long BytesRead { get; set; } = 2L << 20;

        public StreamStats Stream(GameSettings game) => new(BytesRead, 1, 0, 0.01);

        public (StreamStats Stats, bool Complete) StreamPrewarmCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress,
            long maxBytes, long skipBytes, Func<bool> canIssue, bool allowReorder)
        {
            AllowReorder.Add(allowReorder);
            SkipBytes.Add(skipBytes);
            progress?.Invoke(0, Math.Max(0, ((long)game.MaxStreamMib << 20) - skipBytes));
            return (new StreamStats(BytesRead, 1, 0, 0.01), Complete && !stop.IsCancellationRequested);
        }
    }

    private static string Key(ReadOp op) => $"{op.Path}|{op.Offset}|{op.Length}";
}
