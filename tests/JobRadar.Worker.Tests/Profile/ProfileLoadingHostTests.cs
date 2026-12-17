using System.Diagnostics;
using System.Security.Cryptography;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Profile;
using JobRadar.Core.Redaction;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Tests.Profile;

/// <summary>
/// Profile loading in the real worker host: Profile:Path resolution, the profile.load span and log, startup
/// failures, and that nothing from the file reaches logs or spans. Hosts here run with redaction off (a
/// null-returning sensitive-text source), so the captures show what the code itself emits.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed class ProfileLoadingHostTests : IDisposable
{
    private const string LoadedTemplate = "Profile loaded from {ProfilePath} sha256={ProfileSha256}";
    private const string NotConfiguredTemplate = "Profile is not configured";
    private const string FictionalUserAgent = "JobRadar-tests/0.1 (fictional)";

    private static readonly string ExamplePath = Path.Combine(AppContext.BaseDirectory, "Profile", "profile.example.md");

    private readonly string _root = Directory.CreateTempSubdirectory("job-radar-profile-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task AConfiguredExampleProfileLoadsAndOnlyItsPathAndHashAreLoggedAndTraced()
    {
        var path = CopyExample();
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        using var host = BuildHost(path, logs, spans);

        await host.StartAsync();
        var profile = host.Services.GetRequiredService<IProfileProvider>().GetProfile();
        await host.StopAsync();

        Assert.Equal(ProfileParser.Parse(File.ReadAllText(ExamplePath)), profile);
        var sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        var loaded = Assert.Single(logs.Entries, e => e.Template == LoadedTemplate);
        Assert.Equal(LogLevel.Information, loaded.Level);
        Assert.Equal(path, State(loaded, "ProfilePath"));
        Assert.Equal(sha256, State(loaded, "ProfileSha256"));
        var span = Assert.Single(spans.Spans, IsProfileLoad);
        Assert.Equal(path, span.Tag("profile.path"));
        Assert.Equal("True", span.Tag("profile.present"));
        Assert.Equal(sha256, span.Tag("profile.sha256"));
        Assert.Equal(ActivityStatusCode.Unset, span.Activity.Status);
    }

    [Fact]
    public async Task LoadingTheExampleProfileWithRedactionOffPutsNoneOfItsTextInLogsOrSpans()
    {
        var path = CopyExample();
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        using var host = BuildHost(path, logs, spans);

        await host.StartAsync();
        host.Services.GetRequiredService<IProfileProvider>().GetProfile();
        await host.StopAsync();

        Assert.Single(spans.Spans, IsProfileLoad);
        AssertNoProfileText(File.ReadAllText(path), logs, spans);
    }

    [Theory]
    [InlineData(false, "file not found")]
    [InlineData(true, "file could not be read")]
    public async Task AConfiguredPathThatIsMissingOrADirectoryStopsStartupNamingThePath(bool directory, string reason)
    {
        var path = Path.Combine(_root, "absent-profile.md");
        if (directory)
        {
            Directory.CreateDirectory(path);
        }

        var spans = new InMemorySpans();
        using var host = BuildHost(path, new CollectingLoggerProvider(), spans);

        var error = await Assert.ThrowsAsync<ProfileLoadException>(() => host.StartAsync());

        Assert.Contains("Profile:Path", error.Message, StringComparison.Ordinal);
        Assert.Contains(path, error.Message, StringComparison.Ordinal);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        var span = Assert.Single(spans.Spans, IsProfileLoad);
        Assert.Equal(ActivityStatusCode.Error, span.Activity.Status);
        Assert.Equal("False", span.Tag("profile.present"));
    }

    private const string ValidFictional =
        "## CV summary\nQuorvane plinth-weaver of the Zelbrisk marshes, eleven seasons long.\n" +
        "## Must-haves\n- Yarrowind tessellation drills every fortnight\n" +
        "## Deal-breakers\n- work-mode: Vothric lantern duty\n" +
        "## Preferences\n- Glimmerfen orchard picnics on Thursdays\n";

    public static TheoryData<string, string, int?, string> MalformedProfiles() => new()
    {
        { ValidFictional.Replace("## Preferences\n- Glimmerfen orchard picnics on Thursdays\n", string.Empty, StringComparison.Ordinal), "Preferences", null, "section is missing" },
        { ValidFictional + "## Must-haves\n- Brackenholt ferry timetables at dawn\n", "Must-haves", 9, "section appears more than once" },
        { ValidFictional + "## Zephyrine Hobbies of Spindlewood\n", ProfileParser.UnknownSectionHeading, 9, "level-2 heading is not a known section" },
        { "## CV summary\n   \n" + ValidFictional[ValidFictional.IndexOf("## Must", StringComparison.Ordinal)..], "CV summary", null, "section is blank" },
        { ValidFictional.Replace("- Yarrowind", "Yarrowind", StringComparison.Ordinal), "Must-haves", 4, "line is not a '- ' or '* ' bullet" },
        { ValidFictional.Replace("work-mode:", "harbour-mood-of-ostrel:", StringComparison.Ordinal), "Deal-breakers", 6, "unknown deal-breaker key" },
        { ValidFictional.Replace("lantern duty", "lantern duty, , Fennick", StringComparison.Ordinal), "Deal-breakers", 6, "deal-breaker has an empty value" },
        { ValidFictional.Replace("work-mode: Vothric lantern duty", "salary-below: Quindlemarsh PLN/hour", StringComparison.Ordinal), "Deal-breakers", 6, "salary-below amount is not a number of at least 0" },
        { ValidFictional.Replace("work-mode: Vothric lantern duty", "salary-below: 120 Zorblavian/hour", StringComparison.Ordinal), "Deal-breakers", 6, "salary-below currency is not 3 ASCII letters" },
        { ValidFictional.Replace("work-mode: Vothric lantern duty", "salary-below: 120 Z\u00d8R/hour", StringComparison.Ordinal), "Deal-breakers", 6, "salary-below currency is not 3 ASCII letters" },
        { ValidFictional.Replace("work-mode: Vothric lantern duty", "salary-below: 120 PLN/fortnightish-glimmer", StringComparison.Ordinal), "Deal-breakers", 6, "salary-below period is not hour, day, month or year" },
    };

    [Theory]
    [MemberData(nameof(MalformedProfiles))]
    public async Task AMalformedProfileStopsStartupWithSectionAndLineButNoContentAnywhere(string text, string section, int? line, string reason)
    {
        var path = Path.Combine(_root, "profile.md");
        File.WriteAllText(path, text);
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        using var host = BuildHost(path, logs, spans);

        var error = await Assert.ThrowsAsync<ProfileLoadException>(() => host.StartAsync());

        Assert.Contains("Profile:Path", error.Message, StringComparison.Ordinal);
        Assert.Contains(path, error.Message, StringComparison.Ordinal);
        Assert.Contains("file is malformed", error.Message, StringComparison.Ordinal);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        Assert.Contains($"'{section}'", error.Message, StringComparison.Ordinal);
        if (line is { } number)
        {
            Assert.Contains($"line {number}", error.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("line", error.Message, StringComparison.Ordinal);
        }

        ProfileParserTests.AssertNoContent(text, error.ToString(), "exception");
        var span = Assert.Single(spans.Spans, IsProfileLoad);
        Assert.Equal(ActivityStatusCode.Error, span.Activity.Status);
        AssertNoProfileText(text, logs, spans);
    }

    [Fact]
    public async Task WithoutAProfilePathInProductionTheHostStartsAndAskingForTheProfileFails()
    {
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        using var host = BuildHost(string.Empty, logs, spans);

        await host.StartAsync();
        var error = Assert.Throws<ProfileLoadException>(() => host.Services.GetRequiredService<IProfileProvider>().GetProfile());
        await host.StopAsync();

        Assert.Contains("Profile:Path is not set", error.Message, StringComparison.Ordinal);
        var status = Assert.Single(logs.Entries, e => e.Template == NotConfiguredTemplate);
        Assert.Equal(LogLevel.Information, status.Level);
        var span = Assert.Single(spans.Spans, IsProfileLoad);
        Assert.Equal("False", span.Tag("profile.present"));
    }

    [Fact]
    public async Task InDevelopmentABlankPathReadsPrivateProfileUnderTheContentRoot()
    {
        Directory.CreateDirectory(Path.Combine(_root, "private"));
        var expected = Path.Combine(_root, "private", "profile.md");
        File.Copy(ExamplePath, expected);

        var span = await StartDevelopmentHostAsync(string.Empty);

        Assert.Equal(expected, span.Tag("profile.path"));
        Assert.Equal("True", span.Tag("profile.present"));
    }

    [Fact]
    public async Task InDevelopmentABlankPathWithoutTheDefaultFileIsNotConfiguredRatherThanAFailure()
    {
        var logs = new CollectingLoggerProvider();
        ProfileLoadException? error = null;

        var span = await StartDevelopmentHostAsync(
            string.Empty,
            logs,
            host => error = Assert.Throws<ProfileLoadException>(() => host.Services.GetRequiredService<IProfileProvider>().GetProfile()));

        Assert.Equal(Path.Combine(_root, "private", "profile.md"), span.Tag("profile.path"));
        Assert.Equal("False", span.Tag("profile.present"));
        var status = Assert.Single(logs.Entries, e => e.Template == NotConfiguredTemplate);
        Assert.Equal(LogLevel.Information, status.Level);
        Assert.NotNull(error);
        Assert.Contains("Profile:Path is not set", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADriveRelativePathResolvesAgainstTheContentRootNotTheWorkingDirectory()
    {
        Assert.NotEqual(Path.GetFullPath(_root), Path.GetFullPath(Environment.CurrentDirectory));
        Directory.CreateDirectory(Path.Combine(_root, "x"));
        File.Copy(ExamplePath, Path.Combine(_root, "x", "profile.md"));
        // On Windows "C:x\profile.md" is rooted but not fully qualified: it must not resolve against the process's
        // current directory on that drive. Elsewhere the same setting is an ordinary relative path.
        var configured = OperatingSystem.IsWindows()
            ? _root[..2] + Path.Combine("x", "profile.md")
            : Path.Combine("x", "profile.md");

        var span = await StartDevelopmentHostAsync(configured);

        Assert.Equal(Path.Combine(_root, "x", "profile.md"), span.Tag("profile.path"));
        Assert.Equal("True", span.Tag("profile.present"));
    }

    [Fact]
    public async Task ADriveRelativePathResolvesAgainstAnExtendedContentRootOnTheSameDrive()
    {
        Directory.CreateDirectory(Path.Combine(_root, "x"));
        File.Copy(ExamplePath, Path.Combine(_root, "x", "profile.md"));
        // On Windows a content root may use the extended \\?\ prefix; "C:x\profile.md" is still on its drive.
        // Elsewhere there is no such form, and the same setting is an ordinary relative path.
        var contentRoot = OperatingSystem.IsWindows() ? @"\\?\" + _root : _root;
        var configured = OperatingSystem.IsWindows()
            ? char.ToLowerInvariant(_root[0]) + ":" + Path.Combine("x", "profile.md")
            : Path.Combine("x", "profile.md");
        var spans = new InMemorySpans();
        using var host = BuildHost(configured, new CollectingLoggerProvider(), spans, contentRoot);

        await host.StartAsync();
        await host.StopAsync();

        var span = Assert.Single(spans.Spans, IsProfileLoad);
        Assert.Equal(Path.Combine(contentRoot, "x", "profile.md"), span.Tag("profile.path"));
        Assert.Equal("True", span.Tag("profile.present"));
    }

    [Fact]
    public async Task ASameDrivePrefixFollowedByAnotherDriveNeverResolvesOffTheContentRoot()
    {
        // On Windows "C:D:x\profile.md" starts on the content root's drive, but what follows ("D:x\profile.md") is
        // itself drive-relative on another drive: it must stop startup as unreadable, reported as configured.
        // Elsewhere the same setting is an ordinary relative file name under the content root.
        var otherDrive = char.ToUpperInvariant(_root[0]) == 'Q' ? "R" : "Q";
        var configured = OperatingSystem.IsWindows()
            ? _root[..2] + otherDrive + @":x\profile.md"
            : "C:" + otherDrive + @":x\profile.md";
        var spans = new InMemorySpans();
        using var host = BuildHost(configured, new CollectingLoggerProvider(), spans);

        var error = await Assert.ThrowsAsync<ProfileLoadException>(() => host.StartAsync());

        var span = Assert.Single(spans.Spans, IsProfileLoad);
        Assert.Equal(ActivityStatusCode.Error, span.Activity.Status);
        Assert.Equal("False", span.Tag("profile.present"));
        Assert.Null(span.Tag("profile.sha256"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains(configured, error.Message, StringComparison.Ordinal);
            Assert.Contains("file could not be read", error.Message, StringComparison.Ordinal);
            Assert.Equal(configured, span.Tag("profile.path"));
        }
        else
        {
            var expected = Path.Combine(_root, configured);
            Assert.Contains("file not found", error.Message, StringComparison.Ordinal);
            Assert.Equal(expected, span.Tag("profile.path"));
        }
    }

    [Fact]
    public async Task ARelativePathResolvesAgainstTheContentRoot()
    {
        Directory.CreateDirectory(Path.Combine(_root, "x"));
        File.Copy(ExamplePath, Path.Combine(_root, "x", "profile.md"));

        var span = await StartDevelopmentHostAsync("x/profile.md");

        Assert.Equal(Path.Combine(_root, "x", "profile.md"), span.Tag("profile.path"));
        Assert.Equal("True", span.Tag("profile.present"));
    }

    [Fact]
    public async Task AnAbsolutePathIsUsedUnchanged()
    {
        var elsewhere = Directory.CreateTempSubdirectory("job-radar-profile-abs-").FullName;
        try
        {
            // A trailing space is a valid filename character on Linux and macOS; the path must not be trimmed.
            var path = Path.Combine(elsewhere, OperatingSystem.IsWindows() ? "mine.md" : "mine.md ");
            File.Copy(ExamplePath, path);

            var span = await StartDevelopmentHostAsync(path);

            Assert.Equal(path, span.Tag("profile.path"));
            Assert.Equal("True", span.Tag("profile.present"));
        }
        finally
        {
            Directory.Delete(elsewhere, recursive: true);
        }
    }

    [Fact]
    public async Task AnAmbientProfilePathAndDevelopmentEnvironmentDoNotReachAnOrdinaryTestHost()
    {
        var sentinel = Path.Combine(_root, "sentinel.md");
        File.WriteAllText(sentinel, "## Zephyrine sentinel heading that must never be read\n");
        using var ambient = new AmbientProfileEnvironment(sentinel);
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        var builder = WorkerHost.CreateBuilder(["--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated());
        builder.Logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        spans.AttachTo(builder.Services);
        using var host = builder.Build();

        await host.StartAsync();
        await host.StopAsync();

        Assert.True(host.Services.GetRequiredService<IHostEnvironment>().IsProduction());
        Assert.Single(logs.Entries, e => e.Template == NotConfiguredTemplate);
        var span = Assert.Single(spans.Spans, IsProfileLoad);
        Assert.Null(span.Tag("profile.path"));
        Assert.Equal("False", span.Tag("profile.present"));
    }

    [Fact]
    public void TheLeakScanFindsAProfileLineInsideAStructuredSpanOrLogValue()
    {
        const string text = "## CV summary\nOrrimbel quarry-lantern cartographer of Hesk.\n";
        const string line = "Orrimbel quarry-lantern cartographer of Hesk.";
        using var span = new Activity("synthetic");
        span.SetTag("synthetic.values", new[] { "harmless", line });
        var log = new CapturedLogEntry("synthetic", LogLevel.Information, "fixed", [new("Values", new[] { "harmless", line })]);

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertNoProfileText(text, [], [span]));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertNoProfileText(text, [log], []));
    }

    [Fact]
    public void TheLeakScanFindsAProfileLineUsedAsAnEventOrLinkAttributeKey()
    {
        const string text = "## CV summary\nOrrimbel quarry-lantern cartographer of Hesk.\n";
        const string line = "Orrimbel quarry-lantern cartographer of Hesk.";
        using var withEvent = new Activity("synthetic");
        withEvent.AddEvent(new ActivityEvent("fixed", tags: new ActivityTagsCollection { [line] = "harmless" }));
        using var withLink = new Activity("synthetic");
        withLink.AddLink(new ActivityLink(default, new ActivityTagsCollection { [line] = "harmless" }));

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertNoProfileText(text, [], [withEvent]));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertNoProfileText(text, [], [withLink]));
    }

    [Fact]
    public async Task ARelativePathThatCannotBeResolvedStopsStartupAsUnreadable()
    {
        var invalid = "x\0/profile.md";
        var spans = new InMemorySpans();
        using var host = BuildHost(invalid, new CollectingLoggerProvider(), spans);

        var error = await Assert.ThrowsAsync<ProfileLoadException>(() => host.StartAsync());

        Assert.Contains("Profile:Path", error.Message, StringComparison.Ordinal);
        Assert.Contains("file could not be read", error.Message, StringComparison.Ordinal);
        Assert.All(host.Services.GetServices<ISensitiveTextSource>(), source => Assert.Null(source.GetSensitiveText()));
        var span = Assert.Single(spans.Spans, IsProfileLoad);
        Assert.Equal(ActivityStatusCode.Error, span.Activity.Status);
        Assert.Equal("False", span.Tag("profile.present"));
    }

    public static TheoryData<string> VolumeRelativeForms() => new() { "different-drive", "\\x\\profile.md", "/x/profile.md" };

    [Theory]
    [MemberData(nameof(VolumeRelativeForms))]
    public async Task AVolumeRelativePathThatCannotHonorTheContentRootStopsStartupAsUnreadable(string form)
    {
        Directory.CreateDirectory(Path.Combine(_root, "x"));
        File.Copy(ExamplePath, Path.Combine(_root, "x", "profile.md"));
        var absentDirectory = "/job-radar-absent-" + Guid.NewGuid().ToString("N");
        var configured = form switch
        {
            "different-drive" when OperatingSystem.IsWindows() =>
                (char.ToUpperInvariant(_root[0]) == 'Q' ? "R" : "Q") + @":x\profile.md",
            "different-drive" => @"Q:x\profile.md",
            "/x/profile.md" when !OperatingSystem.IsWindows() => absentDirectory + "/profile.md",
            _ => form,
        };
        var spans = new InMemorySpans();
        using var host = BuildHost(configured, new CollectingLoggerProvider(), spans);

        var error = await Assert.ThrowsAsync<ProfileLoadException>(() => host.StartAsync());

        var span = Assert.Single(spans.Spans, IsProfileLoad);
        Assert.Contains("Profile:Path", error.Message, StringComparison.Ordinal);
        Assert.Equal(ActivityStatusCode.Error, span.Activity.Status);
        Assert.Equal("False", span.Tag("profile.present"));
        Assert.Null(span.Tag("profile.sha256"));
        Assert.All(host.Services.GetServices<ISensitiveTextSource>(), source => Assert.Null(source.GetSensitiveText()));
        if (OperatingSystem.IsWindows())
        {
            // AC1, AC2: reported exactly as configured, never read from the volume root or the content root.
            Assert.Contains(configured, error.Message, StringComparison.Ordinal);
            Assert.Contains("file could not be read", error.Message, StringComparison.Ordinal);
            Assert.Equal(configured, span.Tag("profile.path"));
        }
        else if (form == "/x/profile.md")
        {
            // AC4: fully qualified here, so used exactly as written.
            Assert.Contains(configured, error.Message, StringComparison.Ordinal);
            Assert.Contains("file not found", error.Message, StringComparison.Ordinal);
            Assert.Equal(configured, span.Tag("profile.path"));
        }
        else
        {
            // AC3: an ordinary relative file name here, resolved against the content root.
            var expected = Path.Combine(_root, configured);
            Assert.StartsWith(_root, expected, StringComparison.Ordinal);
            Assert.Contains(expected, error.Message, StringComparison.Ordinal);
            Assert.Contains("file not found", error.Message, StringComparison.Ordinal);
            Assert.Equal(expected, span.Tag("profile.path"));
        }
    }

    [Fact]
    public async Task AProfileFileOverTheSizeLimitStopsStartupAsUnreadable()
    {
        const string line = "- Quillfeather marsh-lantern polishing at Drumvelt sluice\n";
        var path = Path.Combine(_root, "oversized.md");
        var bytes = new byte[ProfileFile.MaxBytes + 1];
        var pattern = System.Text.Encoding.ASCII.GetBytes(line);
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = pattern[i % pattern.Length];
        }

        File.WriteAllBytes(path, bytes);
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        using var host = BuildHost(path, logs, spans);

        var error = await Assert.ThrowsAsync<ProfileLoadException>(() => host.StartAsync());

        Assert.Contains("Profile:Path", error.Message, StringComparison.Ordinal);
        Assert.Contains(path, error.Message, StringComparison.Ordinal);
        Assert.Contains("file could not be read", error.Message, StringComparison.Ordinal);
        // The file is one line repeated: two copies hold every line and every 20-character window of it.
        var distinct = line + line;
        ProfileParserTests.AssertNoContent(distinct, error.ToString(), "exception");
        var span = Assert.Single(spans.Spans, IsProfileLoad);
        Assert.Equal(ActivityStatusCode.Error, span.Activity.Status);
        Assert.Equal("False", span.Tag("profile.present"));
        Assert.Null(span.Tag("profile.sha256"));
        Assert.All(host.Services.GetServices<ISensitiveTextSource>(), source => Assert.Null(source.GetSensitiveText()));
        AssertNoProfileText(distinct, logs, spans);
    }

    [Fact]
    public async Task AProfileFileExactlyAtTheSizeLimitLoads()
    {
        var example = File.ReadAllBytes(ExamplePath);
        var bytes = new byte[ProfileFile.MaxBytes];
        example.CopyTo(bytes, 0);
        bytes.AsSpan(example.Length).Fill((byte)'\n');
        var path = Path.Combine(_root, "at-limit.md");
        File.WriteAllBytes(path, bytes);
        var spans = new InMemorySpans();
        using var host = BuildHost(path, new CollectingLoggerProvider(), spans);

        await host.StartAsync();
        await host.StopAsync();

        var span = Assert.Single(spans.Spans, IsProfileLoad);
        Assert.Equal("True", span.Tag("profile.present"));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), span.Tag("profile.sha256"));
    }

    [Fact]
    public async Task AmbientIngestionSettingsDoNotReachEitherProfileTestHost()
    {
        using var ambient = new AmbientIngestionEnvironment();
        IngestionOptions? developmentOptions = null;
        IIngestionJob? developmentJob = null;

        await StartDevelopmentHostAsync(string.Empty, whileRunning: host =>
        {
            developmentOptions = host.Services.GetRequiredService<IOptions<IngestionOptions>>().Value;
            developmentJob = host.Services.GetRequiredService<IIngestionJob>();
        });
        using var production = BuildHost(string.Empty, new CollectingLoggerProvider(), new InMemorySpans());
        await production.StartAsync();
        var productionOptions = production.Services.GetRequiredService<IOptions<IngestionOptions>>().Value;
        var productionJob = production.Services.GetRequiredService<IIngestionJob>();
        await production.StopAsync();

        foreach (var (options, job) in new[] { (developmentOptions, developmentJob), (productionOptions, productionJob) })
        {
            Assert.NotNull(options);
            Assert.Equal(FictionalUserAgent, options.UserAgent);
            Assert.Empty(options.Sources);
            Assert.IsType<NoOpIngestionJob>(job);
        }
    }

    // --- Helpers ---

    private string CopyExample()
    {
        var path = Path.Combine(_root, "profile.md");
        File.Copy(ExamplePath, path);
        return path;
    }

    private IHost BuildHost(string profilePath, CollectingLoggerProvider logs, InMemorySpans spans, string? contentRoot = null)
    {
        var builder = WorkerHost.CreateBuilder(["--environment", "Production", "--contentRoot", contentRoot ?? _root]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            [TelemetryTestSettings.ProfilePath] = profilePath,
        }));
        builder.Logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        spans.AttachTo(builder.Services);
        // Redaction off, so captures show exactly what the code emits.
        builder.Services.AddSingleton<ISensitiveTextSource>(new NoSensitiveText());
        IsolateIngestion(builder.Services);
        return builder.Build();
    }

    private async Task<CapturedSpan> StartDevelopmentHostAsync(
        string profilePath, CollectingLoggerProvider? logs = null, Action<IHost>? whileRunning = null)
    {
        var spans = new InMemorySpans();
        var builder = WorkerHost.CreateBuilder(["--environment", "Development", "--contentRoot", _root]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            [TelemetryTestSettings.ProfilePath] = profilePath,
        }));
        builder.Logging.AddProvider(logs ?? new CollectingLoggerProvider()).SetMinimumLevel(LogLevel.Trace);
        spans.AttachTo(builder.Services);
        builder.Services.AddSingleton<ISensitiveTextSource>(new NoSensitiveText());
        IsolateIngestion(builder.Services);
        using var host = builder.Build();
        await host.StartAsync();
        whileRunning?.Invoke(host);
        await host.StopAsync();
        return Assert.Single(spans.Spans, IsProfileLoad);
    }

    /// <summary>
    /// A no-op ingestion job and a fixed ingestion configuration with no sources, so nothing in appsettings,
    /// environment variables or user secrets reaches the ingestion binder or validator, and no real ingestion runs.
    /// </summary>
    private static void IsolateIngestion(IServiceCollection services)
    {
        services.AddSingleton<IIngestionJob>(new NoOpIngestionJob());
        var bindings = services
            .Where(d => d.ServiceType == typeof(IConfigureOptions<IngestionOptions>)
                || d.ServiceType == typeof(IOptionsChangeTokenSource<IngestionOptions>))
            .ToList();
        foreach (var binding in bindings)
        {
            services.Remove(binding);
        }

        services.Configure<IngestionOptions>(options =>
        {
            options.UserAgent = FictionalUserAgent;
            options.Sources.Clear();
        });
    }

    private static bool IsProfileLoad(CapturedSpan span) =>
        span.Activity.Source.Name == "JobRadar" && span.Activity.OperationName == "profile.load";

    private static string? State(CapturedLogEntry entry, string key) =>
        entry.State.FirstOrDefault(p => p.Key == key).Value?.ToString();

    private static void AssertNoProfileText(string text, CollectingLoggerProvider logs, InMemorySpans spans) =>
        AssertNoProfileText(text, logs.Entries, spans.Spans.Select(s => s.Activity));

    private static void AssertNoProfileText(string text, IEnumerable<CapturedLogEntry> logs, IEnumerable<Activity> spans)
    {
        var captured = new List<string>();
        foreach (var entry in logs)
        {
            captured.Add(entry.Message);
            foreach (var pair in entry.State)
            {
                captured.Add(pair.Key);
                captured.AddRange(Texts(pair.Value));
            }

            for (var exception = entry.Exception; exception is not null; exception = exception.InnerException)
            {
                captured.Add(exception.ToString());
            }
        }

        foreach (var span in spans)
        {
            captured.Add(span.DisplayName);
            captured.Add(span.OperationName);
            captured.Add(span.StatusDescription ?? string.Empty);
            captured.AddRange(Attributes(span.TagObjects));
            foreach (var spanEvent in span.Events)
            {
                captured.Add(spanEvent.Name);
                captured.AddRange(Attributes(spanEvent.Tags));
            }

            foreach (var link in span.Links)
            {
                captured.AddRange(Attributes(link.Tags ?? []));
            }
        }

        Assert.NotEmpty(captured);
        foreach (var value in captured)
        {
            ProfileParserTests.AssertNoContent(text, value, "capture");
            Assert.DoesNotContain("[REDACTED profile", value, StringComparison.Ordinal);
        }
    }

    private static IEnumerable<string> Attributes(IEnumerable<KeyValuePair<string, object?>> attributes) =>
        attributes.SelectMany(a => Texts(a.Value).Prepend(a.Key));

    /// <summary>A value's text, and for a structured value (array, list, pairs) the text of every element.</summary>
    private static IEnumerable<string> Texts(object? value)
    {
        yield return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        if (value is System.Collections.IEnumerable items and not string)
        {
            foreach (var item in items)
            {
                if (item is KeyValuePair<string, object?> pair)
                {
                    yield return pair.Key;
                    foreach (var inner in Texts(pair.Value))
                    {
                        yield return inner;
                    }
                }
                else
                {
                    foreach (var inner in Texts(item))
                    {
                        yield return inner;
                    }
                }
            }
        }
    }

    private sealed class NoSensitiveText : ISensitiveTextSource
    {
        public string? GetSensitiveText() => null;
    }

    private sealed class NoOpIngestionJob : IIngestionJob
    {
        public Task<IngestionRunSummary> RunAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new IngestionRunSummary([]));
    }

    /// <summary>An invalid ingestion configuration (blank user agent, an enabled source) as process variables; restored on dispose.</summary>
    private sealed class AmbientIngestionEnvironment : IDisposable
    {
        private static readonly string[] Names =
        [
            "Ingestion__UserAgent",
            "Ingestion__Sources__ambient__Enabled",
            "Ingestion__Sources__ambient__Kind",
            "Ingestion__Sources__ambient__RateLimit",
        ];

        private readonly Dictionary<string, string?> _previous = Names.ToDictionary(n => n, Environment.GetEnvironmentVariable);

        public AmbientIngestionEnvironment()
        {
            // Whitespace, not empty: an empty value would delete the variable.
            Environment.SetEnvironmentVariable(Names[0], " ");
            Environment.SetEnvironmentVariable(Names[1], "true");
            Environment.SetEnvironmentVariable(Names[2], "Zorblavian");
            Environment.SetEnvironmentVariable(Names[3], "0");
        }

        public void Dispose()
        {
            foreach (var (name, value) in _previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    /// <summary>Profile__Path and DOTNET_ENVIRONMENT as process variables for one test; restored on dispose.</summary>
    private sealed class AmbientProfileEnvironment : IDisposable
    {
        private static readonly string[] Names = ["Profile__Path", "DOTNET_ENVIRONMENT"];
        private readonly Dictionary<string, string?> _previous = Names.ToDictionary(n => n, Environment.GetEnvironmentVariable);

        public AmbientProfileEnvironment(string profilePath)
        {
            Environment.SetEnvironmentVariable(Names[0], profilePath);
            Environment.SetEnvironmentVariable(Names[1], "Development");
        }

        public void Dispose()
        {
            foreach (var (name, value) in _previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }
}
