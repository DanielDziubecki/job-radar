using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JobRadar.Core.Cost;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Ranking;
using JobRadar.Core.Redaction;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Profile;

/// <summary>Where a <see cref="ProfileSnapshot"/> came from.</summary>
public enum ProfileSource
{
    /// <summary>The <c>owner_profile</c> row.</summary>
    Database,

    /// <summary>The legacy <c>profile.md</c> file (<c>Profile:Path</c>).</summary>
    File,
}

/// <summary>What a run's ranking requests carry as the owner's input.</summary>
public enum RankingInputMode
{
    /// <summary>The previous input: the saved preferences with an empty CV summary, or the legacy <c>profile.md</c>.</summary>
    Fallback,

    /// <summary>The saved profile plus the uploaded CV, capped, under a valid cost approval.</summary>
    CvBacked,
}

/// <summary>
/// The profile one pipeline run ranks and composes with, taken once at the start of the Ranking stage: its source, its
/// version (stored with every score and the digest) and its content. Immutable: a save during the run doesn't change it.
/// </summary>
public sealed class ProfileSnapshot
{
    private ProfileSnapshot(ProfileSource source, string version, Profile profile, string preferencesText, RankingInputMode inputMode = RankingInputMode.Fallback)
    {
        if (version is not { Length: 64 } || !version.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
        {
            throw new ArgumentException("The profile version must be a lowercase SHA-256 hex string.", nameof(version));
        }

        Source = source;
        Version = version;
        Profile = profile;
        PreferencesText = preferencesText;
        InputMode = inputMode;
    }

    /// <summary>Whether the run's requests carry the capped CV (<see cref="RankingInputMode.CvBacked"/>) or not.</summary>
    public RankingInputMode InputMode { get; }

    /// <summary>Where the snapshot came from.</summary>
    public ProfileSource Source { get; }

    /// <summary>
    /// The score version stored with every score and the digest. Fallback: <c>owner_profile.version</c>, or the SHA-256
    /// of the file's bytes. CV-backed: <see cref="CvBackedVersion"/> of the row's version and the capped CV.
    /// </summary>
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

    /// <summary>
    /// The CV-backed snapshot of the saved row: as <see cref="FromDatabase"/>, with <paramref name="cappedCv"/> as the CV
    /// summary and <see cref="CvBackedVersion"/> as the version.
    /// </summary>
    public static ProfileSnapshot FromDatabaseWithCv(OwnerProfile row, string cappedCv)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(cappedCv);
        var fallback = FromDatabase(row);
        return new ProfileSnapshot(
            ProfileSource.Database,
            CvBackedVersion(fallback.Version, cappedCv),
            fallback.Profile with { CvSummary = cappedCv },
            fallback.PreferencesText,
            RankingInputMode.CvBacked);
    }

    /// <summary>
    /// The lowercase SHA-256 hex of the UTF-8 canonical JSON
    /// <c>{"profileVersion":…,"inputMode":"cv-backed","cv":&lt;SHA-256 hex of the capped CV&gt;}</c>.
    /// </summary>
    public static string CvBackedVersion(string profileVersion, string cappedCv)
    {
        ArgumentNullException.ThrowIfNull(profileVersion);
        ArgumentNullException.ThrowIfNull(cappedCv);
        var cvHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(cappedCv)));
        var canonical = JsonSerializer.SerializeToUtf8Bytes(new CvBackedInput(profileVersion, "cv-backed", cvHash), CanonicalJson);
        return Convert.ToHexStringLower(SHA256.HashData(canonical));
    }

    private static readonly JsonSerializerOptions CanonicalJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record CvBackedInput(string ProfileVersion, string InputMode, string Cv);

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

