namespace JobRadar.Core.Storage;

/// <summary>
/// The daily pipeline's scheduler state (<c>pipeline_scheduler</c>): the one row (<see cref="SingletonId"/>), seeded by
/// its migration as not paused. While <see cref="Paused"/> is true the worker's scheduler skips its due runs; manual
/// <c>run-pipeline</c> runs ignore it. A missing row means not paused.
/// </summary>
public sealed class PipelineScheduler
{
    /// <summary>The id of the only row.</summary>
    public const int SingletonId = 1;

    /// <summary>Creates the row with <paramref name="paused"/> at <paramref name="updatedAt"/>.</summary>
    public PipelineScheduler(bool paused, DateTimeOffset updatedAt)
    {
        Id = SingletonId;
        Paused = paused;
        UpdatedAt = updatedAt.ToUniversalTime();
    }

    /// <summary>Always <see cref="SingletonId"/>.</summary>
    public int Id { get; private set; }

    /// <summary>True while scheduled runs are skipped.</summary>
    public bool Paused { get; private set; }

    /// <summary>When the flag was last set, in UTC.</summary>
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>
    /// When the last due scheduled run started processing (even one then skipped while paused), in UTC; null until
    /// the first due run. The staging check compares it across the check to prove no scheduled run happened.
    /// </summary>
    public DateTimeOffset? LastRunStartedAt { get; private set; }
}
