using JobRadar.Core.Cost;
using JobRadar.Core.Database;
using JobRadar.Core.Digest;
using JobRadar.Core.Grounding;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace JobRadar.Api.Pages.Application;

/// <summary>What /offers/{id}/application shows.</summary>
public enum ApplicationPageState
{
    /// <summary>The offer and the prepare form, nothing generated yet.</summary>
    Form,

    /// <summary>The kept claims by section, each with its sources.</summary>
    Answered,

    /// <summary>The helper had nothing to cite: no claims, a link to /material.</summary>
    NotEnoughMaterial,

    /// <summary>The private-data guard is closed: no form, no claims and no chunk text.</summary>
    Locked,

    /// <summary>No approved helper allowance, or the 31-day submits reached it: no model call, no form.</summary>
    AllowanceUnavailable,
}

/// <summary>One cited source of a claim: its short label and the chunk text it rests on.</summary>
public sealed record ApplicationSource(string Label, string Text, bool IsCv, bool IsNote);

/// <summary>One kept claim with its sources, in citation order.</summary>
public sealed record ApplicationClaim(string Text, IReadOnlyList<ApplicationSource> Sources);

/// <summary>
/// GET and POST /offers/{id}/application, owner only (the fallback policy): the grounded application helper (#140)
/// for one offer. Every handler checks, in order, the private-data guard (closed: the locked page, 503 on GET, 403 on
/// POST, no query and no model call), schema readiness (not ready: 503) and then the offer (unknown: 404). GET shows
/// the form; POST runs <see cref="ApplicationHelper.GenerateAsync"/> and shows the kept claims, the removed count, or
/// the not-enough-material state. Before the call, under a transaction advisory lock, POST takes the helper allowance
/// of the newest unexpired cost approval of this environment and counts the submits of the last 31 days: with no
/// allowance, or none left, it shows the allowance-unavailable state and calls no model; otherwise it commits one
/// submit row before the call, so a failed call still counts. Nothing else is stored. Logs one content-free event per
/// POST: the status and the counts, or the refusal reason, never claim or chunk text.
/// </summary>
public sealed partial class IndexModel(
    PrivateDataGuard guard,
    SchemaReadinessHealthCheck schema,
    OfferDbContext context,
    ApplicationHelper helper,
    IStringLocalizer<IndexModel> localizer,
    IConfiguration configuration,
    IHostEnvironment hostEnvironment,
    TimeProvider timeProvider,
    ILogger<IndexModel> logger) : PageModel
{
    /// <summary>The refusal reason when no unexpired approval of this environment has a helper allowance.</summary>
    public const string NoApprovalReason = "no_approval";

    /// <summary>The refusal reason when the submits of the last 31 days reached the allowance.</summary>
    public const string AllowanceUsedUpReason = "allowance_used_up";

    /// <summary>The window the submits are counted in.</summary>
    public static readonly TimeSpan AllowanceWindow = TimeSpan.FromDays(CostProjection.DaysPerMonth);

    /// <summary>The advisory lock that serializes the count and the insert of a submit.</summary>
    private const long SubmitLockKey = 7302551840718442031;

    /// <summary>What the page shows.</summary>
    public ApplicationPageState State { get; private set; }

    /// <summary>The offer's id.</summary>
    public long OfferId { get; private set; }

    /// <summary>The offer's title.</summary>
    public string OfferTitle { get; private set; } = string.Empty;

    /// <summary>The offer's company, or the "not given" text in the request's language.</summary>
    public string Company { get; private set; } = string.Empty;

    /// <summary>The offer's salary ranges as the digest shows them, with the period word in the request's language.</summary>
    public string Salary { get; private set; } = string.Empty;

    /// <summary>True when the offer gives no company, so <see cref="Company"/> is the "not given" text.</summary>
    public bool CompanyMissing { get; private set; }

    /// <summary>The offer's URL.</summary>
    public string OfferUrl { get; private set; } = string.Empty;

    /// <summary>The kept fit-summary claims.</summary>
    public IReadOnlyList<ApplicationClaim> FitClaims { get; private set; } = [];

    /// <summary>The kept talking points.</summary>
    public IReadOnlyList<ApplicationClaim> TalkingPoints { get; private set; } = [];

    /// <summary>The kept cover-letter sentences; empty when the letter was not asked for.</summary>
    public IReadOnlyList<ApplicationClaim> CoverLetterClaims { get; private set; } = [];

    /// <summary>How many claims the grounding validator removed.</summary>
    public int RemovedCount { get; private set; }

    /// <summary>The cover-letter checkbox.</summary>
    [BindProperty]
    public bool CoverLetter { get; set; }

    /// <summary>Shows the offer and the prepare form.</summary>
    public async Task<IActionResult> OnGetAsync(long id, CancellationToken cancellationToken)
    {
        if (await RefuseAsync(StatusCodes.Status503ServiceUnavailable, cancellationToken) is { } refused)
        {
            return refused;
        }

        if (!await LoadOfferAsync(id, cancellationToken))
        {
            return NotFound();
        }

        CoverLetter = false;
        State = ApplicationPageState.Form;
        return Page();
    }

    /// <summary>Prepares a fresh answer for the offer and shows it.</summary>
    public async Task<IActionResult> OnPostAsync(long id, CancellationToken cancellationToken)
    {
        if (await RefuseAsync(StatusCodes.Status403Forbidden, cancellationToken) is { } refused)
        {
            return refused;
        }

        if (!await LoadOfferAsync(id, cancellationToken))
        {
            return NotFound();
        }

        if (await CountSubmitAsync(cancellationToken) is { } refusal)
        {
            LogAllowanceRefused(logger, refusal);
            State = ApplicationPageState.AllowanceUnavailable;
            return Page();
        }

        var result = await helper.GenerateAsync(id, CoverLetter, cancellationToken);
        var status = result.Status.ToString();
        var kept = result.FitClaims.Count + result.TalkingPoints.Count + result.CoverLetter.Count;
        LogPrepared(logger, status, CoverLetter, kept, result.RemovedCount);
        switch (result.Status)
        {
            case ApplicationHelperStatus.Locked:
                return Locked(StatusCodes.Status403Forbidden);
            case ApplicationHelperStatus.OfferNotFound:
                return NotFound();
            case ApplicationHelperStatus.NotEnoughMaterial:
                State = ApplicationPageState.NotEnoughMaterial;
                return Page();
        }

        var chunks = (result.Chunks ?? []).ToDictionary(c => c.ChunkId, StringComparer.Ordinal);
        FitClaims = Claims(result.FitClaims, chunks);
        TalkingPoints = Claims(result.TalkingPoints, chunks);
        CoverLetterClaims = CoverLetter ? Claims(result.CoverLetter, chunks) : [];
        RemovedCount = result.RemovedCount;
        State = ApplicationPageState.Answered;
        return Page();
    }

    /// <summary>The short label of a cited chunk: 'CV §n' (n from 1), or the material's 'Project: title' / 'Note: title'.</summary>
    public static string Label(RetrievedChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        return chunk.SourceLabel == MaterialRetriever.CvLabel
            ? $"CV §{(chunk.Ordinal + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            : chunk.SourceLabel;
    }

    private static List<ApplicationClaim> Claims(IReadOnlyList<GroundedClaim> claims, Dictionary<string, RetrievedChunk> chunks) =>
        claims.Select(claim => new ApplicationClaim(
                claim.Text,
                claim.CitedChunkIds
                    .Distinct(StringComparer.Ordinal)
                    .Where(chunks.ContainsKey)
                    .Select(chunkId => chunks[chunkId])
                    .Select(chunk => new ApplicationSource(
                        Label(chunk),
                        chunk.Text,
                        chunk.SourceLabel == MaterialRetriever.CvLabel,
                        chunk.SourceLabel.StartsWith(nameof(OwnerMaterialKind.Note) + ":", StringComparison.Ordinal)))
                    .ToList()))
            .ToList();

    /// <summary>
    /// Under the submit lock: the newest unexpired approval of this environment with a helper allowance, and the submits
    /// of the last 31 days. Returns the refusal reason, or null after committing one submit row.
    /// </summary>
    private async Task<string?> CountSubmitAsync(CancellationToken cancellationToken)
    {
        var environment = CostApprovals.EnvironmentOf(configuration, hostEnvironment.EnvironmentName);
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var since = now - AllowanceWindow;
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await context.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({SubmitLockKey})", cancellationToken);
        if (await CostApprovals.FindApplicationHelperAllowanceAsync(context, environment, now, cancellationToken) is not { } allowance)
        {
            return NoApprovalReason;
        }

        var used = await context.ApplicationHelperSubmits.LongCountAsync(s => s.SubmittedAt > since, cancellationToken);
        if (used >= allowance)
        {
            return AllowanceUsedUpReason;
        }

        await context.Database.ExecuteSqlAsync($"INSERT INTO application_helper_submits (submitted_at) VALUES ({now})", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return null;
    }

    private async Task<bool> LoadOfferAsync(long id, CancellationToken cancellationToken)
    {
        var offer = await context.Offers.AsNoTracking()
            .Include(o => o.SalaryRanges)
            .SingleOrDefaultAsync(o => o.Id == id, cancellationToken);
        if (offer is null)
        {
            return false;
        }

        OfferId = offer.Id;
        OfferTitle = offer.Title;
        CompanyMissing = string.IsNullOrWhiteSpace(offer.Company);
        Company = string.IsNullOrWhiteSpace(offer.Company) ? localizer["CompanyNotGiven"] : offer.Company;
        var ranges = offer.SalaryRanges.OrderBy(r => r.Position).Select(DigestSalarySnapshot.Of).ToList();
        Salary = ranges.Count == 0
            ? localizer["SalaryNotGiven"]
            : string.Join("; ", ranges.Select(r => DigestRenderer.SalaryRange(r, localizer["Period_" + r.Period.ToString()])));
        OfferUrl = offer.Url;
        return true;
    }

    /// <summary>
    /// The guard first (closed: the locked page with <paramref name="lockedStatus"/>), then schema readiness (503),
    /// then the database the context actually targets; null when the request may read the material.
    /// </summary>
    private async Task<IActionResult?> RefuseAsync(int lockedStatus, CancellationToken cancellationToken)
    {
        if (!guard.Evaluate().IsOpen)
        {
            return Locked(lockedStatus);
        }

        var ready = await schema.CheckHealthAsync(new HealthCheckContext(), cancellationToken);
        if (ready.Status != HealthStatus.Healthy)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        try
        {
            guard.EnsureOpenFor(context);
        }
        catch (PrivateDataLockedException)
        {
            return Locked(lockedStatus);
        }

        return null;
    }

    private PageResult Locked(int status)
    {
        State = ApplicationPageState.Locked;
        FitClaims = [];
        TalkingPoints = [];
        CoverLetterClaims = [];
        Response.StatusCode = status;
        return Page();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "application helper refused: {Reason}")]
    private static partial void LogAllowanceRefused(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "application prepared: status {Status}, cover letter {CoverLetter}, kept {KeptCount}, removed {RemovedCount}")]
    private static partial void LogPrepared(ILogger logger, string status, bool coverLetter, int keptCount, int removedCount);
}
