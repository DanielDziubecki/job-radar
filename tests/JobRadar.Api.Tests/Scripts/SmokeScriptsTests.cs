using System.Diagnostics;

namespace JobRadar.Api.Tests.Scripts;

/// <summary>
/// The local smoke scripts (scripts/compose-smoke.sh, scripts/e2e.sh) run copies of themselves in a temporary repo
/// layout against stub docker, dotnet, curl, npm and npx executables that record their argv and cwd. No Docker needed.
/// </summary>
public sealed class SmokeScriptsTests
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
        Assert.EndsWith($"cwd={layout.Root}/e2e", calls[npx], StringComparison.Ordinal);
        Assert.True(IndexOf(calls, "docker") < 0, Describe(run));
        Assert.True(IndexOf(calls, "migrate") < 0, Describe(run));
        Assert.True(IndexOf(calls, "JobRadar.Api.dll") < 0, Describe(run));
    }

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

        public ScriptLayout(bool withWorkerDll = true)
        {
            Root = Path.Combine(Path.GetTempPath(), $"smoke-scripts-{Guid.NewGuid():N}");
            var repo = FindRepoRoot();
            Directory.CreateDirectory(Path.Combine(Root, "scripts"));
            Directory.CreateDirectory(Path.Combine(Root, "e2e"));
            foreach (var script in new[] { "compose-smoke.sh", "e2e.sh" })
            {
                File.Copy(Path.Combine(repo, "scripts", script), Path.Combine(Root, "scripts", script));
            }

            File.Copy(Path.Combine(repo, ".env.example"), Path.Combine(Root, ".env"));
            Touch(Path.Combine(Root, "src/JobRadar.Api/bin/Debug/net10.0/JobRadar.Api.dll"));
            if (withWorkerDll)
            {
                Touch(Path.Combine(Root, "src/JobRadar.Worker/bin/Debug/net10.0/JobRadar.Worker.dll"));
            }

            _bin = Path.Combine(Root, ".stub-bin");
            _log = Path.Combine(Root, ".stub-calls.log");
            Directory.CreateDirectory(_bin);
            File.WriteAllText(_log, string.Empty);
            Stub("docker", Record);
            Stub("npm", Record);
            Stub("npx", Record);
            // migrate exits with STUB_MIGRATE_EXIT; the API records its start, then runs until killed.
            Stub("dotnet", Record + """
                case "$*" in
                  *" migrate") exit "${STUB_MIGRATE_EXIT:-0}" ;;
                  *JobRadar.Api.dll*) exec sleep 30 ;;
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

        public ScriptRun Run(string script, int migrateExit, string? baseUrl = null)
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
    }

    /// <summary>A fact that is skipped only where bash isn't installed (the scripts are bash).</summary>
    private sealed class BashFactAttribute : FactAttribute
    {
        public BashFactAttribute()
        {
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            {
                Skip = "bash scripts run on Linux and macOS only";
            }
            else if (!File.Exists("/bin/bash") && !File.Exists("/usr/bin/bash"))
            {
                Skip = "bash is not installed";
            }
        }
    }
}
