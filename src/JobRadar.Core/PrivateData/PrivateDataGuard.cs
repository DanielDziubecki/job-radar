using System.Collections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace JobRadar.Core.PrivateData;

/// <summary>Where private data is allowed when the guard is open.</summary>
public enum PrivateDataMode
{
    /// <summary>The guard is closed.</summary>
    None,

    /// <summary>Railway staging with <c>PrivateData:Enabled=true</c>.</summary>
    Staging,

    /// <summary>Local Development: no Railway marker and a local database host.</summary>
    LocalDevelopment,
}

/// <summary>Why the guard is closed: a fixed code, never configuration or environment values.</summary>
public enum PrivateDataLockReason
{
    /// <summary>The guard is open.</summary>
    None,

    /// <summary>No Railway marker and an environment other than Development.</summary>
    MissingMarkers,

    /// <summary>
    /// Signals that disagree: Development with a Railway marker or with a database host that is not local, or a
    /// <c>RAILWAY_*</c> key in configuration that the process environment does not hold with the same value.
    /// </summary>
    ConflictingSignals,

    /// <summary>Railway staging without <c>PrivateData:Enabled=true</c>.</summary>
    StagingNotEnabled,

    /// <summary>Railway production, which never opens the guard.</summary>
    Production,

    /// <summary>Railway markers without a known environment name (another, blank or missing <c>RAILWAY_ENVIRONMENT_NAME</c>).</summary>
    UnknownRailwayEnvironment,
}

/// <summary>One evaluation of the guard: open with a mode, or closed with a reason.</summary>
public sealed record PrivateDataDecision(PrivateDataMode Mode, PrivateDataLockReason Reason)
{
    /// <summary>True when private data may be read and written.</summary>
    public bool IsOpen => Reason == PrivateDataLockReason.None && Mode != PrivateDataMode.None;

    internal static PrivateDataDecision Open(PrivateDataMode mode) => new(mode, PrivateDataLockReason.None);

    internal static PrivateDataDecision Closed(PrivateDataLockReason reason) => new(PrivateDataMode.None, reason);
}

/// <summary>Private data was asked for while the guard is closed. Carries only the reason code.</summary>
public sealed class PrivateDataLockedException : InvalidOperationException
{
    /// <summary>Creates the exception for <paramref name="reason"/>.</summary>
    public PrivateDataLockedException(PrivateDataLockReason reason)
        : base($"Private data is locked ({reason}).")
    {
        Reason = reason;
    }

    /// <summary>Why the guard is closed.</summary>
    public PrivateDataLockReason Reason { get; }
}

/// <summary>The <c>RAILWAY_*</c> variables of the process environment: the seam tests replace.</summary>
public interface IEnvironmentVariableReader
{
    /// <summary>Every <c>RAILWAY_*</c> process variable, by name.</summary>
    IReadOnlyDictionary<string, string> Read();
}

/// <summary>Reads the <c>RAILWAY_*</c> variables of the real process environment.</summary>
public sealed class ProcessEnvironmentVariables : IEnvironmentVariableReader
{
    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> Read()
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && PrivateDataGuard.IsRailwayName(name))
            {
                variables[name] = entry.Value as string ?? string.Empty;
            }
        }

        return variables;
    }
}

/// <summary>
/// The fail-closed private-data guard (docs/PROFILE.md). It opens only on positive evidence: Railway staging
/// (process <c>RAILWAY_ENVIRONMENT_NAME=staging</c>, case-insensitive) with <c>PrivateData:Enabled=true</c> outside
/// Development, or local Development (no Railway variable anywhere and every host of <c>ConnectionStrings:JobRadar</c>
/// is <c>localhost</c>, <c>127.0.0.1</c>, <c>::1</c> or <c>postgres</c>). Railway markers come only from the process
/// environment: a <c>RAILWAY_*</c> configuration key the process does not hold with the same value is a conflict.
/// Every evaluation reads all inputs again and caches nothing; it never throws.
/// </summary>
public sealed class PrivateDataGuard(IEnvironmentVariableReader environment, IConfiguration configuration, IHostEnvironment host)
{
    /// <summary>The setting that opts Railway staging in (env <c>PrivateData__Enabled</c>).</summary>
    public const string EnabledSetting = "PrivateData:Enabled";

    /// <summary>The Railway variable that names the environment.</summary>
    public const string EnvironmentNameVariable = "RAILWAY_ENVIRONMENT_NAME";

    private const string RailwayPrefix = "RAILWAY_";
    private const string ConnectionStringKey = "ConnectionStrings:JobRadar";

