namespace JobRadar.Api.Tests.Support;

/// <summary>
/// Sets all four telemetry settings as process environment variables (the lower-priority layer a real
/// machine could carry) for the life of one test, and restores the previous values on dispose. Environment
/// variables are process-wide: use it only in the non-parallel host collection.
/// </summary>
public sealed class AmbientTelemetryEnvironment : IDisposable
{
    private static readonly string[] Names =
    [
        "Telemetry__Langfuse__PublicKey",
        "Telemetry__Langfuse__SecretKey",
        "Telemetry__Langfuse__Endpoint",
        "Telemetry__Otlp__Endpoint",
    ];

    private readonly Dictionary<string, string?> _previous = Names.ToDictionary(n => n, Environment.GetEnvironmentVariable);

    public AmbientTelemetryEnvironment(SyntheticLangfuseKeys keys, string endpoint)
    {
        ArgumentNullException.ThrowIfNull(keys);
        Environment.SetEnvironmentVariable(Names[0], keys.PublicValue);
        Environment.SetEnvironmentVariable(Names[1], keys.SecretValue);
        Environment.SetEnvironmentVariable(Names[2], endpoint);
        Environment.SetEnvironmentVariable(Names[3], endpoint);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _previous)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }
}
