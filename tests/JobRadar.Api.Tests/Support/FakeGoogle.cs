using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace JobRadar.Api.Tests.Support;

/// <summary>One request the fake token endpoint received: method, path, form fields and the raw body.</summary>
public sealed record TokenRequest(string Method, string Path, IReadOnlyDictionary<string, string> Form, string Body);

/// <summary>
/// Stands in for Google's OpenID Connect provider. The app gets a static configuration (no discovery) whose
/// authorization endpoint is a fake https URL and whose token endpoint is a loopback HTTP server reached through the
/// app's real backchannel transport. The token endpoint checks the client credentials and the PKCE verifier, records
/// every request, and answers with an RS256 id_token for the claims the test chose in <see cref="Authorize"/>, or 400
/// with an error body that echoes the code when <see cref="FailTokenExchange"/> is set.
/// </summary>
public sealed class FakeGoogle : IAsyncDisposable
{
    public const string Issuer = "https://accounts.google.test";
    public const string AuthorizationEndpoint = "https://accounts.google.test/o/oauth2/v2/auth";

    private readonly HttpListener _listener = new();
    private readonly Task _loop;
    private readonly RSA _rsa = RSA.Create(2048);
    private readonly RsaSecurityKey _key;
    private readonly ConcurrentQueue<TokenRequest> _requests = new();
    private readonly ConcurrentDictionary<string, Grant> _grants = new();
    private readonly ConcurrentQueue<string> _issued = new();

    public FakeGoogle(string clientId = SyntheticAuth.ClientId, string? clientCredential = null)
    {
        ClientId = clientId;
        ClientCredential = clientCredential ?? SyntheticAuth.ClientCredential;
        _key = new RsaSecurityKey(_rsa) { KeyId = $"fake-{Guid.NewGuid():N}" };
        Port = OtlpTestReceiver.FreeLoopbackPort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    public string ClientId { get; }

    public string ClientCredential { get; }

    public int Port { get; }

    public string TokenEndpoint => $"http://127.0.0.1:{Port}/token";

    /// <summary>When true, the token endpoint answers 400 with an error description that echoes the code.</summary>
    public bool FailTokenExchange { get; set; }

    /// <summary>Every request the loopback endpoint received.</summary>
    public IReadOnlyCollection<TokenRequest> Requests => _requests.ToArray();

    /// <summary>Every id_token and access token the endpoint issued.</summary>
    public IReadOnlyCollection<string> IssuedTokens => _issued.ToArray();

    /// <summary>
    /// What Google does between the authorization redirect and the callback: reads the nonce and PKCE challenge from
    /// <paramref name="authorizationRequest"/> and returns a fresh code that redeems for an id_token with
    /// <paramref name="email"/> and <paramref name="emailVerified"/> (omitted when null).
    /// </summary>
    public string Authorize(Uri authorizationRequest, string email, bool? emailVerified)
    {
        ArgumentNullException.ThrowIfNull(authorizationRequest);
        var query = QueryHelpers.ParseQuery(authorizationRequest.Query);
        var code = $"code-{Guid.NewGuid():N}";
        _grants[code] = new Grant(
            query["nonce"].ToString(),
            query["code_challenge"].ToString(),
            query["redirect_uri"].ToString(),
            email,
            emailVerified);
        return code;
    }

    /// <summary>Points the app's Google scheme at this fake: a static configuration, the real backchannel transport.</summary>
    public void AttachTo(IServiceCollection services)
    {
        var configuration = new OpenIdConnectConfiguration
        {
            Issuer = Issuer,
            AuthorizationEndpoint = AuthorizationEndpoint,
            TokenEndpoint = TokenEndpoint,
        };
        configuration.SigningKeys.Add(_key);
        services.Configure<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>(
            OpenIdConnectDefaults.AuthenticationScheme,
            options => options.Configuration = configuration);
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        try
        {
            await _loop;
        }
        catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException)
        {
        }

        _listener.Close();
        _rsa.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            var form = QueryHelpers.ParseQuery(body).ToDictionary(p => p.Key, p => p.Value.ToString(), StringComparer.Ordinal);
            _requests.Enqueue(new TokenRequest(context.Request.HttpMethod, context.Request.Url?.AbsolutePath ?? string.Empty, form, body));
            var (status, json) = Answer(context.Request.HttpMethod, context.Request.Url?.AbsolutePath, form);
            var bytes = Encoding.UTF8.GetBytes(json);
            context.Response.StatusCode = (int)status;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }
    }

    private (HttpStatusCode Status, string Json) Answer(string method, string? path, Dictionary<string, string> form)
    {
        var code = form.GetValueOrDefault("code") ?? string.Empty;
        if (method != "POST" || path != "/token")
        {
            return (HttpStatusCode.NotFound, "{}");
        }

        if (FailTokenExchange)
        {
            return (HttpStatusCode.BadRequest, JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["error"] = "invalid_grant",
                ["error_description"] = $"Bad code {code}",
            }));
        }

        if (form.GetValueOrDefault("grant_type") != "authorization_code"
            || form.GetValueOrDefault("client_id") != ClientId
            || form.GetValueOrDefault("client_secret") != ClientCredential
            || !_grants.TryRemove(code, out var grant)
            || form.GetValueOrDefault("redirect_uri") != grant.RedirectUri
            || Challenge(form.GetValueOrDefault("code_verifier")) != grant.CodeChallenge)
        {
            return (HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");
        }

        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, object>
        {
            ["sub"] = $"sub-{Guid.NewGuid():N}",
            ["email"] = grant.Email,
            ["nonce"] = grant.Nonce,
        };
        if (grant.EmailVerified is { } verified)
        {
            claims["email_verified"] = verified;
        }

        var idToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = ClientId,
            Claims = claims,
            IssuedAt = now,
            NotBefore = now.AddMinutes(-1),
            Expires = now.AddMinutes(10),
            SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.RsaSha256),
        });
        var accessToken = $"access-{Guid.NewGuid():N}";
        _issued.Enqueue(idToken);
        _issued.Enqueue(accessToken);
        return (HttpStatusCode.OK, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["access_token"] = accessToken,
            ["id_token"] = idToken,
            ["token_type"] = "Bearer",
            ["expires_in"] = 3600,
        }));
    }

    private static string Challenge(string? verifier) =>
        verifier is null ? string.Empty : Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private sealed record Grant(string Nonce, string CodeChallenge, string RedirectUri, string Email, bool? EmailVerified);
}

