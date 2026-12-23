using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using JobRadar.Api.Styles;
using JobRadar.Api.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Api.Tests.Styles;

/// <summary>
/// The layout's inlined CSS: tokens.css, then base.css, then every other embedded Styles/*.css in ordinal name order,
/// each once, and a clear error when tokens.css or base.css is not embedded.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class StylesheetsTests
{
    private const string Prefix = "JobRadar.Api.Styles.";

    private static readonly string[] ShippedFiles =
        ["tokens.css", "base.css", "application.css", "ask.css", "cv.css", "digest.css", "filters.css", "material.css", "profile.css", "sources.css"];

    // ---- AC1, AC4: composition through an in-memory resource set ----------------------------------------------

    [Fact]
    public void ComposesTokensThenBaseThenTheOtherStylesheetsInOrdinalOrder()
    {
        var resources = Resources(("JobRadar.Api.Styles.sources.css", "S"), ("JobRadar.Api.Styles.base.css", "B"),
            ("JobRadar.Api.Styles.ask.css", "A"), ("JobRadar.Api.Styles.tokens.css", "T"), ("JobRadar.Api.Styles.digest.css", "D"));

        var css = Stylesheets.Compose(resources.Keys, Opener(resources));

        Assert.Equal("T\nB\nA\nD\nS", css);
    }

    [Theory]
    [InlineData("alpha", "T\nB\nX\nP")]
    [InlineData("zeta", "T\nB\nP\nX")]
    public void PicksUpANewFeatureFileOnceAfterBaseInOrdinalPosition(string name, string expected)
    {
        var resources = Resources(("JobRadar.Api.Styles.tokens.css", "T"), ("JobRadar.Api.Styles.base.css", "B"),
            ("JobRadar.Api.Styles.profile.css", "P"), ($"JobRadar.Api.Styles.{name}.css", "X"));

        var css = Stylesheets.Compose(resources.Keys, Opener(resources));

        Assert.Equal(expected, css);
    }

    [Fact]
    public void OrdersResourceNamesOrdinallySoUppercaseSortsBeforeLowercase()
    {
        var resources = Resources(("JobRadar.Api.Styles.tokens.css", "T"), ("JobRadar.Api.Styles.base.css", "B"),
            ("JobRadar.Api.Styles.ask.css", "a"), ("JobRadar.Api.Styles.Zed.css", "Z"));

        var css = Stylesheets.Compose(resources.Keys, Opener(resources));

        Assert.Equal("T\nB\nZ\na", css);
    }

    [Fact]
    public void LeavesOutResourcesOutsideTheStylesFolderOrWithoutTheCssSuffix()
    {
        var resources = Resources(("JobRadar.Api.Styles.tokens.css", "T"), ("JobRadar.Api.Styles.base.css", "B"),
            ("JobRadar.Api.Scripts.sources-board.js", "JS"), ("JobRadar.Api.Styles.notes.txt", "TXT"),
            ("JobRadar.Api.Other.extra.css", "OTHER"), ("JobRadar.Api.Styles.cv.css", "C"));

        var css = Stylesheets.Compose(resources.Keys, Opener(resources));

        Assert.Equal("T\nB\nC", css);
    }

    // ---- AC3: a missing tokens.css or base.css fails loudly ----------------------------------------------------

    [Theory]
    [InlineData("tokens.css")]
    [InlineData("base.css")]
    public void ThrowsWhenTokensOrBaseIsNotEmbedded(string missing)
    {
        var resources = Resources(("JobRadar.Api.Styles.tokens.css", "T"), ("JobRadar.Api.Styles.base.css", "B"),
            ("JobRadar.Api.Styles.cv.css", "C"));
        resources.Remove(Prefix + missing);

        var error = Assert.Throws<InvalidOperationException>(() => Stylesheets.Compose(resources.Keys, Opener(resources)));

        Assert.Equal($"The embedded stylesheet {missing} is missing.", error.Message);
    }

    [Fact]
    public void ThrowsWhenAListedResourceCannotBeOpened()
    {
        var resources = Resources(("JobRadar.Api.Styles.tokens.css", "T"), ("JobRadar.Api.Styles.base.css", "B"));
        string[] names = [.. resources.Keys, "JobRadar.Api.Styles.cv.css"];

        var error = Assert.Throws<InvalidOperationException>(() => Stylesheets.Compose(names, Opener(resources)));

        Assert.Equal("The embedded stylesheet cv.css is missing.", error.Message);
    }

    // ---- AC1, AC2: the real assembly ---------------------------------------------------------------------------

    [Fact]
    public void TheAssemblyEmbedsBaseAndTheFeatureFilesAndNoSiteCss()
    {
        var embedded = EmbeddedStylesheets();

        Assert.DoesNotContain(Prefix + "site.css", embedded);
        Assert.Equal(ShippedFiles.Order(StringComparer.Ordinal), embedded.Select(name => name[Prefix.Length..]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AllIsTheEmbeddedStylesheetsInLoadOrderEachOnce()
    {
        var expected = string.Join("\n", ShippedFiles.Select(file => ReadEmbedded(Prefix + file)));

        Assert.Equal(expected, Stylesheets.All);
    }

    // ---- AC5: the layout inlines every stylesheet, in load order ----------------------------------------------

    [Fact]
    public async Task TheLayoutStyleElementHoldsEveryStylesheetInLoadOrder()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", string.Empty);
            builder.ConfigureAppConfiguration(configuration =>
                configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(null)));
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });

        using var response = await client.GetAsync(new Uri("/denied", UriKind.Relative));
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode); // the /denied page is rendered with 403
        var style = StyleElement().Match(html);
        Assert.True(style.Success, "the page has no <style> element");
        var css = style.Groups["css"].Value;
        var at = 0;
        foreach (var file in ShippedFiles)
        {
            var text = ReadEmbedded(Prefix + file);
            var found = css.IndexOf(text, at, StringComparison.Ordinal);
            Assert.True(found >= at, $"{file} is not in the <style> element after the stylesheets before it");
            at = found + text.Length;
        }
    }

    private static Dictionary<string, string> Resources(params (string Name, string Css)[] resources) =>
        resources.ToDictionary(resource => resource.Name, resource => resource.Css, StringComparer.Ordinal);

    private static Func<string, Stream?> Opener(Dictionary<string, string> resources) =>
        name => resources.TryGetValue(name, out var css) ? new MemoryStream(Encoding.UTF8.GetBytes(css)) : null;

    private static string[] EmbeddedStylesheets() =>
        [.. typeof(Stylesheets).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(Prefix, StringComparison.Ordinal) && name.EndsWith(".css", StringComparison.Ordinal))];

    private static string ReadEmbedded(string name)
    {
        using var stream = typeof(Stylesheets).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} is not embedded");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex("<style>(?<css>.*?)</style>", RegexOptions.Singleline)]
    private static partial Regex StyleElement();
}
