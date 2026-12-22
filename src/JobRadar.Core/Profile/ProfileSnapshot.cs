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

/// <summary>What a run starts from: the saved <c>owner_profile</c> row and the CV text its cost approval admits.</summary>
/// <param name="Profile">The saved row, or null when there is none.</param>
/// <param name="ApprovedCv">
/// The extracted text of the uploaded CV when a row exists, a cost approval for the settings in use is valid at the run's
/// start and was recorded by then, and a CV is stored; otherwise null.
/// </param>
public sealed record RunStartInputs(OwnerProfile? Profile, string? ApprovedCv);

/// <summary>Reads a run's starting inputs: the database seam of the snapshot source.</summary>
public interface IRunStartInputsReader
{
    /// <summary>
    /// The <c>owner_profile</c> row, the cost approval and the CV, read from one database snapshot. The run's start is
    /// the moment that snapshot is established, with writes to the inputs held off from just before the start instant is
    /// sampled from <paramref name="clock"/> until the reads end; the approval must be unexpired at it and recorded by it. The settings the approval is checked against are frozen
    /// once, after the lock is held and right before the start instant is sampled. So a row, an approval or a CV committed after the run
    /// started (whatever its timestamps) applies from the next run only. The CV is not read without a row and a valid
    /// approval. Checks the private-data guard against the database it uses.
    /// </summary>
    Task<RunStartInputs> ReadAsync(TimeProvider clock, CancellationToken cancellationToken);
}

/// <summary>
/// Reads the run's inputs in one repeatable-read transaction of a new <see cref="OfferDbContext"/> scope: it first takes a
/// SHARE lock on <c>owner_profile</c>, <c>cost_approvals</c> and <c>owner_cv</c> (writers wait until it ends), samples the
/// start instant, and fixes the snapshot the profile, approval and CV queries all see. The approval is checked against the settings the LLM clients actually send with
/// (<paramref name="effective"/>: the <see cref="LlmOptions"/> and retry counts the process bound when it built them), not
/// only against the live configuration: when the two give different assumptions (a configuration reload the clients
/// don't follow), there is no valid approval.
/// </summary>
public sealed class RunStartInputsReader(
    PrivateDataGuard guard,
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    IHostEnvironment environment,
    EffectiveLlmSettings effective)
    : IRunStartInputsReader
{
    /// <inheritdoc />
    public async Task<RunStartInputs> ReadAsync(TimeProvider clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clock);
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            guard.EnsureOpenFor(context);
            var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                // The run starts here, at one cutoff. The SHARE lock blocks every write to the three input tables until
                // this transaction ends: a write committed before it is part of the run, any later one waits and commits
                // after the snapshot is fixed, so it can't reach this run whatever its timestamps. With no commit possible
                // between the lock, the start instant and the snapshot, the three agree. An approval valid at that instant
                // is valid for the run even if it expires while the snapshot is fixed.
                await context.Database.ExecuteSqlRawAsync(
                    "LOCK TABLE owner_profile, cost_approvals, owner_cv IN SHARE MODE", cancellationToken).ConfigureAwait(false);
                // The settings are frozen once, here, at the same cutoff as the start instant: the hash comparison, the
                // approval lookup and its environment all read this copy, so a configuration reload before or during
                // startup is judged at the run's start, and one after it applies from the next run.
                using var frozen = (ConfigurationRoot)new ConfigurationBuilder().AddInMemoryCollection(configuration.AsEnumerable()).Build();
                var runStart = clock.GetUtcNow();
                await context.Database.ExecuteSqlRawAsync("SELECT 1", cancellationToken).ConfigureAwait(false);
                // Fail closed: the settings in use must project, and hash, exactly as the frozen ones do.
                var projection = effective.MatchingProjection(frozen);
                var row = await OwnerProfileStore.FindAsync(context, cancellationToken).ConfigureAwait(false);
                if (row is null || projection?.AssumptionsHash is not { } hash)
                {
                    return new RunStartInputs(row, null);
                }

                var approval = await CostApprovals.FindValidByHashAsync(
                    context, hash, CostApprovals.EnvironmentOf(frozen, environment.EnvironmentName), runStart, cancellationToken).ConfigureAwait(false);
                // An approval recorded after the run started applies from the next run. Fail closed: when the newest valid
                // approval is that late one, this run is fallback.
                if (approval is null || approval.CreatedAt > runStart.ToUniversalTime())
                {
                    return new RunStartInputs(row, null);
                }

                var cv = await context.OwnerCvs.AsNoTracking()
                    .Where(c => c.Id == OwnerCv.SingletonId)
                    .Select(c => c.ExtractedText)
                    .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                return new RunStartInputs(row, cv);
            }
        }
    }
}