/// <summary>
/// A browser over an <see cref="HttpClient"/> that follows no redirects and keeps cookies itself (so Secure cookies
/// work over plain-HTTP test servers too), recording every Set-Cookie header it received.
/// </summary>
public sealed class TestBrowser(HttpClient client)
{
    private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);
    private readonly List<string> _setCookies = [];

    public HttpClient Client => client;

    /// <summary>The cookies the browser holds now.</summary>
    public IReadOnlyDictionary<string, string> Cookies => _cookies;

    /// <summary>Every Set-Cookie header received so far, in order.</summary>
    public IReadOnlyList<string> SetCookieHeaders => _setCookies;

    public Task<HttpResponseMessage> GetAsync(string pathAndQuery, IReadOnlyDictionary<string, string>? headers = null) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, new Uri(pathAndQuery, UriKind.RelativeOrAbsolute)), headers);

    public Task<HttpResponseMessage> PostFormAsync(string path, IEnumerable<KeyValuePair<string, string>> fields) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = new FormUrlEncodedContent(fields) });

    /// <summary>Forgets the cookie named <paramref name="name"/>.</summary>
    public void Forget(string name) => _cookies.Remove(name);

    /// <summary>Holds <paramref name="name"/>=<paramref name="value"/>, e.g. a cookie copied from another browser.</summary>
    public void Hold(string name, string value) => _cookies[name] = value;

    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_cookies.Count > 0)
        {
            request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}")));
        }

        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        var response = await client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            foreach (var header in values)
            {
                _setCookies.Add(header);
                var pair = header.Split(';', 2)[0];
                var eq = pair.IndexOf('=', StringComparison.Ordinal);
                var name = pair[..eq].Trim();
                var value = pair[(eq + 1)..].Trim();
                var expired = header.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase);
                if (expired || value.Length == 0)
                {
                    _cookies.Remove(name);
                }
                else
                {
                    _cookies[name] = value;
                }
            }
        }

        return response;
    }
}

/// <summary>Drives a Google sign-in the way a browser and Google do, through the app's real routes.</summary>
public static class GoogleSignIn
{
    /// <summary>What one sign-in did: the challenge redirect, the code and state sent back, and the callback's response.</summary>
    public sealed record Run(Uri Authorization, string Code, string State, HttpResponseMessage Callback);

    /// <summary>
    /// GET /signin, "Google" authorizes <paramref name="email"/>, then GET /signin-oidc?code=…&amp;state=… with the
    /// correlation and nonce cookies. <paramref name="tamper"/> may change the callback query (state, error).
    /// </summary>
    public static async Task<Run> RunAsync(
        TestBrowser browser,
        FakeGoogle google,
        string email,
        bool? emailVerified = true,
        string returnUrl = "/",
        Func<string, string, string>? tamper = null)
    {
        ArgumentNullException.ThrowIfNull(browser);
        ArgumentNullException.ThrowIfNull(google);
        using var challenge = await browser.GetAsync($"/signin?ReturnUrl={Uri.EscapeDataString(returnUrl)}");
        if (challenge.StatusCode != HttpStatusCode.Redirect || challenge.Headers.Location is not { IsAbsoluteUri: true } authorization)
        {
            throw new InvalidOperationException($"GET /signin answered {(int)challenge.StatusCode} without an absolute redirect.");
        }

        var state = QueryHelpers.ParseQuery(authorization.Query)["state"].ToString();
        var code = google.Authorize(authorization, email, emailVerified);
        var query = $"code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}";
        if (tamper is not null)
        {
            query = tamper(code, state);
        }

        var callback = await browser.GetAsync($"/signin-oidc?{query}");
        return new Run(authorization, code, state, callback);
    }

    /// <summary>Signs the owner in and fails unless the callback set the auth cookie.</summary>
    public static async Task SignInOwnerAsync(TestBrowser browser, FakeGoogle google, string email = SyntheticAuth.OwnerEmail)
    {
        var run = await RunAsync(browser, google, email);
        run.Callback.Dispose();
        if (!browser.Cookies.ContainsKey("JobRadar.Auth"))
        {
            throw new InvalidOperationException($"the owner sign-in set no auth cookie (callback {(int)run.Callback.StatusCode} to {run.Callback.Headers.Location})");
        }
    }
}
