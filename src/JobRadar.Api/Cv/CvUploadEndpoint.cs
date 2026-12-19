using JobRadar.Api.Auth;
using JobRadar.Core.Cv;
using JobRadar.Core.Database;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Net.Http.Headers;

namespace JobRadar.Api.Cv;

/// <summary>Admits one CV upload at a time: a second one is refused at once, never queued.</summary>
public sealed class CvUploadGate
{
    private int _busy;

    /// <summary>The held slot, or null when another upload holds it. Dispose the slot to free it.</summary>
    public IDisposable? TryEnter() => Interlocked.CompareExchange(ref _busy, 1, 0) == 0 ? new Slot(this) : null;

    private sealed class Slot(CvUploadGate gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Volatile.Write(ref gate._busy, 0);
            }
        }
    }
}

/// <summary>
/// POST /profile/cv: the owner's CV upload. Before the body is read, in order: signed out is 401 (no redirect, by the
/// owner policy); a closed private-data guard is 503; a missing, blank or invalid <c>RequestVerificationToken</c>
/// header is 400; a busy upload slot is 429; a Content-Length over <see cref="MaxRequestBytes"/> is 413. Then the one
/// file part streams into a buffer of at most <see cref="MaxFileBytes"/> (one byte more is 413), its text is read in
/// process within <see cref="ExtractionTimeout"/>, and only a successful extraction replaces the stored CV. No
/// IFormFile and no form reading, so nothing spills to disk. Logs carry only the outcome code, the type and the size.
/// </summary>
internal static partial class CvUploadEndpoint
{
    /// <summary>The route.</summary>
    public const string Path = "/profile/cv";

    /// <summary>The largest file: 5 MB.</summary>
    public const int MaxFileBytes = 5 * 1024 * 1024;

    /// <summary>The largest request: the file and 64 KB of multipart framing.</summary>
    public const long MaxRequestBytes = MaxFileBytes + 65_536L;

    /// <summary>How long the text extraction may take.</summary>
    public static readonly TimeSpan ExtractionTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The fixed code of a file over <see cref="MaxFileBytes"/>.</summary>
    public const string TooLarge = "too_large";

    /// <summary>The fixed code of an extraction that ran out of time.</summary>
    public const string Timeout = "timeout";

    /// <summary>The header the page script sends the antiforgery token in.</summary>
    public const string TokenHeader = "RequestVerificationToken";

    /// <summary>Maps the route, owner only, with a request size limit Kestrel also enforces on chunked bodies.</summary>
    public static IEndpointConventionBuilder MapCvUpload(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost(Path, HandleAsync)
            .WithMetadata(new UnauthorizedWithoutRedirectAttribute(), new RequestSizeLimitAttribute(MaxRequestBytes))
            .DisableAntiforgery();

    /// <summary>Registers the extractor and the upload gate; the clock is the host's <see cref="TimeProvider"/>.</summary>
    public static IServiceCollection AddCvUpload(this IServiceCollection services)
    {
        services.AddSingleton<ICvTextExtractor, CvTextExtractor>();
        services.AddSingleton<CvUploadGate>();
        return services;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context,
        PrivateDataGuard guard,
        IAntiforgery antiforgery,
        CvUploadGate gate,
        SchemaReadinessHealthCheck schema,
        ICvTextExtractor extractor,
        TimeProvider timeProvider,
        OfferDbContext db,
        ILoggerFactory loggers)
    {
        var logger = loggers.CreateLogger(typeof(CvUploadEndpoint).FullName!);
        var cancellationToken = context.RequestAborted;
        if (!guard.Evaluate().IsOpen)
        {
            return Refuse(logger, StatusCodes.Status503ServiceUnavailable, "locked");
        }

        // The header alone: without it the antiforgery service would fall back to reading the form, i.e. the body.
        if (string.IsNullOrWhiteSpace(context.Request.Headers[TokenHeader].ToString())
            || !await antiforgery.IsRequestValidAsync(context))
        {
            return Refuse(logger, StatusCodes.Status400BadRequest, "antiforgery");
        }

        using var slot = gate.TryEnter();
        if (slot is null)
        {
            return Refuse(logger, StatusCodes.Status429TooManyRequests, "busy");
        }

        if (context.Request.ContentLength > MaxRequestBytes)
        {
            return Refuse(logger, StatusCodes.Status413PayloadTooLarge, TooLarge);
        }

        if ((await schema.CheckHealthAsync(new HealthCheckContext(), cancellationToken)).Status != HealthStatus.Healthy)
        {
            return Refuse(logger, StatusCodes.Status503ServiceUnavailable, "schema_pending");
        }

        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var mediaType)
            || !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value is not { Length: > 0 } boundary)
        {
            return Refuse(logger, StatusCodes.Status400BadRequest, "not_multipart");
        }

