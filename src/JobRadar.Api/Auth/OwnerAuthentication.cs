using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace JobRadar.Api.Auth;

/// <summary>
/// Single-owner Google sign-in: a cookie session issued only after an OpenID Connect sign-in (authorization code with
/// PKCE, callback in the query) whose verified email equals <c>Auth:OwnerEmail</c>, re-checked on every request.
/// </summary>
internal static class OwnerAuthentication
{
    /// <summary>The anonymous route that starts a Google sign-in.</summary>
    public const string SignInPath = "/signin";

    /// <summary>The anonymous page a refused or failed sign-in lands on.</summary>
    public const string DeniedPath = "/denied";

    /// <summary>The <see cref="SignInPath"/> query flag that asks Google for its account chooser.</summary>
    public const string SelectAccountQuery = "selectAccount";

    /// <summary>The POST route that ends the session.</summary>
    public const string SignOutPath = "/signout";

    /// <summary>Google's OpenID Connect issuer.</summary>
    public const string GoogleAuthority = "https://accounts.google.com";

    /// <summary>The fallback policy every non-anonymous endpoint needs.</summary>
    public const string OwnerPolicy = "Owner";

    /// <summary>The claim the session carries: the owner's email.</summary>
    public const string EmailClaim = "email";

    /// <summary>The id_token claim that says Google verified the email.</summary>
    public const string EmailVerifiedClaim = "email_verified";

    /// <summary>The auth cookie's name.</summary>
    public const string CookieName = "JobRadar.Auth";

    /// <summary>True when <paramref name="principal"/> carries a verified email equal to <paramref name="ownerEmail"/>.</summary>
    public static bool IsOwner(ClaimsPrincipal? principal, string? ownerEmail) => OwnerEmailOf(principal, ownerEmail) is not null;

    /// <summary>
    /// The trimmed verified email of <paramref name="principal"/> when it equals <paramref name="ownerEmail"/>
    /// (trimmed, ordinal ignore-case); null for anyone else, an unverified email or a blank owner.
    /// </summary>
    public static string? OwnerEmailOf(ClaimsPrincipal? principal, string? ownerEmail)
    {
        if (principal is null || string.IsNullOrWhiteSpace(ownerEmail))
        {
            return null;
        }

        var email = principal.FindFirst(EmailClaim)?.Value?.Trim();
        var verified = principal.FindFirst(EmailVerifiedClaim)?.Value;
        return !string.IsNullOrEmpty(email)
            && string.Equals(verified, "true", StringComparison.OrdinalIgnoreCase)
            && string.Equals(email, ownerEmail.Trim(), StringComparison.OrdinalIgnoreCase)
            ? email
            : null;
    }

    /// <summary>True for a local, same-origin path such as <c>/</c> or <c>/digest</c>; false for anything that can leave the site.</summary>
    public static bool IsLocalUrl(string? url) =>
        !string.IsNullOrEmpty(url)
        && url[0] == '/'
        && (url.Length == 1 || (url[1] != '/' && url[1] != '\\'))
        && !url.Contains('\\', StringComparison.Ordinal)
        && !url.Any(char.IsControl);

    /// <summary>Registers the validated Auth and ForwardedHeaders settings, the cookie and Google schemes, the owner policy and antiforgery.</summary>
    public static IServiceCollection AddOwnerAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<AuthOptions>, AuthOptionsValidator>();
        services.AddOptions<AuthOptions>().Bind(configuration.GetSection(AuthOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ForwardedHeadersSettings>, ForwardedHeadersSettingsValidator>();
        services.AddOptions<ForwardedHeadersSettings>().Bind(configuration.GetSection(ForwardedHeadersSettings.SectionName)).ValidateOnStart();

        services.AddOptions<ForwardedHeadersOptions>().Configure<IOptions<ForwardedHeadersSettings>>((options, settings) =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            // An empty list keeps the framework's loopback defaults; an explicit list replaces them, so only the
            // configured proxy networks are trusted. An invalid list fails validation.
            var networks = ForwardedHeadersSettings.Parse(settings.Value.KnownNetworks) ?? [];
            if (networks.Count > 0)
            {
                options.KnownIPNetworks.Clear();
                options.KnownProxies.Clear();
                foreach (var network in networks)
                {
                    options.KnownIPNetworks.Add(network);
                }
            }
        });

        services.AddAuthentication(options =>
            {
                options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            })
            .AddCookie(ConfigureCookie)
            .AddOpenIdConnect();
        services.AddOptions<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme)
            .Configure<IOptions<AuthOptions>>(ConfigureGoogle);

