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
    public void MatchBlocksRoundTripAndLegacyFilesWithoutMatchFieldsRemainReadable()
    {
        LoadPhaseSetFile source = File2() with
        {
            MatchPlays = 3,
            MatchBlocks = [new LoadPhaseMatchBlock("D:\\g\\a.bin", 7, 4, DateTimeOffset.UnixEpoch.AddHours(4).UtcTicks)],
        };
        string path = _dir.Combine("match-set.json");
        LoadPhaseSetStore.Write(path, source);

        LoadPhaseSetFile read = LoadPhaseSetStore.Read(path)!;

        Assert.Equal(3, read.MatchPlays);
        Assert.Equal([new LoadPhaseMatchBlock("D:\\g\\a.bin", 7, 4, DateTimeOffset.UnixEpoch.AddHours(4).UtcTicks)], read.MatchBlocks);

        string legacyPath = _dir.Combine("legacy-set.json");
        LoadPhaseSetStore.Write(legacyPath, File2());
        LoadPhaseSetFile legacy = LoadPhaseSetStore.Read(legacyPath)!;
        Assert.Equal(0, legacy.MatchPlays);
        Assert.Null(legacy.MatchBlocks);
    }

    [Fact]
    public void IdleBlocksRoundTripAndAFileWithoutThemIsWrittenWithoutTheKeysAndABrokenPartIsDroppedWhileTheKeysAreKept()
    {
        LoadPhaseSetFile source = File2(new LoadPhaseKeySet("1:cod.exe", [B("D:\\g\\a.bin", 3, 1.5, 0.8)], [3.5], 3)) with
        {
            IdleBlocks = [new LoadPhaseIdleBlock("D:\\g\\x.xpakdata", 9, 3, 1500), new LoadPhaseIdleBlock("D:\\g\\x.xpakdata", 2, 2, 40)],
            IdleFileReferences = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase) { ["D:\\g\\x.xpakdata"] = 0xABCDEF0123UL },
        };
        string path = _dir.Combine("idle-set.json");
        LoadPhaseSetStore.Write(path, source);

        LoadPhaseSetFile read = LoadPhaseSetStore.Read(path)!;

        Assert.Equal(source.IdleBlocks, read.IdleBlocks);
        Assert.Equal(0xABCDEF0123UL, read.IdleFileReferences!["D:\\g\\x.xpakdata"]);
        Assert.DoesNotContain("x.xpakdata", string.Concat(read.Files.Keys)); // 파일 표 (읽기 목록의 파일 세대) 에는 들지 않음

        string plain = _dir.Combine("plain-set.json");
        LoadPhaseSetStore.Write(plain, source with { IdleBlocks = null, IdleFileReferences = null });
        Assert.DoesNotContain("idle_", File.ReadAllText(plain), StringComparison.Ordinal);
        Assert.Null(LoadPhaseSetStore.Read(plain)!.IdleBlocks);

        string broken = _dir.Combine("broken-idle.json");
        string text = File.ReadAllText(path);
        File.WriteAllText(broken, text.Replace("[[0, 9, 3, 1500]", "[[7, 9, 3, 1500]", StringComparison.Ordinal));
        Assert.NotEqual(text, File.ReadAllText(broken));
        LoadPhaseSetFile? partial = LoadPhaseSetStore.Read(broken);
        Assert.NotNull(partial);
        Assert.Null(partial!.IdleBlocks); // 깨진 부분만 버림
        Assert.Single(partial.Keys);
    }

    [Fact]
    public void TheBuilderLearnsIdleBlocksOnlyWhenAskedAndLeavesTheKeysFilesAndReferencesExactlyAsWithout()
    {
        var table = new LoadPhasePaths();
        LoadPhasePlayRecord[] plays = [Marked(Play(1, table, 5, [], ("a.bin", 0, 1), ("a.bin", 1, 2)), 8), Marked(Play(2, table, 7, [], ("a.bin", 0, 1), ("a.bin", 1, 2)), 8)];
        foreach (LoadPhasePlayRecord play in plays)
        {
            play.Phases[0].IdleBlocks["D:\\g\\a.bin"] = new Dictionary<long, long> { [4] = 10 };
            play.Phases[0].IdleBlocks["D:\\g\\b.bin"] = new Dictionary<long, long> { [5] = 10 };
        }

        LoadRefillFileStat? Stat(string p) => new LoadRefillFileStat(100 * Block, 1);
        ulong? Now(string p) => p.EndsWith("a.bin", StringComparison.Ordinal) ? 8UL : 5UL;
        LoadPhaseSetFile Build(Func<string, bool>? eligible) =>
            LoadPhaseSetBuilder.Build(plays, table, Stat, _ => false, 8, LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch, LoadPhaseSetRule.FillByFrequency, 8, null, Now, idleEligible: eligible);

        LoadPhaseSetFile without = Build(null);
        LoadPhaseSetFile with = Build(path => path.EndsWith("a.bin", StringComparison.Ordinal));

        Assert.Null(without.IdleBlocks);
        Assert.Equal([("D:\\g\\a.bin", 4L, 2)], with.IdleBlocks!.Select(block => (block.Path, block.Block, block.Plays))); // b.bin 은 허용되지 않음
        Assert.Equal(8UL, with.IdleFileReferences!["D:\\g\\a.bin"]);
        Assert.Equal(Describe(without), Describe(with));
        Assert.Equal(without.Files, with.Files);
        Assert.Equal(without.FileReferences, with.FileReferences);
        Assert.Equal(without.MatchBlocks, with.MatchBlocks);
    }

    [Theory]
    [InlineData("[[0, 1, 2, 5], [0, 1, 2, 6]]")] // 같은 (파일, 블록) 이 중복
    [InlineData("[[9, 1, 2, 5]]")] // 파일 인덱스가 목록 밖
    [InlineData("[[0, 1, 1, 5]]")] // 나온 플레이 수가 2 미만
    [InlineData("\"broken\"")] // 배열이 아님
    public void AMalformedMatchPartIsDroppedButTheStoredKeysAreStillRead(string matchBlocks)
    {
        LoadPhaseSetFile source = File2(new LoadPhaseKeySet("1:cod.exe", [B("D:\\g\\a.bin", 3, 1.5, 0.8)], [3.5], 3)) with
        {
            MatchPlays = 2,
            MatchBlocks = [new LoadPhaseMatchBlock("D:\\g\\a.bin", 7, 4, 1)],
        };
        string path = _dir.Combine("broken-match.json");
        LoadPhaseSetStore.Write(path, source);
        string text = File.ReadAllText(path);
        int start = text.IndexOf("\"match_blocks\":", StringComparison.Ordinal);
        Assert.True(start > 0);
        int end = text.LastIndexOf(']');
        File.WriteAllText(path, text[..start] + "\"match_blocks\": " + matchBlocks + text[(end + 1)..]);

        LoadPhaseSetFile? read = LoadPhaseSetStore.Read(path);

        Assert.NotNull(read);
        Assert.Equal([B("D:\\g\\a.bin", 3, 1.5, 0.8)], Assert.Single(read!.Keys).Blocks); // 기존 열쇠는 그대로
        Assert.Null(read.MatchBlocks);
        Assert.Equal(0, read.MatchPlays);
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
    public void FileReferencesRoundTripAndRowsDropAFileWhoseCurrentIdDiffersOrCannotBeConfirmed()
    {
        LoadPhaseSetFile file = File2(new LoadPhaseKeySet("1:cod.exe", [B("D:\\g\\a.bin", 0, 1), B("D:\\g\\b.bin", 0, 2)], [], 2)) with
        {
            FileReferences = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase) { ["D:\\g\\a.bin"] = 0xABCD }, // b 는 ID 없이 만든 옛 기록
        };
        string path = _dir.Combine("refs.json");

        LoadPhaseSetStore.Write(path, file);
        LoadPhaseSetFile read = LoadPhaseSetStore.Read(path)!;

        Assert.Equal(0xABCDUL, read.SavedFileReference("D:\\g\\a.bin"));
        Assert.Null(read.SavedFileReference("D:\\g\\b.bin"));
        Assert.Equal(2, File.ReadAllText(path).Split("file_ref").Length); // ID 가 있는 파일만 적음
        Assert.Equal(["a.bin", "b.bin"], read.Rows(_ => Stat(), null, _ => 0xABCD).Select(r => Path.GetFileName(r.Path)));
        Assert.Equal(["b.bin"], read.Rows(_ => Stat(), null, _ => 0x1234).Select(r => Path.GetFileName(r.Path))); // 같은 크기·시각이어도 ID 가 다름 (교체)
        Assert.Equal(["b.bin"], read.Rows(_ => Stat(), null, _ => null).Select(r => Path.GetFileName(r.Path))); // 지금 ID 를 읽지 못함
        Assert.Equal(["b.bin"], read.Rows(_ => Stat()).Select(r => Path.GetFileName(r.Path))); // 조회 함수를 주지 않으면 확인할 수 없음

        string plain = _dir.Combine("plain-refs.json");
        LoadPhaseSetStore.Write(plain, File2(new LoadPhaseKeySet("1:cod.exe", [B("D:\\g\\a.bin", 0, 1)], [], 2)));
        Assert.DoesNotContain("file_ref", File.ReadAllText(plain), StringComparison.Ordinal); // ID 를 적지 않으면 기존 파일과 같은 모양
        Assert.Null(LoadPhaseSetStore.Read(plain)!.FileReferences);
    }

    [Fact]
    public void ChangeTimesRoundTripAndMatchRangesRequireTheSameSavedChangeTimeForOverlappingPaths()
    {
        const string path = "D:\\g\\a.bin";
        const long changeTime = 987_654;
        LoadPhaseMatchBlock block = new(path, 7, 2, 123);
        LoadPhaseSetFile source = File2(new LoadPhaseKeySet("1:cod.exe", [B(path, 0, 1)], [], 2)) with
        {
            MatchBlocks = [],
            FileReferences = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase) { [path] = 17 },
            ChangeTimes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [path] = changeTime },
        };
        LoadPhaseSetFile update = File2() with
        {
            MatchPlays = 2,
            MatchBlocks = [block],
            FileReferences = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase) { [path] = 17 },
            ChangeTimes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [path] = changeTime },
        };
        string savedPath = _dir.Combine("change-time-set.json");

        LoadPhaseSetStore.Write(savedPath, source);
        LoadPhaseSetFile read = LoadPhaseSetStore.Read(savedPath)!;
        LoadPhaseSetFile sameGeneration = read.WithMatchRangesFrom(update);
        LoadPhaseSetFile changedGeneration = (read with
        {
            ChangeTimes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [path] = changeTime + 1 },
        }).WithMatchRangesFrom(update);

        Assert.Equal(changeTime, read.SavedChangeTime(path));
        Assert.Contains("change_time_ticks", File.ReadAllText(savedPath), StringComparison.Ordinal);
        Assert.Equal([block], sameGeneration.MatchBlocks);
        Assert.Empty(changedGeneration.MatchBlocks!);
        Assert.Null(LoadPhaseSetStore.Read(_dir.Combine("missing-change-time.json"))?.SavedChangeTime(path));
    }

    [Fact]
    public void MatchRangesMergeAnOverlappingPathOnlyWhenBothSavedGenerationsMatch()
    {
        const string path = "D:\\g\\a.bin";
        const ulong reference = 17;
        LoadPhaseMatchBlock block = new(path, 7, 2, 123);
        LoadPhaseSetFile old = File2(new LoadPhaseKeySet("1:cod.exe", [B(path, 0, 1)], [], 2)) with
        {
            MatchBlocks = [],
            FileReferences = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase) { [path] = reference },
            ChangeTimes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [path] = 5 },
        };
        LoadPhaseSetFile update = File2() with
        {
            MatchPlays = 2,
            MatchBlocks = [block],
            FileReferences = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase) { [path] = reference },
            ChangeTimes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [path] = 5 },
        };

        LoadPhaseSetFile sameGeneration = old.WithMatchRangesFrom(update);
        LoadPhaseSetFile changedGeneration = (old with
        {
            FileReferences = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase) { [path] = reference + 1 },
        }).WithMatchRangesFrom(update);
        LoadPhaseSetFile unknownGeneration = (old with { FileReferences = null }).WithMatchRangesFrom(update);

        Assert.Equal([block], sameGeneration.MatchBlocks);
        Assert.Equal(reference, sameGeneration.SavedFileReference(path));
        Assert.Empty(changedGeneration.MatchBlocks!);
        Assert.Empty(unknownGeneration.MatchBlocks!);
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

    [Fact]
    public void BuilderUsesTheHighestScoresAcrossKeysBeforeApplyingEitherCap()
    {
        var table = new LoadPhasePaths();
        LoadPhaseRecord Phase(int run, int order, long? block)
        {
            var phase = new LoadPhaseRecord(run, order, "cod.exe") { WindowS = 50 };
            if (block is { } value)
            {
                phase.Need[LoadPhaseSet.KeyOf(table.Id("D:\\g\\a.bin"), value)] = 1;
            }

            return phase;
        }

        LoadPhasePlayRecord Play(int run) => new(run, run.ToString(), DateTimeOffset.UnixEpoch.AddHours(run),
            [Phase(run, 1, run == 1 ? 0L : (long?)null), Phase(run, 2, 1)], new HashSet<string>());
        LoadPhaseSetRule includeOneAppearance = new(true, 0, 1, 2);
        LoadPhaseSetFile built = LoadPhaseSetBuilder.Build([Play(1), Play(2)], table, _ => Stat(100 * Block), _ => false, 1, includeOneAppearance,
            DateTimeOffset.UnixEpoch, LoadPhaseSetRule.FillByFrequency, 1);

        Assert.Equal(["1:cod.exe", "2:cod.exe"], built.Keys.Select(key => key.Key));
        Assert.Empty(built.Keys[0].Blocks);
        Assert.Equal([("D:\\g\\a.bin", 1L, 1d)], built.Keys[1].Blocks.Select(block => (block.Path, block.Block, block.Score)));
        Assert.Empty(built.Keys[0].ResidentBlocks!);
        Assert.Equal([("D:\\g\\a.bin", 1L, 1d)], built.Keys[1].ResidentBlocks!.Select(block => (block.Path, block.Block, block.Score)));
    }

    [Fact]
    public void ResidentBlocksRoundTripAndReplaceTheReadListBlocksAsCandidatesWhileTheReadListRowsIgnoreThem()
    {
        LoadPhaseSetFile file = File2(
            new LoadPhaseKeySet("1:cod.exe", [B("D:\\g\\a.bin", 3, 1.5, 0.8)], [], 3, null, null, [B("D:\\g\\a.bin", 3, 1.5, 0.8), B("D:\\g\\b.bin", 7, 2, 0.6)]),
            new LoadPhaseKeySet("2:cod.exe", [B("D:\\g\\a.bin", 3, 4, 0.9), B("D:\\g\\a.bin", 4, 5, 0.5)], [], 3, null, null, [B("D:\\g\\a.bin", 3, 4, 0.9), B("D:\\g\\a.bin", 4, 5, 0.5), B("D:\\g\\B.bin", 7, 6, 0.7)]));
        string path = _dir.Combine("resident.json");

        LoadPhaseSetStore.Write(path, file);
        LoadPhaseSetFile read = LoadPhaseSetStore.Read(path)!;

        Assert.Equal([B("D:\\g\\a.bin", 3, 1.5, 0.8), B("D:\\g\\b.bin", 7, 2, 0.6)], read.Keys[0].ResidentBlocks);
        Assert.Equal(3, read.Keys[1].ResidentBlocks!.Count);
        Assert.Equal(
            [("D:\\g\\a.bin", 3L, 0.9), ("D:\\g\\b.bin", 7L, 0.7), ("D:\\g\\a.bin", 4L, 0.5)], // 중복 블록은 뒤 구간의 더 높은 점수를 사용
            read.Candidates().Select(c => (c.Path, c.Block, c.Score)));
        Assert.Equal([("D:\\g\\a.bin", 3 * Block), ("D:\\g\\a.bin", 4 * Block)], read.Rows(_ => Stat()).Select(r => (r.Path, r.Offset)).Order()); // 지시 파일 전용 블록은 읽기 목록에 들지 않음
    }

    [Fact]
    public void AFileWithoutResidentBlocksIsWrittenWithoutTheKeyUsesTheReadListAsCandidatesAndAMalformedListIsRejected()
    {
        string plain = _dir.Combine("plain.json");
        LoadPhaseSetFile old = File2(new LoadPhaseKeySet("1:cod.exe", [B("D:\\g\\a.bin", 0, 1)], [], 2));
        LoadPhaseSetStore.Write(plain, old);

        Assert.DoesNotContain("resident_blocks", File.ReadAllText(plain), StringComparison.Ordinal);
        Assert.Equal([("D:\\g\\a.bin", 0L)], old.Candidates().Select(c => (c.Path, c.Block))); // 지시 파일 전용 블록이 없는 옛 파일
        string bad = _dir.Combine("bad-resident.json");
        File.WriteAllText(bad, File.ReadAllText(plain).Replace("\"blocks\"", "\"resident_blocks\": [[9, 9, 9, 9]], \"blocks\"", StringComparison.Ordinal));
        Assert.Null(LoadPhaseSetStore.Read(bad)); // 파일 번호가 범위 밖
    }

    [Fact]
    public void TheFrequencyRuleKeepsOneTimeBlocksAndSparseFilesInTheResidentListWhileTheReadListKeepsTheOldRule()
    {
        var table = new LoadPhasePaths();
        LoadPhasePlayRecord[] plays =
        [
            Play(1, table, 5, [], ("a.bin", 0, 1), ("a.bin", 1, 2), ("sparse.bin", 0, 1)),
            Play(2, table, 7, [], ("a.bin", 0, 1), ("a.bin", 1, 2), ("sparse.bin", 0, 1), ("once.bin", 0, 3)),
        ];
        LoadRefillFileStat? Stat(string p) => new LoadRefillFileStat(100 * Block, 1);

        LoadPhaseSetFile built = LoadPhaseSetBuilder.Build(plays, table, Stat, p => p.EndsWith("sparse.bin", StringComparison.Ordinal), 8, LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch,
            LoadPhaseSetRule.FillByFrequency, 8);

        LoadPhaseKeySet key = Assert.Single(built.Keys);
        Assert.All(key.Blocks, b => Assert.EndsWith("a.bin", b.Path, StringComparison.Ordinal)); // 읽기 목록: 한 번만 나온 블록과 스파스 파일은 지금처럼 뺌
        Assert.Equal(2, key.Blocks.Count);
        List<(string Path, long Block, double Score, double TauS)> resident = [.. key.ResidentBlocks!];
        Assert.Equal(4, resident.Count);
        Assert.Equal("once.bin", Path.GetFileName(resident[^1].Path)); // 한 번만 나온 블록은 점수가 낮아 맨 뒤
        Assert.True(resident[^1].Score < resident[0].Score);
        Assert.Contains(resident, b => b.Path.EndsWith("sparse.bin", StringComparison.Ordinal));
        Assert.Equal(3, built.Files.Count);

        Assert.Equal(3, LoadPhaseSetBuilder.Build(plays, table, Stat, _ => false, 8, LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch, LoadPhaseSetRule.FillByFrequency, 3).Keys[0].ResidentBlocks!.Count); // 자기 상한
        Assert.Null(LoadPhaseSetBuilder.Build(plays, table, Stat, _ => false, 8, LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch).Keys[0].ResidentBlocks); // 새 규칙을 주지 않으면 지금 그대로
    }

    private static LoadPhasePlayRecord Marked(LoadPhasePlayRecord play, ulong aReference, long mtime = 1) =>
        play with
        {
            TraceFiles = new Dictionary<string, IoSummaryFile>(StringComparer.OrdinalIgnoreCase)
            {
                ["D:\\g\\a.bin"] = new IoSummaryFile("D:\\g\\a.bin", false, aReference, 100 * Block, mtime),
                ["D:\\g\\b.bin"] = new IoSummaryFile("D:\\g\\b.bin", false, 5, 100 * Block, mtime),
            },
        };

    [Fact]
    public void ABlockOfAFileReplacedBeforeLearningLeavesThatPlaysCountForFirstLoadAndResidentAndTheAdoptedIdIsSaved()
    {
        var table = new LoadPhasePaths();
        LoadPhasePlayRecord[] Plays(ulong firstPlayA) =>
        [
            Marked(Play(1, table, 5, [], ("a.bin", 0, 1), ("a.bin", 1, 2), ("b.bin", 0, 1)), firstPlayA),
            Marked(Play(2, table, 7, [], ("a.bin", 0, 1), ("a.bin", 1, 2), ("b.bin", 0, 1)), 8),
        ];
        LoadRefillFileStat? Stat(string p) => new LoadRefillFileStat(100 * Block, 1);
        ulong? Now(string p) => p.EndsWith("a.bin", StringComparison.Ordinal) ? 8UL : 5UL;
        LoadPhaseSetFile Build(LoadPhasePlayRecord[] plays, Func<string, ulong?>? reference) =>
            LoadPhaseSetBuilder.Build(plays, table, Stat, _ => false, 8, LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch, LoadPhaseSetRule.FillByFrequency, 8, null, reference);

        // 플레이 1 은 a.bin 의 ID 7 을 읽었는데 지금은 ID 8 (같은 크기·시각의 교체 파일): 그 플레이의 a.bin 블록은 세지 않아 한 번만 나온 블록이 되고 읽기 목록 (두 번 이상) 에서 빠짐
        LoadPhaseKeySet replaced = Assert.Single(Build(Plays(7), Now).Keys);
        Assert.Equal(["D:\\g\\b.bin"], replaced.Blocks.Select(b => b.Path).Distinct());
        Assert.Equal(1 / 1.8, replaced.ResidentBlocks!.Single(b => b.Path.EndsWith("a.bin", StringComparison.Ordinal) && b.Block == 0).Score, 6); // 가중 1 ÷ (0.8 + 1)

        LoadPhaseSetFile same = Build(Plays(8), Now);
        Assert.Equal(["D:\\g\\a.bin", "D:\\g\\b.bin"], Assert.Single(same.Keys).Blocks.Select(b => b.Path).Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(8UL, same.SavedFileReference("D:\\g\\a.bin")); // 채택한 세대의 ID 를 집합에 남김
        Assert.Equal(5UL, same.SavedFileReference("D:\\g\\b.bin"));

        // 지금 ID 를 읽지 못하거나 조회 함수가 없으면 ID 를 남긴 플레이는 확인할 수 없어 모두 뺌: 집합에 ID 도 남지 않음
        Assert.Empty(Assert.Single(Build(Plays(8), _ => null).Keys).Blocks);
        LoadPhaseSetFile unconfirmed = Build(Plays(8), null);
        Assert.Empty(Assert.Single(unconfirmed.Keys).Blocks);
        Assert.Null(unconfirmed.FileReferences);

        // 저장한 수정 시각이 지금과 다른 (제자리 수정) 플레이도 뺌
        LoadPhasePlayRecord[] modified = [Marked(Play(1, table, 5, [], ("a.bin", 0, 1)), 8, mtime: 2), Marked(Play(2, table, 7, [], ("a.bin", 0, 1)), 8)];
        Assert.Empty(Assert.Single(Build(modified, Now).Keys).Blocks);
    }

    [Fact]
    public void DiskLogPlaysFeedOnlyTheMatchBlocksAndLeaveTheFirstLoadKeysAndThePlayCountExactlyAsWithoutThem()
    {
        var table = new LoadPhasePaths();
        LoadPhasePlayRecord[] plays = [Play(1, table, 5, [], ("a.bin", 0, 1), ("a.bin", 1, 2)), Play(2, table, 7, [], ("a.bin", 0, 1), ("a.bin", 1, 2))];
        long key = LoadPhaseSet.KeyOf(table.Id("D:\\g\\a.bin"), 3);
        LoadPhasePlayRecord Disk(int number) => new(0, $"disk-{number}", DateTimeOffset.UnixEpoch.AddHours(10 + number), [], new HashSet<string>())
        {
            MatchNeed = new Dictionary<long, float> { [key] = 1 },
            MatchWindowCovered = true,
            MatchPlayId = $"csv-{number}",
            FromDiskLog = true,
        };
        LoadRefillFileStat? Stat(string p) => new LoadRefillFileStat(100 * Block, 1);

        LoadPhaseSetFile without = LoadPhaseSetBuilder.Build(plays, table, Stat, _ => false, 8, LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch, LoadPhaseSetRule.FillByFrequency, 8);
        LoadPhaseSetFile with = LoadPhaseSetBuilder.Build(plays, table, Stat, _ => false, 8, LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch, LoadPhaseSetRule.FillByFrequency, 8,
            null, null, [Disk(1), Disk(2)]);

        Assert.Equal(Describe(without), Describe(with)); // 첫 로딩 목록·지시 파일 전용 블록·틈·플레이 수가 같음
        Assert.Empty(without.MatchBlocks!);
        Assert.Equal([new LoadPhaseMatchBlock("D:\\g\\a.bin", 3, 2, DateTimeOffset.UnixEpoch.AddHours(12).UtcTicks)], with.MatchBlocks);
        Assert.Equal((0, 2), (without.MatchPlays, with.MatchPlays));
        Assert.Equal((2, 2), (without.Plays, with.Plays));
    }

    private static string Describe(LoadPhaseSetFile file) => string.Join(";", file.Keys.Select(k =>
        $"{k.Key}|{k.Phases}|{string.Join(",", k.Blocks)}|{string.Join(",", k.Gaps)}|{(k.ResidentBlocks is null ? "-" : string.Join(",", k.ResidentBlocks))}")) + $"|plays {file.Plays}";

    [Fact]
    public void AnAppearanceInAPlayThatEndedBeforeTheFileWasLastWrittenDoesNotCount()
    {
        var table = new LoadPhasePaths();
        LoadPhasePlayRecord[] plays = [Play(1, table, 5, [], ("a.bin", 0, 1)), Play(2, table, 7, [], ("a.bin", 0, 1))]; // 플레이 1 은 +1시간, 2 는 +2시간에 관찰 시작
        long between = DateTimeOffset.UnixEpoch.AddHours(1.5).UtcTicks;

        LoadPhaseKeySet key = Assert.Single(LoadPhaseSetBuilder.Build(plays, table, _ => new LoadRefillFileStat(100 * Block, between), _ => false, 8, LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch,
            LoadPhaseSetRule.FillByFrequency, 8).Keys);

        Assert.Equal(1d, Assert.Single(key.Blocks).Score); // 읽기 목록은 지금 규칙 그대로
        Assert.Equal(1 / 1.8, Assert.Single(key.ResidentBlocks!).Score, 6); // 파일이 바뀌기 전 플레이 1 의 기록은 세지 않아 가중 1 ÷ (0.8 + 1)
    }
}
