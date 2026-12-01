using AsterCache.Core.Json;
using AsterCache.Core.Plan;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 예열 계획·목록 크기 추정이 같은 경로를 한 번의 계산 안에서 한 번만 풀고, 길이 합에는 출처 복원을 하지 않아도 값이 같습니다.
public sealed class PlanRepeatedCallsTests : IDisposable
{
    private const long Mib = 1L << 20;
    private readonly string _root = Directory.CreateTempSubdirectory("aster_plan_repeat_").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void MemoByPathComputesEachPathOnceAndRemembersNull()
    {
        var calls = new List<string>();
        Func<string, long?> memo = PrefetchStreamer.MemoByPath<long?>(p =>
        {
            calls.Add(p);
            return p == "missing" ? null : p.Length;
        });

        Assert.Equal(1, memo("a"));
        Assert.Equal(1, memo("a"));
        Assert.Null(memo("missing"));
        Assert.Null(memo("missing"));
        Assert.Equal(2, memo("bb"));
        Assert.Equal(["a", "missing", "bb"], calls);
    }

    [Fact]
    public void MemoByPathStartsEmptyForEachCall()
    {
        int calls = 0;
        Func<string, int> first = PrefetchStreamer.MemoByPath<int>(_ => ++calls);
        Func<string, int> second = PrefetchStreamer.MemoByPath<int>(_ => ++calls);

        Assert.Equal(1, first("x"));
        Assert.Equal(2, second("x")); // 호출 사이에는 남지 않음
    }

    [Fact]
    public void RowsKeySeparatesRowsWithoutSourceRestore()
    {
        GameSettings game = Games.Make("key", "key.exe") with { OriginRoot = _root, AllowedRoots = [_root], Trace = Path.Combine(_root, "key.prefetch.json"), Plan = Path.Combine(_root, "key.plan.json") };

        Assert.Equal(PrefetchStreamer.RowsKey(game, true, true), PrefetchStreamer.RowsKey(game, true, true, true));
        Assert.NotEqual(PrefetchStreamer.RowsKey(game, true, true), PrefetchStreamer.RowsKey(game, true, true, false));
    }

    [Fact]
    public void TheWarmListSizeIsTheSameWithAndWithoutSourceRestore()
    {
        string gameRoot = Path.Combine(_root, "game");
        Directory.CreateDirectory(gameRoot);
        string asset = Path.Combine(gameRoot, "asset.bin");
        string cache = Path.Combine(gameRoot, "cache_a.bin"); // 이름 규칙으로 가변 파일
        File.WriteAllBytes(asset, new byte[8 * (int)Mib]);
        File.WriteAllBytes(cache, new byte[2 * (int)Mib]);
        GameSettings game = Games.Make("restore", "restore.exe") with
        {
            OriginRoot = gameRoot,
            AllowedRoots = [gameRoot],
            Plan = Path.Combine(_root, "restore.plan.json"),
            Trace = Path.Combine(_root, "restore.prefetch.json"),
        };
        new PlanFile(PlanFile.CurrentVersion, gameRoot, "C:", 4096, 65536, new PlanZone(null, 256), [], [], [], new JObject()).Save(game.Plan);
        PlanOutput.SavePrefetch(game.Trace, [new TraceEvent(asset, 0, 8 * Mib), new TraceEvent(cache, 0, 2 * Mib)]);
        PlanOutput.SavePrefetch(AutoTracer.RawTracePath(game), [new TraceEvent(asset, 2 * Mib, 2 * Mib)]); // 출처 복원이 첫 행을 세 조각으로 쪼갬

        List<TraceEvent> restored = PrefetchStreamer.LoadRows(game, false); // 복원한 행: 합은 그대로, 행 수만 늘어남

        Assert.Equal(4, restored.Count);
        Assert.Equal(10 * Mib, restored.Sum(r => r.Length));
        Assert.Equal(10 * Mib, PrefetchStreamer.WarmBytes(game)); // 복원 없이 구한 합 (가변 파일 2 MiB 포함)
        Assert.Equal(PrefetchStreamer.ZoneBytes(game), PrefetchStreamer.WarmBytes(game));
    }

    [Theory]
    [InlineData(1025u, false)]
    [InlineData(32767u, false)]
    [InlineData(32768u, false)] // 종료 문자를 포함해 정확히 32768 자인 경로는 수정 전 (32768 버퍼) 에도 성공했음
    [InlineData(32769u, true)]
    public void OnlyARequiredLengthAboveTheOldBufferIsTooLongToResolve(uint required, bool tooLong) =>
        Assert.Equal(tooLong, RealPaths.TooLong(required));

    [Fact]
    public void ResolveGivesTheSameRealPathForShortAndLongPaths()
    {
        string shortPath = Path.Combine(_root, "s.bin");
        File.WriteAllBytes(shortPath, [1]);
        string longDir = _root;
        while (longDir.Length < 1100)
        {
            longDir = Path.Combine(longDir, new string('d', 120));
        }

        string longPath = Path.Combine(longDir, "l.bin");
        string extended = @"\\?\" + longPath; // 긴 경로는 확장 접두로 (시험 호스트가 긴 경로를 허용하는지에 기대지 않음)
        Directory.CreateDirectory(@"\\?\" + longDir);
        File.WriteAllBytes(extended, [1]);

        Assert.Equal(Path.GetFullPath(shortPath), RealPaths.Resolve(shortPath), ignoreCase: true);
        Assert.Equal(Path.GetFullPath(longPath), RealPaths.Resolve(extended), ignoreCase: true); // 스택 버퍼를 넘는 길이는 다시 부름
        Assert.Null(RealPaths.Resolve(Path.Combine(_root, "none.bin")));
    }
}
