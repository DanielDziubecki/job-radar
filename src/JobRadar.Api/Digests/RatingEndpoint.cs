using System.Globalization;
using JobRadar.Api.Auth;
using JobRadar.Core.Digest;
using Microsoft.AspNetCore.Antiforgery;

namespace JobRadar.Api.Digests;

/// <summary>
/// POST /digests/items/{id}/rating: the owner's 👍/👎 for one digest item, from the digest pages' buttons and the
/// signed link's confirmation page. Owner only (signed out 401 with no Location, a non-owner to /denied). An invalid
/// antiforgery token is 400, then the form is read: a <c>vote</c> other than up or down (any case) is 400, an unknown
/// item 404. A stored vote answers 303 to the local <c>returnUrl</c>, or to <c>/digests/{digestId}#o{position}</c>.
/// Not gated by the private-data guard. Logs one event with only the item id and the vote. A stored vote also sends
/// one best-effort Langfuse <c>user-feedback</c> score, skipped without keys or while private data is locked, that
/// never fails the rating.
/// </summary>
internal static partial class RatingEndpoint
{
    /// <summary>The route pattern.</summary>
    public const string Pattern = "/digests/items/{id:long}/rating";

    /// <summary>The log category of the rating event.</summary>
    private const string LoggerCategory = "JobRadar.Api.Digests." + nameof(RatingEndpoint);

    /// <summary>The form action for item <paramref name="digestItemId"/>.</summary>
    public static string Path(long digestItemId) => string.Create(CultureInfo.InvariantCulture, $"/digests/items/{digestItemId}/rating");

    /// <summary>Maps the route, owner only through the fallback policy, signed out without a sign-in redirect.</summary>
    public static IEndpointConventionBuilder MapRating(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost(Pattern, HandleAsync)
            .WithMetadata(new UnauthorizedWithoutRedirectAttribute())
            .DisableAntiforgery();

    private static async Task<IResult> HandleAsync(
        long id,
        HttpContext context,
        IAntiforgery antiforgery,
        ILoggerFactory loggers)
    {
        var logger = loggers.CreateLogger(LoggerCategory);
        if (!await antiforgery.IsRequestValidAsync(context))
        {
            return Results.BadRequest();
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        DigestVote? vote = form["vote"].ToString().ToUpperInvariant() switch
        {
            "UP" => DigestVote.Up,
            "DOWN" => DigestVote.Down,
            _ => null,
        };
        if (vote is null)
        {
            return Results.BadRequest();
        }

        // Resolved only now, so a refused request never builds the database context.
        var recorder = context.RequestServices.GetRequiredService<IDigestFeedbackRecorder>();
        var result = await recorder.RateAsync(id, vote.Value, context.RequestAborted);
        if (result.Outcome != DigestRatingOutcome.Rated)
        {
            return Results.NotFound();
        }

        LogRated(logger, id, vote.Value);
        var returnUrl = form["returnUrl"].ToString();
        var location = OwnerAuthentication.IsLocalUrl(returnUrl)
            ? returnUrl
            : string.Create(CultureInfo.InvariantCulture, $"/digests/{result.DigestId}#o{result.Position}");
        context.Response.Headers.Location = location;
        return Results.StatusCode(StatusCodes.Status303SeeOther);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "digest item {DigestItemId} rated {Vote}")]
    private static partial void LogRated(ILogger logger, long digestItemId, DigestVote vote);
}
