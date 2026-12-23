using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Llm;

namespace JobRadar.Api.Tests.Sources;

/// <summary>
/// The scripted 'Check filter' (#307): the same Check post with the <c>JobRadar-Fragment: check</c> header returns only
/// the check region, and the page carries the hooks the script (Scripts/sources-check.js) needs.
/// </summary>
public sealed partial class SourcesPageTests
{
    private const string FragmentHeader = "JobRadar-Fragment";

    [Theory]
    [InlineData("", "Board", "Write a name.")]
    [InlineData("Fictional other board", "JustJoinIt", "Add a job board by its address.")]
    [InlineData("Fictional other board", "Rss", "Add a job board by its address.")]
    public async Task AScriptedCheckWithAFieldErrorShowsTheErrorInTheFragmentWithoutCallingTheModel(string name, string website, string message)
    {
        var db = await EnglishDatabaseAsync();
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await PostFragmentCheckAsync(browser, Fields(token, name, website, PolishFilter));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var fragment = await check.Content.ReadAsStringAsync();
        AssertIsOnlyTheFragment(fragment);
        Assert.Contains("class=\"field-error\"", fragment, StringComparison.Ordinal);
        Assert.Contains($"<span>{message}</span>", WebUtility.HtmlDecode(fragment), StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"Criteria\"", fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"criteria\"", fragment, StringComparison.Ordinal);
        Assert.Empty(model.Calls);
        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task AScriptedCheckWithoutAValidAntiforgeryTokenIsRefusedWithoutAModelCall()
    {
        var db = await EnglishDatabaseAsync();
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        var missing = Fields(token, "Fictional remote", "Board", PolishFilter);
        missing.RemoveAt(0);

        using var invalid = await PostFragmentCheckAsync(browser, Fields(token + "-invalid", "Fictional remote", "Board", PolishFilter));
        using var without = await PostFragmentCheckAsync(browser, missing);

        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, without.StatusCode);
        Assert.Empty(model.Calls);
        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task AScriptedCheckFromASignedOutOrNonOwnerVisitorIsSentToSignInWithoutSourceQueries()
    {
        var db = await EnglishDatabaseAsync();
        var sql = new CountingCommandInterceptor();
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql, model: model);
        var anonymous = CreateBrowser(factory);
        var stranger = CreateBrowser(factory);
        var signIn = await GoogleSignIn.RunAsync(stranger, google, "stranger@example.test");
        using var callback = signIn.Callback;

        foreach (var browser in new[] { anonymous, stranger })
        {
            using var check = await PostFragmentCheckAsync(browser, Fields("", "Fictional unauthorized", "Board", PolishFilter));

            Assert.Equal(HttpStatusCode.Redirect, check.StatusCode);
            Assert.Equal("/signin?ReturnUrl=%2Fsources", check.Headers.Location?.OriginalString);
        }

        Assert.Equal(0, sql.Count);
        Assert.Empty(model.Calls);
    }

    [Fact]
    public async Task TheEditorCarriesTheCheckRegionTheScriptHooksAndItsLocalizedMessages()
    {
        var db = await EnglishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");

        var page = await response.Content.ReadAsStringAsync();
        var form = EditorForm(page);
        Assert.Matches("<div class=\"check-region\" id=\"check-region\" aria-live=\"polite\">", form);
        Assert.Matches("<button[^>]*formaction=\"/sources\\?handler=Check\"[^>]*data-check", form);
        var tag = EditorFormTag(page);
        Assert.Contains("data-timeout-ms=\"30000\"", tag, StringComparison.Ordinal);
        var decoded = WebUtility.HtmlDecode(tag);
        Assert.Contains("data-msg-checking=\"Checking your filter…\"", decoded, StringComparison.Ordinal);
        Assert.Contains("data-msg-failed=\"The filter could not be checked.\"", decoded, StringComparison.Ordinal);
        Assert.Contains("data-msg-timeout=\"The check took too long.\"", decoded, StringComparison.Ordinal);
        Assert.Contains("data-msg-changed=\"The text changed since the check.\"", decoded, StringComparison.Ordinal);
        Assert.Contains("JobRadar-Fragment", page, StringComparison.Ordinal);
        Assert.Contains("check-region", ScriptBlock(page), StringComparison.Ordinal);
    }

    private static Task<HttpResponseMessage> PostFragmentCheckAsync(TestBrowser browser, IEnumerable<KeyValuePair<string, string>> fields) =>
        browser.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, new Uri("/sources?handler=Check", UriKind.Relative)) { Content = new FormUrlEncodedContent(fields) },
            new Dictionary<string, string> { [FragmentHeader] = "check" });

    private static void AssertIsOnlyTheFragment(string fragment)
    {
        Assert.StartsWith("<div class=\"check-region\" id=\"check-region\"", fragment.TrimStart(), StringComparison.Ordinal);
        Assert.DoesNotContain("<html", fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("<nav", fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"board\"", fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("source-list", fragment, StringComparison.Ordinal);
    }

    private static string EditorFormTag(string page)
    {
        var tag = EditorFormTagPattern().Match(page);
        Assert.True(tag.Success, "No editor form tag.");
        return tag.Value;
    }

    private static string ScriptBlock(string page)
    {
        var script = ScriptPattern().Match(page);
        Assert.True(script.Success, "No script on the page.");
        return script.Value;
    }

    [GeneratedRegex("<form class=\"source-form\" id=\"editor\"[^>]*>")]
    private static partial Regex EditorFormTagPattern();

    [GeneratedRegex("<script>.*?</script>", RegexOptions.Singleline)]
    private static partial Regex ScriptPattern();
}
