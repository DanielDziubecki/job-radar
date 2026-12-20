using System.Diagnostics;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;

namespace JobRadar.Api.Tests.Scripts;

/// <summary>
/// The local smoke scripts (scripts/compose-smoke.sh, scripts/e2e.sh) run copies of themselves in a temporary repo
/// layout against stub docker, dotnet, curl, npm and npx executables that record their argv and cwd. No Docker needed.
/// </summary>
public sealed partial class SmokeScriptsTests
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
        var npx = IndexOf(calls, "npx --no-install playwright test");
        Assert.True(up >= 0 && up < migrate && migrate < api && api < npm && npm < npx, Describe(run));
        Assert.EndsWith($"cwd={layout.Root}/e2e", calls[npm], StringComparison.Ordinal);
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
