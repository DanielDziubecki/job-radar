using System.Collections.Concurrent;
using JobRadar.Core.PrivateData;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace JobRadar.Api.Tests.Support;

/// <summary>
/// The process environment as the private-data guard sees it, set by the test instead of the real process: a test
/// registers it as <see cref="IEnvironmentVariableReader"/> and may change it between runs or requests.
/// </summary>
public sealed class FixedEnvironmentVariables : IEnvironmentVariableReader
{
    private readonly ConcurrentDictionary<string, string> _variables = new(StringComparer.Ordinal);

    public FixedEnvironmentVariables(IReadOnlyDictionary<string, string>? variables = null)
    {
        foreach (var (name, value) in variables ?? new Dictionary<string, string>())
        {
            _variables[name] = value;
        }
    }

    /// <summary>A process environment that marks the Railway staging environment.</summary>
    public static FixedEnvironmentVariables Staging() => new(new Dictionary<string, string> { [PrivateDataGuard.EnvironmentNameVariable] = "staging" });

    /// <summary>A process environment that marks the Railway production environment.</summary>
    public static FixedEnvironmentVariables Production() => new(new Dictionary<string, string> { [PrivateDataGuard.EnvironmentNameVariable] = "production" });

    public void Set(string name, string? value)
    {
        if (value is null)
        {
            _variables.TryRemove(name, out _);
        }
        else
        {
            _variables[name] = value;
        }
    }

    public IReadOnlyDictionary<string, string> Read() => new Dictionary<string, string>(_variables, StringComparer.Ordinal);
}

/// <summary>A host environment with only a name, for code that asks <see cref="IHostEnvironment"/> which environment it runs in.</summary>
public sealed class NamedHostEnvironment(string environmentName) : IHostEnvironment
{
    public string EnvironmentName { get; set; } = environmentName;

    public string ApplicationName { get; set; } = "JobRadar.Tests";

    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

/// <summary>The configuration keys that open the guard together with staging markers.</summary>
public static class PrivateDataTestSettings
{
    public const string Enabled = PrivateDataGuard.EnabledSetting;

    /// <summary><c>PrivateData:Enabled=true</c>, for a host that also gets <see cref="FixedEnvironmentVariables.Staging"/>.</summary>
    public static Dictionary<string, string?> Open() => new() { [Enabled] = "true" };
}
