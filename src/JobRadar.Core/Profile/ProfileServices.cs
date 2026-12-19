using System.Diagnostics;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobRadar.Core.Profile;

/// <summary>The parsed profile, loaded once per process on first use.</summary>
public interface IProfileProvider
{
    /// <summary>
    /// The profile; throws <see cref="PrivateDataLockedException"/> while the private-data guard is closed, and
    /// <see cref="ProfileLoadException"/> when it is not configured or cannot be loaded.
    /// </summary>
    Profile GetProfile();
}

/// <summary>
/// The <see cref="IProfileProvider"/> over <see cref="ProfileFile"/>. Every call checks the private-data guard before it
/// returns, even once the result is cached or was loaded by another caller while this one waited. The first call through an open guard reads the file and parses it inside a
/// <c>profile.load</c> span and logs the outcome; the parsed profile (or the load
/// failure) is cached for the process. A lock denial is never cached: once the guard reopens, the next call loads.
/// </summary>
public sealed partial class FileProfileProvider : IProfileProvider
{
    /// <summary>The reason for a missing file.</summary>
    public const string NotFoundReason = "file not found";

    /// <summary>The reason for a path that exists but cannot be read.</summary>
    public const string UnreadableReason = "file could not be read";

    /// <summary>The reason for a file that breaks the format.</summary>
    public const string MalformedReason = "file is malformed";

    /// <summary>The reason when no path is set.</summary>
    public const string NotConfiguredReason = "not configured";

    private readonly ProfileFile _file;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private Result? _result;

    /// <summary>Loads from <paramref name="file"/> on first use, logging to <paramref name="logger"/>.</summary>
    public FileProfileProvider(ProfileFile file, ILogger<FileProfileProvider>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        _file = file;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public Profile GetProfile()
    {
        var result = Volatile.Read(ref _result);
        if (result is null)
        {
            lock (_gate)
            {
                result = _result ??= Load(_file, _logger);
            }
        }

        // Checked again for every caller once it holds a result: one found cached, one that another caller loaded while
        // this one waited on the gate, and one this caller loaded while the guard closed. None passes a closed guard.
        _file.EnsureAllowed();
        return result.Profile ?? throw result.Error ?? new ProfileLoadException(null, NotConfiguredReason);
    }

    /// <summary>
    /// Checks the guard (a closed guard throws before any span or read, and nothing is cached), then reads and parses
    /// the file inside the <c>profile.load</c> span: the first read, which fills the redaction matcher, runs inside it.
    /// Only the path, presence and the file hash are recorded; a failure sets the span's status to Error with the
    /// fixed reason.
    /// </summary>
    private static Result Load(ProfileFile profileFile, ILogger logger)
    {
        profileFile.EnsureAllowed();
        var options = profileFile.Options;
        using var span = JobRadarActivitySources.ActivitySource.StartActivity(ProfileServiceCollectionExtensions.LoadSpanName);
        if (options.Path is { } resolved)
        {
            span?.SetTag("profile.path", resolved);
        }

        ProfileFileSnapshot file;
        try
        {
            file = profileFile.Read();
        }
        catch (PrivateDataLockedException)
        {
            // The guard closed since the check above: nothing was read, and nothing is cached.
            span?.SetStatus(ActivityStatusCode.Error, nameof(PrivateDataLockedException));
            throw;
        }

        span?.SetTag("profile.present", file.State == ProfileFileState.Read);
        if (file.Sha256 is { } sha256)
        {
            span?.SetTag("profile.sha256", sha256);
        }

        if (file.State == ProfileFileState.NotConfigured)
        {
            LogNotConfigured(logger);
            return new Result(null, new ProfileLoadException(null, NotConfiguredReason));
        }

        var result = Parse(options.Path, file);
        if (result.Error is { } error)
        {
            span?.SetStatus(ActivityStatusCode.Error, error.Reason);
        }
        else
        {
            LogLoaded(logger, options.Path ?? string.Empty, file.Sha256 ?? string.Empty);
        }

        return result;
    }

    private static Result Parse(string? path, ProfileFileSnapshot file)
    {
        switch (file.State)
        {
            case ProfileFileState.NotFound:
                return new Result(null, new ProfileLoadException(path, NotFoundReason));
            case ProfileFileState.Unreadable:
                return new Result(null, new ProfileLoadException(path, UnreadableReason));
            default:
                try
                {
                    return new Result(ProfileParser.Parse(file.Text ?? string.Empty), null);
                }
                catch (ProfileFormatException format)
                {
                    return new Result(null, new ProfileLoadException(path, MalformedReason, format));
                }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Profile loaded from {ProfilePath} sha256={ProfileSha256}")]
    private static partial void LogLoaded(ILogger logger, string profilePath, string profileSha256);

    [LoggerMessage(Level = LogLevel.Information, Message = "Profile is not configured")]
    private static partial void LogNotConfigured(ILogger logger);

    private sealed record Result(Profile? Profile, ProfileLoadException? Error);
}
