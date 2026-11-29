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
        int before = PrefetchStreamer.ProbeOpsBuildsOf(fx.Game.Name);

        var first = PrefetchStreamer.PartialProbeSamples(fx.Game, 1, reuse: true);
        var second = PrefetchStreamer.PartialProbeSamples(fx.Game with { }, 1, reuse: true); // 같은 값의 다른 객체 (점검마다 잘라낸 사본을 새로 만듦)

        Assert.Equal(before + 1, PrefetchStreamer.ProbeOpsBuildsOf(fx.Game.Name));
        Assert.NotEmpty(first);
        Assert.Equal(first, second);
        Assert.Equal(PrefetchStreamer.PartialProbeSamples(fx.Game, 1), second); // 재사용하지 않고 새로 만든 목록과 같은 표본
    }

    private static int Rebuilds(Fixture fx, Action probe)
    {
        int before = PrefetchStreamer.ProbeOpsBuildsOf(fx.Game.Name);
        probe();
        return PrefetchStreamer.ProbeOpsBuildsOf(fx.Game.Name) - before;
    }

    [Fact]
    public void ChangedSettingsRebuildTheList()
    {
        using var fx = new Fixture("probe_reuse_settings");
        _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);

        Assert.Equal(1, Rebuilds(fx, () => PrefetchStreamer.PartialProbeSamples(fx.Game with { MaxStreamMib = 2 }, 0, reuse: true))); // 읽은 앞부분 크기가 다름
    }

    [Fact]
    public void ChangedTraceLengthWithTheSameSettingsRebuildsTheList()
    {
        using var fx = new Fixture("probe_reuse_tracelen");
        _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);

        fx.Save(new TraceEvent(fx.A, 0, 3 * Mib), new TraceEvent(fx.B, 0, 3 * Mib), new TraceEvent(fx.B, 4 * Mib, Mib)); // 설정은 그대로, 트레이스 길이만 달라짐
        File.SetLastWriteTimeUtc(fx.Game.Trace, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)); // 수정 시각은 같게 맞춰 길이만 비교되게 함
        _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true); // 새 서명으로 다시 저장
        int cachedWrite = PrefetchStreamer.ProbeOpsBuildsOf(fx.Game.Name);

        fx.Save(new TraceEvent(fx.A, 0, 3 * Mib), new TraceEvent(fx.B, 0, 3 * Mib)); // 다시 짧아짐
        File.SetLastWriteTimeUtc(fx.Game.Trace, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);
        Assert.Equal(cachedWrite + 1, PrefetchStreamer.ProbeOpsBuildsOf(fx.Game.Name));
    }

    [Fact]
    public void ChangedTraceModificationTimeWithTheSameLengthRebuildsTheList()
    {
        using var fx = new Fixture("probe_reuse_tracetime");
        _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);

        File.SetLastWriteTimeUtc(fx.Game.Trace, File.GetLastWriteTimeUtc(fx.Game.Trace).AddMinutes(1));
        Assert.Equal(1, Rebuilds(fx, () => PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true)));
    }

    [Fact]
    public void ChangedShrunkOrDeletedGameFileRebuildsTheListAndNeverSamplesAMissingFile()
    {
        using var fx = new Fixture("probe_reuse_gamefile");
        _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);
        Assert.Equal(0, Rebuilds(fx, () => PrefetchStreamer.PartialProbeSamples(fx.Game, 1, reuse: true)));

        File.SetLastWriteTimeUtc(fx.A, File.GetLastWriteTimeUtc(fx.A).AddMinutes(1)); // 게임 파일 수정 시각만 바뀜 (계획·트레이스·설정은 그대로)
        Assert.Equal(1, Rebuilds(fx, () => PrefetchStreamer.PartialProbeSamples(fx.Game, 1, reuse: true)));

        File.WriteAllBytes(fx.A, new byte[2 * (int)Mib]); // 파일이 줄어듦
        Assert.Equal(1, Rebuilds(fx, () => PrefetchStreamer.PartialProbeSamples(fx.Game, 1, reuse: true)));

        File.Delete(fx.B); // 파일이 사라짐
        List<(string Path, long Offset, int Bytes)> samples = [];
        Assert.Equal(1, Rebuilds(fx, () => samples = PrefetchStreamer.PartialProbeSamples(fx.Game, 1, reuse: true)));
        Assert.DoesNotContain(samples, s => s.Path == fx.B);
    }

    [Fact]
    public void TheResumeSampleNeverUsesOrFillsTheRememberedList()
    {
        using var fx = new Fixture("probe_reuse_resume");
        _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);
        int builds = PrefetchStreamer.ProbeOpsBuildsOf(fx.Game.Name);
        (int count, long bytes) = PrefetchStreamer.ProbeOpsHeld(fx.Game.Name);

        _ = PrefetchStreamer.ProbeScheduledHead(fx.Game, 2 * Mib); // 이어 읽기 판정은 순서가 맞아야 하므로 항상 새로 만든 목록

        Assert.Equal(builds, PrefetchStreamer.ProbeOpsBuildsOf(fx.Game.Name));
        Assert.Equal((count, bytes), PrefetchStreamer.ProbeOpsHeld(fx.Game.Name));
    }

    [Fact]
    public void AnInvalidationDuringTheBuildKeepsTheResultFromBeingStored()
    {
        using var fx = new Fixture("probe_reuse_race");
        Func<long> saved = PrefetchStreamer.ProbeOpsClock;
        PrefetchStreamer.ProbeOpsClock = () =>
        {
            PrefetchStreamer.ForgetProbeOps(fx.Game.Name); // 계산이 시작된 뒤 다른 스레드의 무효화를 흉내
            return 1_000;
        };
        try
        {
            _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);
            PrefetchStreamer.ProbeOpsClock = saved;
            Assert.Equal(1, Rebuilds(fx, () => PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true))); // 저장되지 않았으므로 다시 만듦
            Assert.Equal(0, Rebuilds(fx, () => PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true))); // 이번에는 저장됨
        }
        finally
        {
            PrefetchStreamer.ProbeOpsClock = saved;
        }
    }

    [Fact]
    public void HeldListsStayUnderTheByteCapAndExpiredOnesAreDroppedWhenAnotherIsStored()
    {
        using var one = new Fixture("probe_reuse_cap1");
        using var two = new Fixture("probe_reuse_cap2");
        string n1 = one.Game.Name, n2 = two.Game.Name;
        long now = 5_000_000;
        Func<long> savedClock = PrefetchStreamer.ProbeOpsClock;
        long savedCap = PrefetchStreamer.ProbeOpsMaxBytes;
        PrefetchStreamer.ProbeOpsClock = () => now;
        try
        {
            PrefetchStreamer.ForgetProbeOps(n1);
            PrefetchStreamer.ForgetProbeOps(n2);
            _ = PrefetchStreamer.PartialProbeSamples(one.Game, 0, reuse: true);
            long oneBytes = PrefetchStreamer.ProbeOpsHeld(n1).Bytes;
            Assert.True(oneBytes > 0);

            PrefetchStreamer.ProbeOpsMaxBytes = oneBytes + oneBytes / 2; // 하나는 들어가지만 둘은 안 들어감
            now += 1000;
            _ = PrefetchStreamer.PartialProbeSamples(two.Game, 0, reuse: true);
            Assert.True(PrefetchStreamer.ProbeOpsHeld(n1, n2).Bytes <= PrefetchStreamer.ProbeOpsMaxBytes); // 상한 안: 오래된 것이 빠짐
            Assert.Equal(1, Rebuilds(one, () => PrefetchStreamer.PartialProbeSamples(one.Game, 0, reuse: true))); // 빠진 쪽은 다시 만듦

            PrefetchStreamer.ProbeOpsMaxBytes = savedCap;
            PrefetchStreamer.ForgetProbeOps(n1);
            PrefetchStreamer.ForgetProbeOps(n2);
            _ = PrefetchStreamer.PartialProbeSamples(one.Game, 0, reuse: true);
            Assert.Equal(1, PrefetchStreamer.ProbeOpsHeld(n1).Count);
            now += (long)PrefetchStreamer.ProbeOpsMaxAge.TotalMilliseconds + 1;
            _ = PrefetchStreamer.PartialProbeSamples(two.Game, 0, reuse: true); // 다른 게임을 저장할 때 만료된 항목이 치워짐
            Assert.Equal((0, 1), (PrefetchStreamer.ProbeOpsHeld(n1).Count, PrefetchStreamer.ProbeOpsHeld(n2).Count));

            PrefetchStreamer.ProbeOpsMaxBytes = 1; // 하나도 못 들어가는 상한: 저장하지 않음
            PrefetchStreamer.ForgetProbeOps(n2);
            _ = PrefetchStreamer.PartialProbeSamples(two.Game, 0, reuse: true);
            Assert.Equal(0, PrefetchStreamer.ProbeOpsHeld(n2).Count);
        }
        finally
        {
            PrefetchStreamer.ProbeOpsClock = savedClock;
            PrefetchStreamer.ProbeOpsMaxBytes = savedCap;
            PrefetchStreamer.ForgetProbeOps(n1);
            PrefetchStreamer.ForgetProbeOps(n2);
        }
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
            int built = PrefetchStreamer.ProbeOpsBuildsOf(fx.Game.Name);

            now += (long)PrefetchStreamer.ProbeOpsMaxAge.TotalMilliseconds - 1;
            _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);
            Assert.Equal(built, PrefetchStreamer.ProbeOpsBuildsOf(fx.Game.Name)); // 기한 안

            now += 1;
            _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);
            Assert.Equal(built + 1, PrefetchStreamer.ProbeOpsBuildsOf(fx.Game.Name)); // 기한이 지남

            using (PrewarmRun.Begin(fx.Game.Name)) // 새 예열 회
            {
            }

            _ = PrefetchStreamer.PartialProbeSamples(fx.Game, 0, reuse: true);
            Assert.Equal(built + 2, PrefetchStreamer.ProbeOpsBuildsOf(fx.Game.Name));
        }
        finally
        {
            PrefetchStreamer.ProbeOpsClock = saved;
        }
    }
}
