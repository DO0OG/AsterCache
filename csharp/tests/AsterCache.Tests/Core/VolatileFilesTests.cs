using System.Text.Json;
using AsterCache.Core.Plan;
using Xunit;

namespace AsterCache.Tests.Core;

/// 게임이 임시 파일에 써서 바꿔 넣는 파일과, 업데이트가 아닌데 플레이 사이에 바뀐 파일을 가변으로 고르는 순수 판정.
public sealed class VolatileFilesTests
{
    private static HashSet<string> Known(params string[] paths) => new(paths, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void AWriteToAKnownFilesPathPlusAShortSuffixPointsAtTheKnownFile()
    {
        HashSet<string> known = Known(@"D:\game\cod26\shadercache\code_post_gfx.psolib", @"D:\game\data.bin");
        string[] written =
        [
            @"D:\game\cod26\shadercache\code_post_gfx.psolib.tmp", // 접미사 4자
            @"D:\game\data.bin~", // 접미사 1자
            @"D:\game\DATA.BIN.new", // 대소문자가 달라도 같은 파일
            @"D:\game\data.bin.0123456789", // 접미사가 8자를 넘음
            @"D:\game\other.log.tmp", // 알려진 파일이 아님
            @"D:\game\data.bin\x", // 폴더 경계를 넘는 꼬리
            @"D:\game\data.bin", // 접미사가 없는 쓰기는 이미 쓰기 표시가 따로 잡음
        ];

        string[] replaced = [.. VolatileFiles.TempReplaced(written, known)];

        Assert.Equal([@"D:\game\cod26\shadercache\code_post_gfx.psolib", @"D:\game\data.bin", @"D:\game\data.bin"], replaced); // 알려진 파일에 저장된 표기
    }

    [Fact]
    public void ThePlanReasonKeepsFilesTheGameWroteAndNeverJudgesByNameOrExtension()
    {
        var marks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [@"D:\game\a.dcache"] = VolatileFiles.DirectWriteReason,
            [@"D:\game\b.psolib"] = VolatileFiles.TempReplacedReason,
            [@"D:\game\c.xsub"] = VolatileFiles.ChangedAloneReason,
            [@"D:\game\d.ff"] = VolatileFiles.ConfirmedReplacementReason,
        };

        Assert.Null(VolatileFiles.PlanReason(@"D:\game\a.dcache", marks)); // 게임이 쓴 파일 (직접 쓰기)
        Assert.Null(VolatileFiles.PlanReason(@"D:\game\b.psolib", marks)); // 게임이 쓴 파일 (임시 파일에 써서 바꿔 넣음)
        Assert.Equal(VolatileFiles.ChangedAloneReason, VolatileFiles.PlanReason(@"D:\game\c.xsub", marks));
        Assert.Equal(VolatileFiles.ConfirmedReplacementReason, VolatileFiles.PlanReason(@"D:\game\d.ff", marks));
        Assert.Null(VolatileFiles.PlanReason(@"D:\game\settings.json", marks)); // 이름·확장자만으로는 빼지 않음
        Assert.Null(VolatileFiles.PlanReason(@"D:\game\run.log", marks));
        Assert.Equal(VolatileFiles.BrowserCacheRule, VolatileFiles.PlanReason(@"D:\game\webcache\x.bin", marks));
        Assert.True(VolatileFiles.IsWrittenByGame(@"D:\game\a.dcache", marks));
        Assert.False(VolatileFiles.IsWrittenByGame(@"D:\game\c.xsub", marks));
    }

    [Fact]
    public void TheIdleLiftKeepsOutBrowserCachesSettingsLogsSavesAndFilesReplacedThroughAnotherNameButAllowsInPlaceWrittenCacheFiles()
    {
        var marks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [@"D:\game\xpak_cache\direct.xpakdata"] = VolatileFiles.DirectWriteReason,
            [@"D:\game\xpak_cache\changed.xpakdata"] = VolatileFiles.ChangedAloneReason,
            [@"D:\game\shader.psolib"] = VolatileFiles.TempReplacedReason,
            [@"D:\game\swapped.bin"] = VolatileFiles.ConfirmedReplacementReason,
        };

