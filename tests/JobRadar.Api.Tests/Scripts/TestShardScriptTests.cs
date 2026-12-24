using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JobRadar.Api.Tests.Scripts;

/// <summary>
/// scripts/test-shard.py builds each CI shard's <c>dotnet test</c> command, and ci.yml uploads what it writes. The script
/// runs with <c>--command</c>, which prints the command without starting dotnet.
/// </summary>
public sealed partial class TestShardScriptTests
{
    [PythonTheory]
    [InlineData("worker")]
    [InlineData("api-hosts-1")]
    [InlineData("api-hosts-2")]
    [InlineData("api-rest")]
    public void EveryShardRunsWithBlameHangAndNoMemoryDump(string shard)
    {
        var command = Command(shard);

        Assert.Equal(["dotnet", "test"], command.Take(2));
        Assert.Contains("--blame-hang", command);
        Assert.Equal("none", ValueOf(command, "--blame-hang-dump-type"));
    }

    [PythonTheory]
    [InlineData("worker")]
    [InlineData("api-hosts-1")]
    [InlineData("api-hosts-2")]
    [InlineData("api-rest")]
    public void TheHangTimeoutIsAboveZeroAndBelowTheTestJobsLimit(string shard)
    {
        var timeout = ParseDuration(ValueOf(Command(shard), "--blame-hang-timeout"));

        Assert.True(timeout > TimeSpan.Zero, $"timeout {timeout} must be above zero");
        Assert.True(timeout < TimeSpan.FromMinutes(20), $"timeout {timeout} must stay below 20 minutes");
        Assert.True(timeout < TestJobLimit(), $"timeout {timeout} must stay below the test job's timeout-minutes");
    }

    [PythonTheory]
    [InlineData("worker", "JobRadar.Worker.Tests")]
    [InlineData("api-hosts-1", "JobRadar.Api.Tests")]
    [InlineData("api-hosts-2", "JobRadar.Api.Tests")]
    [InlineData("api-rest", "JobRadar.Api.Tests")]
    public void EveryShardKeepsItsProjectReportAndFilter(string shard, string project)
    {
        var command = Command(shard);
        var filter = Run("--filter", shard).Output.Trim();

        Assert.Equal($"tests/{project}/{project}.csproj", command[2]);
        Assert.Contains("--no-build", command);
        Assert.Equal("TestResults", ValueOf(command, "--results-directory"));
        Assert.Equal($"trx;LogFileName={project}.{shard}.trx", ValueOf(command, "--logger"));
        if (filter.Length == 0)
        {
            Assert.DoesNotContain("--filter", command);
        }
        else
        {
            Assert.Equal(filter, ValueOf(command, "--filter"));
        }
    }

    [PythonFact]
    public void AnUnknownShardPrintsNoCommandAndFails()
    {
        var run = Run("--command", "nope");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("unknown shard", run.Error, StringComparison.Ordinal);
        Assert.Equal(string.Empty, run.Output.Trim());
    }

    [Fact]
    public void TheShardUploadTakesTheTrxAndTheBlameSequenceButNoDump()
    {
        var step = UploadStep();

        Assert.Contains("TestResults/*.trx", step, StringComparison.Ordinal);
        Assert.Contains("TestResults/**/Sequence_*.xml", step, StringComparison.Ordinal);
        Assert.DoesNotContain(".dmp", step, StringComparison.Ordinal);
        Assert.Contains("if: ${{ !cancelled() }}", step, StringComparison.Ordinal);
        Assert.Contains("if-no-files-found: error", step, StringComparison.Ordinal);
        Assert.Contains("name: test-results-${{ matrix.shard }}", step, StringComparison.Ordinal);
    }

    private static List<string> Command(string shard)
    {
        var run = Run("--command", shard);
        Assert.True(run.ExitCode == 0, $"--command {shard} exited {run.ExitCode}: {run.Error}");
        return JsonSerializer.Deserialize<List<string>>(run.Output) ?? throw new InvalidOperationException("no command printed");
    }

    private static string ValueOf(List<string> command, string flag)
    {
        var at = command.IndexOf(flag);
        Assert.True(at >= 0 && at + 1 < command.Count, $"{flag} with a value is missing from: {string.Join(' ', command)}");
        return command[at + 1];
    }

    private static TimeSpan ParseDuration(string value)
    {
        var match = Duration().Match(value);
        Assert.True(match.Success, $"'{value}' is not a number with an ms, s, m or h suffix");
        var amount = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        return match.Groups[2].Value switch
        {
            "ms" => TimeSpan.FromMilliseconds(amount),
            "s" => TimeSpan.FromSeconds(amount),
            "m" => TimeSpan.FromMinutes(amount),
            _ => TimeSpan.FromHours(amount),
        };
    }

    private static string Workflow() => File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "ci.yml"));

    /// <summary>The test job's timeout-minutes: the first one after the job's <c>test:</c> line.</summary>
    private static TimeSpan TestJobLimit()
    {
        var match = TestJobTimeout().Match(Workflow());
        Assert.True(match.Success, "job `test` in ci.yml has no timeout-minutes");
        return TimeSpan.FromMinutes(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
    }

    private static string UploadStep()
    {
        var workflow = Workflow();
        var start = workflow.IndexOf("- name: Upload the shard's report", StringComparison.Ordinal);
        Assert.True(start >= 0, "ci.yml has no `Upload the shard's report` step");
        var next = NextStepOrJob().Match(workflow, start + 1);
        return next.Success ? workflow[start..next.Index] : workflow[start..];
    }

    private static (int ExitCode, string Output, string Error) Run(params string[] arguments)
    {
        var start = new ProcessStartInfo("python3", ["-I", Path.Combine("scripts", "test-shard.py"), .. arguments])
        {
            WorkingDirectory = FindRepoRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("python3 did not start");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(30)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("test-shard.py did not finish within 30 s");
        }

        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "JobRadar.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("JobRadar.slnx not found above the test output directory");
    }

    private static string? PythonSkipReason() =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, "python3"))) ? null : "python3 is not installed";

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)(ms|s|m|h)$")]
    private static partial Regex Duration();

    [GeneratedRegex(@"^  test:\s*$[\s\S]*?^    timeout-minutes:\s*(\d+)", RegexOptions.Multiline)]
    private static partial Regex TestJobTimeout();

    [GeneratedRegex(@"^\s*- name:|^  \S", RegexOptions.Multiline)]
    private static partial Regex NextStepOrJob();

    /// <summary>A fact skipped only where python3 isn't installed.</summary>
    private sealed class PythonFactAttribute : FactAttribute
    {
        public PythonFactAttribute() => Skip = PythonSkipReason();
    }

    /// <summary>A theory skipped only where python3 isn't installed.</summary>
    private sealed class PythonTheoryAttribute : TheoryAttribute
    {
        public PythonTheoryAttribute() => Skip = PythonSkipReason();
    }
}
