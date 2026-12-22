using JobRadar.Core.Storage;
using JobRadar.Worker;

namespace JobRadar.Worker.Tests;

[Collection(ConsoleCaptureGroup.Name)]
public sealed class RevertScriptCommandTests
{
    [Fact]
    public async Task PrintsOnlyTheScriptForAKnownMigration()
    {
        var run = await RunAsync("AddCvVersions");

        Assert.Equal(0, run.ExitCode);
        Assert.StartsWith(RevertScript.Header + "keeps 20261226090000_AddCvVersions and older", run.Output, StringComparison.Ordinal);
        Assert.Contains("DROP TABLE offer_sources", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP TABLE cv_versions", run.Output, StringComparison.Ordinal);
        Assert.Empty(run.Error);
    }

    [Theory]
    [InlineData]
    [InlineData("NoSuchMigration")]
    [InlineData("AddCvVersions", "AddOwnerCv")]
    public async Task PrintsNoScriptForAnythingElse(params string[] args)
    {
        var run = await RunAsync(args);

        Assert.Equal(2, run.ExitCode);
        Assert.Empty(run.Output);
        Assert.Contains("usage", run.Error, StringComparison.Ordinal);
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(params string[] args)
    {
        var (stdout, stderr) = (Console.Out, Console.Error);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            var exitCode = await WorkerHost.RunAsync(["revert-script", .. args]);
            return (exitCode, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
    }
}