        Assert.Null(VolatileFiles.IdleLiftExclusion(@"D:\game\xpak_cache\direct.xpakdata", marks));
        Assert.Null(VolatileFiles.IdleLiftExclusion(@"D:\game\xpak_cache\changed.xpakdata", marks));
        Assert.Null(VolatileFiles.IdleLiftExclusion(@"D:\game\xpak_cache\cache_001.xpakdata", marks)); // 이름 규칙 (cache*) 만으로 가변인 캐시 파일
        Assert.Equal(VolatileFiles.TempReplacedReason, VolatileFiles.IdleLiftExclusion(@"D:\game\shader.psolib", marks));
        Assert.Equal(VolatileFiles.ConfirmedReplacementReason, VolatileFiles.IdleLiftExclusion(@"D:\game\swapped.bin", marks));
        Assert.Equal(VolatileFiles.BrowserCacheRule, VolatileFiles.IdleLiftExclusion(@"D:\game\webcache\data_1", marks));
        Assert.Equal(VolatileFiles.BrowserCacheRule, VolatileFiles.IdleLiftExclusion(@"D:\game\Cookies", marks));
        foreach (string name in new[] { "game.log", "options.ini", "profile.json", "slot1.sav", "settings_local.dat", "SETTINGS.bin", "notes.txt" })
        {
            Assert.Equal(VolatileFiles.NameRule, VolatileFiles.IdleLiftExclusion(@"D:\game\" + name, marks)); // 설정·로그·세이브
        }
    }

    [Fact]
    public void ABulkChangeWithinTheWindowCountsAsAnUpdateAndTheOthersStayAlone()
    {
        long second = TimeSpan.TicksPerSecond;
        long t0 = 134_000_000_000_000_000;
        (string Path, long MTimeTicks)[] changed =
        [
            ("a", t0), ("b", t0 + (3 * second)), ("c", t0 + (10 * second)), ("d", t0 + (20 * second)), // 20초 안에 4개: 업데이트
            ("shader1", t0 + (600 * second)), ("shader2", t0 + (900 * second)), ("shader3", t0 + (1500 * second)), // 몇 분씩 떨어진 개별 변경
        ];

        string[] alone = [.. VolatileFiles.ChangedAlone(changed)];

        Assert.Equal(["shader1", "shader2", "shader3"], alone);
    }

    [Fact]
    public void FewerThanTheBulkCountAreAllChangedAloneEvenWhenCloseTogether()
    {
        long t0 = 134_000_000_000_000_000;

        string[] alone = [.. VolatileFiles.ChangedAlone([("a", t0), ("b", t0 + 1), ("c", t0 + 2)])];

        Assert.Equal(["a", "b", "c"], alone);
        Assert.Empty(VolatileFiles.ChangedAlone([]));
    }

    [Fact]
    public void DirectWriteOutranksConfirmedReplacementAndConfirmedReplacementOutranksInference()
    {
        const string path = @"D:\game\asset.bin";
        string[] known = [path];
        VolatileFiles.FileChange[] changes = [new(path, 10, true, true)];

        Dictionary<string, string> inferredAndConfirmed = VolatileFiles.ClassifyChanges([path + ".tmp"], known, _ => false, changes);
        Dictionary<string, string> directAndConfirmed = VolatileFiles.ClassifyChanges([path + ".tmp", path], known, _ => false, changes);

        Assert.Equal(VolatileFiles.ConfirmedReplacementReason, inferredAndConfirmed[path]);
        Assert.Equal(VolatileFiles.DirectWriteReason, directAndConfirmed[path]);
    }

    [Theory]
    [InlineData(3, 10, true)]
    [InlineData(4, 10, false)]
    [InlineData(4, 61, true)]
    public void AConfirmedReplacementUsesTheSameBulkWindowRuleAsOtherChanges(int count, int spacingSeconds, bool expected)
    {
        const long first = 134_000_000_000_000_000;
        string[] paths = [.. Enumerable.Range(0, count).Select(index => $"D:\\game\\asset{index}.bin")];
        VolatileFiles.FileChange[] changes = [.. paths.Select((path, index) => new VolatileFiles.FileChange(
            path, first + (index * spacingSeconds * TimeSpan.TicksPerSecond), true, index == 0))];

        Dictionary<string, string> marks = VolatileFiles.ClassifyChanges([], paths, _ => false, changes);

        Assert.Equal(expected, marks.TryGetValue(paths[0], out string? reason));
        if (expected)
        {
            Assert.Equal(VolatileFiles.ConfirmedReplacementReason, reason);
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(20)]
    public void AConfirmedReplacementInABulkGroupWithTempNameEvidenceKeepsTheConfirmedReason(int spacingSeconds)
    {
        const long first = 134_000_000_000_000_000;
        string[] paths = [.. Enumerable.Range(0, VolatileFiles.BulkChangedFiles).Select(index => $"D:\\game\\asset{index}.bin")];
        VolatileFiles.FileChange[] changes = [.. paths.Select((path, index) => new VolatileFiles.FileChange(
            path, first + (index * spacingSeconds * TimeSpan.TicksPerSecond), true, index == 0))];

        Dictionary<string, string> marks = VolatileFiles.ClassifyChanges([paths[0] + ".tmp"], paths, _ => false, changes);

        Assert.Equal(VolatileFiles.ConfirmedReplacementReason, marks[paths[0]]);
        Assert.Single(marks);
    }

    [Fact]
    public void AChangeTimeChangeAloneIsNotAConfirmedReplacement()
    {
        const string path = @"D:\game\asset.bin";
        var change = new VolatileFiles.FileChange(path, 134_000_000_000_000_000, false, ChangeTimeChanged: true);

        Dictionary<string, string> marks = VolatileFiles.ClassifyChanges([], [path], _ => false, [change]);

        Assert.Equal(VolatileFiles.ChangedAloneReason, marks[path]);
    }

    [Fact]
    public void CSharpVolatileRuleMatchesAllSharedCSharpCases()
    {
        string root = FindRepositoryRoot();
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "testdata", "volatile_file_cases.json")));
        JsonElement[] cases = [.. document.RootElement.EnumerateArray().Where(item => item.GetProperty("target").GetString() == "csharp")];

