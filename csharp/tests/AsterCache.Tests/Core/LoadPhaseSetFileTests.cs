using AsterCache.Core.Trace;
using AsterCache.Tests.Windows;
using Xunit;

namespace AsterCache.Tests.Core;

public sealed class LoadPhaseSetFileTests : IDisposable
{
    private const long Block = LoadBoundaries.Block;
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static LoadRefillFileStat Stat(long size = 64 * Block) => new(size, 7);

    private static (string Path, long Block, double Score, double TauS) B(string path, long block, double tau, double score = 1) => (path, block, score, tau);

    private static LoadPhaseSetFile File2(params LoadPhaseKeySet[] keys) =>
        new(DateTimeOffset.UnixEpoch, new Dictionary<string, LoadRefillFileStat>(StringComparer.OrdinalIgnoreCase) { ["D:\\g\\a.bin"] = Stat(), ["D:\\g\\b.bin"] = Stat() }, keys, 4);

    [Fact]
    public void WriteAndReadRoundTripKeysBlocksGapsAndFileStats()
    {
        LoadPhaseSetFile file = File2(new LoadPhaseKeySet("1:cod.exe", [B("D:\\g\\a.bin", 3, 1.5, 0.8), B("D:\\g\\b.bin", 0, 20)], [3.5, 4.25], 3, 90.5, 8000));
        string path = _dir.Combine("set.json");

        LoadPhaseSetStore.Write(path, file);
        LoadPhaseSetFile? read = LoadPhaseSetStore.Read(path);

        Assert.NotNull(read);
        Assert.Equal(4, read!.Plays);
        LoadPhaseKeySet key = Assert.Single(read.Keys);
        Assert.Equal("1:cod.exe", key.Key);
        Assert.Equal([3.5, 4.25], key.Gaps);
        Assert.Equal(3, key.Phases);
        Assert.Equal((90.5, 8000d), (key.WindowS, key.MaxWsMib));
        Assert.Equal([B("D:\\g\\a.bin", 3, 1.5, 0.8), B("D:\\g\\b.bin", 0, 20)], key.Blocks);
        Assert.Equal(Stat(), read.Files["D:\\g\\a.bin"]);
        Assert.Null(LoadPhaseSetStore.Read(_dir.Combine("missing.json")));
        File.WriteAllText(_dir.Combine("bad.json"), "{\"version\": 9}");
        Assert.Null(LoadPhaseSetStore.Read(_dir.Combine("bad.json")));
    }

    [Fact]
    public void RowsFollowKeyOrderThenFirstReadAndJoinNeighbouringBlocks()
    {
        LoadPhaseSetFile file = File2(
            new LoadPhaseKeySet("2:x.exe", [B("D:\\g\\b.bin", 5, 1), B("D:\\g\\a.bin", 0, 1)], [], 2), // 이미 앞 구간이 담은 a 의 블록 0 은 다시 담지 않음
            new LoadPhaseKeySet("1:cod.exe", [B("D:\\g\\a.bin", 0, 4), B("D:\\g\\a.bin", 1, 6), B("D:\\g\\b.bin", 9, 2)], [], 2));

        List<TraceEvent> rows = file.Rows(_ => Stat());

        Assert.Equal(
            [("D:\\g\\b.bin", 9 * Block, Block), ("D:\\g\\a.bin", 0L, 2 * Block), ("D:\\g\\b.bin", 5 * Block, Block)],
            rows.Select(r => (r.Path, r.Offset, r.Length)));
        Assert.Equal([2000L, 4000, 1000], rows.Select(r => r.TMs!.Value)); // 열쇠 1 이 먼저, 열쇠 안에서는 가장 이른 첫 읽기 순
    }

    [Fact]
    public void ChangedMissingOrShorterFilesLoseTheirBlocksAndOnlyFiltersToOneKey()
    {
        LoadPhaseSetFile file = File2(
            new LoadPhaseKeySet("1:cod.exe", [B("D:\\g\\a.bin", 0, 1), B("D:\\g\\a.bin", 70, 2), B("D:\\g\\b.bin", 0, 3)], [], 2),
            new LoadPhaseKeySet("2:cod.exe", [B("D:\\g\\a.bin", 8, 1)], [], 2));

        List<TraceEvent> rows = file.Rows(p => p.EndsWith("b.bin", StringComparison.Ordinal) ? new LoadRefillFileStat(64 * Block, 8) : Stat()); // b 는 수정 시각이 바뀜

        Assert.Equal([("D:\\g\\a.bin", 0L), ("D:\\g\\a.bin", 8 * Block)], rows.Select(r => (r.Path, r.Offset))); // 블록 70 은 파일 끝 밖
        Assert.Equal([0L], file.Rows(_ => Stat(), file.Keys[0]).Where(r => r.Path.EndsWith("a.bin", StringComparison.Ordinal)).Select(r => r.Offset));
        Assert.Empty(file.Rows(_ => null));
    }