        services.AddSingleton<IAuthorizationHandler, OwnerRequirementHandler>();
        services.AddAuthorizationBuilder()
            .AddPolicy(OwnerPolicy, policy => policy.RequireAuthenticatedUser().AddRequirements(new OwnerRequirement()))
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().AddRequirements(new OwnerRequirement()).Build());

        services.AddAntiforgery(options =>
        {
            // The /cv page script sends its token in this header; POST /profile/cv reads no form.
            options.HeaderName = "RequestVerificationToken";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
        });
        return services;
    }

    /// <summary>Validates the antiforgery token of a sign-out POST, then ends the session.</summary>
    public static async Task<IResult> SignOutAsync(HttpContext context, IAntiforgery antiforgery)
    {
        if (!await antiforgery.IsRequestValidAsync(context))
        {
            return Results.BadRequest();
        }

        await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.Redirect("/");
    }

    /// <summary>
    /// Starts a Google sign-in; only a local ReturnUrl is kept, anything else returns home. When
    /// <paramref name="selectAccount"/> is exactly "true" (any case) Google is asked for its account chooser
    /// (<c>prompt=select_account</c>); no other prompt is ever taken from the request.
    /// </summary>
    public static IResult SignIn(string? returnUrl, string? selectAccount = null)
    {
        var redirectUri = IsLocalUrl(returnUrl) ? returnUrl : "/";
        AuthenticationProperties properties = string.Equals(selectAccount, "true", StringComparison.OrdinalIgnoreCase)
            ? new OpenIdConnectChallengeProperties { RedirectUri = redirectUri, Prompt = OpenIdConnectPrompt.SelectAccount }
            : new AuthenticationProperties { RedirectUri = redirectUri };
        return Results.Challenge(properties, [OpenIdConnectDefaults.AuthenticationScheme]);
    }

    private static void ConfigureCookie(CookieAuthenticationOptions options)
    {
        options.Cookie.Name = CookieName;
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.LoginPath = SignInPath;
        options.AccessDeniedPath = DeniedPath;
        options.Events = new CookieAuthenticationEvents
        {
            OnValidatePrincipal = static async context =>
            {
                var owner = context.HttpContext.RequestServices.GetRequiredService<IOptionsMonitor<AuthOptions>>().CurrentValue.OwnerEmail;
                if (!IsOwner(context.Principal, owner))
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                }
            },
            OnRedirectToLogin = static context =>
            {
                if (context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<UnauthorizedWithoutRedirectAttribute>() is not null)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                }

                // After signing in, start at the sources or filters board, not a stale edit, rename or POST handler URL.
                var request = context.Request;
                if (request.Path.Equals("/sources") || request.Path.Equals("/filters"))
                {
                    var pathBase = request.PathBase.ToUriComponent();
                    var board = request.Path.Equals("/sources") ? "/sources" : "/filters";
                    context.Response.Redirect(pathBase + SignInPath + QueryString.Create(context.Options.ReturnUrlParameter, pathBase + board));
                }
                else
                {
                    context.Response.Redirect(LocalPart(context.RedirectUri));
                }
                return Task.CompletedTask;
            },
            OnRedirectToAccessDenied = static context =>
            {
                context.Response.Redirect(DeniedPath);
                return Task.CompletedTask;
            },
        };
    }

    private static void ConfigureGoogle(OpenIdConnectOptions options, IOptions<AuthOptions> auth)
    {
        options.Authority = GoogleAuthority;
        options.ClientId = auth.Value.Google.ClientId;
        options.ClientSecret = auth.Value.Google.ClientSecret;
        options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.ResponseMode = OpenIdConnectResponseMode.Query;
        options.UsePkce = true;
        options.Scope.Clear();
        options.Scope.Add("openid");
        options.Scope.Add("email");
        options.SaveTokens = false;
        options.GetClaimsFromUserInfoEndpoint = false;
        options.MapInboundClaims = false;
        options.DisableTelemetry = true;
        options.CorrelationCookie.SameSite = SameSiteMode.Lax;
        options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
        options.NonceCookie.SameSite = SameSiteMode.Lax;
        options.NonceCookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Events = new OpenIdConnectEvents
        {
            OnTokenValidated = static context =>
            {
                var owner = context.HttpContext.RequestServices.GetRequiredService<IOptionsMonitor<AuthOptions>>().CurrentValue.OwnerEmail;
                var email = OwnerEmailOf(context.Principal, owner);
                if (email is null)
                {
                    context.Fail("The account is not the owner.");
                    return Task.CompletedTask;
                }

                // The session carries only the verified email: no token, no subject, nothing else from Google.
                context.Principal = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(EmailClaim, email), new Claim(EmailVerifiedClaim, "true")],
                    authenticationType: "Google",
                    nameType: EmailClaim,
                    roleType: "role"));
                return Task.CompletedTask;
            },
            OnAccessDenied = static context =>
            {
                context.Response.Redirect(DeniedPath);
                context.HandleResponse();
                return Task.CompletedTask;
            },
            OnRemoteFailure = static context =>
            {
                context.Response.Redirect(DeniedPath);
                context.HandleResponse();
                return Task.CompletedTask;
            },
        };
    }

    /// <summary>The path and query of a redirect target, so redirects stay relative to the site.</summary>
    private static string LocalPart(string redirectUri) =>
        Uri.TryCreate(redirectUri, UriKind.Absolute, out var absolute) ? absolute.PathAndQuery : redirectUri;

    /// <summary>The signed-in user is the current owner.</summary>
    private sealed class OwnerRequirement : IAuthorizationRequirement;

    private sealed class OwnerRequirementHandler(IOptionsMonitor<AuthOptions> auth) : AuthorizationHandler<OwnerRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, OwnerRequirement requirement)
        {
            if (IsOwner(context.User, auth.CurrentValue.OwnerEmail))
            {
                context.Succeed(requirement);
            }

            return Task.CompletedTask;
        }
    }
}
