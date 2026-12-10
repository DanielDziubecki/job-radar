namespace JobRadar.Core.Database;

/// <summary>Options for <see cref="DatabaseHealthCheck"/>.</summary>
public sealed class DatabaseHealthCheckOptions
{
    /// <summary>How long the check may take before the connection attempt is cancelled.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);
}
