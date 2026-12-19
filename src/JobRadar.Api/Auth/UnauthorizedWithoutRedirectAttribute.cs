namespace JobRadar.Api.Auth;

/// <summary>
/// Marks an endpoint whose signed-out requests answer 401 with no Location instead of a redirect to sign-in (a link
/// opened outside a session must not start a sign-in). Only the matched endpoint counts: an unknown path below it still
/// redirects like any other route.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = false)]
internal sealed class UnauthorizedWithoutRedirectAttribute : Attribute;
