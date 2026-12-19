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
    /// <summary>The headline of the locked page.</summary>
    public const string LockedHeadline = "Your CV is not available in this environment.";

    /// <summary>One fixed message per refusal code, never parser text.</summary>
    public static readonly IReadOnlyDictionary<string, (string Short, string Alert)> Refusals = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        [CvTextExtractor.UnsupportedType] = ("Not PDF or DOCX", "Not stored: this file is not a PDF or DOCX, or its content doesn't match its extension."),
        [CvUploadEndpoint.TooLarge] = ("Over 5 MB", "Not stored: this file is over 5 MB. Export it without embedded images and try again."),
        [CvTextExtractor.Malformed] = ("Can't be opened", "Not stored: this file can't be opened. It may be damaged or incomplete; save it again and retry."),
        [CvTextExtractor.NoText] = ("No text", "Not stored: this file has no readable text. It looks like a scan or an image. Export your CV as a text PDF or DOCX and try again."),
        [CvUploadEndpoint.Timeout] = ("Took too long", "Not stored: reading this file took longer than 10 seconds. Try a simpler export."),
    };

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
        Refusal = refused is not null && Refusals.ContainsKey(refused) ? refused : null;
        Stored = Refusal is null && Current is not null && stored == "1";
        return Page();
    }

    /// <summary>The size as the card shows it: bytes, KB or MB.</summary>
    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => bytes.ToString(CultureInfo.InvariantCulture) + " bytes",
        < 1024 * 1024 => Math.Max(1, (long)Math.Round(bytes / 1024d)).ToString(CultureInfo.InvariantCulture) + " KB",
        _ => (bytes / (1024d * 1024d)).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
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
