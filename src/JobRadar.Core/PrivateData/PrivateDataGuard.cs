using System.Collections;
using Microsoft.EntityFrameworkCore;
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

    /// <summary>
    /// Like <see cref="EnsureOpen"/>, and also binds the decision to the database a private operation is about to
    /// use: in local Development, every host of <paramref name="connectionString"/> (the one the resolved context or
    /// connection actually holds, not the one the guard read) must be local, or the operation is refused with
    /// ConflictingSignals. In staging the target is not checked (see docs/RAILWAY.md, accepted risk).
    /// </summary>
    public PrivateDataDecision EnsureOpenForDatabase(string? connectionString)
    {
        var decision = EnsureOpen();
        if (decision.Mode == PrivateDataMode.LocalDevelopment && !IsLocalDatabase(connectionString))
        {
            throw new PrivateDataLockedException(PrivateDataLockReason.ConflictingSignals);
        }

        return decision;
    }

    /// <summary>
    /// <see cref="EnsureOpenForDatabase"/> for the connection string <paramref name="context"/> holds: call it after
    /// resolving a context and before its first private query or write, so a configuration reload between the guard's
    /// evaluation and the operation can never send private data to a database the local mode did not approve.
    /// </summary>
    public PrivateDataDecision EnsureOpenFor(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return EnsureOpenForDatabase(context.Database.GetConnectionString());
    }

    internal static bool IsRailwayName(string name) => name.StartsWith(RailwayPrefix, StringComparison.OrdinalIgnoreCase);

    private PrivateDataDecision Decide()
    {
        var process = environment.Read();
        if (CaseVariantsDisagree(process) || ConfigurationDisagrees(process))
        {
            return PrivateDataDecision.Closed(PrivateDataLockReason.ConflictingSignals);
        }

        if (host.IsDevelopment())
        {
            return process.Count == 0 && IsLocalDatabase(configuration[ConnectionStringKey])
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

    /// <summary>
    /// True when the process holds case variants of one Railway name (a case-sensitive environment allows them) whose
    /// values differ: which one is "the" marker would depend on lookup order, so neither is trusted.
    /// </summary>
    private static bool CaseVariantsDisagree(IReadOnlyDictionary<string, string> process) =>
        process
            .GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Any(group => group.Select(p => p.Value).Distinct(StringComparer.Ordinal).Skip(1).Any());

    /// <summary>
    /// True when configuration holds a <c>RAILWAY_*</c> setting that the process does not hold with the same value.
    /// Every provider that holds the key is compared, not only the one that wins, and a setting a provider holds with
    /// a null value counts as a setting (it can hide or override a marker). Only a synthetic section (the parent of a
    /// nested key that no provider holds itself) is skipped; its nested keys are compared on their own.
    /// </summary>
    private bool ConfigurationDisagrees(IReadOnlyDictionary<string, string> process)
    {
        foreach (var (key, effective) in configuration.AsEnumerable())
        {
            if (!IsRailwayName(key))
            {
                continue;
            }

            // The environment-variable provider turns "__" into ":"; compare in the process form.
            var processName = key.Replace(":", "__", StringComparison.Ordinal);
            var match = process.FirstOrDefault(p => string.Equals(p.Key, processName, StringComparison.OrdinalIgnoreCase));
            foreach (var value in SettingValues(key, effective))
            {
                if (match.Key is null || value is null || !string.Equals(match.Value, value, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The values configuration holds for <paramref name="key"/>: one per provider that holds it (null included). An
    /// empty result means a synthetic section. Without access to the providers, the effective value counts, and a null
    /// one is a setting unless the key has nested keys.
    /// </summary>
    private List<string?> SettingValues(string key, string? effective)
    {
        if (configuration is IConfigurationRoot root)
        {
            var values = new List<string?>();
            foreach (var provider in root.Providers)
            {
                if (provider.TryGet(key, out var value))
                {
                    values.Add(value);
                }
            }

            return values;
        }

        if (effective is null && configuration.GetSection(key).GetChildren().Any())
        {
            return [];
        }

        return [effective];
    }

    private static bool IsLocalDatabase(string? connectionString)
    {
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

    /// <summary>
    /// True when the whole host entry is a local host, optionally with a port: <c>name</c>, <c>name:port</c>,
    /// <c>::1</c>, <c>[::1]</c> or <c>[::1]:port</c>. Anything else, including trailing text after a bracket or a
    /// port that is not a number from 1 to 65535, is not local.
    /// </summary>
    private static bool IsLocalHost(string entry)
    {
        if (LocalHosts.Contains(entry))
        {
            return true;
        }

        if (entry.StartsWith('['))
        {
            var end = entry.IndexOf(']', StringComparison.Ordinal);
            if (end < 0 || !string.Equals(entry[1..end], "::1", StringComparison.Ordinal))
            {
                return false;
            }

            var rest = entry[(end + 1)..];
            return rest.Length == 0 || (rest[0] == ':' && IsPort(rest[1..]));
        }

        var colon = entry.IndexOf(':', StringComparison.Ordinal);
        return colon > 0
            && colon == entry.LastIndexOf(':')
            && LocalHosts.Contains(entry[..colon])
            && IsPort(entry[(colon + 1)..]);
    }

    private static bool IsPort(string text) =>
        text.Length is > 0 and <= 5
        && text.All(char.IsAsciiDigit)
        && int.Parse(text, System.Globalization.CultureInfo.InvariantCulture) is > 0 and <= 65535;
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