    [Fact]
    public void ForKeyPrefersTheExactExecutableThenTheUnknownOneOfTheSameOrder()
    {
        LoadPhaseSetFile file = File2(new LoadPhaseKeySet("1:cod.exe", [], [], 2), new LoadPhaseKeySet("2:?", [], [], 2));

        Assert.Equal("1:cod.exe", file.ForKey(1, "COD.exe")!.Key);
        Assert.Equal("2:?", file.ForKey(2, "cod.exe")!.Key);
        Assert.Null(file.ForKey(1, "other.exe"));
        Assert.Null(file.ForKey(3, "cod.exe"));
    }

    private static LoadPhasePlayRecord Play(int run, LoadPhasePaths table, double? gap, string[]? noCache, params (string File, long Block, float T)[] reads)
    {
        var phase = new LoadPhaseRecord(run, 1, "cod.exe") { WindowS = 100, GapS = gap };
        foreach ((string file, long block, float t) in reads)
        {
            phase.Need[LoadPhaseSet.KeyOf(table.Id("D:\\g\\" + file), block)] = t;
        }

        return new LoadPhasePlayRecord(run, run.ToString(), DateTimeOffset.UnixEpoch.AddHours(run), [phase], new HashSet<string>(noCache ?? [], StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void BuilderNeedsTwoPhasesPerKeyAndDropsExcludedMissingAndPastEndBlocks()
    {
        var table = new LoadPhasePaths();
        LoadPhasePlayRecord[] plays =
        [
            Play(1, table, 5, ["D:\\g\\n.bin"], ("a.bin", 0, 1), ("a.bin", 1, 2), ("n.bin", 0, 1), ("x.bin", 0, 1), ("gone.bin", 0, 1), ("a.bin", 200, 1)),
            Play(2, table, 7, [], ("a.bin", 0, 1), ("a.bin", 1, 2), ("n.bin", 0, 1), ("x.bin", 0, 1), ("gone.bin", 0, 1), ("a.bin", 200, 1)),
        ];
        LoadRefillFileStat? Stat(string p) => p.EndsWith("gone.bin", StringComparison.Ordinal) ? null : new LoadRefillFileStat(100 * Block, 1);

        LoadPhaseSetFile built = LoadPhaseSetBuilder.Build(plays, table, Stat, p => p.EndsWith("x.bin", StringComparison.Ordinal), 1000, LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch);

        LoadPhaseKeySet key = Assert.Single(built.Keys);
        Assert.Equal([("D:\\g\\a.bin", 0L), ("D:\\g\\a.bin", 1L), ("D:\\g\\n.bin", 0L)], key.Blocks.OrderBy(b => b.Path, StringComparer.Ordinal).ThenBy(b => b.Block).Select(b => (b.Path, b.Block))); // x.bin: 제외, gone.bin: 없음, 블록 200: 파일 끝 밖. 한 번이라도 캐시 없이 읽힌 파일은 평가와 같게 빼지 않음 (붙듦에만 걸 규칙)
        Assert.Equal([5d, 7d], key.Gaps);
        Assert.Equal(2, key.Phases);
        Assert.Equal(2, built.Files.Count);

        Assert.Empty(LoadPhaseSetBuilder.Build([plays[0]], table, Stat, _ => false, 1000, LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch).Keys); // 구간 하나로는 배울 수 없음
    }

    [Fact]
    public void BuilderCapsTheWholeListAndNeverTakesABlockTwiceAcrossKeys()
    {
        var table = new LoadPhasePaths();
        LoadPhasePlayRecord TwoKeys(int run) => new(run, run.ToString(), DateTimeOffset.UnixEpoch.AddHours(run),
        [
            Phase(run, 1, table, ("a.bin", 0, 1f), ("a.bin", 1, 2f)),
            Phase(run, 2, table, ("a.bin", 1, 1f), ("a.bin", 2, 2f), ("a.bin", 3, 3f)),
        ], new HashSet<string>());
        LoadPhasePlayRecord[] plays = [TwoKeys(1), TwoKeys(2)];

        LoadPhaseSetFile built = LoadPhaseSetBuilder.Build(plays, table, _ => new LoadRefillFileStat(100 * Block, 1), _ => false, 3, LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch);

        Assert.Equal(["1:cod.exe", "2:cod.exe"], built.Keys.Select(k => k.Key));
        Assert.Equal([2, 1], built.Keys.Select(k => k.Blocks.Count)); // 전체 상한 3 블록, 열쇠 2 의 블록 1 은 열쇠 1 이 이미 담음
        Assert.Equal(3, built.Keys.Sum(k => k.Blocks.Count));

        static LoadPhaseRecord Phase(int run, int order, LoadPhasePaths t, params (string File, long Block, float T)[] reads)
        {
            var p = new LoadPhaseRecord(run, order, "cod.exe") { WindowS = 50 };
            foreach ((string file, long block, float time) in reads)
            {
                p.Need[LoadPhaseSet.KeyOf(t.Id("D:\\g\\" + file), block)] = time;
            }

            return p;
        }
    }
}
