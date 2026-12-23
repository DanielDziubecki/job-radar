using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Pipeline;

/// <summary>Settings under <c>Pipeline</c>: when the daily pipeline runs and by when it should be done.</summary>
public sealed class PipelineOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Pipeline";

    /// <summary>The full name of the <see cref="RunAt"/> setting.</summary>
    public const string RunAtSetting = SectionName + ":" + nameof(RunAt);

    /// <summary>The full name of the <see cref="Deadline"/> setting.</summary>
    public const string DeadlineSetting = SectionName + ":" + nameof(Deadline);

    /// <summary>The full name of the <see cref="TimeZone"/> setting.</summary>
    public const string TimeZoneSetting = SectionName + ":" + nameof(TimeZone);

    /// <summary>The full name of the <see cref="RunNowTimeout"/> setting.</summary>
    public const string RunNowTimeoutSetting = SectionName + ":RunNow:Timeout";

    /// <summary>
    /// The local time of day (in <see cref="TimeZone"/>) the run starts, from 00:00:00 to below 24:00:00. Defaults to
    /// 06:00. A time skipped by a clock change runs at the first valid instant after it; a repeated one runs once, at
    /// its first occurrence.
    /// </summary>
    public TimeSpan RunAt { get; set; } = TimeSpan.FromHours(6);

    /// <summary>
    /// The local time of day the digest should be delivered by, from 00:00:00 to below 24:00:00. Defaults to 07:00.
    /// It falls on the run's local date when later than <see cref="RunAt"/>, otherwise on the next local date.
    /// </summary>
    public TimeSpan Deadline { get; set; } = TimeSpan.FromHours(7);

    /// <summary>The IANA time zone id both times are in. Defaults to <c>Europe/Warsaw</c>.</summary>
    public string TimeZone { get; set; } = "Europe/Warsaw";

    /// <summary>
    /// How long a run-now's pipeline may run, counted once the run lock is taken (the wait for the lock is not limited).
    /// Must be positive. Defaults to 10 minutes. Read from <c>Pipeline:RunNow:Timeout</c>.
    /// </summary>
    public TimeSpan RunNowTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The marker a time setting holds when its configured text is not a time span.</summary>
    internal static readonly TimeSpan Unparsable = TimeSpan.MinValue;

    /// <summary>
    /// Reads the <c>Pipeline</c> section into <paramref name="options"/>. A time that is not a valid time span (such
    /// as <c>24:00:00</c>) is kept as invalid, so startup validation names the setting instead of the binder failing.
    /// </summary>
    internal static void Read(IConfiguration configuration, PipelineOptions options)
    {
        var section = configuration.GetSection(SectionName);
        options.RunAt = ReadTime(section[nameof(RunAt)], options.RunAt);
        options.Deadline = ReadTime(section[nameof(Deadline)], options.Deadline);
        options.RunNowTimeout = ReadTime(section["RunNow:Timeout"], options.RunNowTimeout);
        if (section[nameof(TimeZone)] is { } zone)
        {
            options.TimeZone = zone;
        }
    }

    /// <summary>Resolves <see cref="TimeZone"/>; throws when it is unknown (startup validation rejects that first).</summary>
    public TimeZoneInfo ResolveTimeZone() => TimeZoneInfo.FindSystemTimeZoneById(TimeZone);

    private static TimeSpan ReadTime(string? value, TimeSpan fallback)
    {
        if (value is null)
        {
            return fallback;
        }

        return TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var parsed) ? parsed : Unparsable;
    }
}

/// <summary>Rejects invalid pipeline settings at startup, naming the setting.</summary>
public sealed class PipelineOptionsValidator : IValidateOptions<PipelineOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, PipelineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (!IsTimeOfDay(options.RunAt))
        {
            failures.Add($"{PipelineOptions.RunAtSetting} must be a time of day from 00:00:00 to below 24:00:00.");
        }

        if (!IsTimeOfDay(options.Deadline))
        {
            failures.Add($"{PipelineOptions.DeadlineSetting} must be a time of day from 00:00:00 to below 24:00:00.");
        }

        if (options.RunNowTimeout <= TimeSpan.Zero)
        {
            failures.Add($"{PipelineOptions.RunNowTimeoutSetting} must be a positive time span, e.g. 00:10:00.");
        }

        if (string.IsNullOrWhiteSpace(options.TimeZone) || !TimeZoneInfo.TryFindSystemTimeZoneById(options.TimeZone, out _))
        {
            failures.Add($"{PipelineOptions.TimeZoneSetting} must be a known IANA time zone id, e.g. Europe/Warsaw.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static bool IsTimeOfDay(TimeSpan value) => value >= TimeSpan.Zero && value < TimeSpan.FromDays(1);
}
