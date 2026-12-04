using AsterCache.Cli.Commands;
using AsterCache.Core.Json;
using AsterCache.Tests.Windows;
using Xunit;

namespace AsterCache.Tests.Cli;

[Collection(CliTests.VolumeSeam)]
public sealed class ResidentPlanCliTests
{
    [Fact]
    public void SetSummaryReportsMatchRangesSeparatelyFromTheLegacyRangeBytes()
    {
        JObject set = new()
        {
            { "source", "load_phases" },
            { "bytes", 65_536L },
            { "files", new List<object?>
                {
                    new JObject { { "hold", true } },
                    new JObject { { "hold", false } },
                }
            },
            { "ranges", new List<object?> { new List<object?> { 0L, 0L, 65_536L, 7L } } },
            { "match_ranges", new List<object?> { new List<object?> { 1L, 0L, 32_768L, 6L } } },
        };

        JObject summary = ResidentPlanCommand.SummarizeSet("game", set);

        Assert.Equal(65_536L, summary["bytes"]);
        Assert.Equal(65_536L, summary["grade_bytes"] is List<object?> grades ? grades.Sum(value => (long)value!) : -1L);
        Assert.Equal(32_768L, summary["match_bytes"]);
        Assert.Equal(1L, summary["match_ranges"]);
        Assert.Equal(32_768L, summary["match_grade_bytes"] is List<object?> matchGrades ? (long)matchGrades[6]! : -1L);
    }

    [Theory]
    [InlineData("resident_plan.json")]
    [InlineData("RESIDENT_PLAN.JSON")]
    public void AnOutputNamedLikeTheServicesPlanFileIsRefusedWhicheverInputFolderIsGiven(string name)
    {
        using var input = new TempDir();
        using var other = new TempDir();
        string output = other.Combine(name);

        (int code, _, _) = CliTests.Run("resident-plan", "--data-dir", input.Path, "--out", output);

        Assert.NotEqual(0, code);
        Assert.False(File.Exists(output));
    }
}
