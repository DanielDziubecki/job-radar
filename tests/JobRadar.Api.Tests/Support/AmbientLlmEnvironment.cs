namespace JobRadar.Api.Tests.Support;

/// <summary>
/// Sets or clears the process environment variable <c>Llm__ApiKey</c> for the life of one test and restores
/// the previous value on dispose. Environment variables are process-wide: use it only in the non-parallel
/// host collection.
/// </summary>
public sealed class AmbientLlmEnvironment : IDisposable
{
    public const string ApiKeyVariable = "Llm__ApiKey";

    private readonly string? _previous = Environment.GetEnvironmentVariable(ApiKeyVariable);

    private AmbientLlmEnvironment(string? value) => Environment.SetEnvironmentVariable(ApiKeyVariable, value);

    /// <summary>Sets <c>Llm__ApiKey</c> to <paramref name="value"/>.</summary>
    public static AmbientLlmEnvironment WithKey(string value) => new(value);

    /// <summary>Removes <c>Llm__ApiKey</c>.</summary>
    public static AmbientLlmEnvironment WithoutKey() => new(null);

    public void Dispose() => Environment.SetEnvironmentVariable(ApiKeyVariable, _previous);
}
