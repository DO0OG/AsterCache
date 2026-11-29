using AsterCache.Core.Json;
using AsterCache.Core.Plan;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 표본용 목록의 점검 사이 재사용: 입력이 같은 동안만 다시 쓰고, 바뀌면 놓치지 않고 새로 만듭니다.
public sealed class ProbeOpsReuseTests
{
    private const long Mib = 1L << 20;

    private sealed class Fixture : IDisposable
    {
        public string Dir { get; } = Directory.CreateTempSubdirectory("aster-probe-ops-").FullName;
        public string Root { get; }
        public string A { get; }
        public string B { get; }
        public GameSettings Game { get; }

        public Fixture(string name)
        {
            Root = Path.Combine(Dir, "game");
            Directory.CreateDirectory(Root);
            A = Path.Combine(Root, "a.bin");
            B = Path.Combine(Root, "b.bin");
            foreach (string f in new[] { A, B })
            {
                File.WriteAllBytes(f, new byte[8 * (int)Mib]);
            }

            string plan = Path.Combine(Dir, name + ".plan.json");
            new PlanFile(PlanFile.CurrentVersion, Root, PlanFile.SplitDrive(Root), 4096, 65536, new PlanZone(0, 2048), [], [], [], new JObject()).Save(plan);
            Game = Games.Make(name, name + ".exe") with
            {
                OriginRoot = Root,
                AllowedRoots = [Root],
                Trace = Path.Combine(Dir, name + ".prefetch.json"),
                Plan = plan,
                MaxStreamMib = 4,
                MaxStreamSet = true,
            };
            Save(new TraceEvent(A, 0, 3 * Mib), new TraceEvent(B, 0, 3 * Mib));
        }

        public void Save(params TraceEvent[] events) => PlanOutput.SavePrefetch(Game.Trace, [.. events], []);

        public void Dispose() => Directory.Delete(Dir, true);
    }

    [Fact]
    public void SecondProbeWithTheSameInputsReusesTheListAndPicksTheSameSamples()
    {
        using var fx = new Fixture("probe_reuse_same");
        int before = PrefetchStreamer.ProbeOpsBuilds;

        var first = PrefetchStreamer.PartialProbeSamples(fx.Game, 1, reuse: true);
        var second = PrefetchStreamer.PartialProbeSamples(fx.Game with { }, 1, reuse: true); // 같은 값의 다른 객체 (점검마다 잘라낸 사본을 새로 만듦)

        Assert.Equal(before + 1, PrefetchStreamer.ProbeOpsBuilds);
        Assert.NotEmpty(first);
        Assert.Equal(first, second);
        Assert.Equal(PrefetchStreamer.PartialProbeSamples(fx.Game, 1), second); // 재사용하지 않고 새로 만든 목록과 같은 표본
    }

    [Fact]
    public void ChangedTraceOrSettingsRebuildTheList()
    {
        using var fx = new Fixture("probe_reuse_changed");
        _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);
        int built = PrefetchStreamer.ProbeOpsBuilds;

        _ = PrefetchStreamer.PartialProbeSamples(fx.Game with { MaxStreamMib = 2 }, 0, reuse: true); // 읽은 앞부분 크기가 다름
        Assert.Equal(built + 1, PrefetchStreamer.ProbeOpsBuilds);

        fx.Save(new TraceEvent(fx.A, 0, 3 * Mib), new TraceEvent(fx.B, 0, 3 * Mib), new TraceEvent(fx.B, 4 * Mib, Mib)); // 트레이스 길이가 달라짐
        built = PrefetchStreamer.ProbeOpsBuilds;
        _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);
        Assert.Equal(built + 1, PrefetchStreamer.ProbeOpsBuilds);

        File.SetLastWriteTimeUtc(fx.Game.Trace, File.GetLastWriteTimeUtc(fx.Game.Trace).AddMinutes(1)); // 길이는 같고 수정 시각만 달라짐
        built = PrefetchStreamer.ProbeOpsBuilds;
        _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);
        Assert.Equal(built + 1, PrefetchStreamer.ProbeOpsBuilds);
    }

    [Fact]
    public void ExpiredOrForgottenListIsRebuiltAndANewWarmRunForgetsIt()
    {
        using var fx = new Fixture("probe_reuse_expiry");
        long now = 1_000_000;
        Func<long> saved = PrefetchStreamer.ProbeOpsClock;
        PrefetchStreamer.ProbeOpsClock = () => now;
        try
        {
            _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);
            int built = PrefetchStreamer.ProbeOpsBuilds;

            now += (long)PrefetchStreamer.ProbeOpsMaxAge.TotalMilliseconds - 1;
            _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);
            Assert.Equal(built, PrefetchStreamer.ProbeOpsBuilds); // 기한 안

            now += 1;
            _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);
            Assert.Equal(built + 1, PrefetchStreamer.ProbeOpsBuilds); // 기한이 지남

            using (PrewarmRun.Begin(fx.Game.Name)) // 새 예열 회
            {
            }

            _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);
            Assert.Equal(built + 2, PrefetchStreamer.ProbeOpsBuilds);
        }
        finally
        {
            PrefetchStreamer.ProbeOpsClock = saved;
        }
    }
}