/// <summary>
/// The LLM settings the process's clients and jobs send with: the <see cref="LlmOptions"/> bound when the container was
/// built (endpoint, models, limits, including screening and tailoring) and the bound <c>Ranking:MaxAttempts</c>,
/// <c>Ranking:Cascade:Enabled</c>, <c>Ranking:PrefilterTopN</c> and <c>Extraction:MaxAttempts</c>.
/// </summary>
public sealed class EffectiveLlmSettings(LlmOptions llm, IOptions<RankingOptions> ranking, IOptions<ExtractionOptions> extraction)
{
    /// <summary>Projects frozen live settings only if the settings bound by the clients and jobs give the same approval hash.</summary>
    internal CostProjectionResult? MatchingProjection(IConfiguration frozen)
    {
        var live = CostProjection.Evaluate(frozen);
        if (live.AssumptionsHash is not { } hash)
        {
            return null;
        }

        using var inUse = Over(frozen);
        var effective = CostProjection.Evaluate(inUse);
        return string.Equals(hash, effective.AssumptionsHash, StringComparison.Ordinal) ? effective : null;
    }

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
            [LlmOptions.StepModelSetting(LlmSteps.Screening)] = llm.Steps.Screening.Model,
            [LlmOptions.StepModelSetting(LlmSteps.MarketClassify)] = llm.Steps.MarketClassify.Model,
            [LlmOptions.StepModelSetting(LlmSteps.MarketFilters)] = llm.Steps.MarketFilters.Model,
            [LlmOptions.StepModelSetting(LlmSteps.MarketRerank)] = llm.Steps.MarketRerank.Model,
            [LlmOptions.StepModelSetting(LlmSteps.MarketAnswer)] = llm.Steps.MarketAnswer.Model,
            [LlmOptions.StepModelSetting(LlmSteps.Tailoring)] = llm.Steps.Tailoring.Model,
            [LlmOptions.StepModelSetting(LlmSteps.ApplicationHelper)] = llm.Steps.ApplicationHelper.Model,
            [LlmOptions.StepModelSetting(LlmSteps.GroundingJudge)] = llm.Steps.GroundingJudge.Model,
            [LlmOptions.StepModelSetting(LlmSteps.CriteriaJudge)] = llm.Steps.CriteriaJudge.Model,
            [LlmOptions.EmbeddingModelSetting] = llm.Embeddings.Model,
            [LlmLimits.MaxInputTokensSetting(LlmSteps.Extraction)] = llm.Limits.Extraction.MaxInputTokens,
            [LlmLimits.MaxOutputTokensSetting(LlmSteps.Extraction)] = llm.Limits.Extraction.MaxOutputTokens,
            [LlmLimits.MaxInputTokensSetting(LlmSteps.Ranking)] = llm.Limits.Ranking.MaxInputTokens,
            [LlmLimits.MaxOutputTokensSetting(LlmSteps.Ranking)] = llm.Limits.Ranking.MaxOutputTokens,
            [LlmLimits.MaxInputTokensSetting(LlmSteps.Screening)] = llm.Limits.Screening.MaxInputTokens,
            [LlmLimits.MaxOutputTokensSetting(LlmSteps.Screening)] = llm.Limits.Screening.MaxOutputTokens,
            [LlmLimits.MaxInputTokensSetting(LlmSteps.MarketClassify)] = llm.Limits.MarketClassify.MaxInputTokens,
            [LlmLimits.MaxOutputTokensSetting(LlmSteps.MarketClassify)] = llm.Limits.MarketClassify.MaxOutputTokens,
            [LlmLimits.MaxInputTokensSetting(LlmSteps.MarketFilters)] = llm.Limits.MarketFilters.MaxInputTokens,
            [LlmLimits.MaxOutputTokensSetting(LlmSteps.MarketFilters)] = llm.Limits.MarketFilters.MaxOutputTokens,
            [LlmLimits.MaxInputTokensSetting(LlmSteps.MarketRerank)] = llm.Limits.MarketRerank.MaxInputTokens,
            [LlmLimits.MaxOutputTokensSetting(LlmSteps.MarketRerank)] = llm.Limits.MarketRerank.MaxOutputTokens,
            [LlmLimits.MaxInputTokensSetting(LlmSteps.MarketAnswer)] = llm.Limits.MarketAnswer.MaxInputTokens,
            [LlmLimits.MaxOutputTokensSetting(LlmSteps.MarketAnswer)] = llm.Limits.MarketAnswer.MaxOutputTokens,
            [LlmLimits.MaxInputTokensSetting(LlmSteps.Tailoring)] = llm.Limits.Tailoring.MaxInputTokens,
            [LlmLimits.MaxOutputTokensSetting(LlmSteps.Tailoring)] = llm.Limits.Tailoring.MaxOutputTokens,
            [LlmLimits.MaxInputTokensSetting(LlmSteps.ApplicationHelper)] = llm.Limits.ApplicationHelper.MaxInputTokens,
            [LlmLimits.MaxOutputTokensSetting(LlmSteps.ApplicationHelper)] = llm.Limits.ApplicationHelper.MaxOutputTokens,
            [LlmLimits.MaxInputTokensSetting(LlmSteps.GroundingJudge)] = llm.Limits.GroundingJudge.MaxInputTokens,
            [LlmLimits.MaxOutputTokensSetting(LlmSteps.GroundingJudge)] = llm.Limits.GroundingJudge.MaxOutputTokens,
            [LlmLimits.MaxInputTokensSetting(LlmSteps.CriteriaJudge)] = llm.Limits.CriteriaJudge.MaxInputTokens,
            [LlmLimits.EmbeddingMaxInputTokensSetting] = llm.Limits.Embeddings.MaxInputTokens,
            [LlmLimits.EmbeddingMaxBatchSizeSetting] = llm.Limits.Embeddings.MaxBatchSize,
            [RankingOptions.SectionName + ":" + nameof(RankingOptions.MaxAttempts)] =
                ranking.Value.MaxAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [CostProjection.CascadeSetting] = ranking.Value.Cascade.Enabled ? "true" : "false",
            [CostProjection.PrefilterSetting] = ranking.Value.PrefilterTopN.ToString(System.Globalization.CultureInfo.InvariantCulture),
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

/// <summary>The <see cref="IProfileSnapshotSource"/> over <see cref="IRunStartInputsReader"/> and <see cref="IProfileProvider"/>.</summary>
public sealed partial class ProfileSnapshotSource(
    PrivateDataGuard guard,
    IRunStartInputsReader database,
    IProfileProvider fileProfile,
    ProfileFile file,
    TimeProvider timeProvider,
    int maxCvTokens,
    ProfileRedactionState? redaction = null,
    ILogger<ProfileSnapshotSource>? logger = null) : IProfileSnapshotSource
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <inheritdoc />
    public async Task<ProfileSnapshot?> TakeAsync(CancellationToken cancellationToken)
    {
        guard.EnsureOpen();
        // The row, the approval and the CV come from one database snapshot, and the run's start instant is sampled as it is
        // fixed: an approval recorded, an expiry or a CV replacement after it takes effect from the next run.
        var inputs = await database.ReadAsync(timeProvider, cancellationToken).ConfigureAwait(false);
        if (inputs.Profile is { } row)
        {
            // Redacted before anything that carries it (ranking spans, logs) can be emitted.
            redaction?.Add(row.Preferences);

            var cvText = inputs.ApprovedCv;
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
