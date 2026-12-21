using System.Globalization;
using JobRadar.Api.Auth;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Api.Cv;

/// <summary>
/// GET /cv/offers/{offerId}/versions/{uploadId}/download: one Ready tailored CV version as a PDF attachment named
/// <see cref="FileName"/>, rendered on demand from its saved approved text and never stored. Owner only (signed out
/// 401 with no Location, a non-owner to /denied). A closed private-data guard is 503 before any query. Only the
/// <c>result_text</c> of the exact (offer, upload) row in Ready status is read; any other row, a missing one, or
/// Ready text that is blank or cannot be drawn is 404 with no body. Logs carry only the outcome code.
/// </summary>
internal static partial class CvDownloadEndpoint
{
    /// <summary>The route pattern.</summary>
    public const string Pattern = "/cv/offers/{offerId:long}/versions/{uploadId:guid}/download";

    /// <summary>The generic attachment name: never the offer, the company or the uploaded file's name.</summary>
    public const string FileName = "tailored-cv.pdf";

    /// <summary>The download link of the version of offer <paramref name="offerId"/> queued from <paramref name="uploadId"/>.</summary>
    public static string Path(long offerId, Guid uploadId) =>
        string.Create(CultureInfo.InvariantCulture, $"/cv/offers/{offerId}/versions/{uploadId:D}/download");

    /// <summary>Maps the route, owner only through the fallback policy, signed out without a sign-in redirect.</summary>
    public static IEndpointConventionBuilder MapCvDownload(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet(Pattern, HandleAsync)
            .WithMetadata(new UnauthorizedWithoutRedirectAttribute());

    /// <summary>Registers the in-process PDF renderer.</summary>
    public static IServiceCollection AddCvDownload(this IServiceCollection services)
    {
        services.AddSingleton<CvPdfRenderer>();
        return services;
    }

    private static async Task<IResult> HandleAsync(
        long offerId,
        Guid uploadId,
        HttpContext context,
        PrivateDataGuard guard,
        CvPdfRenderer renderer,
        ILoggerFactory loggers)
    {
        var logger = loggers.CreateLogger(typeof(CvDownloadEndpoint).FullName ?? nameof(CvDownloadEndpoint));
        if (!guard.Evaluate().IsOpen)
        {
            return Refuse(logger, StatusCodes.Status503ServiceUnavailable, "locked");
        }

        // Resolved only now, so a locked request never builds the database context.
        var db = context.RequestServices.GetRequiredService<OfferDbContext>();
        try
        {
            guard.EnsureOpenFor(db);
        }
        catch (PrivateDataLockedException)
        {
            return Refuse(logger, StatusCodes.Status503ServiceUnavailable, "locked");
        }

        var text = await db.CvVersions.AsNoTracking()
            .Where(v => v.OfferId == offerId && v.UploadId == uploadId && v.Status == CvVersionStatus.Ready)
            .Select(v => v.ResultText)
            .FirstOrDefaultAsync(context.RequestAborted);
        if (string.IsNullOrWhiteSpace(text))
        {
            return Refuse(logger, StatusCodes.Status404NotFound, "not_ready");
        }

        byte[] pdf;
        try
        {
            pdf = renderer.Render(text);
        }
        catch (ArgumentException)
        {
            return Refuse(logger, StatusCodes.Status404NotFound, "unrenderable");
        }

        LogOutcome(logger, "downloaded");
        return Results.File(pdf, "application/pdf", FileName);
    }

    private static IResult Refuse(ILogger logger, int status, string code)
    {
        LogOutcome(logger, code);
        return Results.StatusCode(status);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "cv download {Outcome}")]
    private static partial void LogOutcome(ILogger logger, string outcome);
}
