using JobRadar.Api.Auth;
using JobRadar.Core.Digest;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Pages.Digest;

/// <summary>
/// GET /digest/feedback, owner only and read-only: a 👍/👎 link from a digest opens a confirmation page whose form
/// POSTs the vote to /digests/items/{id}/rating, so a link alone never writes. A valid token answers 200, a tampered
/// or missing one 400, and a blank signing key 503. The private-data guard does not apply to ratings (#67). Nothing is
/// looked up or written, and the token is never shown or logged: the page carries only the item id and the vote.
/// </summary>
[UnauthorizedWithoutRedirect]
public sealed class FeedbackModel(IOptions<DigestOptions> options) : PageModel
{
    /// <summary>Which page to show.</summary>
    public FeedbackOutcome Outcome { get; private set; }

    /// <summary>For <see cref="FeedbackOutcome.Confirm"/>, the link's digest item id and vote; otherwise null.</summary>
    public DigestLinkClaims? Claims { get; private set; }

    /// <summary>
    /// Verifies the token's signature only. The token is read from the query here, not bound as a handler argument:
    /// MVC logs handler arguments at Trace, and the token is a capability.
    /// </summary>
    public void OnGet()
    {
        var token = Request.Query.TryGetValue("token", out var values) && values.Count == 1 ? values[0] : null;
        var key = options.Value.LinkSigningKey;
        Claims = string.IsNullOrWhiteSpace(key) ? null : DigestLinkToken.Verify(token, key);
        Outcome = string.IsNullOrWhiteSpace(key) ? FeedbackOutcome.Unavailable
            : Claims is null ? FeedbackOutcome.Invalid
            : FeedbackOutcome.Confirm;
        Response.StatusCode = Outcome switch
        {
            FeedbackOutcome.Unavailable => StatusCodes.Status503ServiceUnavailable,
            FeedbackOutcome.Invalid => StatusCodes.Status400BadRequest,
            _ => StatusCodes.Status200OK,
        };
    }
}

/// <summary>The result of opening a rating link.</summary>
public enum FeedbackOutcome
{
    /// <summary>A valid link; the page asks the owner to confirm, nothing is recorded yet.</summary>
    Confirm,

    /// <summary>A tampered, foreign or missing token.</summary>
    Invalid,

    /// <summary>No signing key is configured.</summary>
    Unavailable,
}
