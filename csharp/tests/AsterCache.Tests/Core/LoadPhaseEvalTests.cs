using AsterCache.Core.Trace;
using Xunit;

namespace AsterCache.Tests.Core;

public sealed class LoadPhaseEvalTests
{
    private const long Block = LoadBoundaries.Block;
    private const double BlockMib = 64d / 1024;
    private static readonly LoadPhaseDisk Disk = new(10, 100); // 시크 10 ms, 100 MB/s
    private static readonly double Each = 0.010 + (Block / 100e6); // 덩어리 하나 (블록 하나) 를 읽는 시간

    // 파일마다 따로 떨어진 한 블록 짜리 덩어리
    private static long K(int file) => LoadPhaseSet.KeyOf(file, 0);

    private static IReadOnlyList<LoadPhaseSegment> Physical(long key) => [new(((key >> 32) << 40) + ((key & 0xFFFFFFFFL) * Block), Block)];

    private static IReadOnlyDictionary<long, float> Need(params (int File, float T)[] blocks) => blocks.ToDictionary(b => K(b.File), b => b.T);

    private static LoadPhasePlay Play(string id, IReadOnlyDictionary<long, float> need, double? gap = null, IReadOnlySet<long>? diskWaited = null, IReadOnlyList<PlaySecond>? seconds = null) =>
        new(id, 180, gap, need, diskWaited, seconds);

    private static LoadPhaseEvalOptions Options(double? fixedGap = null, LoadPhaseGapMode mode = LoadPhaseGapMode.Q25) =>
        new(LoadPhaseSetRule.Default, 3, Disk, Physical, 100_000, mode, fixedGap);

    private static List<LoadPhasePlay> ThreeHistoryPlus(LoadPhasePlay evaluated) =>
        [Play("p0", Need((1, 1), (2, 1))), Play("p1", Need((1, 1), (2, 1))), Play("p2", Need((1, 1), (2, 1))), evaluated];

    private static LoadPhaseMethodResult Method(LoadPhaseEvalPlay play, string name) => play.Methods.Single(m => m.Name == name);

    [Fact]
    public void AnEvaluatedPlayIsLearnedOnlyFromPlaysBeforeIt()
    {
        // 파일 9 는 p2 와 p3 에만 있음: p3 를 평가할 때는 앞선 세 플레이에서 한 번뿐이라 빠지고, p4 를 평가할 때는 p2·p3 두 번이라 듦
        List<LoadPhasePlay> plays =
        [
            Play("p0", Need((1, 1), (2, 1))),
            Play("p1", Need((1, 1), (2, 1))),
            Play("p2", Need((1, 1), (2, 1), (9, 1))),
            Play("p3", Need((1, 1), (2, 1), (9, 1))),
            Play("p4", Need((1, 1), (2, 1), (9, 1))),
        ];

        List<LoadPhaseEvalPlay> results = LoadPhaseEval.Evaluate(plays, Options());

        Assert.Equal(["p3", "p4"], results.Select(r => r.Id));
        Assert.Equal([3, 4], results.Select(r => r.HistoryPlays));
        Assert.Equal(2 * BlockMib, results[0].SetMib, 9);
        Assert.Equal(3 * BlockMib, results[1].SetMib, 9);
        Assert.Empty(LoadPhaseEval.Evaluate(plays.Take(3).ToList(), Options())); // 앞선 플레이가 세 개 미만이면 평가할 플레이가 없음
    }

    [Fact]
    public void GapOnlyCountsChunksThatFinishBeforeTheBulkReadStarts()
    {
        LoadPhasePlay evaluated = Play("p3", Need((1, 10), (2, 10), (3, 10)), gap: 3);

        LoadPhaseEvalPlay result = LoadPhaseEval.Evaluate(ThreeHistoryPlus(evaluated), Options(fixedGap: 5)).Single();

        LoadPhaseMethodResult gapOnly = Method(result, LoadPhaseEval.GapOnlyName);
        Assert.Equal(2d / 3, gapOnly.TimelyShare!.Value, 9);
        Assert.Equal(2d / 3, gapOnly.StartShare!.Value, 9);
        Assert.Equal(0, gapOnly.WasteShare!.Value);
        Assert.Equal(2 * Each, gapOnly.ReadSeconds!.Value, 9);
        Assert.Equal(2 * BlockMib, gapOnly.LoadedMib!.Value, 9);
    }