/// <summary>Reads the CV text a CV-backed run may use: the database seam of the approval gate.</summary>
public interface IApprovedCvReader
{
    /// <summary>
    /// The extracted text of the uploaded CV when a cost approval for the current settings and environment is valid at
    /// <paramref name="now"/> (<see cref="CostApprovals.FindValidAsync"/>) and was recorded by then, and a CV is stored;
    /// otherwise null. The CV is not read without a valid approval. Checks the private-data guard against the database
    /// it uses.
    /// </summary>
    Task<string?> FindAsync(DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>
/// Reads the approval and <c>owner_cv</c> through a new <see cref="OfferDbContext"/> scope. The approval is checked
/// against the settings the LLM clients actually send with (<paramref name="effective"/>: the <see cref="LlmOptions"/>
/// and retry counts the process bound when it built them), not only against the live configuration: when the two give
/// different assumptions (a configuration reload the clients don't follow), there is no valid approval.
/// </summary>
public sealed class ApprovedCvReader(
    PrivateDataGuard guard,
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    IHostEnvironment environment,
    EffectiveLlmSettings effective)
    : IApprovedCvReader
{
    /// <inheritdoc />
    public async Task<string?> FindAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Fail closed: the settings in use must project, and hash, exactly as the live ones do.
        using var inUse = effective.Over(configuration);
        var live = CostProjection.Evaluate(configuration);
        var used = CostProjection.Evaluate(inUse);
        if (live.AssumptionsHash is not { } liveHash || used.AssumptionsHash is not { } usedHash || !string.Equals(liveHash, usedHash, StringComparison.Ordinal))
        {
            return null;
        }

        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            guard.EnsureOpenFor(context);
            var approval = await CostApprovals.FindValidAsync(
                context, inUse, CostApprovals.EnvironmentOf(configuration, environment.EnvironmentName), now, cancellationToken).ConfigureAwait(false);
            // An approval recorded after the run started (while its first reads were in flight) applies from the next
            // run. Fail closed: when the newest valid approval is that late one, this run is fallback.
            if (approval is null || approval.CreatedAt > now.ToUniversalTime())
            {
                return null;
            }

            return await context.OwnerCvs.AsNoTracking()
                .Where(c => c.Id == OwnerCv.SingletonId)
                .Select(c => c.ExtractedText)
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// The LLM settings the process's clients and jobs send with: the <see cref="LlmOptions"/> bound when the container was
/// built (endpoint, models, limits) and the bound <c>Ranking:MaxAttempts</c> and <c>Extraction:MaxAttempts</c>.
/// </summary>
public sealed class EffectiveLlmSettings(LlmOptions llm, IOptions<RankingOptions> ranking, IOptions<ExtractionOptions> extraction)
{
    /// <summary>
    /// <paramref name="configuration"/> with every setting the clients cached replaced by the cached value, so a cost
    /// projection of it projects what is actually sent. Prices and volumes stay as configured.
    /// </summary>
    public ConfigurationRoot Over(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var inUse = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [LlmOptions.BaseUrlSetting] = llm.BaseUrl,
            [LlmOptions.StepModelSetting(LlmSteps.Extraction)] = llm.Steps.Extraction.Model,
            [LlmOptions.StepModelSetting(LlmSteps.Ranking)] = llm.Steps.Ranking.Model,
            [LlmOptions.EmbeddingModelSetting] = llm.Embeddings.Model,
            [LlmLimits.MaxInputTokensSetting(LlmSteps.Extraction)] = llm.Limits.Extraction.MaxInputTokens,
            [LlmLimits.MaxOutputTokensSetting(LlmSteps.Extraction)] = llm.Limits.Extraction.MaxOutputTokens,
            [LlmLimits.MaxInputTokensSetting(LlmSteps.Ranking)] = llm.Limits.Ranking.MaxInputTokens,
            [LlmLimits.MaxOutputTokensSetting(LlmSteps.Ranking)] = llm.Limits.Ranking.MaxOutputTokens,
            [LlmLimits.EmbeddingMaxInputTokensSetting] = llm.Limits.Embeddings.MaxInputTokens,
            [LlmLimits.EmbeddingMaxBatchSizeSetting] = llm.Limits.Embeddings.MaxBatchSize,
            [RankingOptions.SectionName + ":" + nameof(RankingOptions.MaxAttempts)] =
                ranking.Value.MaxAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [ExtractionOptions.SectionName + ":" + nameof(ExtractionOptions.MaxAttempts)] =
                extraction.Value.MaxAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        return (ConfigurationRoot)new ConfigurationBuilder().AddConfiguration(configuration, shouldDisposeConfiguration: false).AddInMemoryCollection(inUse).Build();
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
    IApprovedCvReader cv,
    TimeProvider timeProvider,
    int maxCvTokens,
    ProfileRedactionState? redaction = null,
    ILogger<ProfileSnapshotSource>? logger = null) : IProfileSnapshotSource
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <inheritdoc />
    public async Task<ProfileSnapshot?> TakeAsync(CancellationToken cancellationToken)
    {
        // The run's start instant, sampled before any read: the approval must be recorded by it and unexpired at it.
        var runStart = timeProvider.GetUtcNow();
        guard.EnsureOpen();
        if (await database.FindAsync(cancellationToken).ConfigureAwait(false) is { } row)
        {
            // Redacted before anything that carries it (ranking spans, logs) can be emitted.
            redaction?.Add(row.Preferences);

            // The approval is checked once, at the run's start instant: an approval recorded, an expiry or a CV
            // replacement during the run takes effect from the next run.
            var cvText = await cv.FindAsync(runStart, cancellationToken).ConfigureAwait(false);
            ProfileSnapshot snapshot;
            if (string.IsNullOrEmpty(cvText))
            {
                snapshot = ProfileSnapshot.FromDatabase(row);
            }
            else
            {
                var capped = CvCap.Apply(cvText, maxCvTokens);
                redaction?.Add(capped);
                snapshot = ProfileSnapshot.FromDatabaseWithCv(row, capped);
            }

            LogTaken(_logger, nameof(ProfileSource.Database), snapshot.Version, snapshot.InputMode);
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
        LogTaken(_logger, nameof(ProfileSource.File), fromFile.Version, fromFile.InputMode);
        return fromFile;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Profile snapshot taken from {ProfileSource}, version {ProfileVersion}, ranking input {RankingInputMode}")]
    private static partial void LogTaken(ILogger logger, string profileSource, string profileVersion, RankingInputMode rankingInputMode);

    [LoggerMessage(Level = LogLevel.Information, Message = "No profile: no owner_profile row and no profile file")]
    private static partial void LogNoProfile(ILogger logger);
}
