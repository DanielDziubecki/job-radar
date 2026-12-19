using JobRadar.Api.Tests.Support;
using JobRadar.Core.PrivateData;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Worker.Tests.PrivateData;

/// <summary>
/// The fail-closed private-data guard: it opens only in opted-in Railway staging or in local Development, and every
/// other combination of process markers, configuration and host environment keeps it closed with a fixed reason.
/// </summary>
public sealed class PrivateDataGuardTests
{
    private const string LocalDatabase = "Host=localhost;Port=5432;Username=jobradar;Database=jobradar";

    public sealed record GuardCase(
        string Name,
        Dictionary<string, string> Process,
        Dictionary<string, string?> Configuration,
        string HostEnvironment,
        bool Open,
        PrivateDataMode Mode,
        PrivateDataLockReason Reason)
    {
        public override string ToString() => Name;
    }

    private static GuardCase Opened(string name, Dictionary<string, string> process, Dictionary<string, string?> configuration, string environment, PrivateDataMode mode) =>
        new(name, process, configuration, environment, true, mode, PrivateDataLockReason.None);

    private static GuardCase Closed(string name, Dictionary<string, string> process, Dictionary<string, string?> configuration, string environment, PrivateDataLockReason reason) =>
        new(name, process, configuration, environment, false, PrivateDataMode.None, reason);

    private static Dictionary<string, string> Railway(string? name, params (string Key, string Value)[] more)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        if (name is not null)
        {
            variables["RAILWAY_ENVIRONMENT_NAME"] = name;
        }

        foreach (var (key, value) in more)
        {
            variables[key] = value;
        }

