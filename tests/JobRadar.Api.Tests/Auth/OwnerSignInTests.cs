using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Digest;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Tests.Auth;

/// <summary>
/// Single-owner Google sign-in through the app's real routes: the fallback owner policy, the OpenID Connect
/// authorization-code flow against a fake Google (loopback token endpoint), the owner check on every request,
/// antiforgery sign-out, no-store responses, forwarded headers and startup validation.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class OwnerSignInTests
{
    private const string AuthCookie = "JobRadar.Auth";
    private const string RemoteIpHeader = "X-Test-Remote-Ip";

    // ---- AC1: signed out, every non-anonymous path redirects to /signin without contacting Google -----------

    [Theory]
    [InlineData("/", "/signin?ReturnUrl=%2F")]
    [InlineData("/no-such-route", "/signin?ReturnUrl=%2Fno-such-route")]
    [InlineData("/digest", "/signin?ReturnUrl=%2Fdigest")]
    [InlineData("/digest/feedback/no-such-route", "/signin?ReturnUrl=%2Fdigest%2Ffeedback%2Fno-such-route")]
    public async Task ASignedOutRequestToAPageRedirectsToSignInWithALocalReturnUrlAndContactsNoOidcEndpoint(string path, string expected)
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));

        using var response = await browser.GetAsync(path);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expected, response.Headers.Location?.OriginalString);
        Assert.Empty(google.Requests);
    }

    [Fact]
    public async Task ASignedInOwnerGets404ForAnUnknownRoute()
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var response = await browser.GetAsync("/no-such-route");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---- AC3: the challenge is Google's authorization-code flow with PKCE; ReturnUrl stays local -------------

    [Fact]
    public async Task SignInRedirectsToTheAuthorizationEndpointForACodeWithPkceStateAndTheQueryCallback()
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));

        using var response = await browser.GetAsync("/signin?ReturnUrl=/");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.Equal(FakeGoogle.AuthorizationEndpoint, location.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal("code", query["response_type"].ToString());
        Assert.Contains("openid", query["scope"].ToString().Split(' '));
        Assert.Contains("email", query["scope"].ToString().Split(' '));
        Assert.False(string.IsNullOrEmpty(query["code_challenge"].ToString()));
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.False(string.IsNullOrEmpty(query["state"].ToString()));
        Assert.EndsWith("/signin-oidc", query["redirect_uri"].ToString(), StringComparison.Ordinal);
        Assert.NotEqual("form_post", query.TryGetValue("response_mode", out var mode) ? mode.ToString() : null);
        Assert.Empty(google.Requests);
    }

    [Theory]
    [InlineData("/signin?selectAccount=true")]
    [InlineData("/signin?selectAccount=True")]
    [InlineData("/signin?selectAccount=TRUE&ReturnUrl=/digest")]
    public async Task SignInWithSelectAccountAsksGoogleForTheAccountChooserInTheSameCodeFlowWithPkce(string path)
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));

        using var response = await browser.GetAsync(path);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location;
        Assert.NotNull(location);
        Assert.Equal(FakeGoogle.AuthorizationEndpoint, location.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal("select_account", query["prompt"].ToString());
        Assert.Equal("code", query["response_type"].ToString());
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.False(string.IsNullOrEmpty(query["code_challenge"].ToString()));
        Assert.False(string.IsNullOrEmpty(query["state"].ToString()));
        Assert.EndsWith("/signin-oidc", query["redirect_uri"].ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/signin")]
    [InlineData("/signin?ReturnUrl=/digest")]
    [InlineData("/signin?selectAccount=false")]
    [InlineData("/signin?selectAccount=nonsense")]
    [InlineData("/signin?selectAccount=")]
    [InlineData("/signin?prompt=none")]
    [InlineData("/signin?prompt=consent&selectAccount=no")]
    public async Task AnOrdinarySignInSendsNoPromptToGoogleAndNeverFails(string path)
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));

        using var response = await browser.GetAsync(path);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location;
        Assert.NotNull(location);
        Assert.Equal(FakeGoogle.AuthorizationEndpoint, location.GetLeftPart(UriPartial.Path));
        Assert.False(QueryHelpers.ParseQuery(location.Query).ContainsKey("prompt"), $"{path} sent a prompt: {location.Query}");
    }

    [Fact]
    public async Task AnOwnerSignInStartedWithALocalReturnUrlLandsThereAfterTheCallback()
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));

        var run = await GoogleSignIn.RunAsync(browser, google, SyntheticAuth.OwnerEmail, returnUrl: "/digest");
        using var callback = run.Callback;

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/digest", callback.Headers.Location?.OriginalString);
        Assert.True(browser.Cookies.ContainsKey(AuthCookie));
    }

    [Theory]
    [InlineData("https://evil.example/")]
    [InlineData("//evil.example/")]
    [InlineData("/\\evil.example/")]
    public async Task ASignInStartedWithAForeignReturnUrlNeverRedirectsOffSite(string returnUrl)
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));

        var run = await GoogleSignIn.RunAsync(browser, google, SyntheticAuth.OwnerEmail, returnUrl: returnUrl);
        using var callback = run.Callback;

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/", callback.Headers.Location?.OriginalString);
        Assert.DoesNotContain("evil.example", run.Authorization.ToString(), StringComparison.Ordinal);
    }

    // ---- AC4: the verified owner signs in through the GET callback and reaches the home page -----------------

    [Fact]
    public async Task TheVerifiedOwnerInAnotherCaseSignsInWithOneCodeExchangeAndIsSentHomeToTheLatestDigestWithASignOutForm()
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));

        var run = await GoogleSignIn.RunAsync(browser, google, "Owner@Example.TEST", emailVerified: true);
        using var callback = run.Callback;
        using var home = await browser.GetAsync("/");
        using var latest = await browser.GetAsync("/digests/latest");
        var page = await latest.Content.ReadAsStringAsync();

        var exchange = Assert.Single(google.Requests);
        Assert.Equal("POST", exchange.Method);
        Assert.Equal(run.Code, exchange.Form["code"]);
        Assert.False(string.IsNullOrEmpty(exchange.Form["code_verifier"]));
        Assert.Equal(SyntheticAuth.ClientId, exchange.Form["client_id"]);
        Assert.Equal(SyntheticAuth.ClientCredential, exchange.Form["client_secret"]);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/", callback.Headers.Location?.OriginalString);
        var authCookie = Assert.Single(browser.SetCookieHeaders, h => h.StartsWith(AuthCookie + "=", StringComparison.Ordinal));
        Assert.Contains("secure", authCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", authCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", authCookie, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
        Assert.Equal("/digests/latest", home.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.OK, latest.StatusCode);
        Assert.StartsWith("text/html", latest.Content.Headers.ContentType?.ToString(), StringComparison.Ordinal);
        // No database here, so no stored language: the page is Polish, the default (M1-T1).
        Assert.Contains("Nie opublikowano jeszcze żadnego przeglądu.", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        Assert.Contains("<form method=\"post\" action=\"/signout\">", page, StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(AntiforgeryToken(page)));
    }

    // ---- AC5: anyone else, or a failed sign-in, lands on /denied with no cookie ----------------------------

    public static TheoryData<string, bool?> RefusedAccounts => new()
    {
        { "someone.else@example.test", true },
        { SyntheticAuth.OwnerEmail, false },
        { SyntheticAuth.OwnerEmail, null },
    };

    [Theory]
    [MemberData(nameof(RefusedAccounts))]
    public async Task AnotherOrUnverifiedEmailIsRedirectedToDeniedWithNoAuthCookie(string email, bool? verified)
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));

        var run = await GoogleSignIn.RunAsync(browser, google, email, verified);
        using var callback = run.Callback;
        using var home = await browser.GetAsync("/");

        Assert.Single(google.Requests);
        AssertDenied(callback, browser);
        Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
        Assert.StartsWith("/signin", home.Headers.Location?.OriginalString, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("tampered-state")]
    [InlineData("token-endpoint-400")]
    public async Task AFailedSignInIsRedirectedToDeniedWithNoAuthCookieAndNo500(string failure)
    {
        await using var google = new FakeGoogle { FailTokenExchange = failure == "token-endpoint-400" };
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));

        var run = await GoogleSignIn.RunAsync(browser, google, SyntheticAuth.OwnerEmail, tamper: (code, state) => failure switch
        {
            "error" => $"error=access_denied&state={Uri.EscapeDataString(state)}",
            "tampered-state" => $"code={code}&state={Uri.EscapeDataString(state[..^4] + "AAAA")}",
            _ => $"code={code}&state={Uri.EscapeDataString(state)}",
        });
        using var callback = run.Callback;

        AssertDenied(callback, browser);
    }

    [Fact]
    public async Task TheDeniedPageAnswers403SayingNotAllowedWithoutASignOutForm()
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));

        using var response = await browser.GetAsync("/denied");
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var text = WebUtility.HtmlDecode(page);
        Assert.Contains("<html lang=\"pl\">", text, StringComparison.Ordinal);
        Assert.Contains("<h1>To konto nie ma tu dostępu.</h1>", text, StringComparison.Ordinal);
        Assert.Contains("<title>Brak dostępu · Job Radar</title>", text, StringComparison.Ordinal);
        Assert.Contains("Nie rozpoczęto sesji.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("not allowed", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/signout", page, StringComparison.Ordinal);
        Assert.Contains("href=\"/signin?selectAccount=true\"", page, StringComparison.Ordinal);
        Assert.Contains("<form class=\"lang\" method=\"post\" action=\"/language\"", page, StringComparison.Ordinal);
        Assert.Contains("name=\"returnUrl\" value=\"/denied\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAnonymousSwitchToEnglishOnDeniedSetsALanguageCookieForThatBrowserOnly()
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));
        using var denied = await browser.GetAsync("/denied");
        var token = AntiforgeryToken(await denied.Content.ReadAsStringAsync());

        using var switched = await browser.PostFormAsync("/language", [new("__RequestVerificationToken", token), new("language", "en"), new("returnUrl", "/denied")]);

        Assert.Equal(HttpStatusCode.SeeOther, switched.StatusCode);
        Assert.Equal("/denied", switched.Headers.Location?.OriginalString);
        var cookie = Assert.Single(browser.SetCookieHeaders, h => h.StartsWith("JobRadar.Language=", StringComparison.Ordinal));
        Assert.StartsWith("JobRadar.Language=en;", cookie, StringComparison.Ordinal);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);

        using var english = await browser.GetAsync("/denied");
        var englishPage = WebUtility.HtmlDecode(await english.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, english.StatusCode);
        Assert.Contains("<html lang=\"en\">", englishPage, StringComparison.Ordinal);
        Assert.Contains("This account is not allowed in.", englishPage, StringComparison.Ordinal);
        Assert.Contains("No session was started.", englishPage, StringComparison.Ordinal);
        Assert.Contains("value=\"en\" lang=\"en\" aria-pressed=\"true\"", englishPage, StringComparison.Ordinal);

        var other = new TestBrowser(CreateClient(factory));
        using var polish = await other.GetAsync("/denied");
        var polishPage = WebUtility.HtmlDecode(await polish.Content.ReadAsStringAsync());
        Assert.Contains("<html lang=\"pl\">", polishPage, StringComparison.Ordinal);
        Assert.Contains("To konto nie ma tu dostępu.", polishPage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryAnotherAccountFromTheDeniedPageShowsGooglesChooserAndLetsTheOwnerIn()
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));
        var refused = await GoogleSignIn.RunAsync(browser, google, "someone.else@example.test");
        using (var refusedCallback = refused.Callback)
        {
            AssertDenied(refusedCallback, browser);
        }

        using var denied = await browser.GetAsync("/denied");
        var retryHref = TryAnotherAccountHref(await denied.Content.ReadAsStringAsync());
        using var challenge = await browser.GetAsync(retryHref);
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        var authorization = challenge.Headers.Location;
        Assert.NotNull(authorization);
        var state = QueryHelpers.ParseQuery(authorization.Query)["state"].ToString();
        var code = google.Authorize(authorization, SyntheticAuth.OwnerEmail, true);
        using var callback = await browser.GetAsync($"/signin-oidc?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}");
        using var home = await browser.GetAsync("/");

        Assert.Equal("select_account", QueryHelpers.ParseQuery(authorization.Query)["prompt"].ToString());
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/", callback.Headers.Location?.OriginalString);
        Assert.True(browser.Cookies.ContainsKey(AuthCookie));
        Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
        Assert.Equal("/digests/latest", home.Headers.Location?.OriginalString);
    }

    // ---- AC6: a reloaded OwnerEmail refuses the old cookie -----------------------------------------------

    [Fact]
    public async Task AfterOwnerEmailIsReloadedTheOldOwnersCookieIsRefusedAndCleared()
    {
        await using var google = new FakeGoogle();
        var reloadable = new ReloadableSettings();
        await using var factory = CreateFactory(google, reloadable: reloadable);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        using (var before = await browser.GetAsync("/digests/latest"))
        {
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        }

        reloadable.Set(SyntheticAuth.OwnerEmailSetting, "new.owner@example.test");
        Assert.Equal("new.owner@example.test", factory.Services.GetRequiredService<IOptionsMonitor<JobRadar.Api.Auth.AuthOptions>>().CurrentValue.OwnerEmail);
        var setCookiesBefore = browser.SetCookieHeaders.Count;

        using var after = await browser.GetAsync("/");

        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
        Assert.Equal("/signin?ReturnUrl=%2F", after.Headers.Location?.OriginalString);
        Assert.Contains(browser.SetCookieHeaders.Skip(setCookiesBefore), h =>
            h.StartsWith(AuthCookie + "=;", StringComparison.Ordinal) && h.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));
        Assert.False(browser.Cookies.ContainsKey(AuthCookie));
    }

    // ---- AC7: sign-out is an antiforgery POST ------------------------------------------------------------

    [Fact]
    public async Task SignOutWithTheAntiforgeryTokenFromTheLatestDigestPageEndsTheSession()
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        using var home = await browser.GetAsync("/digests/latest");
        var token = AntiforgeryToken(await home.Content.ReadAsStringAsync());

        using var signOut = await browser.PostFormAsync("/signout", [new("__RequestVerificationToken", token)]);
        using var after = await browser.GetAsync("/");

        Assert.Equal(HttpStatusCode.Redirect, signOut.StatusCode);
        Assert.False(browser.Cookies.ContainsKey(AuthCookie));
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
        Assert.Equal("/signin?ReturnUrl=%2F", after.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task SignOutWithoutTheAntiforgeryTokenIs400AndTheSessionStillWorks()
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        using (var home = await browser.GetAsync("/digests/latest"))
        {
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        }

        using var signOut = await browser.PostFormAsync("/signout", []);
        using var after = await browser.GetAsync("/digests/latest");

        Assert.Equal(HttpStatusCode.BadRequest, signOut.StatusCode);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    [Fact]
    public async Task GetSignOutDoesNotSignOut()
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var signOut = await browser.GetAsync("/signout");
        using var after = await browser.GetAsync("/digests/latest");

        Assert.Contains(signOut.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    // ---- AC8: a missing Auth setting or an invalid proxy network stops startup, naming the setting -------

    public static TheoryData<string, string> InvalidSettings => new()
    {
        { SyntheticAuth.OwnerEmailSetting, string.Empty },
        { SyntheticAuth.OwnerEmailSetting, "   " },
        { SyntheticAuth.ClientIdSetting, string.Empty },
        { SyntheticAuth.ClientIdSetting, " " },
        { SyntheticAuth.ClientSecretSetting, string.Empty },
        { SyntheticAuth.ClientSecretSetting, "\t" },
        { SyntheticAuth.KnownNetworksSetting, "10.0.0.0/8, not-a-network-7f3a" },
        { SyntheticAuth.KnownNetworksSetting, "10.0.0.0/99" },
    };

    [Theory]
    [MemberData(nameof(InvalidSettings))]
    public async Task AMissingOrInvalidSettingStopsStartupNamingTheSettingAndNoValue(string setting, string value)
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google, new Dictionary<string, string?> { [setting] = value });

        var error = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains(setting, error.Message, StringComparison.Ordinal);
        string[] values = [SyntheticAuth.OwnerEmail, SyntheticAuth.ClientId, SyntheticAuth.ClientCredential, "not-a-network-7f3a", "10.0.0.0/99"];
        Assert.All(values, v => Assert.DoesNotContain(v, error.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AMissingAuthSectionNamesEveryRequiredSetting()
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google, new Dictionary<string, string?>
        {
            [SyntheticAuth.OwnerEmailSetting] = null,
            [SyntheticAuth.ClientIdSetting] = null,
            [SyntheticAuth.ClientSecretSetting] = null,
        });

        var error = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains(SyntheticAuth.OwnerEmailSetting, error.Message, StringComparison.Ordinal);
        Assert.Contains(SyntheticAuth.ClientIdSetting, error.Message, StringComparison.Ordinal);
        Assert.Contains(SyntheticAuth.ClientSecretSetting, error.Message, StringComparison.Ordinal);
    }

    // ---- AC10: X-Forwarded-Proto and -For only from known networks, one hop -----------------------------

    [Theory]
    // An untrusted peer: nothing is applied.
    [InlineData("10.0.0.0/8", "198.51.100.9", "203.0.113.7", "https", "http", "198.51.100.9")]
    // A trusted peer: Proto and For are applied.
    [InlineData("10.0.0.0/8", "10.1.2.3", "203.0.113.7", "https", "https", "203.0.113.7")]
    // A trusted peer whose last hop is trusted too: only that last hop is applied (ForwardLimit 1).
    [InlineData("10.0.0.0/8", "10.1.2.3", "203.0.113.7, 10.9.9.9", "http, https", "https", "10.9.9.9")]
    // An explicit list replaces the loopback default: a loopback peer outside it is ignored.
    [InlineData("10.0.0.0/8", "127.0.0.1", "203.0.113.7", "https", "http", "127.0.0.1")]
    // An empty list trusts only loopback.
    [InlineData("", "127.0.0.1", "203.0.113.7", "https", "https", "203.0.113.7")]
    [InlineData("", "10.1.2.3", "203.0.113.7", "https", "http", "10.1.2.3")]
    public async Task ForwardedHeadersAreAppliedOnlyFromKnownNetworksAndOnlyForTheLastHop(
        string knownNetworks, string peer, string forwardedFor, string forwardedProto, string expectedScheme, string expectedRemoteIp)
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(
            google,
            new Dictionary<string, string?> { [SyntheticAuth.KnownNetworksSetting] = knownNetworks },
            peer: IPAddress.Parse(peer));
        var browser = new TestBrowser(CreateClient(factory, new Uri("http://localhost")));

        using var response = await browser.GetAsync("/signin", new Dictionary<string, string>
        {
            ["X-Forwarded-Proto"] = forwardedProto,
            ["X-Forwarded-For"] = forwardedFor,
        });

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var redirectUri = new Uri(QueryHelpers.ParseQuery(response.Headers.Location!.Query)["redirect_uri"].ToString());
        Assert.Equal(expectedScheme, redirectUri.Scheme);
        Assert.Equal("/signin-oidc", redirectUri.AbsolutePath);
        Assert.Equal(expectedRemoteIp, Assert.Single(response.Headers.GetValues(RemoteIpHeader)));
    }

    // ---- AC11: no response may be cached ------------------------------------------------------------------

    [Fact]
    public async Task EveryResponseSignedOutAndSignedInCarriesCacheControlNoStore()
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(google);
        var anonymous = new TestBrowser(CreateClient(factory));
        var responses = new List<(string What, HttpResponseMessage Response)>();
        foreach (var path in new[] { "/health", "/", "/no-such-route", "/signin", "/denied", "/digest/feedback?token=x", "/signin-oidc?error=access_denied" })
        {
            responses.Add(($"signed out {path}", await anonymous.GetAsync(path)));
        }

        responses.Add(("signed out POST /digests/items/1/rating", await anonymous.PostFormAsync("/digests/items/1/rating", [new("vote", "up")])));

        var owner = new TestBrowser(CreateClient(factory));
        var run = await GoogleSignIn.RunAsync(owner, google, SyntheticAuth.OwnerEmail);
        responses.Add(("callback", run.Callback));
        foreach (var path in new[] { "/", "/digests/latest", "/digests", "/no-such-route", "/denied", "/digest/feedback?token=x", "/signout" })
        {
            responses.Add(($"signed in {path}", await owner.GetAsync(path)));
        }

        responses.Add(("signed in POST /signout without token", await owner.PostFormAsync("/signout", [])));
        responses.Add(("signed in POST /digests/items/1/rating without token", await owner.PostFormAsync("/digests/items/1/rating", [new("vote", "up")])));

        Assert.All(responses, r => Assert.True(
            r.Response.Headers.CacheControl?.ToString() == "no-store",
            $"{r.What} answered {(int)r.Response.StatusCode} with Cache-Control '{r.Response.Headers.CacheControl}'"));
        foreach (var (_, response) in responses)
        {
            response.Dispose();
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------

    private static void AssertDenied(HttpResponseMessage callback, TestBrowser browser)
    {
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/denied", callback.Headers.Location?.OriginalString);
        Assert.DoesNotContain(browser.SetCookieHeaders, h => h.StartsWith(AuthCookie + "=", StringComparison.Ordinal) && !h.StartsWith(AuthCookie + "=;", StringComparison.Ordinal));
        Assert.False(browser.Cookies.ContainsKey(AuthCookie));
    }

    private static string AntiforgeryToken(string page) =>
        AntiforgeryField().Match(page) is { Success: true } match ? WebUtility.HtmlDecode(match.Groups["value"].Value) : string.Empty;

    private static string TryAnotherAccountHref(string page) =>
        TryAnotherAccountLink().Match(page) is { Success: true } match
            ? WebUtility.HtmlDecode(match.Groups["href"].Value)
            : throw new InvalidOperationException("The denied page has no \"Try another account\" link.");

    // The page's primary action, whatever language it is in.
    [GeneratedRegex("<a class=\"btn btn-primary\" href=\"(?<href>[^\"]+)\"")]
    private static partial Regex TryAnotherAccountLink();

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory, Uri? baseAddress = null) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = baseAddress ?? new Uri("https://localhost"),
        });

    private static WebApplicationFactory<Program> CreateFactory(
        FakeGoogle google,
        IReadOnlyDictionary<string, string?>? settings = null,
        ReloadableSettings? reloadable = null,
        IPAddress? peer = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", string.Empty);
            builder.ConfigureAppConfiguration(configuration =>
            {
                configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
                if (reloadable is not null)
                {
                    configuration.Add(reloadable);
                }
            });
            builder.ConfigureTestServices(services =>
            {
                google.AttachTo(services);
                // No database here: the digest pages read an empty archive.
                services.AddScoped<IDigestReader, NoDigests>();
                if (peer is not null)
                {
                    services.AddSingleton<IStartupFilter>(new PeerAddress(peer));
                }
            });
        });

    /// <summary>Sets the socket peer before the app's pipeline, and echoes the effective remote IP in a response header.</summary>
    private sealed class PeerAddress(IPAddress peer) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = peer;
                context.Response.OnStarting(() =>
                {
                    context.Response.Headers[RemoteIpHeader] = context.Connection.RemoteIpAddress?.ToString();
                    return Task.CompletedTask;
                });
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    /// <summary>A digest reader with no digest published, so the pages render their empty state without a database.</summary>
    private sealed class NoDigests : IDigestReader
    {
        public Task<DigestView?> LatestAsync(CancellationToken cancellationToken) => Task.FromResult<DigestView?>(null);

        public Task<IReadOnlyList<DigestSummary>> ListAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<DigestSummary>>([]);

        public Task<DigestView?> FindAsync(long id, CancellationToken cancellationToken) => Task.FromResult<DigestView?>(null);
    }

    /// <summary>A configuration layer a test changes at run time, raising a reload like a changed file would.</summary>
    private sealed class ReloadableSettings : ConfigurationProvider, IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

        public new void Set(string key, string? value)
        {
            Data[key] = value;
            OnReload();
        }
    }
}
