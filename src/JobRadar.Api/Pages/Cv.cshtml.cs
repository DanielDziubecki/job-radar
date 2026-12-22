using System.Globalization;
using JobRadar.Api.Cv;
using JobRadar.Core.Cv;
using JobRadar.Core.Database;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace JobRadar.Api.Pages;

/// <summary>What /cv shows.</summary>
public enum CvPageState
{
    /// <summary>No CV on file.</summary>
    Empty,

    /// <summary>The current CV's card.</summary>
    OnFile,

    /// <summary>The private-data guard is closed: no CV metadata and no form.</summary>
    Locked,
}

/// <summary>
/// GET /cv, owner only (the fallback policy): the current CV's name, type, size and upload date, and the form whose
/// script posts a new file to POST /profile/cv. The guard comes first (closed: 503 and the locked page, no query), then
/// schema readiness (503). After an upload the script reloads the page with <c>?stored=1</c> or <c>?refused=code</c>,
/// which only picks the notice; the card always comes from the database.
/// </summary>
public sealed class CvModel(PrivateDataGuard guard, SchemaReadinessHealthCheck schema, OfferDbContext context) : PageModel
{
    /// <summary>
    /// The refusal codes the page explains, in the order of its facts. Each has the resource keys <c>Short.code</c>,
    /// <c>Alert.code</c> and <c>Fact.code</c> (Resources/Pages/Cv.resx); never parser text.
    /// </summary>
    public static readonly IReadOnlyList<string> RefusalCodes =
    [
        CvTextExtractor.UnsupportedType,
        CvUploadEndpoint.TooLarge,
        CvTextExtractor.Malformed,
        CvTextExtractor.NoText,
        CvUploadEndpoint.Timeout,
    ];

    /// <summary>What the page shows.</summary>
    public CvPageState State { get; private set; }

    /// <summary>The current CV, when there is one.</summary>
    public OwnerCvSummary? Current { get; private set; }

    /// <summary>True right after a stored upload.</summary>
    public bool Stored { get; private set; }

    /// <summary>The refusal code of the last upload, when it was refused.</summary>
    public string? Refusal { get; private set; }

    /// <summary>Shows the current CV, the empty card, or the locked page.</summary>
    public async Task<IActionResult> OnGetAsync(string? stored, string? refused, CancellationToken cancellationToken)
    {
        if (!guard.Evaluate().IsOpen)
        {
            return Locked();
        }

        var ready = await schema.CheckHealthAsync(new HealthCheckContext(), cancellationToken);
        if (ready.Status != HealthStatus.Healthy)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        try
        {
            Current = await OwnerCvStore.FindSummaryAsync(context, guard, cancellationToken);
        }
        catch (PrivateDataLockedException)
        {
            return Locked();
        }

        State = Current is null ? CvPageState.Empty : CvPageState.OnFile;
        Refusal = refused is not null && RefusalCodes.Contains(refused, StringComparer.Ordinal) ? refused : null;
        Stored = Refusal is null && Current is not null && stored == "1";
        return Page();
    }

    /// <summary>The size as the card shows it in <paramref name="culture"/>: whole bytes (with <paramref name="bytesUnit"/>), whole KB or MB to one decimal.</summary>
    public static string FormatSize(long bytes, CultureInfo culture, string bytesUnit) => bytes switch
    {
        < 1024 => bytes.ToString(culture) + " " + bytesUnit,
        < 1024 * 1024 => Math.Max(1, (long)Math.Round(bytes / 1024d)).ToString(culture) + " KB",
        _ => (bytes / (1024d * 1024d)).ToString("0.0", culture) + " MB",
    };

    /// <summary>The type badge: PDF or DOCX.</summary>
    public static string TypeLabel(CvContentType type) => type.ToString().ToUpperInvariant();

    private PageResult Locked()
    {
        State = CvPageState.Locked;
        Current = null;
        Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return Page();
    }
}