    [Fact]
    public void GapOnlyStopsAtTheBudgetAndAtTheActualBulkReadStart()
    {
        LoadPhasePlay evaluated = Play("p3", Need((1, 10), (2, 10), (3, 10)), gap: 1.655);

        LoadPhaseEvalPlay cut = LoadPhaseEval.Evaluate(ThreeHistoryPlus(evaluated), Options(fixedGap: 5)).Single();
        LoadPhaseEvalPlay noBudget = LoadPhaseEval.Evaluate(ThreeHistoryPlus(evaluated), Options(fixedGap: 1)).Single();

        Assert.Equal(1d / 3, Method(cut, LoadPhaseEval.GapOnlyName).StartShare!.Value, 9); // 첫 덩어리는 1.6507 초, 둘째는 1.6613 초에 끝남
        Assert.Equal(0, Method(noBudget, LoadPhaseEval.GapOnlyName).TimelyShare!.Value); // 예산 1 초는 감지 지연과 상주 표본에 다 쓰임
        Assert.Null(Method(noBudget, LoadPhaseEval.GapOnlyName).WasteShare);
    }

    [Fact]
    public void WithoutAnyGapRecordTheNewPathDoesNotRunAndOnlyTheResidentPartCounts()
    {
        LoadPhasePlay evaluated = Play("p3", Need((1, 10), (2, 10), (3, 10)));

        LoadPhaseEvalPlay result = LoadPhaseEval.Evaluate(ThreeHistoryPlus(evaluated), Options()).Single();

        Assert.Null(result.GapBudgetS);
        Assert.Null(Method(result, LoadPhaseEval.GapOnlyName).TimelyShare);
        Assert.Equal(0, Method(result, LoadPhaseEval.PreloadedName(0)).TimelyShare!.Value);
        Assert.Equal(2d / 3, Method(result, LoadPhaseEval.PreloadedName(1)).TimelyShare!.Value, 9);
    }

    [Fact]
    public void PreloadingTheWholeSetNeedsNoGapReadAndTheModelTimeIsTheWholeSet()
    {
        LoadPhasePlay evaluated = Play("p3", Need((1, 10), (2, 10), (3, 10)), gap: 3);

        LoadPhaseEvalPlay result = LoadPhaseEval.Evaluate(ThreeHistoryPlus(evaluated), Options(fixedGap: 5)).Single();

        LoadPhaseMethodResult all = Method(result, LoadPhaseEval.PreloadedName(1));
        Assert.Equal(0, all.ReadSeconds!.Value);
        Assert.Equal(2 * Each, all.PreReadSeconds!.Value, 9);
        Assert.Equal(2d / 3, all.StartShare!.Value, 9);
        Assert.Equal(2 * BlockMib, all.PeakMib!.Value, 9);
        LoadPhaseMethodResult none = Method(result, LoadPhaseEval.PreloadedName(0)); // 하나도 안 남았으면 틈에서 전부 읽음
        Assert.Equal(2 * Each, none.ReadSeconds!.Value, 9);
        Assert.Equal(2d / 3, none.StartShare!.Value, 9);
    }

    [Fact]
    public void CurrentMethodIsTheShareOfNeededBlocksWithoutADiskRead()
    {
        LoadPhasePlay withDisk = Play("p3", Need((1, 10), (2, 10), (3, 10)), diskWaited: new HashSet<long> { K(3) });
        LoadPhasePlay withoutSummary = Play("p3", Need((1, 10), (2, 10), (3, 10)));

        Assert.Equal(2d / 3, Method(LoadPhaseEval.Evaluate(ThreeHistoryPlus(withDisk), Options()).Single(), LoadPhaseEval.CurrentName).TimelyShare!.Value, 9);
        Assert.Null(Method(LoadPhaseEval.Evaluate(ThreeHistoryPlus(withoutSummary), Options()).Single(), LoadPhaseEval.CurrentName).TimelyShare);
    }