        foreach (JsonElement item in cases)
        {
            string id = item.GetProperty("id").GetString()!;
            JsonElement input = item.GetProperty("input");
            JsonElement expected = item.GetProperty("expect");
            string target = input.GetProperty("path").GetString()!;
            string[] written = input.GetProperty("written").EnumerateArray().Select(path => path.GetString()!).ToArray();
            string[] known = item.TryGetProperty("known", out JsonElement knownElement)
                ? knownElement.EnumerateArray().Select(path => path.GetString()!).ToArray()
                : [target];
            var neighborValues = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
            if (input.TryGetProperty("neighbor_exists", out JsonElement neighbors))
            {
                foreach (JsonProperty neighbor in neighbors.EnumerateObject())
                {
                    neighborValues[neighbor.Name] = neighbor.Value.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => null,
                    };
                }
            }

            bool originalChanged = input.TryGetProperty("original_changed", out JsonElement original)
                && original.ValueKind == JsonValueKind.True;
            bool idChanged = input.TryGetProperty("file_id_changed", out JsonElement fileIdChanged) && fileIdChanged.GetBoolean();
            long[] changedAt = input.TryGetProperty("changed_mtime_seconds", out JsonElement times)
                ? [.. times.EnumerateArray().Select(value => value.GetInt64())]
                : originalChanged ? [0] : [];
            var changes = new List<VolatileFiles.FileChange>();
            for (int index = 0; index < changedAt.Length; index++)
            {
                string path = index == 0 ? target : $"{target}#bulk-{index}";
                if (index > 0)
                {
                    known = [.. known, path];
                }

                changes.Add(new VolatileFiles.FileChange(path, changedAt[index] * TimeSpan.TicksPerSecond,
                    index > 0 || originalChanged, index == 0 && idChanged));
            }

            Dictionary<string, string> marks = VolatileFiles.ClassifyChanges(written, known,
                path => neighborValues.TryGetValue(path, out bool? exists) ? exists : false, changes);
            bool volatileFile = marks.TryGetValue(target, out string? reason);
            Assert.Equal(expected.GetProperty("csharp_volatile").GetBoolean(), volatileFile);
            if (volatileFile)
            {
                string kind = expected.GetProperty("kind").GetString()!;
                Assert.True(kind switch
                {
                    "direct_write" => reason == VolatileFiles.DirectWriteReason,
                    "confirmed_replacement" => reason == VolatileFiles.ConfirmedReplacementReason,
                    "inferred" => reason is VolatileFiles.TempReplacedReason or VolatileFiles.ChangedAloneReason,
                    _ => false,
                }, id);
            }
        }

        Assert.Equal(16, cases.Length);
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "testdata", "volatile_file_cases.json")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("testdata/volatile_file_cases.json was not found");
    }
}
