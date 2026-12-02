using AsterCache.Tests.Windows;
using Xunit;

namespace AsterCache.Tests.Cli;

[Collection(CliTests.VolumeSeam)]
public sealed class ResidentPlanCliTests
{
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