    [Fact]
    public void MemoryBudgetStopsTheGapReadAndShortageEvictsTheOldestUnusedBlocks()
    {
        PlaySecond[] tight = [.. Enumerable.Range(0, 11).Select(t => new PlaySecond(t, 0, 500, 0, true))];
        PlaySecond[] roomy = [.. Enumerable.Range(0, 11).Select(t => new PlaySecond(t, 0, 50_000, 0, true))];
        PlaySecond[] none = [.. Enumerable.Range(0, 11).Select(t => new PlaySecond(t, 0, 0, 0, true))];

        LoadPhaseEvalPlay tightPlay = LoadPhaseEval.Evaluate(ThreeHistoryPlus(Play("p3", Need((1, 10), (2, 10)), 3, seconds: tight)), Options(fixedGap: 5)).Single();
        LoadPhaseEvalPlay roomyPlay = LoadPhaseEval.Evaluate(ThreeHistoryPlus(Play("p3", Need((1, 10), (2, 10)), 3, seconds: roomy)), Options(fixedGap: 5)).Single();
        LoadPhaseEvalPlay nonePlay = LoadPhaseEval.Evaluate(ThreeHistoryPlus(Play("p3", Need((1, 10), (2, 10)), 3, seconds: none)), Options(fixedGap: 5)).Single();

        Assert.Equal(0, Method(tightPlay, LoadPhaseEval.GapOnlyName).LoadedMib!.Value); // 가용 500 MiB - 게임 몫 40,000 MiB - 예비 1,024 MiB < 0
        Assert.Equal(1, Method(roomyPlay, LoadPhaseEval.GapOnlyName).TimelyShare!.Value);
        Assert.Equal(0, Method(roomyPlay, LoadPhaseEval.PreloadedName(1)).EvictedMib);
        LoadPhaseMethodResult evicted = Method(nonePlay, LoadPhaseEval.PreloadedName(1)); // 가용이 0 이면 올려 둔 블록이 첫 초에 모두 밀려남
        Assert.Equal(0, evicted.TimelyShare!.Value);
        Assert.Equal(2 * BlockMib, evicted.EvictedMib!.Value, 9);
    }

    [Fact]
    public void GapBudgetIsTheLowerQuartileOfTheLastEightEarlierGapsAndWithheldBelowThree()
    {
        List<LoadPhasePlay> plays =
        [
            Play("p0", Need((1, 1), (2, 1)), 10),
            Play("p1", Need((1, 1), (2, 1)), 20),
            Play("p2", Need((1, 1), (2, 1)), 30),
            Play("p3", Need((1, 1), (2, 1)), 40),
            Play("p4", Need((1, 1), (2, 1)), 50),
        ];

        List<LoadPhaseEvalPlay> q25 = LoadPhaseEval.Evaluate(plays, Options());

        Assert.Equal([10d, 20d], q25.Select(r => r.GapBudgetS!.Value));
        Assert.Equal([3, 4], q25.Select(r => r.GapObservations));
        Assert.Equal([10d, 10d], LoadPhaseEval.Evaluate(plays, Options(mode: LoadPhaseGapMode.Min)).Select(r => r.GapBudgetS!.Value));
        Assert.Equal([7d, 7d], LoadPhaseEval.Evaluate(plays, Options(fixedGap: 7)).Select(r => r.GapBudgetS!.Value));

        // 앞선 관측이 둘뿐이면 판정 보류: 틈 읽기를 돌리지 않았다고 쓰고 예산을 실제 틈처럼 쓰지 않음
        List<LoadPhasePlay> few = [Play("p0", Need((1, 1), (2, 1)), 10), Play("p1", Need((1, 1), (2, 1)), 20), Play("p2", Need((1, 1), (2, 1))), Play("p3", Need((1, 1), (2, 1)), 5)];
        LoadPhaseEvalPlay withheld = LoadPhaseEval.Evaluate(few, Options()).Single();
        Assert.Null(withheld.GapBudgetS);
        Assert.Equal(2, withheld.GapObservations);
        Assert.Contains("withheld", Method(withheld, LoadPhaseEval.GapOnlyName).Note, StringComparison.Ordinal);

        // 최근 여덟 개만 봄: 오래된 틈 1초 셋은 빠지고 여덟 개 100초가 남음
        List<LoadPhasePlay> many = [.. Enumerable.Range(0, 11).Select(i => Play($"p{i}", Need((1, 1), (2, 1)), i < 3 ? 1 : 100)), Play("p11", Need((1, 1), (2, 1)), 100)];
        Assert.Equal(100, LoadPhaseEval.Evaluate(many, Options()).Last().GapBudgetS!.Value);
    }

