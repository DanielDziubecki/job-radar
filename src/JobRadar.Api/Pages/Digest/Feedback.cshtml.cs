using JobRadar.Api.Auth;
using JobRadar.Core.Digest;
using JobRadar.Core.PrivateData;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Pages.Digest;

/// <summary>
/// GET /digest/feedback, owner only and read-only: a 👍/👎 link from an older digest no longer records anything. A
/// valid token answers 200, a tampered or missing one 400, and a blank signing key 503. While the private-data guard
/// is closed (evaluated on every request) every link answers 503 before its token is checked. Nothing is looked up or
/// written, and the token is never shown or logged.
/// </summary>
[UnauthorizedWithoutRedirect]
public sealed class FeedbackModel(IOptions<DigestOptions> options, PrivateDataGuard guard) : PageModel
{
    /// <summary>Which page to show.</summary>
    public FeedbackOutcome Outcome { get; private set; }

    /// <summary>
    /// Verifies the token's signature only. The token is read from the query here, not bound as a handler argument:
    /// MVC logs handler arguments at Trace, and the token is a capability.
    /// </summary>
    public void OnGet()
    {
        var token = Request.Query.TryGetValue("token", out var values) && values.Count == 1 ? values[0] : null;
        var key = options.Value.LinkSigningKey;
        Outcome = string.IsNullOrWhiteSpace(key) || !guard.Evaluate().IsOpen ? FeedbackOutcome.Unavailable
            : DigestLinkToken.Verify(token, key) is null ? FeedbackOutcome.Invalid
            : FeedbackOutcome.ReadOnly;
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
    /// <summary>A valid link; nothing is recorded.</summary>
    ReadOnly,

    /// <summary>A tampered, foreign or missing token.</summary>
    Invalid,

    /// <summary>No signing key is configured, or the private-data guard is closed.</summary>
    Unavailable,
}
