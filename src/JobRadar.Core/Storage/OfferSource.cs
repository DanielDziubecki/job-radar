using System.Security.Cryptography;
using System.Text.Json;

namespace JobRadar.Core.Storage;

/// <summary>The outcome of one fetch of a managed offer source.</summary>
public enum OfferSourceFetchStatus
{
    /// <summary>The source was read successfully.</summary>
    Succeeded,

    /// <summary>The fetch failed; the failure reason is a fixed code.</summary>
    Failed,
}

/// <summary>
/// One fetch result to record against the archive key that was fetched: the UTC run time, the outcome, how many
/// offers were read and an optional fixed failure reason code (at most <see cref="OfferSource.MaxFailureReasonLength"/> characters).
/// </summary>
public sealed record OfferSourceFetchResult(DateTimeOffset RunAt, OfferSourceFetchStatus Status, int OffersRead, string? FailureReason)
{
    /// <summary>How many offers the run saved; null when the caller doesn't know (stored as given).</summary>
    public int? OffersSaved { get; init; }
}

/// <summary>
/// A managed offer source the owner edits in the app (<c>offer_sources</c>): a display name, the generated archive
/// key offers are stored under, its kind, URL, optional filter, optional confirmed criteria (opaque JSON) and enabled
/// state, the last fetch outcome and an optional run-now request. The display name is not the archive key: renaming
/// keeps the key, replacing the kind, URL, filter or criteria gets a fresh one, and archived offers are never deleted
/// or rekeyed.
/// </summary>
public sealed class OfferSource
{
    /// <summary>
    /// The prefix of every generated archive key. Reserved: no configured source name may start with it
    /// (in any case), so configured, rehearsal and managed archives stay disjoint.
    /// </summary>
    public const string ArchiveKeyPrefix = "src-";

    /// <summary>The RSS/Atom kind (#165).</summary>
    public const string RssKind = "Rss";

    /// <summary>
    /// The legacy justjoin.it kind (#166). Its adapter is gone (#366); existing rows and the AddSourceFilters migration
    /// still use it, so such rows load, are skipped by every run and can be removed on /sources.
    /// </summary>
    public const string JustJoinItKind = "JustJoinIt";

    /// <summary>
    /// The legacy No Fluff Jobs kind (#167). Its adapter is gone (#366); existing rows and the AddSourceFilters migration
    /// still use it, so such rows load, are skipped by every run and can be removed on /sources.
    /// </summary>
    public const string NoFluffJobsKind = "NoFluffJobs";

    /// <summary>A job board added by its address, read from its saved <see cref="Ingestion.ReadPlan"/> (#263).</summary>
    public const string BoardKind = "Board";

    /// <summary>
    /// The fixed failure reason of a <see cref="BoardKind"/> source that can't be read any more (#267): its fetch failed,
    /// every entry failed to parse, or a board that read offers before read nothing. It doesn't fail the run.
    /// </summary>
    public const string BoardUnreadableReason = "board_unreadable";

    /// <summary>
    /// The fixed reason of a source whose offers were not all read because the extraction run reached its spending limit
    /// (<c>Extraction:MaxUsdPerRun</c>, #430). Set on top of the fetch result (its status stays); the next fetch result clears it.
    /// </summary>
    public const string RunCostLimitReason = "run_cost_limit";

    /// <summary>The longest display name, in .NET characters.</summary>
    public const int MaxDisplayNameLength = 100;

    /// <summary>The longest failure reason code, in .NET characters.</summary>
    public const int MaxFailureReasonLength = 100;

    /// <summary>The run stage while a managed source's offers are being fetched (#368).</summary>
    public const string RunStageIngestion = "ingestion";

    /// <summary>The run stage while a managed source's listing, API or feed pages are read (#369).</summary>
    public const string RunStageListing = "listing";

    /// <summary>The run stage while a managed Board source opens an offer's own page (#369).</summary>
    public const string RunStageOfferPages = "offer_pages";