    [Fact]
    public void WithoutAnObservedGapTheBudgetIsNotUsedAsTheRealGap()
    {
        LoadPhasePlay evaluated = Play("p3", Need((1, 10), (2, 10), (3, 10)));

        LoadPhaseEvalPlay result = LoadPhaseEval.Evaluate(ThreeHistoryPlus(evaluated), Options(fixedGap: 5)).Single();

        LoadPhaseMethodResult gapOnly = Method(result, LoadPhaseEval.GapOnlyName);
        Assert.Equal(2d / 3, gapOnly.TimelyShare!.Value, 9); // 예산 안의 앞부분은 읽음
        Assert.Null(gapOnly.StartShare); // 실제 큰 읽기 시작을 모르므로 시작 시점 비율은 없음
        Assert.Contains("no observed gap", gapOnly.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadTimeLoadedAmountWasteAndMemoryComeFromTheSameReadRanges()
    {
        // 집합은 파일 1 의 블록 0 과 2: 읽는 범위가 사이의 블록 1 도 덮음. 필요한 블록은 0 과 1 이고 2 는 쓰이지 않음
        IReadOnlyList<LoadPhaseSegment> Layout(long key) => [new LoadPhaseSegment((key & 0xFFFFFFFFL) * Block, Block)];
        List<LoadPhasePlay> plays =
        [
            Play("p0", Blocks((0, 1), (2, 1))), Play("p1", Blocks((0, 1), (2, 1))), Play("p2", Blocks((0, 1), (2, 1))),
            Play("p3", Blocks((0, 10), (1, 10)), gap: 5),
        ];
        var options = new LoadPhaseEvalOptions(LoadPhaseSetRule.Default, 3, Disk, Layout, 100_000, FixedGapS: 5);

        LoadPhaseMethodResult gapOnly = Method(LoadPhaseEval.Evaluate(plays, options).Single(), LoadPhaseEval.GapOnlyName);

        Assert.Equal(3 * BlockMib, gapOnly.LoadedMib!.Value, 9); // 세 블록 분량 (빈 곳 포함)
        Assert.Equal(1d / 3, gapOnly.WasteShare!.Value, 9); // 올라간 셋 가운데 블록 2 만 헛읽기
        Assert.Equal(3 * BlockMib, gapOnly.PeakMib!.Value, 9);
        Assert.Equal(1, gapOnly.TimelyShare!.Value, 9); // 빈 곳이던 블록 1 도 필요 블록이라 제때
        static IReadOnlyDictionary<long, float> Blocks(params (long Block, float T)[] b) => b.ToDictionary(x => LoadPhaseSet.KeyOf(1, x.Block), x => x.T);
    }

    [Fact]
    public void ChangingTheLatestPlayNeverChangesEarlierEvaluations()
    {
        List<LoadPhasePlay> Plays(IReadOnlyDictionary<long, float> last) =>
        [
            Play("p0", Need((1, 1), (2, 1)), 10), Play("p1", Need((1, 1), (2, 1)), 12), Play("p2", Need((1, 1), (2, 1)), 14),
            Play("p3", Need((1, 1), (2, 1), (3, 10)), 16), Play("p4", last, 18, seconds: [new PlaySecond(0, 0, 0, 0, true)]),
        ];

        List<LoadPhaseEvalPlay> before = LoadPhaseEval.Evaluate(Plays(Need((1, 1), (9, 1))), Options());
        List<LoadPhaseEvalPlay> after = LoadPhaseEval.Evaluate(Plays(Need((5, 1), (6, 1), (7, 1))), Options());

        static string Flat(LoadPhaseEvalPlay r) => $"{r.Id}|{r.SetMib}|{r.GapBudgetS}|{r.GapObservations}|{string.Join(';', r.Methods.Select(m => m.ToString()))}";
        Assert.Equal(Flat(before[0]), Flat(after[0]));
        Assert.NotEqual(Flat(before[1]), Flat(after[1])); // 마지막 플레이 자신의 결과는 달라짐
    }

    [Fact]
    public void SummaryTakesMediansAndCountsPlaysNotBelowTheCurrentMethod()
    {
        LoadPhasePlay evaluated = Play("p3", Need((1, 10), (2, 10), (3, 10)), gap: 3, diskWaited: new HashSet<long> { K(3) });

        List<LoadPhaseMethodSummary> summary = LoadPhaseEval.Summarize(LoadPhaseEval.Evaluate(ThreeHistoryPlus(evaluated), Options(fixedGap: 5)));

        Assert.Equal(["current", "gap-only", "preloaded-0%", "preloaded-50%", "preloaded-100%"], summary.Select(s => s.Name));
        LoadPhaseMethodSummary gapOnly = summary[1];
        Assert.Equal(2d / 3, gapOnly.MedianTimely!.Value, 9);
        Assert.Equal((1, 1), (gapOnly.NotBelowCurrent, gapOnly.Comparable)); // 지금 방식도 2/3 이라 같음 = 아래가 아님
        Assert.Equal(0, gapOnly.MedianStartMinusCurrent!.Value, 9);
        Assert.Empty(LoadPhaseEval.Summarize([]));
    }
}
