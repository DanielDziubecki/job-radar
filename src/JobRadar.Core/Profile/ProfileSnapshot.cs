using JobRadar.Core.PrivateData;
using JobRadar.Core.Redaction;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobRadar.Core.Profile;

/// <summary>Where a <see cref="ProfileSnapshot"/> came from.</summary>
public enum ProfileSource
{
    /// <summary>The <c>owner_profile</c> row.</summary>
    Database,

    /// <summary>The legacy <c>profile.md</c> file (<c>Profile:Path</c>).</summary>
    File,
}

/// <summary>
/// The profile one pipeline run ranks and composes with, taken once at the start of the Ranking stage: its source, its
/// version (stored with every score and the digest) and its content. Immutable: a save during the run doesn't change it.
/// </summary>
public sealed class ProfileSnapshot
{
    private ProfileSnapshot(ProfileSource source, string version, Profile profile, string preferencesText)
    {
        if (version is not { Length: 64 } || !version.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
        {
            throw new ArgumentException("The profile version must be a lowercase SHA-256 hex string.", nameof(version));
        }

        Source = source;
        Version = version;
        Profile = profile;
        PreferencesText = preferencesText;
    }

    /// <summary>Where the snapshot came from.</summary>
    public ProfileSource Source { get; }

    /// <summary>The profile version: <c>owner_profile.version</c>, or the SHA-256 of the file's bytes.</summary>
    public string Version { get; }

    /// <summary>
    /// The profile's sections. From the database the CV summary and must-haves are empty and the deal-breakers are the
    /// stored hard filters (<see cref="HardFilters.ToDealBreakers"/>); the free-text preferences never become one.
    /// </summary>
    public Profile Profile { get; }

    /// <summary>What the ranking request carries between its preferences delimiters: lines ending with a line feed.</summary>
    public string PreferencesText { get; }

    /// <summary>The snapshot of the saved <c>owner_profile</c> row.</summary>
    public static ProfileSnapshot FromDatabase(OwnerProfile row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var text = row.Preferences.EndsWith('\n') ? row.Preferences : row.Preferences + "\n";
        return new ProfileSnapshot(ProfileSource.Database, row.Version.Trim(), new Profile(string.Empty, [], HardFilters.FromJson(row.HardFilters).ToDealBreakers(), [row.Preferences]), text);
    }

    /// <summary>The snapshot of a parsed profile file whose bytes hash to <paramref name="sha256"/>.</summary>
    public static ProfileSnapshot FromFile(Profile profile, string sha256)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return new ProfileSnapshot(ProfileSource.File, sha256, profile, string.Concat(profile.Preferences.Select(item => $"- {item}\n")));
    }
}

/// <summary>Reads the saved <c>owner_profile</c> row: the database seam of the snapshot source.</summary>
public interface IOwnerProfileReader
{
    /// <summary>The saved row, or null when there is none. Checks the private-data guard against the database it uses.</summary>
    Task<OwnerProfile?> FindAsync(CancellationToken cancellationToken);
}

/// <summary>Reads <c>owner_profile</c> through a new <see cref="OfferDbContext"/> scope.</summary>
public sealed class OwnerProfileReader(PrivateDataGuard guard, IServiceScopeFactory scopes) : IOwnerProfileReader
{
    /// <inheritdoc />
    public async Task<OwnerProfile?> FindAsync(CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            guard.EnsureOpenFor(context);
            return await OwnerProfileStore.FindAsync(context, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Takes the profile snapshot of one run.</summary>
public interface IProfileSnapshotSource
{
    /// <summary>
    /// The <c>owner_profile</c> row when there is one (the file is then never read), otherwise the <c>profile.md</c>
    /// fallback, otherwise null ("no profile"). Throws <see cref="PrivateDataLockedException"/> while the guard is closed
    /// and <see cref="ProfileLoadException"/> when a configured file is missing, unreadable or malformed. The text it
    /// reads is added to the telemetry redaction before it returns.
    /// </summary>
    Task<ProfileSnapshot?> TakeAsync(CancellationToken cancellationToken);
}

/// <summary>The <see cref="IProfileSnapshotSource"/> over <see cref="IOwnerProfileReader"/> and <see cref="IProfileProvider"/>.</summary>
public sealed partial class ProfileSnapshotSource(
    PrivateDataGuard guard,
    IOwnerProfileReader database,
    IProfileProvider fileProfile,
    ProfileFile file,
    ProfileRedactionState? redaction = null,
    ILogger<ProfileSnapshotSource>? logger = null) : IProfileSnapshotSource
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <inheritdoc />
    public async Task<ProfileSnapshot?> TakeAsync(CancellationToken cancellationToken)
    {
        guard.EnsureOpen();
        if (await database.FindAsync(cancellationToken).ConfigureAwait(false) is { } row)
        {
            // Redacted before anything that carries it (ranking spans, logs) can be emitted.
            redaction?.Add(row.Preferences);
            var snapshot = ProfileSnapshot.FromDatabase(row);
            LogTaken(_logger, nameof(ProfileSource.Database), snapshot.Version);
            return snapshot;
        }

        Profile profile;
        try
        {
            profile = fileProfile.GetProfile();
        }
        catch (ProfileLoadException error) when (error.ResolvedPath is null && error.Reason == FileProfileProvider.NotConfiguredReason)
        {
            LogNoProfile(_logger);
            return null;
        }

        var version = file.Sha256 ?? throw new ProfileLoadException(file.Options.Path, FileProfileProvider.NotConfiguredReason);
        var fromFile = ProfileSnapshot.FromFile(profile, version);
        LogTaken(_logger, nameof(ProfileSource.File), fromFile.Version);
        return fromFile;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Profile snapshot taken from {ProfileSource}, version {ProfileVersion}")]
    private static partial void LogTaken(ILogger logger, string profileSource, string profileVersion);

    [LoggerMessage(Level = LogLevel.Information, Message = "No profile: no owner_profile row and no profile file")]
    private static partial void LogNoProfile(ILogger logger);
}
