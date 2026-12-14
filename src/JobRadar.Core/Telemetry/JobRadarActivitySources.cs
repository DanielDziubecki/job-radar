using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace JobRadar.Core.Telemetry;

/// <summary>The app's own <see cref="ActivitySource"/> and <see cref="Meter"/>; every JobRadar job adds its spans and instruments here.</summary>
public static class JobRadarActivitySources
{
    /// <summary>The name of the activity source and the meter.</summary>
    public const string Name = "JobRadar";

    /// <summary>Spans for the app's own work (worker jobs and, later, pipeline steps).</summary>
    public static readonly ActivitySource ActivitySource = new(Name);

    /// <summary>Instruments for the app's own work.</summary>
    public static readonly Meter Meter = new(Name);
}