    private static readonly HashSet<string> LocalHosts = new(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1", "::1", "postgres" };

    /// <summary>Evaluates the guard from the current process environment, configuration and host environment.</summary>
    public PrivateDataDecision Evaluate()
    {
        try
        {
            return Decide();
        }
        // Fail closed on any failure: evaluation must never throw.
        catch (Exception)
        {
            return PrivateDataDecision.Closed(PrivateDataLockReason.ConflictingSignals);
        }
    }

    /// <summary>Returns the open decision, or throws <see cref="PrivateDataLockedException"/> with the reason code.</summary>
    public PrivateDataDecision EnsureOpen()
    {
        var decision = Evaluate();
        return decision.IsOpen ? decision : throw new PrivateDataLockedException(decision.Reason);
    }

    internal static bool IsRailwayName(string name) => name.StartsWith(RailwayPrefix, StringComparison.OrdinalIgnoreCase);

    private PrivateDataDecision Decide()
    {
        var process = environment.Read();
        if (ConfigurationDisagrees(process))
        {
            return PrivateDataDecision.Closed(PrivateDataLockReason.ConflictingSignals);
        }

        if (host.IsDevelopment())
        {
            return process.Count == 0 && DatabaseIsLocal()
                ? PrivateDataDecision.Open(PrivateDataMode.LocalDevelopment)
                : PrivateDataDecision.Closed(PrivateDataLockReason.ConflictingSignals);
        }

        if (process.Count == 0)
        {
            return PrivateDataDecision.Closed(PrivateDataLockReason.MissingMarkers);
        }

        var name = process.FirstOrDefault(p => string.Equals(p.Key, EnvironmentNameVariable, StringComparison.Ordinal)).Value;
        if (string.Equals(name, "production", StringComparison.OrdinalIgnoreCase))
        {
            return PrivateDataDecision.Closed(PrivateDataLockReason.Production);
        }

        if (!string.Equals(name, "staging", StringComparison.OrdinalIgnoreCase))
        {
            return PrivateDataDecision.Closed(PrivateDataLockReason.UnknownRailwayEnvironment);
        }

        return string.Equals(configuration[EnabledSetting], "true", StringComparison.OrdinalIgnoreCase)
            ? PrivateDataDecision.Open(PrivateDataMode.Staging)
            : PrivateDataDecision.Closed(PrivateDataLockReason.StagingNotEnabled);
    }

    /// <summary>True when configuration holds a <c>RAILWAY_*</c> key that the process does not hold with the same value.</summary>
    private bool ConfigurationDisagrees(IReadOnlyDictionary<string, string> process)
    {
        foreach (var (key, value) in configuration.AsEnumerable())
        {
            // A null value is a section (the parent of a nested key), not a setting.
            if (value is null || !IsRailwayName(key))
            {
                continue;
            }

            // The environment-variable provider turns "__" into ":"; compare in the process form.
            var processName = key.Replace(":", "__", StringComparison.Ordinal);
            var match = process.FirstOrDefault(p => string.Equals(p.Key, processName, StringComparison.OrdinalIgnoreCase));
            if (match.Key is null || !string.Equals(match.Value, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private bool DatabaseIsLocal()
    {
        var connectionString = configuration[ConnectionStringKey];
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return false;
        }

        string? hosts;
        try
        {
            hosts = new NpgsqlConnectionStringBuilder(connectionString).Host;
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(hosts))
        {
            return false;
        }

        return hosts.Split(',', StringSplitOptions.TrimEntries).All(IsLocalHost);
    }

    private static bool IsLocalHost(string entry)
    {
        if (LocalHosts.Contains(entry))
        {
            return true;
        }

        // host:port, or [::1]:port
        if (entry.StartsWith('['))
        {
            var end = entry.IndexOf(']', StringComparison.Ordinal);
            return end > 0 && LocalHosts.Contains(entry[1..end]);
        }

        var colon = entry.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 && colon == entry.LastIndexOf(':') && LocalHosts.Contains(entry[..colon]);
    }
}

/// <summary>Registers the guard, shared by both hosts and by every registration that reads or writes private data.</summary>
public static class PrivateDataServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="PrivateDataGuard"/> and the process <see cref="IEnvironmentVariableReader"/> unless registered.
    /// The guard needs <see cref="IConfiguration"/> and <see cref="IHostEnvironment"/>, which a host provides.
    /// </summary>
    public static IServiceCollection AddJobRadarPrivateDataGuard(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IEnvironmentVariableReader, ProcessEnvironmentVariables>();
        services.TryAddSingleton<PrivateDataGuard>();
        return services;
    }
}
