using JobRadar.Api.Auth;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Localization;

/// <summary>
/// POST /language: the header's language switch, on every page, signed in or not. An invalid antiforgery token is
/// 400, then the form is read: a <c>language</c> other than pl or en (any case) is 400. The signed-in owner's choice
/// is stored in <c>app_settings</c>; anyone else gets the <see cref="AppCulture.CookieName"/> cookie for that browser
/// only. Answers 303 to the local <c>returnUrl</c>, or to <c>/</c> for anything else.
/// </summary>
internal static class LanguageEndpoint
{
    /// <summary>The route.</summary>
    public const string Pattern = "/language";

    /// <summary>Maps the route, anonymous-allowed, with its own antiforgery check.</summary>
    public static IEndpointConventionBuilder MapLanguage(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost(Pattern, HandleAsync)
            .AllowAnonymous()
            .DisableAntiforgery();

    private static async Task<IResult> HandleAsync(HttpContext context, IAntiforgery antiforgery, IOptionsMonitor<AuthOptions> auth)
    {
        if (!await antiforgery.IsRequestValidAsync(context))
        {
            return Results.BadRequest();
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (AppSettingsStore.FromCode(form["language"].ToString()) is not { } language)
        {
            return Results.BadRequest();
        }

        if (OwnerAuthentication.IsOwner(context.User, auth.CurrentValue.OwnerEmail))
        {
            // Resolved only now, so a refused or anonymous request never builds the database context.
            var store = context.RequestServices.GetRequiredService<AppSettingsStore>();
            await store.SetLanguageAsync(language, context.RequestAborted);
        }
        else
        {
            context.Response.Cookies.Append(AppCulture.CookieName, AppSettingsStore.ToCode(language), new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Lax,
                IsEssential = true,
                MaxAge = TimeSpan.FromDays(365),
                Path = "/",
            });
        }

        var returnUrl = form["returnUrl"].ToString();
        context.Response.Headers.Location = OwnerAuthentication.IsLocalUrl(returnUrl) ? returnUrl : "/";
        return Results.StatusCode(StatusCodes.Status303SeeOther);
    }
}