        return variables;
    }

    private static Dictionary<string, string?> Settings(string? enabled = null, string? connectionString = null, params (string Key, string? Value)[] more)
    {
        var settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (enabled is not null)
        {
            settings["PrivateData:Enabled"] = enabled;
        }

        if (connectionString is not null)
        {
            settings["ConnectionStrings:JobRadar"] = connectionString;
        }

        foreach (var (key, value) in more)
        {
            settings[key] = value;
        }

        return settings;
    }

    private static readonly Dictionary<string, string> NoMarkers = new(StringComparer.Ordinal);

    public static TheoryData<GuardCase> OpenCases() =>
    [
        // AC1: opted-in Railway staging, outside Development.
        Opened("staging, flag true, Production host", Railway("staging"), Settings("true"), "Production", PrivateDataMode.Staging),
        Opened("staging, flag TRUE, Staging host", Railway("staging"), Settings("TRUE"), "Staging", PrivateDataMode.Staging),
        Opened("STAGING name, flag True", Railway("STAGING", ("RAILWAY_PROJECT_ID", "p-1")), Settings("True"), "Production", PrivateDataMode.Staging),
        // AC1 with the same marker also present (with the same value) in configuration, as the env-var provider adds it.
        Opened("staging echoed in configuration", Railway("staging"), Settings("true", null, ("RAILWAY_ENVIRONMENT_NAME", "staging")), "Production", PrivateDataMode.Staging),
        // AC2: local Development with a local database host.
        Opened("Development, localhost", NoMarkers, Settings(null, LocalDatabase), "Development", PrivateDataMode.LocalDevelopment),
        Opened("Development, 127.0.0.1", NoMarkers, Settings(null, "Host=127.0.0.1;Port=5432;Database=jobradar"), "Development", PrivateDataMode.LocalDevelopment),
        Opened("Development, ::1", NoMarkers, Settings(null, "Host=::1;Database=jobradar"), "Development", PrivateDataMode.LocalDevelopment),
        Opened("Development, compose postgres", NoMarkers, Settings(null, "Host=postgres;Database=jobradar"), "Development", PrivateDataMode.LocalDevelopment),
        Opened("Development, LOCALHOST", NoMarkers, Settings(null, "Host=LOCALHOST;Database=jobradar"), "Development", PrivateDataMode.LocalDevelopment),
        Opened("Development, two local hosts", NoMarkers, Settings(null, "Host=localhost,127.0.0.1;Database=jobradar"), "Development", PrivateDataMode.LocalDevelopment),
        Opened("Development, localhost with port", NoMarkers, Settings(null, "Host=localhost:5432;Database=jobradar"), "Development", PrivateDataMode.LocalDevelopment),
        Opened("Development, compose postgres with port", NoMarkers, Settings(null, "Host=postgres:5433;Database=jobradar"), "Development", PrivateDataMode.LocalDevelopment),
        Opened("Development, bracketed ::1", NoMarkers, Settings(null, "Host=[::1];Database=jobradar"), "Development", PrivateDataMode.LocalDevelopment),
        Opened("Development, bracketed ::1 with port", NoMarkers, Settings(null, "Host=[::1]:5432;Database=jobradar"), "Development", PrivateDataMode.LocalDevelopment),
        Opened("Development, two local hosts with ports", NoMarkers, Settings(null, "Host=localhost:5432,[::1]:5433;Database=jobradar"), "Development", PrivateDataMode.LocalDevelopment),
    ];

    public static TheoryData<GuardCase> ClosedCases() =>
    [
        // (a) no Railway marker outside Development.
        Closed("a: no markers, Production", NoMarkers, Settings("true", LocalDatabase), "Production", PrivateDataLockReason.MissingMarkers),
        Closed("a: no markers, Staging host", NoMarkers, Settings("true", LocalDatabase), "Staging", PrivateDataLockReason.MissingMarkers),
        // (b) Development with any Railway process variable.
        Closed("b: Development with staging marker", Railway("staging"), Settings("true", LocalDatabase), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("b: Development with another Railway variable", Railway(null, ("RAILWAY_SERVICE_ID", "s-1")), Settings(null, LocalDatabase), "Development", PrivateDataLockReason.ConflictingSignals),
        // (c) Development with a database host that is not local, missing or unparsable.
        Closed("c: Development, remote host", NoMarkers, Settings(null, "Host=db.example.test;Database=jobradar"), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("c: Development, one remote host of two", NoMarkers, Settings(null, "Host=localhost,db.example.test;Database=jobradar"), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("c: Development, no connection string", NoMarkers, Settings(), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("c: Development, no host", NoMarkers, Settings(null, "Database=jobradar"), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("c: Development, unparsable", NoMarkers, Settings(null, "this is = not ; a = connection ; string = ="), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("c: Development, text after a bracketed ::1", NoMarkers, Settings(null, "Host=[::1]junk;Database=jobradar"), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("c: Development, text after a bracketed port", NoMarkers, Settings(null, "Host=[::1]:5432junk;Database=jobradar"), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("c: Development, unclosed bracket", NoMarkers, Settings(null, "Host=[::1;Database=jobradar"), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("c: Development, bracketed name", NoMarkers, Settings(null, "Host=[localhost];Database=jobradar"), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("c: Development, port that is not a number", NoMarkers, Settings(null, "Host=localhost:not-a-port;Database=jobradar"), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("c: Development, empty port", NoMarkers, Settings(null, "Host=localhost:;Database=jobradar"), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("c: Development, port out of range", NoMarkers, Settings(null, "Host=localhost:65536;Database=jobradar"), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("c: Development, signed port", NoMarkers, Settings(null, "Host=localhost:+5432;Database=jobradar"), "Development", PrivateDataLockReason.ConflictingSignals),
        // (d) staging without the flag.
        Closed("d: staging, flag missing", Railway("staging"), Settings(), "Production", PrivateDataLockReason.StagingNotEnabled),
        Closed("d: staging, flag false", Railway("staging"), Settings("false"), "Production", PrivateDataLockReason.StagingNotEnabled),
        Closed("d: staging, flag 1", Railway("staging"), Settings("1"), "Production", PrivateDataLockReason.StagingNotEnabled),
        Closed("d: staging, flag yes", Railway("staging"), Settings("yes"), "Production", PrivateDataLockReason.StagingNotEnabled),
        Closed("d: staging, flag blank", Railway("staging"), Settings(" "), "Production", PrivateDataLockReason.StagingNotEnabled),
        Closed("d: staging, flag unparsable", Railway("staging"), Settings("tru e"), "Production", PrivateDataLockReason.StagingNotEnabled),
        // (e) production never opens.
        Closed("e: production, flag true", Railway("production"), Settings("true"), "Production", PrivateDataLockReason.Production),
        Closed("e: PRODUCTION, flag true", Railway("PRODUCTION"), Settings("true"), "Production", PrivateDataLockReason.Production),
        Closed("e: production, flag missing", Railway("production"), Settings(), "Production", PrivateDataLockReason.Production),
        // (f) another or blank name, or Railway variables without the name, with the flag set.
        Closed("f: another name", Railway("preview-42"), Settings("true"), "Production", PrivateDataLockReason.UnknownRailwayEnvironment),
        Closed("f: blank name", Railway(" "), Settings("true"), "Production", PrivateDataLockReason.UnknownRailwayEnvironment),
        Closed("f: empty name", Railway(string.Empty), Settings("true"), "Production", PrivateDataLockReason.UnknownRailwayEnvironment),
        Closed("f: no name", Railway(null, ("RAILWAY_PROJECT_ID", "p-1")), Settings("true"), "Production", PrivateDataLockReason.UnknownRailwayEnvironment),
        // (g) configuration cannot supply or override a marker.
        Closed("g: configuration says staging over process production", Railway("production"), Settings("true", null, ("RAILWAY_ENVIRONMENT_NAME", "staging")), "Production", PrivateDataLockReason.ConflictingSignals),
        Closed("g: configuration says production over process staging", Railway("staging"), Settings("true", null, ("RAILWAY_ENVIRONMENT_NAME", "production")), "Production", PrivateDataLockReason.ConflictingSignals),
        Closed("g: staging only in configuration", NoMarkers, Settings("true", null, ("RAILWAY_ENVIRONMENT_NAME", "staging")), "Production", PrivateDataLockReason.ConflictingSignals),
        Closed("g: another Railway key only in configuration", Railway("staging"), Settings("true", null, ("RAILWAY_SERVICE_ID", "s-1")), "Production", PrivateDataLockReason.ConflictingSignals),
        Closed("g: Railway key only in configuration, Development", NoMarkers, Settings(null, LocalDatabase, ("RAILWAY_ENVIRONMENT_NAME", "staging")), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("g: null Railway key only in configuration", NoMarkers, Settings("true", null, ("RAILWAY_ENVIRONMENT_NAME", null)), "Production", PrivateDataLockReason.ConflictingSignals),
        Closed("g: null Railway key only in configuration, Development", NoMarkers, Settings(null, LocalDatabase, ("RAILWAY_ENVIRONMENT_NAME", null)), "Development", PrivateDataLockReason.ConflictingSignals),
        Closed("g: null override of a staging marker", Railway("staging"), Settings("true", null, ("RAILWAY_ENVIRONMENT_NAME", null)), "Production", PrivateDataLockReason.ConflictingSignals),
        Closed("g: null nested Railway key", Railway("staging"), Settings("true", null, ("RAILWAY_X:Y", null)), "Production", PrivateDataLockReason.ConflictingSignals),
    ];

    [Theory]
    [MemberData(nameof(OpenCases))]
    public void TheGuardOpensOnlyInOptedInStagingOrLocalDevelopment(GuardCase testCase)
    {
        var guard = Guard(testCase);

        var decision = guard.Evaluate();

        Assert.True(decision.IsOpen, $"{testCase.Name}: closed with {decision.Reason}");
        Assert.Equal(testCase.Mode, decision.Mode);
        Assert.Equal(PrivateDataLockReason.None, decision.Reason);
    }

    [Theory]
    [MemberData(nameof(ClosedCases))]
    public void EveryOtherCombinationKeepsTheGuardClosedWithItsFixedReason(GuardCase testCase)
    {
        var guard = Guard(testCase);

        var decision = guard.Evaluate();

        Assert.False(decision.IsOpen, $"{testCase.Name}: opened as {decision.Mode}");
        Assert.Equal(PrivateDataMode.None, decision.Mode);
        Assert.Equal(testCase.Reason, decision.Reason);
        var locked = Assert.Throws<PrivateDataLockedException>(guard.EnsureOpen);
        Assert.Equal(testCase.Reason, locked.Reason);
    }

    /// <summary>
    /// A case-sensitive process environment can hold case variants of one Railway name. When their values disagree
    /// the guard is closed as ConflictingSignals, whichever variant the reader lists first and whatever configuration
    /// echoes, even when the exact uppercase variant and configuration both say staging.
    /// </summary>
    [Theory]
    [InlineData("RAILWAY_ENVIRONMENT_NAME", "staging", "railway_environment_name", "production", "staging")]
    [InlineData("railway_environment_name", "production", "RAILWAY_ENVIRONMENT_NAME", "staging", "staging")]
    [InlineData("RAILWAY_ENVIRONMENT_NAME", "staging", "Railway_Environment_Name", "production", null)]
    [InlineData("Railway_Environment_Name", "production", "RAILWAY_ENVIRONMENT_NAME", "staging", "production")]
    [InlineData("RAILWAY_ENVIRONMENT_NAME", "staging", "RAILWAY_environment_name", "STAGING-2", "staging")]
    public void ConflictingCaseVariantsOfAProcessRailwayMarkerKeepTheGuardClosed(string firstName, string firstValue, string secondName, string secondValue, string? configured)
    {
        var process = new OrderedEnvironmentVariables((firstName, firstValue), (secondName, secondValue));
        var settings = Settings("true");
        if (configured is not null)
        {
            settings["RAILWAY_ENVIRONMENT_NAME"] = configured;
        }

        var guard = new PrivateDataGuard(process, new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), new NamedHostEnvironment("Production"));

        var decision = guard.Evaluate();

        Assert.False(decision.IsOpen, $"opened as {decision.Mode}");
        Assert.Equal(PrivateDataLockReason.ConflictingSignals, decision.Reason);
    }

    [Fact]
    public void CaseVariantsOfAProcessRailwayMarkerWithTheSameValueStillOpenOptedInStaging()
    {
        var process = new OrderedEnvironmentVariables(("RAILWAY_ENVIRONMENT_NAME", "staging"), ("railway_environment_name", "staging"));
        var guard = new PrivateDataGuard(process, new ConfigurationBuilder().AddInMemoryCollection(Settings("true")).Build(), new NamedHostEnvironment("Production"));

        var decision = guard.Evaluate();

        Assert.True(decision.IsOpen);
        Assert.Equal(PrivateDataMode.Staging, decision.Mode);
    }

    /// <summary>
    /// Local Development is bound to the database a private operation actually uses: the connection string a
    /// resolved context holds is checked again, so a target that changed after the guard was evaluated is refused.
    /// </summary>
    [Theory]
    [InlineData("Host=db.example.test;Database=jobradar")]
    [InlineData("Host=localhost,db.example.test;Database=jobradar")]
    [InlineData("Database=jobradar")]
    [InlineData("")]
    [InlineData(null)]
    public void InLocalDevelopmentADatabaseOperationOnANonLocalTargetIsRefused(string? target)
    {
        var guard = new PrivateDataGuard(new FixedEnvironmentVariables(), new ConfigurationBuilder().AddInMemoryCollection(Settings(null, LocalDatabase)).Build(), new NamedHostEnvironment("Development"));

        var locked = Assert.Throws<PrivateDataLockedException>(() => guard.EnsureOpenForDatabase(target));

        Assert.Equal(PrivateDataLockReason.ConflictingSignals, locked.Reason);
    }

    [Theory]
    [InlineData("Host=127.0.0.1;Port=5432;Database=other")]
    [InlineData("Host=postgres:5433;Database=jobradar")]
    public void InLocalDevelopmentADatabaseOperationOnALocalTargetIsAllowed(string target)
    {
        var guard = new PrivateDataGuard(new FixedEnvironmentVariables(), new ConfigurationBuilder().AddInMemoryCollection(Settings(null, LocalDatabase)).Build(), new NamedHostEnvironment("Development"));

        var decision = guard.EnsureOpenForDatabase(target);

        Assert.Equal(PrivateDataMode.LocalDevelopment, decision.Mode);
    }

    [Fact]
    public void ADatabaseOperationWhileTheGuardIsClosedIsRefusedWithTheGuardsReason()
    {
        var guard = new PrivateDataGuard(FixedEnvironmentVariables.Production(), new ConfigurationBuilder().AddInMemoryCollection(Settings("true", LocalDatabase)).Build(), new NamedHostEnvironment("Production"));

        var locked = Assert.Throws<PrivateDataLockedException>(() => guard.EnsureOpenForDatabase(LocalDatabase));

        Assert.Equal(PrivateDataLockReason.Production, locked.Reason);
    }

    [Fact]
    public void AnAppSettingsMarkerHiddenBehindAMatchingLaterProviderStillKeepsTheGuardClosed()
    {
        // appsettings says staging; the environment-variable provider (added later, so it wins) echoes the process.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(Settings("true", null, ("RAILWAY_ENVIRONMENT_NAME", "staging")))
            .AddInMemoryCollection(Settings(null, null, ("RAILWAY_ENVIRONMENT_NAME", "production")))
            .Build();
        var guard = new PrivateDataGuard(FixedEnvironmentVariables.Production(), configuration, new NamedHostEnvironment("Production"));

        var decision = guard.Evaluate();

        Assert.False(decision.IsOpen);
        Assert.Equal(PrivateDataLockReason.ConflictingSignals, decision.Reason);
    }

    [Fact]
    public void ANullMarkerInALaterProviderOverridingAStagingMarkerKeepsTheGuardClosed()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(Settings("true", null, ("RAILWAY_ENVIRONMENT_NAME", "staging")))
            .AddInMemoryCollection(Settings(null, null, ("RAILWAY_ENVIRONMENT_NAME", null)))
            .Build();
        var guard = new PrivateDataGuard(FixedEnvironmentVariables.Staging(), configuration, new NamedHostEnvironment("Production"));

        var decision = guard.Evaluate();

        Assert.False(decision.IsOpen);
        Assert.Equal(PrivateDataLockReason.ConflictingSignals, decision.Reason);
    }

    [Fact]
    public void AnEnvironmentReaderThatThrowsKeepsTheGuardClosedWithoutThrowing()
    {
        var guard = new PrivateDataGuard(new ThrowingReader(), new ConfigurationBuilder().AddInMemoryCollection(Settings("true")).Build(), new NamedHostEnvironment("Production"));

        var decision = guard.Evaluate();

        Assert.False(decision.IsOpen);
        Assert.Equal(PrivateDataLockReason.ConflictingSignals, decision.Reason);
    }

    [Fact]
    public void TheGuardReadsItsInputsOnEveryEvaluation()
    {
        var reader = FixedEnvironmentVariables.Staging();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(Settings("false")).Build();
        var guard = new PrivateDataGuard(reader, configuration, new NamedHostEnvironment("Production"));

        var before = guard.Evaluate();
        configuration["PrivateData:Enabled"] = "true";
        var opened = guard.Evaluate();
        reader.Set("RAILWAY_ENVIRONMENT_NAME", "production");
        var after = guard.Evaluate();

        Assert.Equal(PrivateDataLockReason.StagingNotEnabled, before.Reason);
        Assert.True(opened.IsOpen);
        Assert.Equal(PrivateDataLockReason.Production, after.Reason);
    }

    private static PrivateDataGuard Guard(GuardCase testCase) => new(
        new FixedEnvironmentVariables(testCase.Process),
        new ConfigurationBuilder().AddInMemoryCollection(testCase.Configuration).Build(),
        new NamedHostEnvironment(testCase.HostEnvironment));

    /// <summary>A case-sensitive process environment listing its variables in a fixed order.</summary>
    private sealed class OrderedEnvironmentVariables(params (string Name, string Value)[] variables) : IEnvironmentVariableReader
    {
        public IReadOnlyDictionary<string, string> Read()
        {
            var result = new OrderedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, value) in variables)
            {
                result.Add(name, value);
            }

            return result;
        }
    }

    private sealed class ThrowingReader : IEnvironmentVariableReader
    {
        public IReadOnlyDictionary<string, string> Read() => throw new InvalidOperationException("synthetic environment failure");
    }
}
