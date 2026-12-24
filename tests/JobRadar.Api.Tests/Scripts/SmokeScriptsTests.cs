using System.Diagnostics;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace JobRadar.Api.Tests.Scripts;

/// <summary>
/// The local smoke scripts (scripts/compose-smoke.sh, scripts/e2e.sh) run copies of themselves in a temporary repo
/// layout against stub docker, dotnet, curl, npm and npx executables that record their argv and cwd. No Docker needed.
/// The staging-check SQL round trips run against the shared Testcontainers Postgres.
/// </summary>
public sealed partial class SmokeScriptsTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    [BashFact]
    public void ComposeSmokeMigratesAfterComposeUpAndBeforeStartingTheApi()
    {
        using var layout = new ScriptLayout();

        var run = layout.Run("compose-smoke.sh", migrateExit: 0);

        Assert.Equal(0, run.ExitCode);
        var calls = run.Calls;
        var up = IndexOf(calls, "docker compose up -d --wait");
        var migrate = IndexOf(calls, "dotnet src/JobRadar.Worker/bin/Debug/net10.0/JobRadar.Worker.dll migrate");
        var api = IndexOf(calls, "dotnet src/JobRadar.Api/bin/Debug/net10.0/JobRadar.Api.dll");
        Assert.True(up >= 0 && up < migrate && migrate < api, Describe(run));
    }

    [BashFact]
    public void ComposeSmokeStopsWithoutStartingTheApiWhenMigrateFails()
    {
        using var layout = new ScriptLayout();

        var run = layout.Run("compose-smoke.sh", migrateExit: 1);

        Assert.NotEqual(0, run.ExitCode);
        Assert.True(IndexOf(run.Calls, "JobRadar.Worker.dll migrate") >= 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "JobRadar.Api.dll") < 0, Describe(run));
    }

    [BashFact]
    public void ComposeSmokeStopsWhenTheWorkerIsNotBuilt()
    {
        using var layout = new ScriptLayout(withWorkerDll: false);

        var run = layout.Run("compose-smoke.sh", migrateExit: 0);

        Assert.NotEqual(0, run.ExitCode);
        Assert.True(IndexOf(run.Calls, "JobRadar.Api.dll") < 0, Describe(run));
    }

    [BashFact]
    public void E2eOnTheLocalStackMigratesBeforeTheApiAndThenRunsPlaywrightInE2e()
    {
        using var layout = new ScriptLayout();

        var run = layout.Run("e2e.sh", migrateExit: 0);

        Assert.Equal(0, run.ExitCode);
        var calls = run.Calls;
        var up = IndexOf(calls, "docker compose up -d --wait");
        var migrate = IndexOf(calls, "JobRadar.Worker.dll migrate");
        var api = IndexOf(calls, "JobRadar.Api.dll");
        var npm = IndexOf(calls, "npm ci");
        var install = IndexOf(calls, "npx --no-install playwright install --with-deps chromium");
        var npx = IndexOf(calls, "npx --no-install playwright test");
        Assert.True(up >= 0 && up < migrate && migrate < api && api < npm && npm < install && install < npx, Describe(run));
        Assert.EndsWith($"cwd={layout.Root}/e2e", calls[npm], StringComparison.Ordinal);
        Assert.EndsWith($"cwd={layout.Root}/e2e", calls[install], StringComparison.Ordinal);
        Assert.EndsWith($"cwd={layout.Root}/e2e", calls[npx], StringComparison.Ordinal);
    }

    [BashTheory]
    [InlineData("compose-smoke.sh")]
    [InlineData("e2e.sh")]
    public void LocalSmokeStartsTheApiWithNonEmptyAuthSettingsAfterMigrating(string script)
    {
        using var layout = new ScriptLayout();

        var run = layout.Run(script, migrateExit: 0);

        Assert.Equal(0, run.ExitCode);
        var migrate = IndexOf(run.Calls, "JobRadar.Worker.dll migrate");
        var api = IndexOf(run.Calls, "JobRadar.Api.dll");
        Assert.True(migrate >= 0 && migrate < api, Describe(run));
        Assert.Contains("auth=Auth__OwnerEmail:set,Auth__Google__ClientId:set,Auth__Google__ClientSecret:set", run.Calls[api], StringComparison.Ordinal);
    }

    [Fact]
    public void TheRailwayIaCLeavesAuthAndForwardedHeadersVariablesToEachEnvironment()
    {
        var railway = File.ReadAllText(Path.Combine(ScriptLayout.FindRepoRoot(), ".railway", "railway.ts"));
        var ignore = IgnoreList().Match(railway);

        Assert.True(ignore.Success, "no ignore list in .railway/railway.ts");
        Assert.Contains("\"Auth__*\"", ignore.Value, StringComparison.Ordinal);
        Assert.Contains("\"ForwardedHeaders__*\"", ignore.Value, StringComparison.Ordinal);

        // #66 AC13: the staging-only settings are left to each environment; none is managed here.
        foreach (var pattern in new[] { "worker/Ingestion__Sources__fixture__*", "PrivateData__*", "worker/Llm__Steps__*", "worker/Llm__Embeddings__*", "worker/Ranking__Cascade__*" })
        {
            Assert.Contains($"\"{pattern}\"", ignore.Value, StringComparison.Ordinal);
        }

        var managed = ManagedVariable().Matches(railway).Select(m => m.Groups[1].Value).ToList();
        Assert.Contains("ConnectionStrings__JobRadar", managed);
        foreach (var prefix in new[] { "Ingestion__Sources__fixture__", "PrivateData__", "Llm__Steps__", "Llm__Embeddings__", "Ranking__Cascade__" })
        {
            Assert.DoesNotContain(managed, name => name.StartsWith(prefix, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void TheRailwayIaCGivesTheApiTheWorkersOpenRouterKeyByReference()
    {
        var railway = File.ReadAllText(Path.Combine(ScriptLayout.FindRepoRoot(), ".railway", "railway.ts"));

        // #132 AC1: the api takes the worker's OpenRouter key by Railway reference, never a key value,
        // and keeps its two existing variables with their shared expressions.
        var api = ApiServiceBlock().Match(railway);
        Assert.True(api.Success, "no api service block in .railway/railway.ts");
        Assert.Contains("Llm__ApiKey: { value: \"${{worker.Llm__ApiKey}}\" }", api.Value, StringComparison.Ordinal);
        Assert.Contains("ConnectionStrings__JobRadar: { value: connectionString }", api.Value, StringComparison.Ordinal);
        Assert.Contains("Digest__FeedbackBaseUrl: { value: feedbackBaseUrl }", api.Value, StringComparison.Ordinal);

        // #132 AC4: exactly one managed key in the whole file, on the api; the worker's stays in Railway.
        var managed = ManagedVariable().Matches(railway).Select(m => m.Groups[1].Value).ToList();
        Assert.Single(managed, name => name == "Llm__ApiKey");
        var worker = WorkerServiceBlock().Match(railway);
        Assert.True(worker.Success, "no worker service block in .railway/railway.ts");
        Assert.DoesNotContain(ManagedVariable().Matches(worker.Value), m => m.Groups[1].Value == "Llm__ApiKey");
        foreach (var prefix in new[] { "Llm__Steps__", "Llm__Embeddings__", "Llm__Limits__" })
        {
            Assert.DoesNotContain(managed, name => name.StartsWith(prefix, StringComparison.Ordinal));
        }
        Assert.DoesNotContain("sk-" + "or-", railway, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRailwayIaCKeepsTheApisMarketModelSettingsInRailway()
    {
        var railway = File.ReadAllText(Path.Combine(ScriptLayout.FindRepoRoot(), ".railway", "railway.ts"));
        var ignore = IgnoreList().Match(railway);
        Assert.True(ignore.Success, "no ignore list in .railway/railway.ts");

        // #132 AC2: the api's market models, embedding model and limits live only in Railway.
        foreach (var entry in new[]
        {
            "api/Llm__Steps__MarketClassify__Model",
            "api/Llm__Steps__MarketFilters__Model",
            "api/Llm__Steps__MarketRerank__Model",
            "api/Llm__Steps__MarketAnswer__Model",
            "api/Llm__Embeddings__Model",
            "api/Llm__Limits__*",
        })
        {
            Assert.Contains($"\"{entry}\"", ignore.Value, StringComparison.Ordinal);
        }

        // #132 AC3: every entry the ignore list has on main stays.
        foreach (var entry in new[]
        {
            "RAILWAY_*",
            "worker/Llm__ApiKey",
            "Digest__LinkSigningKey",
            "Auth__*",
            "ForwardedHeaders__*",
            "Telemetry__*",
            "worker/Profile__Path",
            "worker/Llm__Steps__*",
            "worker/Llm__Embeddings__*",
            "worker/Llm__Limits__*",
            "worker/CostProjection__*",
            "worker/Extraction__MaxAttempts",
            "worker/Ranking__MaxAttempts",
            "worker/Ranking__Cascade__*",
            "worker/Prompts__*",
            "PrivateData__*",
            "worker/Ingestion__Sources__fixture__*",
        })
        {
            Assert.Contains($"\"{entry}\"", ignore.Value, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheRailwayIaCKeepsTheApisBoardSetupModelSettingsInRailway()
    {
        var railway = File.ReadAllText(Path.Combine(ScriptLayout.FindRepoRoot(), ".railway", "railway.ts"));
        var ignore = IgnoreList().Match(railway);
        Assert.True(ignore.Success, "no ignore list in .railway/railway.ts");

        // #351: the /sources board setup and its test read run on the api with models set by hand in Railway.
        string[] names = ["Llm__Steps__BoardSetup__Model", "Llm__Steps__Extraction__Model", "Llm__Steps__CriteriaJudge__Model"];
        foreach (var name in names)
        {
            Assert.Contains($"\"api/{name}\"", ignore.Value, StringComparison.Ordinal);
        }

        var managed = ManagedVariable().Matches(railway).Select(m => m.Groups[1].Value).ToList();
        foreach (var name in names)
        {
            Assert.DoesNotContain(name, managed);
        }
    }

    /// <summary>The <c>const api = service("api", …);</c> call, up to its closing <c>});</c>.</summary>
    [GeneratedRegex(@"const api = service\(""api"",[\s\S]*?\n  \}\);")]
    private static partial Regex ApiServiceBlock();

    /// <summary>The <c>const worker = service("worker", …);</c> call, up to its closing <c>});</c>.</summary>
    [GeneratedRegex(@"const worker = service\(""worker"",[\s\S]*?\n  \}\);")]
    private static partial Regex WorkerServiceBlock();

    [Fact]
    public void TheRailwayIaCDeclaresTheOnePostgresResourceFromThePinnedPgvectorImage()
    {
        var root = ScriptLayout.FindRepoRoot();
        var railway = File.ReadAllText(Path.Combine(root, ".railway", "railway.ts"));

        // #114 AC1: the one database resource, still named "postgres", runs the pinned pgvector image.
        var declaration = PostgresDeclaration().Match(railway);
        Assert.True(declaration.Success, "no database resource declaration in .railway/railway.ts");
        Assert.Contains("\"postgres\"", declaration.Value, StringComparison.Ordinal);
        Assert.Contains(PostgresImage.Name, declaration.Value, StringComparison.Ordinal);
        Assert.Single(DatabaseResourceCall().Matches(railway));

        // Drift check: local compose runs the same image the declaration pins.
        var compose = File.ReadAllText(Path.Combine(root, "docker-compose.yml"));
        Assert.Contains($"image: {PostgresImage.Name}", compose, StringComparison.Ordinal);
    }

    /// <summary>The declaration of the database resource passed in <c>resources</c>: <c>const db = …;</c>.</summary>
    [GeneratedRegex(@"const db = [\s\S]*?;")]
    private static partial Regex PostgresDeclaration();

    [Fact]
    public void TheRailwayIaCConnectionStringStillReferencesEveryPostgresVariableForWorkerAndApi()
    {
        var railway = File.ReadAllText(Path.Combine(ScriptLayout.FindRepoRoot(), ".railway", "railway.ts"));

        // #114 AC2: the image change keeps every reference, so no literal host or password enters the file.
        var constant = ConnectionStringConstant().Match(railway);
        Assert.True(constant.Success, "no connectionString constant in .railway/railway.ts");
        foreach (var variable in new[] { "PGHOST", "PGPORT", "PGUSER", "PGPASSWORD", "PGDATABASE" })
        {
            Assert.Contains($"${{{{postgres.{variable}}}}}", constant.Value, StringComparison.Ordinal);
        }

        // Both consumers, worker and api, still take the shared constant.
        Assert.Equal(2, ConnectionStringConsumer().Count(railway));
    }

    [GeneratedRegex(@"const connectionString =[\s\S]*?;\r?\n")]
    private static partial Regex ConnectionStringConstant();

    [GeneratedRegex(@"ConnectionStrings__JobRadar\s*:\s*\{\s*value\s*:\s*connectionString\s*\}")]
    private static partial Regex ConnectionStringConsumer();

    /// <summary>Any database-helper call, <c>postgres(…)</c> or <c>database(…)</c>; the file must hold exactly one.</summary>
    [GeneratedRegex(@"\b(?:postgres|database)\(")]
    private static partial Regex DatabaseResourceCall();

    [GeneratedRegex(@"ignore:\s*\[[^\]]*\]", RegexOptions.Singleline)]
    private static partial Regex IgnoreList();

    /// <summary>A variable a service's <c>env</c> block sets: <c>Name: { value: … }</c>.</summary>
    [GeneratedRegex(@"([A-Za-z_][A-Za-z0-9_]*)\s*:\s*\{\s*value\s*:")]
    private static partial Regex ManagedVariable();

    [BashFact]
    public void E2eOnTheLocalStackStopsWithoutApiOrPlaywrightWhenMigrateFails()
    {
        using var layout = new ScriptLayout();

        var run = layout.Run("e2e.sh", migrateExit: 1);

        Assert.NotEqual(0, run.ExitCode);
        Assert.True(IndexOf(run.Calls, "JobRadar.Worker.dll migrate") >= 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "JobRadar.Api.dll") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "npx ") < 0, Describe(run));
    }

    [BashFact]
    public void E2eAgainstARemoteBaseUrlRunsOnlyPlaywright()
    {
        using var layout = new ScriptLayout();

        var run = layout.Run("e2e.sh", migrateExit: 0, baseUrl: "http://staging.invalid");

        Assert.Equal(0, run.ExitCode);
        var calls = run.Calls;
        var npm = IndexOf(calls, "npm ci");
        var npx = IndexOf(calls, "npx --no-install playwright test");
        Assert.True(npm >= 0 && npm < npx, Describe(run));
        Assert.EndsWith($"cwd={layout.Root}/e2e", calls[npm], StringComparison.Ordinal);
        Assert.EndsWith($"cwd={layout.Root}/e2e", calls[npx], StringComparison.Ordinal);
        Assert.True(IndexOf(calls, "docker") < 0, Describe(run));
        Assert.True(IndexOf(calls, "migrate") < 0, Describe(run));
        Assert.True(IndexOf(calls, "JobRadar.Api.dll") < 0, Describe(run));
        Assert.True(IndexOf(calls, "playwright install") < 0, Describe(run));
    }

    [BashTheory]
    [InlineData("compose-smoke.sh", "Host=db.example.invalid;Port=5432;Username=jobradar;Password=PW;Database=jobradar")]
    [InlineData("compose-smoke.sh", "Host=127.0.0.1;Port=6543;Username=jobradar;Password=PW;Database=jobradar")]
    [InlineData("compose-smoke.sh", "Host=127.0.0.1;Port=5432;Username=jobradar;Password=PW;Database=production")]
    [InlineData("e2e.sh", "Host=db.example.invalid;Port=5432;Username=jobradar;Password=PW;Database=jobradar")]
    [InlineData("e2e.sh", "Host=127.0.0.1;Port=6543;Username=jobradar;Password=PW;Database=jobradar")]
    [InlineData("e2e.sh", "Host=127.0.0.1;Port=5432;Username=other;Password=PW;Database=jobradar")]
    public void LocalSmokeNeverMigratesADatabaseOtherThanTheComposePostgres(string script, string target)
    {
        var password = $"pw-{Guid.NewGuid():N}";
        using var layout = new ScriptLayout(connectionString: target.Replace("PW", password, StringComparison.Ordinal));

        var run = layout.Run(script, migrateExit: 0);

        Assert.NotEqual(0, run.ExitCode);
        Assert.True(IndexOf(run.Calls, "docker compose up -d --wait") >= 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "migrate") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "JobRadar.Api.dll") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "npx ") < 0, Describe(run));
        Assert.Contains("does not point at the Compose Postgres", run.StandardError, StringComparison.Ordinal);
        Assert.All([password, "db.example.invalid", "6543", "production"], text =>
            Assert.DoesNotContain(text, run.StandardError, StringComparison.Ordinal));
    }

    [BashTheory]
    [InlineData("compose-smoke.sh", "Host=localhost;Port=5432;Username=jobradar;Password=jobradar-local;Database=jobradar")]
    [InlineData("compose-smoke.sh", "Host=127.0.0.1;Port=5432;Username=jobradar;Password=\"x;Host=db.example.invalid\";Database=jobradar")]
    [InlineData("compose-smoke.sh", "Host=127.0.0.1;Port=5432;Username=jobradar;Password=jobradar-local;Database=jobradar;Host=db.example.invalid")]
    [InlineData("e2e.sh", "Host=127.0.0.1;Port=5432;Username=jobradar;Password='x;Database=production';Database=jobradar")]
    [InlineData("e2e.sh", " Host = 127.0.0.1;Port=5432;Username=jobradar;Password=jobradar-local;Database=jobradar")]
    [InlineData("e2e.sh", "Host=127.0.0.1;Port=5432;Username=jobradar;Password=jobradar-local;Database=jobradar;Server=db.example.invalid")]
    public void LocalSmokeNeverMigratesWithAConnectionStringThatIsNotTheExactComposeTarget(string script, string target)
    {
        using var layout = new ScriptLayout(connectionString: target);

        var run = layout.Run(script, migrateExit: 0);

        Assert.NotEqual(0, run.ExitCode);
        Assert.True(IndexOf(run.Calls, "migrate") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "JobRadar.Api.dll") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "npx ") < 0, Describe(run));
        Assert.Contains("does not point at the Compose Postgres", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("db.example.invalid", run.StandardError, StringComparison.Ordinal);
    }

    [BashTheory]
    [InlineData("compose-smoke.sh", "10.20.30.40:5432")]
    [InlineData("compose-smoke.sh", "0.0.0.0:5432")]
    [InlineData("e2e.sh", "10.20.30.40:5432")]
    [InlineData("e2e.sh", "[::1]:5432")]
    public void LocalSmokeNeverMigratesWhenComposePublishesPostgresAnywhereButLoopback(string script, string published)
    {
        using var layout = new ScriptLayout();

        var run = layout.Run(script, migrateExit: 0, publishedPostgres: published);

        Assert.NotEqual(0, run.ExitCode);
        Assert.True(IndexOf(run.Calls, "migrate") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "JobRadar.Api.dll") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "npx ") < 0, Describe(run));
        Assert.Contains("does not point at the Compose Postgres", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("10.20.30.40", run.StandardError, StringComparison.Ordinal);
    }

    [BashTheory]
    [InlineData("compose-smoke.sh", "tcp://10.20.30.40:2375", null)]
    [InlineData("compose-smoke.sh", null, "ssh://deploy@10.20.30.40")]
    [InlineData("e2e.sh", "ssh://deploy@10.20.30.40", null)]
    [InlineData("e2e.sh", null, "tcp://10.20.30.40:2376")]
    public void LocalSmokeNeverStartsOrTearsDownComposeOnARemoteDockerEngine(
        string script, string? dockerHost, string? contextEndpoint)
    {
        using var layout = new ScriptLayout();

        var run = layout.Run(script, migrateExit: 0, dockerHost: dockerHost, dockerContextEndpoint: contextEndpoint);

        Assert.NotEqual(0, run.ExitCode);
        Assert.True(IndexOf(run.Calls, "docker compose") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "migrate") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "JobRadar.Api.dll") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "npx ") < 0, Describe(run));
        Assert.Contains("is not local", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("10.20.30.40", run.StandardError, StringComparison.Ordinal);
    }

    private static readonly string[] ApiSignInVariables =
        ["Auth__OwnerEmail", "Auth__Google__ClientId", "Auth__Google__ClientSecret", "ForwardedHeaders__KnownNetworks"];

    [BashNodeFact]
    public void BootstrapDeploysWorkerThenApiInProductionThenStagingWhenTheApiHasItsSignInSettings()
    {
        using var layout = new BootstrapLayout();

        var run = layout.Run();

        Assert.Equal(0, run.ExitCode);
        Assert.DoesNotContain("OpenRouter API key", run.StandardError, StringComparison.Ordinal);
        Assert.Equal(
            [
                $"railway redeploy --service worker --environment production --commit {BootstrapLayout.Commit} --yes",
                $"railway redeploy --service api --environment production --commit {BootstrapLayout.Commit} --yes",
                $"railway redeploy --service worker --environment staging --commit {BootstrapLayout.Commit} --yes",
                $"railway redeploy --service api --environment staging --commit {BootstrapLayout.Commit} --yes",
            ],
            BootstrapLayout.Redeploys(run));
    }

    [BashNodeFact]
    public void BootstrapDeploysNothingWhenTheApiInProductionLacksSignInSettings()
    {
        using var layout = new BootstrapLayout();
        layout.RemoveApiVariables("production", "Auth__Google__ClientSecret", "ForwardedHeaders__KnownNetworks");

        var run = layout.Run();

        Assert.NotEqual(0, run.ExitCode);
        Assert.DoesNotContain("OpenRouter API key", run.StandardError, StringComparison.Ordinal);
        Assert.Empty(BootstrapLayout.Redeploys(run));
        var failure = FailureLine(run);
        Assert.Contains("production", failure, StringComparison.Ordinal);
        Assert.Contains("Auth__Google__ClientSecret", failure, StringComparison.Ordinal);
        Assert.Contains("ForwardedHeaders__KnownNetworks", failure, StringComparison.Ordinal);
        Assert.Contains("docs/RAILWAY.md \"Google sign-in\"", failure, StringComparison.Ordinal);
        Assert.DoesNotContain("Auth__OwnerEmail", failure, StringComparison.Ordinal);
        Assert.DoesNotContain("Auth__Google__ClientId", failure, StringComparison.Ordinal);
    }

    [BashNodeFact]
    public void BootstrapDeploysNothingWhenOnlyTheGoogleClientIdIsMissingInProduction()
    {
        using var layout = new BootstrapLayout();
        layout.RemoveApiVariables("production", "Auth__Google__ClientId");

        var run = layout.Run();

        Assert.NotEqual(0, run.ExitCode);
        Assert.Empty(BootstrapLayout.Redeploys(run));
        var failure = FailureLine(run);
        Assert.Contains("production", failure, StringComparison.Ordinal);
        Assert.Contains("Auth__Google__ClientId", failure, StringComparison.Ordinal);
    }

    [BashNodeFact]
    public void BootstrapDeploysProductionButNotStagingWhenTheApiInStagingLacksTheOwnerEmail()
    {
        using var layout = new BootstrapLayout();
        layout.RemoveApiVariables("staging", "Auth__OwnerEmail");

        var run = layout.Run();

        Assert.NotEqual(0, run.ExitCode);
        Assert.DoesNotContain("OpenRouter API key", run.StandardError, StringComparison.Ordinal);
        Assert.Equal(
            [
                $"railway redeploy --service worker --environment production --commit {BootstrapLayout.Commit} --yes",
                $"railway redeploy --service api --environment production --commit {BootstrapLayout.Commit} --yes",
            ],
            BootstrapLayout.Redeploys(run));
        var failure = FailureLine(run);
        Assert.Contains("staging", failure, StringComparison.Ordinal);
        Assert.Contains("Auth__OwnerEmail", failure, StringComparison.Ordinal);
    }

    [BashNodeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void BootstrapPrintsVariableNamesButNeverTheirValues(bool productionLacksSettings)
    {
        using var layout = new BootstrapLayout();
        if (productionLacksSettings)
        {
            layout.RemoveApiVariables("production", "Auth__Google__ClientSecret", "ForwardedHeaders__KnownNetworks");
        }

        var run = layout.Run();

        Assert.Equal(productionLacksSettings, run.ExitCode != 0);
        Assert.DoesNotContain("OpenRouter API key", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(layout.Marker, run.StandardError, StringComparison.Ordinal);
    }

    private static string FailureLine(ScriptRun run) =>
        run.StandardError.Split('\n').LastOrDefault(line => line.StartsWith("railway-bootstrap: ", StringComparison.Ordinal))
        ?? throw new Xunit.Sdk.XunitException($"no railway-bootstrap failure line; {Describe(run)}");

    private static int IndexOf(IReadOnlyList<string> calls, string fragment)
    {
        for (var i = 0; i < calls.Count; i++)
        {
            if (calls[i].Contains(fragment, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static string Describe(ScriptRun run) =>
        $"exit {run.ExitCode}; calls:\n{string.Join('\n', run.Calls)}\nstderr:\n{run.StandardError}";

    private sealed record ScriptRun(int ExitCode, IReadOnlyList<string> Calls, string StandardError);

    /// <summary>A throwaway repo layout with copies of the real scripts and stub executables first on PATH.</summary>
    private sealed class ScriptLayout : IDisposable
    {
        // Every stub appends "<name> <argv> | cwd=<cwd>" to the call log.
        private const string Record = "echo \"$(basename \"$0\") $* | cwd=$PWD\" >> \"$STUB_LOG\"\n";

        private readonly string _bin;
        private readonly string _log;

        public ScriptLayout(bool withWorkerDll = true, string? connectionString = null)
        {
            Root = Path.Combine(Path.GetTempPath(), $"smoke-scripts-{Guid.NewGuid():N}");
            var repo = FindRepoRoot();
            Directory.CreateDirectory(Path.Combine(Root, "scripts"));
            Directory.CreateDirectory(Path.Combine(Root, "e2e"));
            foreach (var script in new[] { "compose-smoke.sh", "e2e.sh", "compose-target.sh" })
            {
                File.Copy(Path.Combine(repo, "scripts", script), Path.Combine(Root, "scripts", script));
            }

            var env = File.ReadAllLines(Path.Combine(repo, ".env.example"));
            if (connectionString is not null)
            {
                env = [.. env.Select(line => line.StartsWith("ConnectionStrings__JobRadar=", StringComparison.Ordinal)
                    ? $"ConnectionStrings__JobRadar={connectionString}"
                    : line)];
            }

            File.WriteAllLines(Path.Combine(Root, ".env"), env);
            Touch(Path.Combine(Root, "src/JobRadar.Api/bin/Debug/net10.0/JobRadar.Api.dll"));
            if (withWorkerDll)
            {
                Touch(Path.Combine(Root, "src/JobRadar.Worker/bin/Debug/net10.0/JobRadar.Worker.dll"));
            }

            _bin = Path.Combine(Root, ".stub-bin");
            _log = Path.Combine(Root, ".stub-calls.log");
            Directory.CreateDirectory(_bin);
            File.WriteAllText(_log, string.Empty);
            // `docker compose port postgres 5432` answers with the binding docker-compose.yml publishes for
            // .env.example (127.0.0.1:5432) unless a test sets another; `docker context inspect` answers with a local
            // socket unless a test sets a remote endpoint.
            Stub("docker", Record + """
                if [[ "$*" == "compose port postgres 5432" ]]; then echo "${STUB_PUBLISHED:-127.0.0.1:5432}"; fi
                if [[ "$1 $2" == "context inspect" ]]; then echo "${STUB_CONTEXT_ENDPOINT:-unix:///var/run/docker.sock}"; fi
                """);
            Stub("npm", Record);
            Stub("npx", Record);
            // migrate exits with STUB_MIGRATE_EXIT; the API records its start and whether each Auth setting it needs is
            // non-empty (never the values), then runs until killed.
            Stub("dotnet", """
                case "$*" in
                  *JobRadar.Api.dll*)
                    auth=""
                    for name in Auth__OwnerEmail Auth__Google__ClientId Auth__Google__ClientSecret; do
                      if [[ -n "${!name:-}" ]]; then state=set; else state=empty; fi
                      auth="${auth:+$auth,}$name:$state"
                    done
                    echo "$(basename "$0") $* auth=$auth | cwd=$PWD" >> "$STUB_LOG"
                    exec sleep 30 ;;
                esac
                """ + "\n" + Record + """
                case "$*" in
                  *" migrate") exit "${STUB_MIGRATE_EXIT:-0}" ;;
                esac
                """);
            // Ready only once the API stub has recorded its start, so cleanup never races it.
            Stub("curl", Record + """
                for _ in $(seq 1 100); do
                  if grep -q 'JobRadar.Api.dll' "$STUB_LOG"; then printf 200; exit 0; fi
                  sleep 0.05
                done
                printf 000
                exit 7
                """);
        }

        public string Root { get; }

        public ScriptRun Run(
            string script,
            int migrateExit,
            string? baseUrl = null,
            string? publishedPostgres = null,
            string? dockerHost = null,
            string? dockerContextEndpoint = null)
        {
            var start = new ProcessStartInfo("bash", [Path.Combine("scripts", script)])
            {
                WorkingDirectory = Root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment["PATH"] = $"{_bin}:{Environment.GetEnvironmentVariable("PATH")}";
            start.Environment["STUB_LOG"] = _log;
            start.Environment["STUB_MIGRATE_EXIT"] = migrateExit.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment.Remove("E2E_BASE_URL");
            start.Environment.Remove("DOCKER_HOST");
            start.Environment.Remove("DOCKER_CONTEXT");
            // The scripts must supply the Auth settings themselves: nothing from the caller's shell may stand in for them.
            start.Environment.Remove("Auth__OwnerEmail");
            start.Environment.Remove("Auth__Google__ClientId");
            start.Environment.Remove("Auth__Google__ClientSecret");
            SetIfGiven(start, "DOCKER_HOST", dockerHost);
            SetIfGiven(start, "STUB_PUBLISHED", publishedPostgres);
            SetIfGiven(start, "STUB_CONTEXT_ENDPOINT", dockerContextEndpoint);
            if (baseUrl is not null)
            {
                start.Environment["E2E_BASE_URL"] = baseUrl;
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException("bash did not start");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException($"{script} did not finish within 60 s");
            }

            process.WaitForExit();
            return new ScriptRun(process.ExitCode, File.ReadAllLines(_log), stderr.Result + stdout.Result);
        }

        private static void SetIfGiven(ProcessStartInfo start, string name, string? value)
        {
            if (value is not null)
            {
                start.Environment[name] = value;
            }
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        private void Stub(string name, string body)
        {
            var path = Path.Combine(_bin, name);
            File.WriteAllText(path, "#!/usr/bin/env bash\n" + body + "\n");
            if (OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("the stubs are bash scripts");
            }

            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        private static void Touch(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            File.WriteAllText(path, string.Empty);
        }

        public static string FindRepoRoot()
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
    }

    /// <summary>
    /// A throwaway repo with a copy of scripts/railway-bootstrap.sh and stub railway, git, npm and openssl first on PATH.
    /// The railway stub answers as an already set-up project whose variable lists come from per-service, per-environment
    /// JSON files the test controls; every value in them carries <see cref="Marker"/>.
    /// </summary>
    private sealed class BootstrapLayout : IDisposable
    {
        public const string Commit = "0123456789abcdef0123456789abcdef01234567";
        private const string Record = "echo \"$(basename \"$0\") $* | cwd=$PWD\" >> \"$STUB_LOG\"\n";

        private readonly string _bin;
        private readonly string _log;
        private readonly string _vars;
        private readonly Dictionary<(string Service, string Environment), List<string>> _keys = [];

        public BootstrapLayout()
        {
            Root = Path.Combine(Path.GetTempPath(), $"bootstrap-script-{Guid.NewGuid():N}");
            Marker = $"marker-{Guid.NewGuid():N}";
            Directory.CreateDirectory(Path.Combine(Root, "scripts"));
            File.Copy(
                Path.Combine(ScriptLayout.FindRepoRoot(), "scripts", "railway-bootstrap.sh"),
                Path.Combine(Root, "scripts", "railway-bootstrap.sh"));
            _bin = Path.Combine(Root, ".stub-bin");
            _log = Path.Combine(Root, ".stub-calls.log");
            _vars = Path.Combine(Root, ".stub-vars");
            Directory.CreateDirectory(_bin);
            Directory.CreateDirectory(_vars);
            File.WriteAllText(_log, string.Empty);

            foreach (var env in new[] { "production", "staging" })
            {
                _keys[("worker", env)] = ["Llm__ApiKey", "Digest__LinkSigningKey"];
                _keys[("api", env)] = ["Digest__LinkSigningKey", .. ApiSignInVariables];
            }

            Stub("npm", Record);
            Stub("openssl", Record + "echo fixed-openssl-output\n");
            Stub("git", Record + $"if [[ \"$*\" == \"rev-parse origin/main\" ]]; then echo {Commit}; fi\n");
            Stub("railway", Record + """
                arg() { local want="$1"; shift; while [[ $# -gt 0 ]]; do [[ "$1" == "$want" ]] && { echo "$2"; return; }; shift; done; }
                case "$1 $2" in
                  "whoami "*) exit 0 ;;
                  "status --json") echo '{"name":"job-radar"}' ;;
                  "environment list") echo '[{"name":"production"},{"name":"staging"}]' ;;
                  "config plan"|"config apply") exit 0 ;;
                  "domain list")
                    if [[ "$(arg --environment "$@")" == staging ]]; then echo '[{"domain":"job-radar-staging.up.railway.app"}]'
                    else echo '[{"domain":"job-radar.up.railway.app"}]'; fi ;;
                  "variable list") cat "$STUB_VARS/$(arg --service "$@")-$(arg --environment "$@").json" ;;
                  "redeploy "*) exit 0 ;;
                  *) exit 0 ;;
                esac
                """);
        }

        public string Root { get; }

        public string Marker { get; }

        public void RemoveApiVariables(string environment, params string[] names) =>
            _keys[("api", environment)].RemoveAll(names.Contains);

        public static IReadOnlyList<string> Redeploys(ScriptRun run) =>
            [.. run.Calls.Where(call => call.StartsWith("railway redeploy ", StringComparison.Ordinal))
                .Select(call => call[..call.IndexOf(" | cwd=", StringComparison.Ordinal)])];

        public ScriptRun Run()
        {
            foreach (var ((service, env), keys) in _keys)
            {
                var json = string.Join(',', keys.Select(key => $"\"{key}\":\"{Marker}-{service}-{env}-{key}\""));
                File.WriteAllText(Path.Combine(_vars, $"{service}-{env}.json"), "{" + json + "}");
            }

            var start = new ProcessStartInfo("bash", [Path.Combine("scripts", "railway-bootstrap.sh")])
            {
                WorkingDirectory = Root,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment["PATH"] = $"{_bin}:{Environment.GetEnvironmentVariable("PATH")}";
            start.Environment["STUB_LOG"] = _log;
            start.Environment["STUB_VARS"] = _vars;

            using var process = Process.Start(start) ?? throw new InvalidOperationException("bash did not start");
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("railway-bootstrap.sh did not finish within 60 s");
            }

            process.WaitForExit();
            return new ScriptRun(process.ExitCode, File.ReadAllLines(_log), stderr.Result + stdout.Result);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        private void Stub(string name, string body)
        {
            var path = Path.Combine(_bin, name);
            File.WriteAllText(path, "#!/usr/bin/env bash\n" + body + "\n");
            if (OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("the stubs are bash scripts");
            }

            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // scripts/staging-check.sh, against stub railway and psql executables that record their argv and answer with
    // canned project, service, deployment, variable and scheduler JSON. The psql stub verifies the connection the
    // script must build (loopback tunnel, the staging credentials, no inherited libpq routing) without logging values.

    [BashNodeFact]
    public void StartBacksUpTheOwnerRowsPausesTheSchedulerAndExitsZero()
    {
        using var layout = new StagingCheckLayout();

        var run = layout.Run("start");

        Assert.Equal(0, run.ExitCode);
        var calls = run.Calls;
        var target = IndexOf(calls, "railway status --json");
        var apiDeployments = IndexOf(calls, "railway deployment list --service api");
        var workerDeployments = IndexOf(calls, "railway deployment list --service worker");
        var connect = IndexOf(calls, "railway connect postgres --environment staging --ssh --tunnel-only");
        var probe = IndexOf(calls, "SELECT 'probe=1'");
        var identity = IndexOf(calls, "current_database()");
        var backup = IndexOf(calls, "backup.sql");
        var pause = IndexOf(calls, "scheduler pause");
        var statusAfterPause = LastIndexOf(calls, "scheduler status");
        Assert.True(
            target >= 0 && target < apiDeployments && apiDeployments < workerDeployments && workerDeployments < connect
            && connect < probe && probe < identity && identity < backup && backup < pause && pause < statusAfterPause,
            Describe(run));
        // The identity call itself must ask for the user too: the stub answers dbuser whenever current_database()
        // appears, so a query without current_user would pass the mismatch tests without ever verifying the user.
        Assert.Contains("current_user", calls[identity], StringComparison.Ordinal);
        Assert.Contains($"api deployment=11111111-1111-4111-8111-111111111111 commit={StagingCheckLayout.Commit}", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains($"worker deployment=22222222-2222-4222-8222-222222222222 commit={StagingCheckLayout.Commit}", run.StandardOutput, StringComparison.Ordinal);
        var state = layout.ReadStateFile();
        Assert.Contains("start_iso=", state, StringComparison.Ordinal);
        Assert.Contains("api_deployment=11111111-1111-4111-8111-111111111111", state, StringComparison.Ordinal);
        Assert.Contains($"api_commit={StagingCheckLayout.Commit}", state, StringComparison.Ordinal);
        Assert.Contains("worker_deployment=22222222-2222-4222-8222-222222222222", state, StringComparison.Ordinal);
        Assert.Contains($"worker_commit={StagingCheckLayout.Commit}", state, StringComparison.Ordinal);
        Assert.Contains("last_scheduled_run_start=2026-01-01T06:00:00Z", state, StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(layout.StateDir));
        }

        // AC1: the state directory lives outside the checkout, not merely under an operator-chosen root.
        Assert.False(layout.StateDir.StartsWith(layout.Root, StringComparison.Ordinal), "the state directory must be outside the checkout");
    }

    [BashNodeFact]
    public void StartRefusesAStateDirectoryInsideTheCheckout()
    {
        using var layout = new StagingCheckLayout();

        var run = layout.Run("start", extraEnv: new Dictionary<string, string> { ["XDG_STATE_HOME"] = Path.Combine(layout.Root, "state-home") });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("outside the repository checkout", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartRefusesAStateDirectoryThatResolvesIntoTheCheckoutThroughAnAlias()
    {
        using var layout = new StagingCheckLayout();

        // A symlink outside the checkout whose target is inside it: the physical destination decides, not the
        // spelling.
        var alias = Path.Combine(Path.GetTempPath(), $"staging-check-alias-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(layout.Root, "state-home"));
        Directory.CreateSymbolicLink(alias, Path.Combine(layout.Root, "state-home"));
        try
        {
            var run = layout.Run("start", extraEnv: new Dictionary<string, string> { ["XDG_STATE_HOME"] = alias });

            Assert.NotEqual(0, run.ExitCode);
            Assert.Contains("outside the repository checkout", run.StandardError, StringComparison.Ordinal);
            Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
            Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
        }
        finally
        {
            Directory.Delete(alias);
        }

        // A parent segment that lands back inside the checkout is the same alias in another spelling.
        var viaParent = Path.Combine(layout.Root, "sub", "..", "state-home");
        var parentRun = layout.Run("start", extraEnv: new Dictionary<string, string> { ["XDG_STATE_HOME"] = viaParent });

        Assert.NotEqual(0, parentRun.ExitCode);
        Assert.Contains("outside the repository checkout", parentRun.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(parentRun.Calls, "scheduler pause") < 0, Describe(parentRun));
        Assert.True(IndexOf(parentRun.Calls, "psql") < 0, Describe(parentRun));
    }

    [BashNodeFact]
    public void StartStopsWithoutPauseOrDatabaseWriteWhenTheLinkedProjectIsWrong()
    {
        using var layout = new StagingCheckLayout();
        layout.SetWrongProject();

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("wrong project", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithAFixedMessageWhenTheWrongProjectNameCarriesASyntheticValue()
    {
        using var layout = new StagingCheckLayout();
        // Parseable metadata, wrong name: the refusal must not echo the unexpected value it was handed.
        layout.SetProjectJson($$"""{"name":"{{layout.CanarySecret}}"}""");

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("wrong project", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(layout.CanarySecret, run.StandardOutput + run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithoutPauseOrDatabaseWriteWhenAStagingServiceIsMissing()
    {
        using var layout = new StagingCheckLayout();
        layout.RemoveService("worker");

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("missing service", run.StandardError, StringComparison.Ordinal);
        Assert.Contains("worker", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithoutPauseOrDatabaseWriteWhenTheApiAndWorkerCommitsDiffer()
    {
        using var layout = new StagingCheckLayout();
        layout.SetDeployments("worker", """[{"id":"22222222-2222-4222-8222-222222222222","status":"SUCCESS","createdAt":"2020-01-01T00:00:00.000Z","meta":{"commitHash":"ffffffffffffffffffffffffffffffffffffffff"}}]""");

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("commits differ", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithoutPauseOrDatabaseWriteWhenAServiceHasNoActiveDeployment()
    {
        using var layout = new StagingCheckLayout();
        layout.SetDeployments("api", """[{"id":"33333333-3333-4333-8333-333333333333","status":"FAILED","createdAt":"2020-01-01T00:00:00.000Z","meta":{"commitHash":"0123456789abcdef0123456789abcdef01234567"}}]""");

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("no active deployment", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithoutOverwritingAnExistingBackupAndSaysToRunFinish()
    {
        using var layout = new StagingCheckLayout();

        var run = layout.Run("start", extraEnv: new Dictionary<string, string> { ["STUB_BACKUP_TABLES"] = "1" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("unfinished check: run finish --result fail", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "backup.sql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithoutPauseOrDatabaseWriteWhenTheSchedulerStatusContractIsUnavailable()
    {
        using var layout = new StagingCheckLayout();

        // A worker without the evidence contracts refuses `scheduler status` (exit 2): the check must fail preflight, not guess.
        var run = layout.Run("start", extraEnv: new Dictionary<string, string> { ["STUB_STATUS_EXIT"] = "2" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("scheduler status unavailable", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithoutPauseOrDatabaseWriteWhenTheLastRunStartIsNotATimestamp()
    {
        using var layout = new StagingCheckLayout();
        // Parseable status output, unexpected last-run value: it must never be printed or persisted.
        layout.SetLastRun(layout.CanarySecret);

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("scheduler status unavailable", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(layout.CanarySecret, run.StandardOutput + run.StandardError, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(layout.StateDir, "state.env")), "no state file may hold the unexpected value");
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartResumesAndExitsNonZeroWhenTheStatusAfterThePauseIsNotPaused()
    {
        using var layout = new StagingCheckLayout();
        layout.SetStatusOverride("scheduler=running\nrun_in_progress=false\nlast_scheduled_run_start=2026-01-01T06:00:00Z");

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("check did not start", run.StandardError, StringComparison.Ordinal);
        var pause = IndexOf(run.Calls, "scheduler pause");
        var resume = IndexOf(run.Calls, "scheduler resume");
        Assert.True(pause >= 0 && pause < resume, Describe(run));
        // The backup tables stay for finish --result fail: no restore ran.
        Assert.True(IndexOf(run.Calls, "restore.sql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartPrintsTheRecoveryCommandWhenTheResumeFails()
    {
        using var layout = new StagingCheckLayout();
        layout.SetStatusOverride("scheduler=running\nrun_in_progress=false\nlast_scheduled_run_start=2026-01-01T06:00:00Z");

        var run = layout.Run("start", extraEnv: new Dictionary<string, string> { ["STUB_RESUME_EXIT"] = "1" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("scheduler not resumed", run.StandardError, StringComparison.Ordinal);
        Assert.Contains("railway ssh --service worker --environment staging", run.StandardError, StringComparison.Ordinal);
        Assert.Contains("dotnet JobRadar.Worker.dll scheduler resume", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "restore.sql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartPrintsTheRecoveryCommandWhenTheResumeSucceedsButTheStatusStillReportsPaused()
    {
        using var layout = new StagingCheckLayout();
        // The pause command claims success, but the status reports a run in progress; the resume exits 0 and the
        // status still does not report running afterwards.
        layout.SetStatusOverride("scheduler=paused\nrun_in_progress=true\nlast_scheduled_run_start=2026-01-01T06:00:00Z");

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("scheduler not resumed", run.StandardError, StringComparison.Ordinal);
        Assert.Contains("dotnet JobRadar.Worker.dll scheduler resume", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "restore.sql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishRestoresTheOwnerRowsResumesTheSchedulerAndPrintsOnePassEvidenceLine()
    {
        using var layout = new StagingCheckLayout();
        var start = layout.Run("start");
        Assert.Equal(0, start.ExitCode);

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.Equal(0, run.ExitCode);
        var calls = run.Calls.Skip(start.Calls.Count).ToList();
        var deployments = IndexOf(calls, "railway deployment list --service api");
        var status = IndexOf(calls, "scheduler status");
        var restore = IndexOf(calls, "restore.sql");
        var resume = IndexOf(calls, "scheduler resume");
        var statusAfterResume = LastIndexOf(calls, "scheduler status");
        Assert.True(deployments >= 0 && deployments < restore && status >= 0 && status < restore && restore < resume && resume < statusAfterResume, Describe(run));
        var evidence = run.StandardOutput.Split('\n').Where(line => line.StartsWith("staging-check date=", StringComparison.Ordinal)).ToList();
        var line = Assert.Single(evidence);
        Assert.Contains("result=PASS", line, StringComparison.Ordinal);
        Assert.Contains("reason=ok", line, StringComparison.Ordinal);
        Assert.Contains("digest=42", line, StringComparison.Ordinal);
        Assert.Contains($"commit_start={StagingCheckLayout.Commit}", line, StringComparison.Ordinal);
        Assert.Contains($"commit_finish={StagingCheckLayout.Commit}", line, StringComparison.Ordinal);
        Assert.Contains("api_start=11111111-1111-4111-8111-111111111111", line, StringComparison.Ordinal);
        Assert.Contains("worker_start=22222222-2222-4222-8222-222222222222", line, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(layout.StateDir, "finish.env")), "the finish record is written");
    }

    [BashNodeFact]
    public void FinishPrintsFailWhenTheWorkerCommitChangedSinceTheStart()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);
        layout.SetDeployments("worker", """[{"id":"22222222-2222-4222-8222-222222222222","status":"SUCCESS","createdAt":"2020-01-01T00:00:00.000Z","meta":{"commitHash":"ffffffffffffffffffffffffffffffffffffffff"}}]""");

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("result=FAIL", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("reason=commit_changed", run.StandardOutput, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "restore.sql") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishPrintsFailWhenANewDeploymentWasCreatedAfterTheStart()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);
        layout.SetDeployments("api", """
            [{"id":"11111111-1111-4111-8111-111111111111","status":"SUCCESS","createdAt":"2020-01-01T00:00:00.000Z","meta":{"commitHash":"0123456789abcdef0123456789abcdef01234567"}},
             {"id":"33333333-3333-4333-8333-333333333333","status":"BUILDING","createdAt":"2999-01-01T00:00:00.000Z","meta":{"commitHash":"0123456789abcdef0123456789abcdef01234567"}}]
            """);

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("reason=new_deployment", run.StandardOutput, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishPrintsFailWhenADeploymentChangesDuringTheRestore()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);
        // The new deployment lands while the restore runs, after finish's first snapshot: the verdict must still
        // see it, because the evidence is refreshed after the restore and immediately before the resume.
        layout.SetDeploymentsAfterRestore("api", """[{"id":"33333333-3333-4333-8333-333333333333","status":"SUCCESS","createdAt":"2999-01-01T00:00:00.000Z","meta":{"commitHash":"0123456789abcdef0123456789abcdef01234567"}}]""");

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("result=FAIL", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("reason=deployment_changed", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("api_finish=33333333-3333-4333-8333-333333333333", run.StandardOutput, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "restore.sql") >= 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishPrintsFailWhenTheSchedulerWasNotPausedBeforeTheResume()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);
        layout.SetStatusOverride("scheduler=running\nrun_in_progress=false\nlast_scheduled_run_start=2026-01-01T06:00:00Z");

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("reason=not_paused", run.StandardOutput, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "restore.sql") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishPrintsFailWhenTheLastScheduledRunStartChanged()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);
        layout.SetLastRun("2026-02-02T06:00:00Z");

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("reason=scheduled_run_changed", run.StandardOutput, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishWithResultFailStillRestoresAndResumesAndPrintsFail()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);

        var run = layout.Run("finish --result fail");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("result=FAIL", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("reason=result_fail", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("digest=none", run.StandardOutput, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "restore.sql") >= 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishWithAFailedServiceListingStillRestoresAndResumesAndPrintsFail()
    {
        using var layout = new StagingCheckLayout();
        var start = layout.Run("start");
        Assert.Equal(0, start.ExitCode);
        layout.SetServicesJson($$"""[{"name":"postgres"},{"name":"{{layout.CanarySecret}}""");

        var run = layout.Run("finish --result fail");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("result=FAIL", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("reason=service_check_failed", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("api_start=", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("cannot list the services", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(layout.CanarySecret, run.StandardOutput + run.StandardError, StringComparison.Ordinal);
        var calls = run.Calls.Skip(start.Calls.Count).ToList();
        var restore = IndexOf(calls, "restore.sql");
        var resume = IndexOf(calls, "scheduler resume");
        Assert.True(restore >= 0, Describe(run));
        Assert.True(resume > restore, Describe(run));
        Assert.True(IndexOf(calls.Skip(resume).ToList(), "scheduler status") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishWithAMissingApiServicePrintsFailNeverPassAfterRestoringAndResuming()
    {
        using var layout = new StagingCheckLayout();
        var start = layout.Run("start");
        Assert.Equal(0, start.ExitCode);
        layout.RemoveService("api");

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("reason=service_check_failed", run.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("result=PASS", run.StandardOutput, StringComparison.Ordinal);
        var calls = run.Calls.Skip(start.Calls.Count).ToList();
        Assert.True(IndexOf(calls, "restore.sql") >= 0, Describe(run));
        Assert.True(IndexOf(calls, "scheduler resume") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishKeepsTheServiceCheckReasonWhenTheRestoreAlsoFails()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);
        layout.RemoveService("api");

        var run = layout.Run("finish --result fail", extraEnv: new Dictionary<string, string> { ["STUB_RESTORE_EXIT"] = "1" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("reason=service_check_failed", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("restore failed", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishWithAFailedServiceListingPrintsTheRecoveryCommandWhenTheResumeFails()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);
        layout.SetServicesJson($$"""[{"name":"postgres"},{"name":"{{layout.CanarySecret}}""");

        var run = layout.Run("finish --result fail", extraEnv: new Dictionary<string, string> { ["STUB_RESUME_EXIT"] = "1" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("reason=scheduler_not_resumed", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("scheduler not resumed", run.StandardError, StringComparison.Ordinal);
        Assert.Contains("dotnet JobRadar.Worker.dll scheduler resume", run.StandardError, StringComparison.Ordinal);
    }

    [BashNodeFact]
    public void FinishPrintsFailAndAUsableRetryCommandWhenTheRestoreFailsWithoutADigest()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);

        var run = layout.Run("finish --result fail", extraEnv: new Dictionary<string, string> { ["STUB_RESTORE_EXIT"] = "1" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("reason=restore_failed", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("retry: bash scripts/staging-check.sh finish --result fail", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("--digest none", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));

        // The exact printed retry command works once the restore can succeed again.
        var retry = layout.Run("finish --result fail");
        Assert.True(IndexOf(retry.Calls.Skip(run.Calls.Count).ToList(), "restore.sql") >= 0, Describe(retry));
        Assert.True(IndexOf(retry.Calls.Skip(run.Calls.Count).ToList(), "scheduler resume") >= 0, Describe(retry));
    }

    [BashNodeFact]
    public void FinishKeepsTheDigestInTheRetryCommandWhenOneWasGiven()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);

        var run = layout.Run("finish --digest 42 --result pass", extraEnv: new Dictionary<string, string> { ["STUB_RESTORE_EXIT"] = "1" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("retry: bash scripts/staging-check.sh finish --result fail --digest 42", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishPrintsFailAndTheRecoveryCommandWhenTheResumeFails()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);

        var run = layout.Run("finish --digest 42 --result pass", extraEnv: new Dictionary<string, string> { ["STUB_RESUME_EXIT"] = "1" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("result=FAIL", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("reason=scheduler_not_resumed", run.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("result=PASS", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("scheduler not resumed", run.StandardError, StringComparison.Ordinal);
        Assert.Contains("railway ssh --service worker --environment staging", run.StandardError, StringComparison.Ordinal);
        Assert.Contains("dotnet JobRadar.Worker.dll scheduler resume", run.StandardError, StringComparison.Ordinal);
    }

    [BashNodeFact]
    public void FinishRecordHoldsTheFinalVerdictWhenTheResumeFails()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);

        var run = layout.Run("finish --digest 42 --result pass", extraEnv: new Dictionary<string, string> { ["STUB_RESUME_EXIT"] = "1" });

        Assert.NotEqual(0, run.ExitCode);
        // The local record is written only after the resume is verified: it can never claim the requested pass
        // while the evidence line reads FAIL.
        var record = File.ReadAllText(Path.Combine(layout.StateDir, "finish.env"));
        Assert.Contains("result=FAIL", record, StringComparison.Ordinal);
        Assert.Contains("reason=scheduler_not_resumed", record, StringComparison.Ordinal);
        Assert.DoesNotContain("result=pass", record, StringComparison.Ordinal);
    }

    [BashNodeFact]
    public void FinishPrintsFailWhenTheStatusAfterTheResumeIsNotRunning()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);
        // The resume exits 0, but the status still reports paused afterwards.
        layout.SetStatusOverride("scheduler=paused\nrun_in_progress=false\nlast_scheduled_run_start=2026-01-01T06:00:00Z");

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("reason=scheduler_not_resumed", run.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("result=PASS", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("scheduler not resumed", run.StandardError, StringComparison.Ordinal);
        Assert.Contains("dotnet JobRadar.Worker.dll scheduler resume", run.StandardError, StringComparison.Ordinal);
    }

    [BashNodeFact]
    public void FinishStopsBeforeAnyDatabaseWriteWhenTheLinkedProjectIsWrong()
    {
        using var layout = new StagingCheckLayout();
        var start = layout.Run("start");
        Assert.Equal(0, start.ExitCode);
        layout.SetWrongProject();

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("wrong project", run.StandardError, StringComparison.Ordinal);
        Assert.Contains("result=FAIL reason=target_check_failed", run.StandardOutput, StringComparison.Ordinal);
        var calls = run.Calls.Skip(start.Calls.Count).ToList();
        Assert.True(IndexOf(calls, "psql") < 0, Describe(run));
        Assert.True(IndexOf(calls, "scheduler resume") < 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishStillResumesAndPrintsFailWhenTheFinishRecordCannotBeWrittenAfterARestore()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);
        layout.BlockFinishRecord();

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("result=FAIL", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("reason=state_update_failed", run.StandardOutput, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
        // The restore already committed: the guidance must not assume the backup tables remain.
        Assert.Contains("restore already committed", run.StandardError, StringComparison.Ordinal);
        Assert.Contains("backup tables are dropped", run.StandardError, StringComparison.Ordinal);
    }

    [BashNodeFact]
    public void FinishRestoresAndResumesEvenWithoutTheLocalStateFile()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);
        File.Delete(Path.Combine(layout.StateDir, "state.env"));

        var run = layout.Run("finish --result fail");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("reason=state_missing", run.StandardOutput, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "restore.sql") >= 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void AmbientLibpqSettingsCannotRedirectTheStagingCheck()
    {
        using var layout = new StagingCheckLayout();

        // The psql stub exits 3 unless the inherited PGHOSTADDR/PGHOST/PGPORT/PGPASSWORD/PGSERVICE/PGOPTIONS are
        // cleared and the verified staging credentials are exported: both steps must still succeed. The three
        // libpq file settings are set here too (the fixture strips inherited PG*), so the stub's check that they
        // are cleared is exercised rather than passing vacuously.
        var ambientFiles = new Dictionary<string, string>
        {
            ["PGSERVICEFILE"] = Path.Combine(layout.Root, "ambient-pgservice-file"),
            ["PGSYSCONFDIR"] = Path.Combine(layout.Root, "ambient-sysconf-dir"),
            ["PGPASSFILE"] = Path.Combine(layout.Root, "ambient-pgpass-file"),
        };
        var start = layout.Run("start", ambientLibpq: true, extraEnv: ambientFiles);
        Assert.Equal(0, start.ExitCode);
        var finish = layout.Run("finish --digest 42 --result pass", ambientLibpq: true, extraEnv: ambientFiles);
        Assert.Equal(0, finish.ExitCode);
        Assert.Contains("result=PASS", finish.StandardOutput, StringComparison.Ordinal);
    }

    [BashNodeFact]
    public void StagingCheckNeverPrintsPrivateValuesOrTheDatabaseUrl()
    {
        using var layout = new StagingCheckLayout();

        var start = layout.Run("start", ambientLibpq: true);
        Assert.Equal(0, start.ExitCode);
        // The failing restore emits a synthetic private-row diagnostic on psql's stderr; it must reach nothing.
        var finish = layout.Run("finish --digest 42 --result pass", ambientLibpq: true, extraEnv: new Dictionary<string, string> { ["STUB_RESTORE_EXIT"] = "1" });
        Assert.NotEqual(0, finish.ExitCode);

        string[] privateValues = [layout.Password, layout.CanaryPreferences, layout.CanaryCv, layout.CanaryFilter, layout.CanarySecret, "10.99.99.99", "db.ambient.invalid", "ambient-service", "jobradar-staging"];
        foreach (var output in new[] { start.StandardOutput, start.StandardError, finish.StandardOutput, finish.StandardError })
        {
            Assert.All(privateValues, value => Assert.DoesNotContain(value, output, StringComparison.Ordinal));
        }

        foreach (var file in Directory.GetFiles(layout.StateHome, "*", SearchOption.AllDirectories))
        {
            var content = File.ReadAllText(file);
            Assert.All(privateValues, value => Assert.DoesNotContain(value, content, StringComparison.Ordinal));
        }
    }

    [BashNodeFact]
    public void StagingCheckNeverPrintsPrivateValuesEvenWithShellTracingEnabled()
    {
        using var layout = new StagingCheckLayout();

        // Tracing enabled for troubleshooting (bash -x): the credential fetch and export in start must not be traced.
        var start = layout.Run("start", ambientLibpq: true, tracing: true);
        Assert.Equal(0, start.ExitCode);

        // Tracing inherited at startup (an exported SHELLOPTS): the failing-row diagnostic the restore captures must
        // not be traced either.
        var finish = layout.Run("finish --digest 42 --result pass", ambientLibpq: true, extraEnv: new Dictionary<string, string>
        {
            ["STUB_RESTORE_EXIT"] = "1",
            ["SHELLOPTS"] = "xtrace",
        });
        Assert.NotEqual(0, finish.ExitCode);

        string[] privateValues = [layout.Password, layout.CanaryPreferences, layout.CanaryCv, layout.CanaryFilter, layout.CanarySecret, "10.99.99.99", "db.ambient.invalid", "ambient-service", "jobradar-staging"];
        foreach (var output in new[] { start.StandardOutput, start.StandardError, finish.StandardOutput, finish.StandardError })
        {
            Assert.All(privateValues, value => Assert.DoesNotContain(value, output, StringComparison.Ordinal));
        }

        foreach (var file in Directory.GetFiles(layout.StateHome, "*", SearchOption.AllDirectories))
        {
            var content = File.ReadAllText(file);
            Assert.All(privateValues, value => Assert.DoesNotContain(value, content, StringComparison.Ordinal));
        }
    }

    [BashNodeFact]
    public void StartStopsWithAFixedMessageWhenTheCredentialFetchFails()
    {
        using var layout = new StagingCheckLayout();

        // The failing CLI call carries a synthetic secret in its stderr diagnostics; none of it may be forwarded.
        var run = layout.Run("start", extraEnv: new Dictionary<string, string> { ["STUB_VARS_EXIT"] = "1" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("cannot read the staging postgres variables", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(layout.CanarySecret, run.StandardOutput + run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithAFixedMessageWhenTheCredentialJsonIsMalformed()
    {
        using var layout = new StagingCheckLayout();

        // Truncated credential JSON carrying a synthetic secret: the parser must not echo any excerpt of it.
        var run = layout.Run("start", extraEnv: new Dictionary<string, string> { ["STUB_VARS_MALFORMED"] = "1" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("staging postgres variables", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(layout.CanarySecret, run.StandardOutput + run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithoutPauseOrDatabaseWriteWhenBothDeploymentsLackACommitSha()
    {
        using var layout = new StagingCheckLayout();
        layout.SetDeployments("api", """[{"id":"11111111-1111-4111-8111-111111111111","status":"SUCCESS","createdAt":"2020-01-01T00:00:00.000Z"}]""");
        layout.SetDeployments("worker", """[{"id":"22222222-2222-4222-8222-222222222222","status":"SUCCESS","createdAt":"2020-01-01T00:00:00.000Z"}]""");

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("deployment missing", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithoutPauseOrDatabaseWriteWhenADeploymentCommitIsMalformed()
    {
        using var layout = new StagingCheckLayout();
        layout.SetDeployments("api", """[{"id":"11111111-1111-4111-8111-111111111111","status":"SUCCESS","createdAt":"2020-01-01T00:00:00.000Z","meta":{"commitHash":"abc123"}}]""");

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("deployment missing", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithoutPauseOrDatabaseWriteWhenADeploymentCreatedAtIsMissing()
    {
        using var layout = new StagingCheckLayout();
        layout.SetDeployments("worker", """[{"id":"22222222-2222-4222-8222-222222222222","status":"SUCCESS","meta":{"commitHash":"0123456789abcdef0123456789abcdef01234567"}}]""");

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("deployment missing", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithoutPauseOrDatabaseWriteWhenADeploymentIdIsNotAUuid()
    {
        using var layout = new StagingCheckLayout();
        // Parseable deployment metadata whose id is not a Railway UUID: it must never be printed or persisted.
        layout.SetDeployments("api", $$$"""[{"id":"{{{layout.CanarySecret}}}","status":"SUCCESS","createdAt":"2020-01-01T00:00:00.000Z","meta":{"commitHash":"0123456789abcdef0123456789abcdef01234567"}}]""");

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("deployment missing", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(layout.CanarySecret, run.StandardOutput + run.StandardError, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(layout.StateDir, "state.env")), "no state file may hold the unexpected value");
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartBacksUpAndPausesWhenAnOlderDeploymentRecordHasNoCommitSha()
    {
        using var layout = new StagingCheckLayout();
        // The active Git deployment is valid; an older non-Git record carries no commit metadata. Only the active
        // record's SHA is evidence, so the history without one must not refuse the check.
        layout.SetDeployments("api", $$$"""
            [{"id":"11111111-1111-4111-8111-111111111111","status":"SUCCESS","createdAt":"2020-01-02T00:00:00.000Z","meta":{"commitHash":"{{{StagingCheckLayout.Commit}}}"}},
             {"id":"44444444-4444-4444-8444-444444444444","status":"REMOVED","createdAt":"2020-01-01T00:00:00.000Z"}]
            """);

        var run = layout.Run("start");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains($"api deployment=11111111-1111-4111-8111-111111111111 commit={StagingCheckLayout.Commit}", run.StandardOutput, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithoutPauseOrDatabaseWriteWhenTheActiveDeploymentLacksACommitSha()
    {
        using var layout = new StagingCheckLayout();
        // The history is well-formed, but the selected active record has no Git SHA: there is no commit evidence.
        layout.SetDeployments("api", $$$"""
            [{"id":"11111111-1111-4111-8111-111111111111","status":"SUCCESS","createdAt":"2020-01-02T00:00:00.000Z"},
             {"id":"44444444-4444-4444-8444-444444444444","status":"REMOVED","createdAt":"2020-01-01T00:00:00.000Z","meta":{"commitHash":"{{{StagingCheckLayout.Commit}}}"}}]
            """);

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("deployment missing", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishPrintsFailWhenADeploymentWasCreatedDuringStartup()
    {
        using var layout = new StagingCheckLayout();
        // A deployment lands after the history cutoff but while start is still running its preflight; the active id
        // never changes. The cutoff must precede the first snapshot, so finish still sees the newer record.
        layout.CreateDeploymentOnFirstList("api");
        Assert.Equal(0, layout.Run("start").ExitCode);

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("result=FAIL", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("reason=new_deployment", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("api_start=11111111-1111-4111-8111-111111111111 api_finish=11111111-1111-4111-8111-111111111111", run.StandardOutput, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithAFixedMessageWhenTheProjectResponseIsMalformed()
    {
        using var layout = new StagingCheckLayout();
        layout.SetProjectJson($$"""{"name":"job-radar","truncated":"{{layout.CanarySecret}}""");

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("cannot read the linked Railway project", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(layout.CanarySecret, run.StandardOutput + run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithAFixedMessageWhenTheServiceListResponseIsMalformed()
    {
        using var layout = new StagingCheckLayout();
        layout.SetServicesJson($$"""[{"name":"postgres"},{"name":"{{layout.CanarySecret}}""");

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("cannot list the services", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(layout.CanarySecret, run.StandardOutput + run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsWithAFixedMessageWhenTheDeploymentResponseIsMalformed()
    {
        using var layout = new StagingCheckLayout();
        layout.SetDeployments("api", $$"""[{"id":"11111111-1111-4111-8111-111111111111","status":"SUCCESS","commit":"{{layout.CanarySecret}}""");

        var run = layout.Run("start");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("deployment missing", run.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(layout.CanarySecret, run.StandardOutput + run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "psql") < 0, Describe(run));
    }

    [BashNodeFact]
    public void RailwayCommandDiagnosticsNeverReachTheOutputOrTheStateFiles()
    {
        using var layout = new StagingCheckLayout();
        var canaryEnv = new Dictionary<string, string> { ["STUB_CLI_STDERR_CANARY"] = layout.CanarySecret };

        // Every metadata and worker boundary answers with a synthetic secret on stderr while the check runs normally.
        var start = layout.Run("start", extraEnv: canaryEnv);
        Assert.Equal(0, start.ExitCode);
        var finish = layout.Run("finish --digest 42 --result pass", extraEnv: canaryEnv);
        Assert.Equal(0, finish.ExitCode);

        var output = start.StandardOutput + start.StandardError + finish.StandardOutput + finish.StandardError;
        Assert.DoesNotContain(layout.CanarySecret, output, StringComparison.Ordinal);
        foreach (var file in Directory.GetFiles(layout.StateHome, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain(layout.CanarySecret, File.ReadAllText(file), StringComparison.Ordinal);
        }
    }

    [BashNodeFact]
    public void StartKeepsTheOriginalBaselineWhenASecondStartIsRefused()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);
        var stateBefore = layout.ReadStateFile();
        // A scheduled run fired during the first rehearsal (the last scheduled run start moved). A second start
        // must refuse on the existing backup without replacing the comparison baseline with the new last-run.
        layout.SetLastRun("2026-02-02T06:00:00Z");

        var second = layout.Run("start", extraEnv: new Dictionary<string, string> { ["STUB_BACKUP_TABLES"] = "1" });

        Assert.NotEqual(0, second.ExitCode);
        Assert.Contains("unfinished check: run finish --result fail", second.StandardError, StringComparison.Ordinal);
        Assert.Equal(stateBefore, layout.ReadStateFile());

        var finish = layout.Run("finish --digest 42 --result pass");
        Assert.NotEqual(0, finish.ExitCode);
        Assert.Contains("result=FAIL", finish.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("reason=scheduled_run_changed", finish.StandardOutput, StringComparison.Ordinal);
    }

    [BashNodeFact]
    public void FinishPrintsFailWhenTheDeploymentIdChangedWithTheSameCommit()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);
        layout.SetDeployments("api", """[{"id":"33333333-3333-4333-8333-333333333333","status":"SUCCESS","createdAt":"2020-01-01T00:00:00.000Z","meta":{"commitHash":"0123456789abcdef0123456789abcdef01234567"}}]""");

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("reason=deployment_changed", run.StandardOutput, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "restore.sql") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishPrintsFailWithoutLeakingAnInvalidDeploymentId()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);
        // A parseable list whose id is not a UUID: the verdict names the cause, never the unexpected value.
        layout.SetDeployments("api", $$$"""[{"id":"{{{layout.CanarySecret}}}","status":"SUCCESS","createdAt":"2020-01-01T00:00:00.000Z","meta":{"commitHash":"0123456789abcdef0123456789abcdef01234567"}}]""");

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("result=FAIL", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("reason=deployments_unreadable", run.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(layout.CanarySecret, run.StandardOutput + run.StandardError, StringComparison.Ordinal);
        foreach (var file in Directory.GetFiles(layout.StateHome, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain(layout.CanarySecret, File.ReadAllText(file), StringComparison.Ordinal);
        }

        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishEvidenceNamesAllFourServiceCommits()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.Equal(0, run.ExitCode);
        var line = Assert.Single(run.StandardOutput.Split('\n'), l => l.StartsWith("staging-check date=", StringComparison.Ordinal));
        Assert.Contains($"api_commit_start={StagingCheckLayout.Commit}", line, StringComparison.Ordinal);
        Assert.Contains($"api_commit_finish={StagingCheckLayout.Commit}", line, StringComparison.Ordinal);
        Assert.Contains($"worker_commit_start={StagingCheckLayout.Commit}", line, StringComparison.Ordinal);
        Assert.Contains($"worker_commit_finish={StagingCheckLayout.Commit}", line, StringComparison.Ordinal);
    }

    [BashNodeFact]
    public void FinishPrintsFailWhenOnlyTheWorkerCommitChangedAndTheEvidenceShowsIt()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);
        layout.SetDeployments("worker", """[{"id":"22222222-2222-4222-8222-222222222222","status":"SUCCESS","createdAt":"2020-01-01T00:00:00.000Z","meta":{"commitHash":"ffffffffffffffffffffffffffffffffffffffff"}}]""");

        var run = layout.Run("finish --digest 42 --result pass");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("reason=commit_changed", run.StandardOutput, StringComparison.Ordinal);
        var line = Assert.Single(run.StandardOutput.Split('\n'), l => l.StartsWith("staging-check date=", StringComparison.Ordinal));
        Assert.Contains($"api_commit_start={StagingCheckLayout.Commit}", line, StringComparison.Ordinal);
        Assert.Contains($"api_commit_finish={StagingCheckLayout.Commit}", line, StringComparison.Ordinal);
        Assert.Contains($"worker_commit_start={StagingCheckLayout.Commit}", line, StringComparison.Ordinal);
        Assert.Contains("worker_commit_finish=ffffffffffffffffffffffffffffffffffffffff", line, StringComparison.Ordinal);
    }

    [BashNodeFact]
    public void FinishWithResultPassWithoutADigestRestoresResumesAndPrintsFail()
    {
        using var layout = new StagingCheckLayout();
        Assert.Equal(0, layout.Run("start").ExitCode);

        var run = layout.Run("finish --result pass");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("result=FAIL", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("reason=missing_digest", run.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("result=PASS", run.StandardOutput, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "restore.sql") >= 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "scheduler resume") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsBeforeBackupOrPauseWhenTheTunnelReachesAnotherDatabase()
    {
        using var layout = new StagingCheckLayout();

        // A reachable listener that is not the staging postgres service: its database name differs from the
        // verified staging PGDATABASE, so the identity probe must refuse before any write or pause.
        var run = layout.Run("start", extraEnv: new Dictionary<string, string> { ["STUB_DB_NAME"] = "unrelated-db" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("database identity", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "backup.sql") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsBeforeBackupOrPauseWhenTheTunnelReachesADifferentUser()
    {
        using var layout = new StagingCheckLayout();

        // The database name matches, but the connected user is not the staging service's PGUSER: the identity
        // probe must refuse on the user alone, before any write or pause.
        var run = layout.Run("start", extraEnv: new Dictionary<string, string> { ["STUB_DB_USER"] = "another-user" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("database identity", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "backup.sql") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
    }

    [BashNodeFact]
    public void StartStopsBeforeBackupOrPauseWhenTheDatabaseIsUnreachable()
    {
        using var layout = new StagingCheckLayout();

        var run = layout.Run("start", extraEnv: new Dictionary<string, string> { ["STUB_PROBE_EXIT"] = "1" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("not reachable", run.StandardError, StringComparison.Ordinal);
        Assert.True(IndexOf(run.Calls, "backup.sql") < 0, Describe(run));
        Assert.True(IndexOf(run.Calls, "scheduler pause") < 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishStopsBeforeRestoreWhenTheTunnelReachesAnotherDatabase()
    {
        using var layout = new StagingCheckLayout();
        var start = layout.Run("start");
        Assert.Equal(0, start.ExitCode);

        // The tunnel now reaches a reachable database that is not the staging service: finish must refuse the
        // restore on the identity mismatch, print FAIL with reason=connection_failed, and still resume.
        var run = layout.Run("finish --result fail", extraEnv: new Dictionary<string, string> { ["STUB_DB_NAME"] = "unrelated-db" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("database identity", run.StandardError, StringComparison.Ordinal);
        var evidence = run.StandardOutput.Split('\n').Where(line => line.StartsWith("staging-check date=", StringComparison.Ordinal)).ToList();
        var line = Assert.Single(evidence);
        Assert.Contains("result=FAIL", line, StringComparison.Ordinal);
        Assert.Contains("reason=connection_failed", line, StringComparison.Ordinal);
        var calls = run.Calls.Skip(start.Calls.Count).ToList();
        Assert.True(IndexOf(calls, "restore.sql") < 0, Describe(run));
        Assert.True(IndexOf(calls, "scheduler resume") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void FinishStopsBeforeRestoreWhenTheDatabaseIsUnreachable()
    {
        using var layout = new StagingCheckLayout();
        var start = layout.Run("start");
        Assert.Equal(0, start.ExitCode);

        // The staging database is no longer reachable through the tunnel: finish must refuse the restore, print
        // FAIL with reason=connection_failed, and still resume the scheduler.
        var run = layout.Run("finish --result fail", extraEnv: new Dictionary<string, string> { ["STUB_PROBE_EXIT"] = "1" });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("not reachable", run.StandardError, StringComparison.Ordinal);
        var evidence = run.StandardOutput.Split('\n').Where(line => line.StartsWith("staging-check date=", StringComparison.Ordinal)).ToList();
        var line = Assert.Single(evidence);
        Assert.Contains("result=FAIL", line, StringComparison.Ordinal);
        Assert.Contains("reason=connection_failed", line, StringComparison.Ordinal);
        var calls = run.Calls.Skip(start.Calls.Count).ToList();
        Assert.True(IndexOf(calls, "restore.sql") < 0, Describe(run));
        Assert.True(IndexOf(calls, "scheduler resume") >= 0, Describe(run));
    }

    [BashNodeFact]
    public void StartOpensItsOwnAuthenticatedTunnelAndIgnoresAnAmbientPort()
    {
        using var layout = new StagingCheckLayout();

        // No operator-supplied port: the helper opens its own authenticated tunnel to the staging postgres service.
        // An ambient STAGING_CHECK_TUNNEL_PORT pointing elsewhere must not be used.
        var run = layout.Run("start", extraEnv: new Dictionary<string, string> { ["STAGING_CHECK_TUNNEL_PORT"] = "1" });

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("railway connect postgres --environment staging --ssh --tunnel-only", string.Join('\n', run.Calls), StringComparison.Ordinal);
        var connect = IndexOf(run.Calls, "railway connect postgres");
        var probe = IndexOf(run.Calls, "SELECT 'probe=1'");
        Assert.True(connect >= 0 && connect < probe, Describe(run));
    }

    private static int LastIndexOf(IReadOnlyList<string> calls, string fragment)
    {
        for (var i = calls.Count - 1; i >= 0; i--)
        {
            if (calls[i].Contains(fragment, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static string Describe(StagingCheckRun run) =>
        $"exit {run.ExitCode}; calls:\n{string.Join('\n', run.Calls)}\nstdout:\n{run.StandardOutput}\nstderr:\n{run.StandardError}";

    private sealed record StagingCheckRun(int ExitCode, IReadOnlyList<string> Calls, string StandardOutput, string StandardError);

    /// <summary>
    /// A throwaway repo with a copy of scripts/staging-check.sh and its SQL, and stub railway and psql first on PATH.
    /// The railway stub answers as the linked job-radar project with staging's postgres, api and worker; deployments,
    /// scheduler status and the psql answers come from files and settings the test controls. The psql stub checks the
    /// connection (loopback tunnel port, the staging credentials from the variable list, no inherited PG routing,
    /// --no-psqlrc) and exits 3 when any of it is wrong; it never logs a credential or a diagnostic value.
    /// </summary>
    private sealed class StagingCheckLayout : IDisposable
    {
        public const string Commit = "0123456789abcdef0123456789abcdef01234567";
        // The stubs stand for binaries (the Railway CLI, psql): they are never traced, even when an exported
        // SHELLOPTS turns tracing on for every bash that starts, so each disables it before doing anything.
        private const string Record = "set +x +v\necho \"$(basename \"$0\") $* | cwd=$PWD\" >> \"$STUB_LOG\"\n";
        private const string TunnelPort = "54329";

        private readonly string _bin;
        private readonly string _log;
        private readonly string _stubState;
        private readonly string _vars;
        private readonly string _stateHome;

        public StagingCheckLayout()
        {
            Root = Path.Combine(Path.GetTempPath(), $"staging-check-{Guid.NewGuid():N}");
            Password = $"pw-{Guid.NewGuid():N}";
            CanaryPreferences = $"canary-preferences-{Guid.NewGuid():N}";
            CanaryCv = $"canary-cv-{Guid.NewGuid():N}";
            CanaryFilter = $"canary-filter-{Guid.NewGuid():N}";
            CanarySecret = $"canary-secret-{Guid.NewGuid():N}";
            var repo = ScriptLayout.FindRepoRoot();
            Directory.CreateDirectory(Path.Combine(Root, "scripts", "staging-check"));
            File.Copy(Path.Combine(repo, "scripts", "staging-check.sh"), Path.Combine(Root, "scripts", "staging-check.sh"));
            foreach (var sql in new[] { "backup.sql", "restore.sql" })
            {
                File.Copy(Path.Combine(repo, "scripts", "staging-check", sql), Path.Combine(Root, "scripts", "staging-check", sql));
            }

            _bin = Path.Combine(Root, ".stub-bin");
            _log = Path.Combine(Root, ".stub-calls.log");
            _stubState = Path.Combine(Root, ".stub-state");
            _vars = Path.Combine(Root, ".stub-vars");
            // The state home lives outside the throwaway checkout, as the helper requires of the real one.
            _stateHome = Path.Combine(Path.GetTempPath(), $"staging-check-state-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_bin);
            Directory.CreateDirectory(_stubState);
            Directory.CreateDirectory(_vars);
            File.WriteAllText(_log, string.Empty);
            File.WriteAllText(Path.Combine(_stubState, "project.json"), """{"name":"job-radar"}""");
            File.WriteAllText(Path.Combine(_stubState, "services.json"), """[{"name":"postgres"},{"name":"api"},{"name":"worker"}]""");
            // Sanitized Railway CLI deployment-list records: ids are UUIDs, the Git SHA lives in meta.commitHash.
            foreach (var (service, id) in new[] { ("api", "11111111-1111-4111-8111-111111111111"), ("worker", "22222222-2222-4222-8222-222222222222") })
            {
                SetDeployments(service, $$"""[{"id":"{{id}}","status":"SUCCESS","createdAt":"2020-01-01T00:00:00.000Z","meta":{ "commitHash":"{{Commit}}" } }]""");
            }

            File.WriteAllText(Path.Combine(_stubState, "scheduler"), "running");
            File.WriteAllText(Path.Combine(_stubState, "last-run"), "2026-01-01T06:00:00Z");
            File.WriteAllText(Path.Combine(_vars, "postgres-staging.json"),
                $$"""{"PGUSER":"jobradar-staging","PGPASSWORD":"{{Password}}","PGDATABASE":"jobradar-staging"}""");

            Stub("railway", Record + """
                arg() { local want="$1"; shift; while [[ $# -gt 0 ]]; do [[ "$1" == "$want" ]] && { echo "$2"; return; }; shift; done; }
                # A synthetic secret in the CLI's raw diagnostics on the metadata and worker boundaries: it must never
                # reach the script's output or files.
                if [[ -n "${STUB_CLI_STDERR_CANARY:-}" ]]; then
                  case "$1 $2" in
                    "status --json"|"service list"|"deployment list"|"ssh "*)
                      printf 'ERROR: synthetic railway diagnostic carrying %s\n' "$STUB_CLI_STDERR_CANARY" >&2 ;;
                  esac
                fi
                case "$1 $2" in
                  "whoami "*) exit 0 ;;
                  "status --json") cat "$STUB_STATE/project.json" ;;
                  "service list") cat "$STUB_STATE/services.json" ;;
                  "variable list")
                    if [[ "${STUB_VARS_EXIT:-0}" != 0 ]]; then
                      printf 'ERROR: synthetic railway failure carrying token %s\n' "${STUB_CANARY_SECRET:-}" >&2
                      exit "$STUB_VARS_EXIT"
                    fi
                    if [[ "${STUB_VARS_MALFORMED:-0}" != 0 ]]; then
                      printf '{"PGUSER":"jobradar-staging","PGPASSWORD":"%s","PGDATABASE":' "${STUB_CANARY_SECRET:-}"
                      exit 0
                    fi
                    cat "$STUB_VARS/postgres-staging.json" ;;
                  "deployment list")
                    svc="$(arg --service "$@")"
                    if [[ -f "$STUB_STATE/create-$svc-on-list" ]]; then
                      rm -f "$STUB_STATE/create-$svc-on-list"
                      node -e 'const fs=require("fs");const p=process.argv[1];const j=JSON.parse(fs.readFileSync(p,"utf8"));j.push({id:"55555555-5555-4555-8555-555555555555",status:"BUILDING",createdAt:new Date(Date.now()+100).toISOString(),meta:{commitHash:j[0].meta.commitHash}});fs.writeFileSync(p,JSON.stringify(j));' "$STUB_STATE/deployments-$svc.json"
                      sleep 0.4
                    fi
                    cat "$STUB_STATE/deployments-$svc.json" ;;
                  "connect postgres")
                    echo "Tunnel listening on 127.0.0.1:${STUB_TUNNEL_PORT:-54329}"
                    exec sleep 30 ;;
                  "ssh "*)
                    action="${@: -1}"
                    case "$action" in
                      pause)
                        if [[ "${STUB_PAUSE_EXIT:-0}" != 0 ]]; then exit "$STUB_PAUSE_EXIT"; fi
                        echo paused > "$STUB_STATE/scheduler"; echo "scheduler=paused" ;;
                      resume)
                        if [[ "${STUB_RESUME_EXIT:-0}" != 0 ]]; then exit "$STUB_RESUME_EXIT"; fi
                        echo running > "$STUB_STATE/scheduler"; echo "scheduler=resumed" ;;
                      status)
                        if [[ "${STUB_STATUS_EXIT:-0}" != 0 ]]; then echo "refused=bad_arguments"; exit "$STUB_STATUS_EXIT"; fi
                        if [[ -f "$STUB_STATE/status-override" ]]; then cat "$STUB_STATE/status-override"; exit 0; fi
                        echo "scheduler=$(cat "$STUB_STATE/scheduler")"
                        echo "run_in_progress=${STUB_RUN_IN_PROGRESS:-false}"
                        echo "last_scheduled_run_start=$(cat "$STUB_STATE/last-run")" ;;
                      *) exit 2 ;;
                    esac ;;
                  *) exit 0 ;;
                esac
                """);
            Stub("psql", Record + """
                # The verified staging connection: loopback tunnel, the staging credentials, no inherited routing.
                [[ "${PGHOST:-}" == "127.0.0.1" ]] || exit 3
                [[ "${PGPORT:-}" == "${STUB_TUNNEL_PORT:-}" ]] || exit 3
                [[ "${PGUSER:-}" == "${STUB_PGUSER:-}" ]] || exit 3
                [[ "${PGPASSWORD:-}" == "${STUB_PGPASSWORD:-}" ]] || exit 3
                [[ "${PGDATABASE:-}" == "${STUB_PGDATABASE:-}" ]] || exit 3
                for name in PGHOSTADDR PGSERVICE PGSERVICEFILE PGSYSCONFDIR PGOPTIONS PGPASSFILE; do
                  [[ -z "${!name:-}" ]] || exit 3
                done
                [[ "$*" == *"--no-psqlrc"* ]] || exit 3
                case "$*" in
                  *"SELECT 'probe=1'"*)
                    if [[ "${STUB_PROBE_EXIT:-0}" != 0 ]]; then exit "$STUB_PROBE_EXIT"; fi
                    echo "probe=1" ;;
                  *"current_database()"*)
                    echo "db=${STUB_DB_NAME:-jobradar-staging}"
                    echo "dbuser=${STUB_DB_USER:-jobradar-staging}" ;;
                  *"backup_tables="*) echo "backup_tables=${STUB_BACKUP_TABLES:-0}" ;;
                  *"backup.sql"*)
                    if [[ "${STUB_BACKUP_EXIT:-0}" != 0 ]]; then echo "ERROR: synthetic backup failure" >&2; exit "$STUB_BACKUP_EXIT"; fi
                    echo "backup_profile_rows=1"; echo "backup_cv_rows=1" ;;
                  *"restore.sql"*)
                    if [[ "${STUB_RESTORE_EXIT:-0}" != 0 ]]; then
                      printf 'ERROR: new row for relation "owner_profile" violates check constraint\nDETAIL: Failing row contains (1, %s, [%s]).\nERROR: owner_cv failing row: %s\n' "${STUB_CANARY_PREFERENCES:-}" "${STUB_CANARY_FILTER:-}" "${STUB_CANARY_CV:-}" >&2
                      exit "$STUB_RESTORE_EXIT"
                    fi
                    for svc in api worker; do
                      if [[ -f "$STUB_STATE/deployments-$svc-after-restore.json" ]]; then
                        mv "$STUB_STATE/deployments-$svc-after-restore.json" "$STUB_STATE/deployments-$svc.json"
                      fi
                    done
                    echo "restored_profile_rows=1"; echo "restored_cv_rows=1" ;;
                  *) exit 4 ;;
                esac
                """);
        }

        public string Root { get; }

        public string StateDir => Path.Combine(_stateHome, "job-radar", "staging-check");

        /// <summary>The XDG state root the helper writes to; it lives outside the throwaway checkout.</summary>
        public string StateHome => _stateHome;

        /// <summary>The synthetic staging password the variable list hands out; never a real secret.</summary>
        public string Password { get; }

        /// <summary>A synthetic private value the failing-restore diagnostic carries; it must never be printed.</summary>
        public string CanaryPreferences { get; }

        /// <summary>A synthetic CV value the failing-restore diagnostic carries; it must never be printed.</summary>
        public string CanaryCv { get; }

        /// <summary>A synthetic hard-filter value the failing-restore diagnostic carries; it must never be printed.</summary>
        public string CanaryFilter { get; }

        /// <summary>A synthetic secret a failing or malformed credential response carries; it must never be printed.</summary>
        public string CanarySecret { get; }

        private static readonly string[] StagingServices = ["postgres", "api", "worker"];

        public void SetWrongProject() => File.WriteAllText(Path.Combine(_stubState, "project.json"), """{"name":"another-project"}""");

        /// <summary>Raw content for the linked-project response, e.g. a malformed body carrying a synthetic secret.</summary>
        public void SetProjectJson(string json) => File.WriteAllText(Path.Combine(_stubState, "project.json"), json);

        /// <summary>Raw content for the service-list response, e.g. a malformed body carrying a synthetic secret.</summary>
        public void SetServicesJson(string json) => File.WriteAllText(Path.Combine(_stubState, "services.json"), json);

        public void RemoveService(string name) =>
            File.WriteAllText(Path.Combine(_stubState, "services.json"),
                "[" + string.Join(',', StagingServices.Where(s => s != name).Select(s => $$"""{"name":"{{s}}"}""")) + "]");

        public void SetDeployments(string service, string json) =>
            File.WriteAllText(Path.Combine(_stubState, $"deployments-{service}.json"), json);

        /// <summary>A deployment list that lands while the restore runs: the psql stub swaps it in on restore.sql.</summary>
        public void SetDeploymentsAfterRestore(string service, string json) =>
            File.WriteAllText(Path.Combine(_stubState, $"deployments-{service}-after-restore.json"), json);

        /// <summary>
        /// A deployment created during startup: the railway stub appends a BUILDING record (createdAt just after the
        /// first list call) on the service's first deployment list, then pauses briefly, so the record lands after the
        /// history cutoff but before a start time recorded only after the preflight. The active id stays unchanged.
        /// </summary>
        public void CreateDeploymentOnFirstList(string service) =>
            File.WriteAllText(Path.Combine(_stubState, $"create-{service}-on-list"), string.Empty);

        public void SetStatusOverride(string output) =>
            File.WriteAllText(Path.Combine(_stubState, "status-override"), output);

        public void SetLastRun(string value) =>
            File.WriteAllText(Path.Combine(_stubState, "last-run"), value);

        /// <summary>Makes the finish record unwritable (a directory stands where the file would go).</summary>
        public void BlockFinishRecord() => Directory.CreateDirectory(Path.Combine(StateDir, "finish.env"));

        public string ReadStateFile() => File.ReadAllText(Path.Combine(StateDir, "state.env"));

        public StagingCheckRun Run(string command, Dictionary<string, string>? extraEnv = null, bool ambientLibpq = false, bool tracing = false)
        {
            var arguments = new List<string>();
            if (tracing)
            {
                arguments.Add("-x");
            }

            arguments.Add(Path.Combine("scripts", "staging-check.sh"));
            arguments.AddRange(command.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            var start = new ProcessStartInfo("bash", arguments)
            {
                WorkingDirectory = Root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment["PATH"] = $"{_bin}:{Environment.GetEnvironmentVariable("PATH")}";
            start.Environment["STUB_LOG"] = _log;
            start.Environment["STUB_STATE"] = _stubState;
            start.Environment["STUB_VARS"] = _vars;
            start.Environment["STUB_TUNNEL_PORT"] = TunnelPort;
            start.Environment["STUB_PGUSER"] = "jobradar-staging";
            start.Environment["STUB_PGPASSWORD"] = Password;
            start.Environment["STUB_PGDATABASE"] = "jobradar-staging";
            start.Environment["STUB_CANARY_PREFERENCES"] = CanaryPreferences;
            start.Environment["STUB_CANARY_CV"] = CanaryCv;
            start.Environment["STUB_CANARY_FILTER"] = CanaryFilter;
            start.Environment["STUB_CANARY_SECRET"] = CanarySecret;
            start.Environment["XDG_STATE_HOME"] = _stateHome;
            foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("PG", StringComparison.Ordinal)).ToList())
            {
                start.Environment.Remove(key);
            }

            if (ambientLibpq)
            {
                start.Environment["PGHOSTADDR"] = "10.99.99.99";
                start.Environment["PGHOST"] = "db.ambient.invalid";
                start.Environment["PGPORT"] = "65432";
                start.Environment["PGPASSWORD"] = $"ambient-{Guid.NewGuid():N}";
                start.Environment["PGSERVICE"] = "ambient-service";
                start.Environment["PGOPTIONS"] = "-c statement_timeout=1";
                start.Environment["DATABASE_URL"] = $"postgres://jobradar:{Password}@db.ambient.invalid:65432/jobradar-staging";
            }

            if (extraEnv is not null)
            {
                foreach (var (key, value) in extraEnv)
                {
                    start.Environment[key] = value;
                }
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException("bash did not start");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("staging-check.sh did not finish within 60 s");
            }

            process.WaitForExit();
            return new StagingCheckRun(process.ExitCode, File.ReadAllLines(_log), stdout.Result, stderr.Result);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }

            try
            {
                Directory.Delete(_stateHome, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        private void Stub(string name, string body)
        {
            var path = Path.Combine(_bin, name);
            File.WriteAllText(path, "#!/usr/bin/env bash\n" + body + "\n");
            if (OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("the stubs are bash scripts");
            }

            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // The staging-check SQL (scripts/staging-check/*.sql), against a real migrated Postgres: the backup copies the
    // owner's rows, the restore puts them back in one transaction, and digests and ratings are never touched.

    [Fact]
    [Trait("Category", "Integration")]
    public async Task BackupAndRestorePutBackTheOriginalOwnerRowsAndLeaveDigestsAndRatingsUntouched()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var preferences = $"original-preferences-{Guid.NewGuid():N}";
        var cvText = $"original-cv-{Guid.NewGuid():N}";
        await SeedArchiveAndOwnerAsync(connectionString, preferences, cvText);

        await ExecuteSqlFileAsync(connectionString, "scripts/staging-check/backup.sql");
        await ReplaceOwnerRowsAsync(connectionString, $"fictional-preferences-{Guid.NewGuid():N}", $"fictional-cv-{Guid.NewGuid():N}");
        await ExecuteSqlFileAsync(connectionString, "scripts/staging-check/restore.sql");

        Assert.Equal(preferences, await ScalarAsync(connectionString, "SELECT preferences AS \"Value\" FROM owner_profile WHERE id = 1"));
        Assert.Equal(cvText, await ScalarAsync(connectionString, "SELECT extracted_text AS \"Value\" FROM owner_cv WHERE id = 1"));
        Assert.Equal("0", await ScalarAsync(connectionString, "SELECT count(*)::text AS \"Value\" FROM pg_tables WHERE tablename LIKE 'staging_check_%'"));
        Assert.Equal("1", await ScalarAsync(connectionString, "SELECT count(*)::text AS \"Value\" FROM digests"));
        Assert.Equal("1", await ScalarAsync(connectionString, "SELECT count(*)::text AS \"Value\" FROM digest_items"));
        Assert.Equal("Up", await ScalarAsync(connectionString, "SELECT vote AS \"Value\" FROM digest_feedback WHERE digest_item_id = 1"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoreDeletesTheOwnerRowsThatDidNotExistBeforeTheCheck()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await SeedArchiveAndOwnerAsync(connectionString, preferences: null, cvText: null);

        await ExecuteSqlFileAsync(connectionString, "scripts/staging-check/backup.sql");
        await ReplaceOwnerRowsAsync(connectionString, $"fictional-preferences-{Guid.NewGuid():N}", $"fictional-cv-{Guid.NewGuid():N}");
        await ExecuteSqlFileAsync(connectionString, "scripts/staging-check/restore.sql");

        Assert.Equal("0", await ScalarAsync(connectionString, "SELECT count(*)::text AS \"Value\" FROM owner_profile"));
        Assert.Equal("0", await ScalarAsync(connectionString, "SELECT count(*)::text AS \"Value\" FROM owner_cv"));
        Assert.Equal("0", await ScalarAsync(connectionString, "SELECT count(*)::text AS \"Value\" FROM pg_tables WHERE tablename LIKE 'staging_check_%'"));
        Assert.Equal("1", await ScalarAsync(connectionString, "SELECT count(*)::text AS \"Value\" FROM digests"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task BackupRefusesToOverwriteAnExistingBackup()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var preferences = $"original-preferences-{Guid.NewGuid():N}";
        await SeedArchiveAndOwnerAsync(connectionString, preferences, cvText: null);
        await ExecuteSqlFileAsync(connectionString, "scripts/staging-check/backup.sql");
        await ReplaceOwnerRowsAsync(connectionString, $"fictional-preferences-{Guid.NewGuid():N}", cvText: null);

        await Assert.ThrowsAnyAsync<PostgresException>(() => ExecuteSqlFileAsync(connectionString, "scripts/staging-check/backup.sql"));

        // The first backup is untouched: it still holds the original row, not the fictional replacement.
        Assert.Equal(preferences, await ScalarAsync(connectionString, "SELECT preferences AS \"Value\" FROM staging_check_owner_profile WHERE id = 1"));
        Assert.Equal("1", await ScalarAsync(connectionString, "SELECT count(*)::text AS \"Value\" FROM staging_check_owner_profile"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AForcedRestoreFailureRollsBackAndKeepsTheOwnerRowsAndBackupTables()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var preferences = $"original-preferences-{Guid.NewGuid():N}";
        var cvText = $"original-cv-{Guid.NewGuid():N}";
        await SeedArchiveAndOwnerAsync(connectionString, preferences, cvText);
        await ExecuteSqlFileAsync(connectionString, "scripts/staging-check/backup.sql");
        // A second backup row breaks the single-row CHECK on insert: the restore must fail and roll back whole.
        var intruder = $"intruding-preferences-{Guid.NewGuid():N}";
        await ExecuteInterpolatedAsync(connectionString,
            $"INSERT INTO staging_check_owner_profile (id, preferences, hard_filters, version, updated_at) VALUES (2, {intruder}, '[]', repeat('c', 64), now())");
        var fictionalPreferences = $"fictional-preferences-{Guid.NewGuid():N}";
        var fictionalCv = $"fictional-cv-{Guid.NewGuid():N}";
        await ReplaceOwnerRowsAsync(connectionString, fictionalPreferences, fictionalCv);

        await Assert.ThrowsAnyAsync<PostgresException>(() => ExecuteSqlFileAsync(connectionString, "scripts/staging-check/restore.sql"));

        // Nothing moved: the fictional rows are still in place, both backup tables stay, the archive is untouched.
        Assert.Equal(fictionalPreferences, await ScalarAsync(connectionString, "SELECT preferences AS \"Value\" FROM owner_profile WHERE id = 1"));
        Assert.Equal(fictionalCv, await ScalarAsync(connectionString, "SELECT extracted_text AS \"Value\" FROM owner_cv WHERE id = 1"));
        Assert.Equal("2", await ScalarAsync(connectionString, "SELECT count(*)::text AS \"Value\" FROM staging_check_owner_profile"));
        Assert.Equal("1", await ScalarAsync(connectionString, "SELECT count(*)::text AS \"Value\" FROM staging_check_owner_cv"));
        Assert.Equal(preferences, await ScalarAsync(connectionString, "SELECT preferences AS \"Value\" FROM staging_check_owner_profile WHERE id = 1"));
        Assert.Equal("1", await ScalarAsync(connectionString, "SELECT count(*)::text AS \"Value\" FROM digests"));
        Assert.Equal("Up", await ScalarAsync(connectionString, "SELECT vote AS \"Value\" FROM digest_feedback WHERE digest_item_id = 1"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoreKeepsFailingRowDetailsOutOfThePostgresServerLogs()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var originalPreferences = $"original-preferences-{Guid.NewGuid():N}";
        await SeedArchiveAndOwnerAsync(connectionString, originalPreferences, cvText: null);
        await ExecuteSqlFileAsync(connectionString, "scripts/staging-check/backup.sql");
        // A second backup row breaks the single-row CHECK on insert; its text is what a failing-row DETAIL carries.
        var intruder = $"intruding-preferences-{Guid.NewGuid():N}";
        await ExecuteInterpolatedAsync(connectionString,
            $"INSERT INTO staging_check_owner_profile (id, preferences, hard_filters, version, updated_at) VALUES (2, {intruder}, '[]', repeat('c', 64), now())");
        await ReplaceOwnerRowsAsync(connectionString, $"fictional-preferences-{Guid.NewGuid():N}", cvText: null);
        var since = DateTime.UtcNow;

        var failure = await Assert.ThrowsAnyAsync<PostgresException>(() => ExecuteSqlFileAsync(connectionString, "scripts/staging-check/restore.sql"));

        // The constraint failure really happened, but the server log must not carry the failing row's text.
        Assert.Equal("23514", failure.SqlState);
        // Docker collects the container's stderr asynchronously, and every class in the test process logs to the same
        // server (another class can violate CK_owner_profile_single_row too): wait until the STATEMENT line that only
        // this restore's failure writes has reached the collected log instead of reading it once.
        var serverLog = await WaitForServerLogAsync(since, "INSERT INTO owner_profile SELECT * FROM staging_check_owner_profile");
        Assert.Contains("INSERT INTO owner_profile SELECT * FROM staging_check_owner_profile", serverLog, StringComparison.Ordinal);
        // Positive control: the constraint failure itself must be in the server log, or the check below proves nothing.
        Assert.Contains("CK_owner_profile_single_row", serverLog, StringComparison.Ordinal);
        Assert.DoesNotContain(intruder, serverLog, StringComparison.Ordinal);
        Assert.DoesNotContain(originalPreferences, serverLog, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoreRefusesToRunWhenTheRowDetailProtectionCannotBeApplied()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var originalPreferences = $"original-preferences-{Guid.NewGuid():N}";
        await SeedArchiveAndOwnerAsync(connectionString, originalPreferences, cvText: null);
        await ExecuteSqlFileAsync(connectionString, "scripts/staging-check/backup.sql");
        var fictionalPreferences = $"fictional-preferences-{Guid.NewGuid():N}";
        await ReplaceOwnerRowsAsync(connectionString, fictionalPreferences, cvText: null);
        // A role that owns the tables and could restore them, but cannot set log_error_verbosity (superuser only):
        // the restore must refuse before touching a row rather than run without the server-log protection.
        var password = $"pw-{Guid.NewGuid():N}";
        await using (var admin = PostgresContainerFixture.NewContext(connectionString))
        {
            // The password is a synthetic runtime GUID, never a literal; concatenation keeps it out of an interpolated SQL call.
            var createRole = "CREATE ROLE staging_check_limited LOGIN PASSWORD '" + password + "'";
            await admin.Database.ExecuteSqlRawAsync(createRole);
            await admin.Database.ExecuteSqlRawAsync(
                "ALTER TABLE owner_profile OWNER TO staging_check_limited; ALTER TABLE owner_cv OWNER TO staging_check_limited; "
                + "ALTER TABLE staging_check_owner_profile OWNER TO staging_check_limited; ALTER TABLE staging_check_owner_cv OWNER TO staging_check_limited");
        }

        var limitedConnectionString = new NpgsqlConnectionStringBuilder(connectionString) { Username = "staging_check_limited", Password = password }.ConnectionString;
        var failure = await Assert.ThrowsAnyAsync<PostgresException>(() => ExecuteSqlFileAsync(limitedConnectionString, "scripts/staging-check/restore.sql"));

        Assert.Equal("42501", failure.SqlState);
        Assert.Equal(fictionalPreferences, await ScalarAsync(connectionString, "SELECT preferences AS \"Value\" FROM owner_profile WHERE id = 1"));
        Assert.Equal(originalPreferences, await ScalarAsync(connectionString, "SELECT preferences AS \"Value\" FROM staging_check_owner_profile WHERE id = 1"));
        Assert.Equal("2", await ScalarAsync(connectionString, "SELECT count(*)::text AS \"Value\" FROM pg_tables WHERE tablename LIKE 'staging_check_%'"));
    }

    /// <summary>The server log since the given time, read again until it holds the expected text or 30 seconds pass.</summary>
    private async Task<string> WaitForServerLogAsync(DateTime since, string expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var logs = await postgres.GetLogsAsync(since.AddSeconds(-1));
            var text = logs.Stdout + logs.Stderr;
            if (text.Contains(expected, StringComparison.Ordinal) || DateTime.UtcNow > deadline)
            {
                return text;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    private static async Task ExecuteSqlFileAsync(string connectionString, string relativePath)
    {
        var sql = await File.ReadAllTextAsync(Path.Combine(ScriptLayout.FindRepoRoot(), relativePath));
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        await context.Database.ExecuteSqlRawAsync(sql);
    }

    private static async Task ExecuteInterpolatedAsync(string connectionString, FormattableString sql)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        await context.Database.ExecuteSqlInterpolatedAsync(sql);
    }

    private static async Task<string> ScalarAsync(string connectionString, string sql)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await context.Database.SqlQueryRaw<string>(sql).SingleAsync();
    }

    /// <summary>One earlier digest with a rated item, and optionally the owner's profile and CV rows.</summary>
    private static async Task SeedArchiveAndOwnerAsync(string connectionString, string? preferences, string? cvText)
    {
        await ExecuteInterpolatedAsync(connectionString, $$"""
            INSERT INTO raw_offers (id, source, external_id, fetched_at, payload, content_hash)
            VALUES (1, 'fixture', 'A1', now(), 'payload', repeat('a', 64));
            INSERT INTO offers (id, raw_offer_id, title, url, contract_types, locations, required_skills, nice_to_have_skills)
            VALUES (1, 1, 'Earlier offer', 'https://example.invalid/1', '{}', '{}', '{}', '{}');
            INSERT INTO digests (id, composed_at, profile_version, offer_count) VALUES (1, now(), repeat('b', 64), 1);
            INSERT INTO digest_items (id, digest_id, offer_id, position, score) VALUES (1, 1, 1, 1, 90);
            INSERT INTO digest_feedback (digest_item_id, vote, recorded_at) VALUES (1, 'Up', now());
            """);
        if (preferences is not null)
        {
            await ExecuteInterpolatedAsync(connectionString,
                $"INSERT INTO owner_profile (id, preferences, hard_filters, version, updated_at) VALUES (1, {preferences}, '[]', repeat('c', 64), now())");
        }

        if (cvText is not null)
        {
            await ExecuteInterpolatedAsync(connectionString,
                $"INSERT INTO owner_cv (id, content, file_name, extracted_text, content_type, size_bytes, sha256, uploaded_at) VALUES (1, '\\x0102'::bytea, 'cv.pdf', {cvText}, 'Pdf', 2, repeat('d', 64), now())");
        }
    }

    private static async Task ReplaceOwnerRowsAsync(string connectionString, string? preferences, string? cvText)
    {
        if (preferences is not null)
        {
            await ExecuteInterpolatedAsync(connectionString,
                $"INSERT INTO owner_profile (id, preferences, hard_filters, version, updated_at) VALUES (1, {preferences}, '[]', repeat('e', 64), now()) ON CONFLICT (id) DO UPDATE SET preferences = EXCLUDED.preferences, version = EXCLUDED.version, updated_at = EXCLUDED.updated_at");
        }

        if (cvText is not null)
        {
            await ExecuteInterpolatedAsync(connectionString,
                $"INSERT INTO owner_cv (id, content, file_name, extracted_text, content_type, size_bytes, sha256, uploaded_at) VALUES (1, '\\x0304'::bytea, 'fictional.pdf', {cvText}, 'Pdf', 2, repeat('f', 64), now()) ON CONFLICT (id) DO UPDATE SET extracted_text = EXCLUDED.extracted_text, file_name = EXCLUDED.file_name, sha256 = EXCLUDED.sha256, uploaded_at = EXCLUDED.uploaded_at");
        }
    }


    /// <summary>A fact that is skipped only where bash or node isn't installed (the bootstrap's JSON helpers use node).</summary>
    private sealed class BashNodeFactAttribute : FactAttribute
    {
        public BashNodeFactAttribute() => Skip = BashSkipReason() ?? NodeSkipReason();
    }

    /// <summary>A theory that is skipped only where bash or node isn't installed.</summary>
    private sealed class BashNodeTheoryAttribute : TheoryAttribute
    {
        public BashNodeTheoryAttribute() => Skip = BashSkipReason() ?? NodeSkipReason();
    }

    private static string? NodeSkipReason() =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, "node")))
            ? null
            : "node is not installed";

    /// <summary>A fact that is skipped only where bash isn't installed (the scripts are bash).</summary>
    private sealed class BashFactAttribute : FactAttribute
    {
        public BashFactAttribute() => Skip = BashSkipReason();
    }

    /// <summary>A theory that is skipped only where bash isn't installed (the scripts are bash).</summary>
    private sealed class BashTheoryAttribute : TheoryAttribute
    {
        public BashTheoryAttribute() => Skip = BashSkipReason();
    }

    private static string? BashSkipReason() =>
        !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS() ? "bash scripts run on Linux and macOS only"
        : !File.Exists("/bin/bash") && !File.Exists("/usr/bin/bash") ? "bash is not installed"
        : null;
}