    /// <summary>The run stage after the fetch, while a run-now processes the source's offers (#368).</summary>
    public const string RunStageProcessing = "processing";

    /// <summary>The longest run stage code, in .NET characters.</summary>
    public const int MaxRunStageLength = 20;

    private static readonly string[] ManagedKinds = [RssKind, JustJoinItKind, NoFluffJobsKind, BoardKind];

    private OfferSource()
    {
        DisplayName = string.Empty;
        ArchiveKey = string.Empty;
        Kind = string.Empty;
        Url = string.Empty;
    }

    /// <summary>
    /// Creates a managed source with validated settings and a generated archive key. <paramref name="createdAt"/> must
    /// be in UTC; <paramref name="criteria"/> is null or valid JSON text; <paramref name="readPlan"/> is a valid read plan
    /// for a <see cref="BoardKind"/> source and null for every other kind (see <see cref="CanonicalReadPlan"/>).
    /// </summary>
    public OfferSource(string displayName, string archiveKey, string kind, string url, string? filter, bool enabled, DateTimeOffset createdAt, string? criteria = null, string? readPlan = null, long? filterId = null)
    {
        ValidateSettings(displayName, kind, url);
        ValidateJson(criteria, nameof(criteria));
        var plan = CanonicalReadPlan(kind, readPlan);
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveKey);
        if (createdAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The creation time must be in UTC.", nameof(createdAt));
        }

