using Microsoft.Extensions.Options;

namespace JobRadar.Worker;

/// <summary>Settings under <c>Worker</c>.</summary>
public sealed class WorkerOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Worker";

    /// <summary>Time between heartbeats; must be positive.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>Rejects a zero or negative heartbeat interval at startup.</summary>
internal sealed class WorkerOptionsValidator : IValidateOptions<WorkerOptions>
{
    public ValidateOptionsResult Validate(string? name, WorkerOptions options) =>
        options.HeartbeatInterval > TimeSpan.Zero
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"{WorkerOptions.SectionName}:{nameof(WorkerOptions.HeartbeatInterval)} must be a positive time span.");
}