        Upload? upload;
        try
        {
            upload = await ReadFileAsync(context.Request.Body, boundary, cancellationToken);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Refuse(logger, StatusCodes.Status413PayloadTooLarge, TooLarge);
        }
        catch (Exception exception) when (exception is BadHttpRequestException or InvalidDataException or IOException)
        {
            return Refuse(logger, StatusCodes.Status400BadRequest, "bad_multipart");
        }

        if (upload is null)
        {
            return Refuse(logger, StatusCodes.Status400BadRequest, "no_file");
        }

        if (upload.TooLarge)
        {
            return Refuse(logger, StatusCodes.Status413PayloadTooLarge, TooLarge);
        }

        CvExtraction extraction;
        try
        {
            // For the MVP a parse that runs out of time keeps running in the background; the request and its slot end.
            extraction = await Task.Run(() => extractor.Extract(upload.FileName, upload.Content), CancellationToken.None)
                .WaitAsync(ExtractionTimeout, timeProvider, cancellationToken);
        }
        catch (TimeoutException)
        {
            return Refused(logger, Timeout, upload.Content.Length);
        }

        if (!extraction.Succeeded)
        {
            return Refused(logger, extraction.Refusal!, upload.Content.Length);
        }

        var type = extraction.ContentType!.Value;
        var typeName = type == CvContentType.Pdf ? "Pdf" : "Docx";
        DateTimeOffset uploadedAt;
        try
        {
            uploadedAt = await OwnerCvStore.SaveAsync(db, guard, upload.Content, upload.FileName, type, extraction.Text!, timeProvider.GetUtcNow(), cancellationToken);
        }
        catch (PrivateDataLockedException)
        {
            return Refuse(logger, StatusCodes.Status503ServiceUnavailable, "locked");
        }

        LogOutcome(logger, "stored", typeName, upload.Content.Length);
        return Results.Ok(new { status = "stored", uploadedAt });
    }

    private sealed record Upload(string FileName, byte[] Content, bool TooLarge);

    /// <summary>
    /// The first file part of the multipart body: its name and bytes, copied into a buffer of at most
    /// <see cref="MaxFileBytes"/>. When the buffer is full, a one-byte probe read (never appended) tells a file of exactly
    /// the limit from a larger one, and reading stops. Null when the body has no file part.
    /// </summary>
    private static async Task<Upload?> ReadFileAsync(Stream body, string boundary, CancellationToken cancellationToken)
    {
        var reader = new MultipartReader(boundary, body);
        for (var section = await reader.ReadNextSectionAsync(cancellationToken);
             section is not null;
             section = await reader.ReadNextSectionAsync(cancellationToken))
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                || !disposition.IsFileDisposition())
            {
                continue;
            }

            var name = System.IO.Path.GetFileName(HeaderUtilities.RemoveQuotes(
                disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value ?? string.Empty);
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            var buffer = new byte[MaxFileBytes];
            var filled = 0;
            while (filled < buffer.Length)
            {
                var read = await section.Body.ReadAsync(buffer.AsMemory(filled), cancellationToken);
                if (read == 0)
                {
                    return new Upload(name, buffer.AsSpan(0, filled).ToArray(), TooLarge: false);
                }

                filled += read;
            }

            var probe = new byte[1];
            if (await section.Body.ReadAsync(probe, cancellationToken) > 0)
            {
                return new Upload(name, [], TooLarge: true);
            }

            return new Upload(name, buffer, TooLarge: false);
        }

        return null;
    }

    private static IResult Refused(ILogger logger, string code, long size)
    {
        LogOutcome(logger, code, "unknown", size);
        return Results.Json(new { reason = code }, statusCode: StatusCodes.Status422UnprocessableEntity);
    }

    private static IResult Refuse(ILogger logger, int status, string code)
    {
        LogOutcome(logger, code, "unknown", 0);
        return Results.Json(new { reason = code }, statusCode: status);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "cv upload {Outcome}, type {CvType}, size {SizeBytes}")]
    private static partial void LogOutcome(ILogger logger, string outcome, string cvType, long sizeBytes);
}