        DisplayName = displayName;
        ArchiveKey = archiveKey;
        Kind = CanonicalKind(kind);
        Url = url;
        Filter = filter;
        Criteria = criteria;
        ReadPlan = plan;
        FilterId = filterId;
        Enabled = enabled;
        CreatedAt = Truncate(createdAt);
        UpdatedAt = Truncate(createdAt);
    }

    /// <summary>The database key.</summary>
    public long Id { get; internal set; }

    /// <summary>The name shown in the app; not unique and never the archive key.</summary>
    public string DisplayName { get; private set; }

    /// <summary>The generated key offers are archived under (<c>raw_offers.source</c>): 'src-' plus 12 lowercase hex characters.</summary>
    public string ArchiveKey { get; private set; }

    /// <summary>One of <see cref="RssKind"/>, <see cref="JustJoinItKind"/>, <see cref="NoFluffJobsKind"/> and <see cref="BoardKind"/>.</summary>
    public string Kind { get; private set; }

    /// <summary>The absolute http/https URL the source is read from.</summary>
    public string Url { get; private set; }

    /// <summary>The optional filter, opaque text whose format belongs to the kind's adapter.</summary>
    public string? Filter { get; private set; }

    /// <summary>The confirmed criteria as opaque JSON text, or null for a source without criteria.</summary>
    public string? Criteria { get; private set; }

    /// <summary>
    /// A <see cref="BoardKind"/> source's read plan as JSON text (stored in its canonical form), or null for every other
    /// kind. Compared as JSON values, so key order and whitespace don't count.
    /// </summary>
    public string? ReadPlan { get; private set; }

    /// <summary>
    /// The saved filter (<c>source_filters</c>) this source uses, or null. The source keeps its own
    /// <see cref="Filter"/> and <see cref="Criteria"/> copy, board fields included, which the adapters read.
    /// </summary>
    public long? FilterId { get; private set; }

    /// <summary>When the owner asked for this source to run now, in UTC; null when no request is pending.</summary>
    public DateTimeOffset? RunRequestedAt { get; private set; }

    /// <summary>Whether the daily worker fetches this source.</summary>
    public bool Enabled { get; private set; }

    /// <summary>When the row was created, in UTC.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When the settings were last saved, in UTC.</summary>
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>When the last fetch ran, in UTC; null until the first result.</summary>
    public DateTimeOffset? LastRunAt { get; private set; }

    /// <summary>The last fetch outcome; null until the first result.</summary>
    public OfferSourceFetchStatus? LastStatus { get; private set; }

    /// <summary>How many offers the last fetch read; null until the first result.</summary>
    public int? OffersRead { get; private set; }

    /// <summary>The last fetch's fixed failure reason code; null until the first result and on success.</summary>
    public string? FailureReason { get; private set; }

    /// <summary>The stage of the run in progress (a short fixed code such as <see cref="RunStageIngestion"/>); null when no run is in progress.</summary>
    public string? RunStage { get; private set; }

    /// <summary>When the current or last run started, in UTC; null before the first run.</summary>
    public DateTimeOffset? RunStartedAt { get; private set; }

    /// <summary>When the current or last run last reported progress, in UTC; null before the first run.</summary>
    public DateTimeOffset? ProgressUpdatedAt { get; private set; }

    /// <summary>How many listing pages the current or last run scanned; null before the first run.</summary>
    public int? PagesScanned { get; private set; }

    /// <summary>How many listing pages the current or last run expects; null when not known.</summary>
    public int? PagesTotal { get; private set; }

    /// <summary>How many offers the current or last run scanned; null before the first run.</summary>
    public int? OffersScanned { get; private set; }

    /// <summary>How many offers the last run saved; null when not known.</summary>
    public int? OffersSaved { get; private set; }

    /// <summary>A fresh archive key: <see cref="ArchiveKeyPrefix"/> plus 12 lowercase hex characters.</summary>
    public static string NewArchiveKey() => ArchiveKeyPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));

    /// <summary>Changes the display name only; the archive key and every fetch-status value stay. <paramref name="updatedAt"/> must be in UTC.</summary>
    public void Rename(string displayName, DateTimeOffset updatedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        if (displayName.Length > MaxDisplayNameLength)
        {
            throw new ArgumentException($"The display name is at most {MaxDisplayNameLength} characters.", nameof(displayName));
        }

        DisplayName = displayName;
        UpdatedAt = Truncate(updatedAt);
    }

    /// <summary>Points the source at the saved filter <paramref name="filterId"/>, or at none; the archive key and every fetch-status value stay.</summary>
    public void UseFilter(long? filterId, DateTimeOffset updatedAt)
    {
        FilterId = filterId;
        UpdatedAt = Truncate(updatedAt);
    }

    /// <summary>Enables or disables the source; the archive key and every fetch-status value stay. <paramref name="updatedAt"/> must be in UTC.</summary>
    public void SetEnabled(bool enabled, DateTimeOffset updatedAt)
    {
        Enabled = enabled;
        UpdatedAt = Truncate(updatedAt);
    }

    /// <summary>
    /// Replaces the kind, URL, filter, criteria or read plan: the row gets the fresh archive key <paramref name="archiveKey"/> and
    /// all four fetch-status fields and the seven run-progress fields reset to null; a pending run request stays. Archived offers under the old key are
    /// untouched. <paramref name="updatedAt"/> must be in UTC.
    /// </summary>
    public void Replace(string kind, string url, string? filter, string? criteria, string? readPlan, string archiveKey, DateTimeOffset updatedAt)
    {
        ValidateJson(criteria, nameof(criteria));
        var plan = CanonicalReadPlan(kind, readPlan);
        if (CanonicalKindOrNull(kind) is null)
        {
            throw new ArgumentException($"The kind must be one of {string.Join(", ", ManagedKinds)}.", nameof(kind));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("The URL must be an absolute http or https URI.", nameof(url));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(archiveKey);
        Kind = CanonicalKind(kind);
        Url = url;
        Filter = filter;
        Criteria = criteria;
        ReadPlan = plan;
        ArchiveKey = archiveKey;
        LastRunAt = null;
        LastStatus = null;
        OffersRead = null;
        FailureReason = null;
        RunStage = null;
        RunStartedAt = null;
        ProgressUpdatedAt = null;
        PagesScanned = null;
        PagesTotal = null;
        OffersScanned = null;
        OffersSaved = null;
        UpdatedAt = Truncate(updatedAt);
    }

    /// <summary>Throws an <see cref="ArgumentException"/> naming the invalid setting when the settings can't be stored.</summary>
    public static void ValidateSettings(string displayName, string kind, string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        if (displayName.Length > MaxDisplayNameLength)
        {
            throw new ArgumentException($"The display name is at most {MaxDisplayNameLength} characters.", nameof(displayName));
        }

        if (CanonicalKindOrNull(kind) is null)
        {
            throw new ArgumentException($"The kind must be one of {string.Join(", ", ManagedKinds)}.", nameof(kind));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("The URL must be an absolute http or https URI.", nameof(url));
        }
    }

    /// <summary>Throws an <see cref="ArgumentException"/> when <paramref name="json"/> is neither null nor valid JSON text.</summary>
    public static void ValidateJson(string? json, string paramName)
    {
        if (json is null)
        {
            return;
        }

        try
        {
            using var _ = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new ArgumentException("The value must be valid JSON.", paramName);
        }
    }

    /// <summary>
    /// The canonical JSON of <paramref name="readPlan"/> for a source of <paramref name="kind"/>: a
    /// <see cref="BoardKind"/> source needs a valid <see cref="Ingestion.ReadPlan"/>, and every other kind must have
    /// none (null). Throws an <see cref="ArgumentException"/> naming <c>readPlan</c> otherwise.
    /// </summary>
    public static string? CanonicalReadPlan(string kind, string? readPlan)
    {
        if (!string.Equals(CanonicalKindOrNull(kind), BoardKind, StringComparison.Ordinal))
        {
            return readPlan is null ? null : throw new ArgumentException("Only a Board source has a read plan.", nameof(readPlan));
        }

        if (readPlan is null)
        {
            throw new ArgumentException("A Board source needs a read plan.", nameof(readPlan));
        }

        try
        {
            return Ingestion.ReadPlan.FromJson(readPlan).ToCanonicalJson();
        }
        catch (FormatException)
        {
            throw new ArgumentException("The read plan is not a valid read plan.", nameof(readPlan));
        }
    }

    /// <summary>Whether two criteria values are the same JSON value (whitespace and key order don't count); null equals only null.</summary>
    public static bool SameJson(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        using var a = JsonDocument.Parse(left);
        using var b = JsonDocument.Parse(right);
        return JsonElement.DeepEquals(a.RootElement, b.RootElement);
    }

    /// <summary>
    /// Whether <paramref name="kind"/> names a retired kind (#365): <see cref="JustJoinItKind"/> or
    /// <see cref="NoFluffJobsKind"/>, compared case-insensitively. Rows of a retired kind stay stored but are never
    /// fetched, their run-now requests are cleared without a run and /filters sentence edits skip them. Never throws.
    /// </summary>
    public static bool IsRetiredKind(string kind) =>
        string.Equals(kind, JustJoinItKind, StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, NoFluffJobsKind, StringComparison.OrdinalIgnoreCase);

    /// <summary>The allow-list constant <paramref name="kind"/> names, compared case-insensitively.</summary>
    public static string CanonicalKind(string kind) =>
        CanonicalKindOrNull(kind) ?? throw new ArgumentException($"The kind must be one of {string.Join(", ", ManagedKinds)}.", nameof(kind));

    /// <summary>
    /// Whether <paramref name="kind"/> is an older kind (#364): RSS / Atom, justjoin.it or No Fluff Jobs, compared
    /// case-insensitively. /sources lists and removes such a row but never edits it; a new source is always a board.
    /// </summary>
    public static bool IsLegacyKind(string? kind) => CanonicalKindOrNull(kind) is RssKind or JustJoinItKind or NoFluffJobsKind;

    private static string? CanonicalKindOrNull(string? kind) =>
        ManagedKinds.FirstOrDefault(k => string.Equals(k, kind, StringComparison.OrdinalIgnoreCase));

    /// <summary>To whole microseconds in UTC, as Postgres stores it.</summary>
    private static DateTimeOffset Truncate(DateTimeOffset at)
    {
        var utc = at.ToUniversalTime();
        return utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerMicrosecond));
    }
}
