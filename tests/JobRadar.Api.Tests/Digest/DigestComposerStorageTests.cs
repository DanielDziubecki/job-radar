using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Digest;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace JobRadar.Api.Tests.Digest;

/// <summary>The digest composer against a real Postgres database, a fictional profile file and synthetic scores.</summary>
public sealed partial class DigestComposerStorageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>, IDisposable
{
    private const string Source = "fixture";
    private const string BaseUrl = "https://feedback.example.test/digest/feedback";
    private const string EmptyMessage = "No new offers match your profile today.";

    // Synthetic signing material, built at run time from parts; never a real one.
    private static readonly string Signer = string.Concat(Enumerable.Repeat("synthetic-digest-signing-", 2)) + Guid.NewGuid().ToString("N");

    private readonly string _directory = Directory.CreateTempSubdirectory("jobradar-digest-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // ---- AC1: top MaxOffers in score order, ties by lowest offers.id ---------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheDigestListsTheTopMaxOffersByScoreAndBreaksATieAtTheCutoffByTheLowerOfferId()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        // Scores deliberately out of id order; the two 70s tie for 5th place.
        int[] scores = [40, 70, 95, 10, 88, 70, 60, 91, 30, 79, 20, 50];
        var offers = new List<Seeded>();
        for (var i = 0; i < scores.Length; i++)
        {
            var offer = await SeedAsync(db, $"offer-{i:00}");
            await ScoreAsync(db, offer, profile.Version, scores[i]);
            offers.Add(offer);
        }

        await using var services = BuildServices(db, profile, maxOffers: 5);

        var digest = await services.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None);

        long[] expected = [offers[2].OfferId, offers[7].OfferId, offers[4].OfferId, offers[9].OfferId, offers[1].OfferId];
        Assert.True(offers[1].OfferId < offers[5].OfferId);
        Assert.Equal(expected, digest.Items.Select(i => i.OfferId));
        Assert.Equal([95, 91, 88, 79, 70], digest.Items.Select(i => i.Score));
        Assert.Equal([1, 2, 3, 4, 5], digest.Items.Select(i => i.Position));
        Assert.DoesNotContain(offers[5].Title, digest.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain(offers[5].Title, digest.TextBody, StringComparison.Ordinal);
        var titles = expected.Select(id => offers.Single(o => o.OfferId == id).Title).ToList();
        Assert.Equal(titles, HtmlOffers(digest.HtmlBody).Select(o => o.Title));
        Assert.Equal(titles, TextOffers(digest.TextBody).Select(o => o.Title));
    }

    // ---- AC2: only qualifying canonical offers -----------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnlyCanonicalOffersWithASucceededCurrentScoreForThisProfileVersionAreListed()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var group = Guid.NewGuid();
        var canonical = await SeedAsync(db, "canonical", group: group);
        var duplicate = await SeedAsync(db, "duplicate", group: group);
        var ungrouped = await SeedAsync(db, "ungrouped", setGroup: false);
        var failed = await SeedAsync(db, "failed");
        var stale = await SeedAsync(db, "stale");
        var otherVersion = await SeedAsync(db, "other-version");
        await ScoreAsync(db, canonical, profile.Version, 50);
        await ScoreAsync(db, duplicate, profile.Version, 99);
        await ScoreAsync(db, ungrouped, profile.Version, 99);
        await ScoreAsync(db, failed, profile.Version, null);
        await ScoreAsync(db, stale, profile.Version, 99, contentHash: new string('e', 64));
        await ScoreAsync(db, otherVersion, new string('b', 64), 99);
        await using var services = BuildServices(db, profile);

        var digest = await services.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None);

        Assert.True(canonical.OfferId < duplicate.OfferId);
        Assert.Equal([canonical.OfferId], digest.Items.Select(i => i.OfferId));
        foreach (var excluded in new[] { duplicate, ungrouped, failed, stale, otherVersion })
        {
            Assert.DoesNotContain(excluded.Title, digest.HtmlBody, StringComparison.Ordinal);
            Assert.DoesNotContain(excluded.Title, digest.TextBody, StringComparison.Ordinal);
        }
    }

    // ---- M1-T4 AC10: a Rejected row never qualifies ---------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferWithARejectedRowForTheCurrentProfileVersionAndContentIsNotListed()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var rejected = await SeedAsync(db, "rejected");
        var scored = await SeedAsync(db, "scored");
        await RejectAsync(db, rejected, profile.Version);
        await ScoreAsync(db, scored, profile.Version, 60);
        await using var services = BuildServices(db, profile);

        var digest = await services.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal([scored.OfferId], digest.Items.Select(i => i.OfferId));
        Assert.DoesNotContain(rejected.Title, digest.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain(rejected.Title, digest.TextBody, StringComparison.Ordinal);
    }

    // ---- M1-T3 AC9: a Cut row never qualifies ---------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferWithACutRowForTheCurrentProfileVersionAndContentIsNotListedOrPreviewed()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var cut = await SeedAsync(db, "cut");
        var scored = await SeedAsync(db, "scored");
        await CutAsync(db, cut, profile.Version);
        await ScoreAsync(db, scored, profile.Version, 60);
        await using var services = BuildServices(db, profile);
        var composer = services.GetRequiredService<IDigestComposer>();

        var preview = await composer.PreviewAsync(profile.Snapshot, batch: null, CancellationToken.None);
        var digest = await composer.ComposeAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal([scored.OfferId], preview);
        Assert.Equal([scored.OfferId], digest.Items.Select(i => i.OfferId));
        Assert.DoesNotContain(cut.Title, digest.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain(cut.Title, digest.TextBody, StringComparison.Ordinal);
    }

    // ---- AC3: nothing shown before, per dedup group -----------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferShownInAnEarlierDigestIsNotListedAgainWhileANewOneIs()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var shown = await SeedAsync(db, "x");
        await ScoreAsync(db, shown, profile.Version, 90);
        await using var services = BuildServices(db, profile);
        var composer = services.GetRequiredService<IDigestComposer>();
        var first = await composer.ComposeAsync(profile.Snapshot, CancellationToken.None);
        Assert.Equal([shown.OfferId], first.Items.Select(i => i.OfferId));
        var unrelated = await SeedAsync(db, "u");
        await ScoreAsync(db, unrelated, profile.Version, 40);

        var second = await composer.ComposeAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal([unrelated.OfferId], second.Items.Select(i => i.OfferId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AfterAMergeTheNewCanonicalMemberOfAGroupAlreadyShownIsNotListed()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var y = await SeedAsync(db, "y", setGroup: false);
        var group = Guid.NewGuid();
        var x = await SeedAsync(db, "x", group: group);
        await ScoreAsync(db, y, profile.Version, 95);
        await ScoreAsync(db, x, profile.Version, 80);
        await using var services = BuildServices(db, profile);
        var composer = services.GetRequiredService<IDigestComposer>();
        var first = await composer.ComposeAsync(profile.Snapshot, CancellationToken.None);
        Assert.Equal([x.OfferId], first.Items.Select(i => i.OfferId));
        await SetGroupAsync(db, y, group);
        var unrelated = await SeedAsync(db, "u");
        await ScoreAsync(db, unrelated, profile.Version, 40);

        var second = await composer.ComposeAsync(profile.Snapshot, CancellationToken.None);

        Assert.True(y.OfferId < x.OfferId);
        Assert.Equal([unrelated.OfferId], second.Items.Select(i => i.OfferId));
        Assert.DoesNotContain(y.Title, second.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain(x.Title, second.HtmlBody, StringComparison.Ordinal);
    }

    // ---- M1-T12 AC3, AC4: a shown group's repost is not republished; an undated new offer is -----------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARepostJoiningAPublishedOffersGroupIsNotListedWhileANewOfferWithNoPostedDateIs()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var group = Guid.NewGuid();
        var shown = await SeedAsync(db, "shown", group: group);
        await ScoreAsync(db, shown, profile.Version, 80);
        await using var services = BuildServices(db, profile);
        var composer = services.GetRequiredService<IDigestComposer>();
        var first = await composer.ComposeAsync(profile.Snapshot, CancellationToken.None);
        Assert.Equal([shown.OfferId], first.Items.Select(i => i.OfferId));
        var repost = await SeedAsync(db, "repost", group: group);
        await ScoreAsync(db, repost, profile.Version, 99);
        var undated = await SeedAsync(db, "undated");
        await ScoreAsync(db, undated, profile.Version, 40);

        var second = await composer.ComposeAsync(profile.Snapshot, CancellationToken.None);

        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Null((await context.Offers.AsNoTracking().SingleAsync(o => o.Id == undated.OfferId)).PostedDate);
        Assert.Equal([undated.OfferId], second.Items.Select(i => i.OfferId));
        Assert.DoesNotContain(repost.Title, second.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain(shown.Title, second.HtmlBody, StringComparison.Ordinal);
    }

    // ---- M1-T12 AC5: scores of a run whose digest was never published stay eligible ------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OffersScoredForADigestThatFailedBeforeItsCommitAreListedByTheNextCompose()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedAsync(db, "unpublished");
        await ScoreAsync(db, offer, profile.Version, 80);
        await using (var failing = BuildServices(db, profile, interceptor: new FailingCommitInterceptor()))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => failing.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None));
        }

        await using var services = BuildServices(db, profile);

        var next = await services.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal([offer.OfferId], next.Items.Select(i => i.OfferId));
    }

    // ---- AC4: every field and both links per offer -----------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EachOfferShowsItsFieldsAndAThumbsUpAndAThumbsDownLinkToTheFeedbackUrl()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var paid = await SeedAsync(
            db,
            "paid",
            company: "Acme Synthetic",
            salaries: [new SalaryRange("B2B", 180.125m, 220.4999m, "PLN", SalaryPeriod.Hour), new SalaryRange("UoP", 15000m, null, "PLN", SalaryPeriod.Month)]);
        var bare = await SeedAsync(db, "bare", company: null);
        await ScoreAsync(db, paid, profile.Version, 80, "Strong fit for retrieval work.", ["LangGraph", "Python"]);
        await ScoreAsync(db, bare, profile.Version, 60, "Partial fit.", []);
        await using var services = BuildServices(db, profile);

        var digest = await services.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None);

        var html = HtmlOffers(digest.HtmlBody);
        var text = TextOffers(digest.TextBody);
        var expectedPaid = new RenderedOffer(
            paid.Title, "Acme Synthetic", "B2B 180.125–220.4999 PLN/hour; UoP 15000+ PLN/month", paid.Url,
            "Strong fit for retrieval work.", "Missing: LangGraph, Python", null, null);
        var expectedBare = new RenderedOffer(bare.Title, "Company not given", "Salary not given", bare.Url, "Partial fit.", "Missing: nothing", null, null);
        Assert.Equal([expectedPaid, expectedBare], html.Select(o => o with { UpLink = null, DownLink = null, OfferHref = null }));
        Assert.Equal([expectedPaid, expectedBare], text.Select(o => o with { UpLink = null, DownLink = null }));
        Assert.Equal([paid.Url, bare.Url], html.Select(o => o.OfferHref));
        foreach (var rendered in html.Concat(text))
        {
            Assert.Matches(TokenLink(), Present(rendered.UpLink));
            Assert.Matches(TokenLink(), Present(rendered.DownLink));
        }

        Assert.Equal(html.Select(o => (o.UpLink, o.DownLink)), text.Select(o => (o.UpLink, o.DownLink)));
    }

    // ---- AC5: tokens are unique and verify to their own item and vote ----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EveryTokenInTwoDigestsIsDistinctAndVerifiesToItsOwnDigestItemAndVote()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var a = await SeedAsync(db, "a");
        var b = await SeedAsync(db, "b");
        await ScoreAsync(db, a, profile.Version, 80);
        await ScoreAsync(db, b, profile.Version, 70);
        await using var services = BuildServices(db, profile);
        var composer = services.GetRequiredService<IDigestComposer>();
        var first = await composer.ComposeAsync(profile.Snapshot, CancellationToken.None);
        var c = await SeedAsync(db, "c");
        var d = await SeedAsync(db, "d");
        await ScoreAsync(db, c, profile.Version, 90);
        await ScoreAsync(db, d, profile.Version, 50);

        var second = await composer.ComposeAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal([a.OfferId, b.OfferId], first.Items.Select(i => i.OfferId));
        Assert.Equal([c.OfferId, d.OfferId], second.Items.Select(i => i.OfferId));
        var tokens = new List<string>();
        foreach (var digest in new[] { first, second })
        {
            var rendered = HtmlOffers(digest.HtmlBody);
            Assert.Equal(digest.Items.Count, rendered.Count);
            for (var i = 0; i < rendered.Count; i++)
            {
                var up = Token(Present(rendered[i].UpLink));
                var down = Token(Present(rendered[i].DownLink));
                Assert.Equal(new DigestLinkClaims(digest.Items[i].DigestItemId, DigestVote.Up), DigestLinkToken.Verify(up, Signer));
                Assert.Equal(new DigestLinkClaims(digest.Items[i].DigestItemId, DigestVote.Down), DigestLinkToken.Verify(down, Signer));
                tokens.Add(up);
                tokens.Add(down);
            }
        }

        Assert.Equal(8, tokens.Count);
        Assert.Equal(tokens.Count, tokens.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(4, first.Items.Concat(second.Items).Select(i => i.DigestItemId).Distinct().Count());
    }

    // ---- AC7: an empty digest says so and is still recorded ----------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnEmptyDatabaseGivesAnEmptyDigestThatSaysSoWithNoLinksAndIsRecorded()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        await using var services = BuildServices(db, profile);

        var digest = await services.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None);

        AssertEmptyDigest(digest);
        Assert.Equal([$"{digest.DigestId} 0 {profile.Version}"], await DigestRowsAsync(db));
        Assert.Empty(await DigestItemRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WhenEveryQualifyingOfferWasShownBeforeTheNextDigestIsEmptyAndRecorded()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var shown = await SeedAsync(db, "shown");
        await ScoreAsync(db, shown, profile.Version, 80);
        await using var services = BuildServices(db, profile);
        var composer = services.GetRequiredService<IDigestComposer>();
        var first = await composer.ComposeAsync(profile.Snapshot, CancellationToken.None);

        var second = await composer.ComposeAsync(profile.Snapshot, CancellationToken.None);

        Assert.Single(first.Items);
        AssertEmptyDigest(second);
        Assert.Equal(
            [$"{first.DigestId} 1 {profile.Version}", $"{second.DigestId} 0 {profile.Version}"],
            await DigestRowsAsync(db));
        Assert.Single(await DigestItemRowsAsync(db));
    }

    // ---- #245: each item records the marks of its own source's criteria and check --------------------------

    private static async Task<string> SeedSourceAsync(string connectionString, string? criteria)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var source = new OfferSource("Synthetic source", OfferSource.NewArchiveKey(), OfferSource.JustJoinItKind, "https://justjoin.example.test/", null, true, DateTimeOffset.UtcNow, criteria);
        context.OfferSources.Add(source);
        await context.SaveChangesAsync();
        return source.ArchiveKey;
    }

    private static async Task CheckAsync(string connectionString, Seeded offer, CriteriaCheckOutcome outcome, string? verdicts)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        context.OfferCriteriaChecks.Add(new OfferCriteriaCheck(offer.RawOfferId, offer.ContentHash, outcome, verdicts, null, null, DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
    }

    private static async Task<string?> StoredMarksAsync(string connectionString, long offerId)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await context.DigestItems.Where(i => i.OfferId == offerId).Select(i => i.CriteriaMarks).SingleAsync();
    }

    private static void AssertMarks(string[] expected, string? stored)
    {
        Assert.NotNull(stored);
        Assert.Equal(expected, System.Text.Json.JsonSerializer.Deserialize<string[]>(stored));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EachItemRecordsTheMarksOfItsOwnSourcesCriteriaAndCheck()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var criteria = new JobRadar.Core.Ingestion.SourceCriteria(
        [
            new JobRadar.Core.Ingestion.SourceCriterion("c1", JobRadar.Core.Ingestion.SourceCriterionKind.Contract, "B2B"),
            new JobRadar.Core.Ingestion.SourceCriterion(
                "c2", JobRadar.Core.Ingestion.SourceCriterionKind.SalaryFloor, "at least 100 PLN/h", new JobRadar.Core.Ingestion.SalaryFloor(100m, "PLN", SalaryPeriod.Hour)),
        ]).ToJson();
        var withCriteria = await SeedSourceAsync(db, criteria);
        var withoutCriteria = await SeedSourceAsync(db, null);
        static SalaryRange Hourly() => new("B2B", 150m, 150m, "PLN", SalaryPeriod.Hour);
        var meets = await SeedAsync(db, "meets", salaries: [Hourly()], source: withCriteria);
        var unclear = await SeedAsync(db, "unclear", salaries: [Hourly()], source: withCriteria);
        var notChecked = await SeedAsync(db, "not-checked", salaries: [Hourly()], source: withCriteria);
        var noCheckRow = await SeedAsync(db, "no-check-row", source: withCriteria);
        var plain = await SeedAsync(db, "plain", salaries: [Hourly()], source: withoutCriteria);
        var configured = await SeedAsync(db, "configured", salaries: [Hourly()]);
        await CheckAsync(db, meets, CriteriaCheckOutcome.Checked, """[{"criterion": "c1", "verdict": "meets", "probability": 0.9}]""");
        await CheckAsync(db, unclear, CriteriaCheckOutcome.Checked, """[{"criterion": "c1", "verdict": "unclear", "probability": 0.5}]""");
        await CheckAsync(db, notChecked, CriteriaCheckOutcome.NotChecked, null);
        await CheckAsync(db, plain, CriteriaCheckOutcome.Checked, """[{"criterion": "c1", "verdict": "unclear", "probability": 0.5}]""");
        foreach (var offer in new[] { meets, unclear, notChecked, noCheckRow, plain, configured })
        {
            await ScoreAsync(db, offer, profile.Version, 70);
        }

        await using var services = BuildServices(db, profile, maxOffers: 10);

        var digest = await services.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal(6, digest.Items.Count);
        AssertMarks([], await StoredMarksAsync(db, meets.OfferId));
        AssertMarks(["uncertain: B2B"], await StoredMarksAsync(db, unclear.OfferId));
        AssertMarks(["not checked"], await StoredMarksAsync(db, notChecked.OfferId));
        AssertMarks(["not checked"], await StoredMarksAsync(db, noCheckRow.OfferId));
        AssertMarks([], await StoredMarksAsync(db, plain.OfferId));
        AssertMarks([], await StoredMarksAsync(db, configured.OfferId));
    }

    // ---- AC8: the stored rows ---------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OneDigestRowAndOneItemRowPerListedOfferAreStoredInTheResultsOrder()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var low = await SeedAsync(db, "low");
        var high = await SeedAsync(db, "high");
        var mid = await SeedAsync(db, "mid");
        await ScoreAsync(db, low, profile.Version, 30);
        await ScoreAsync(db, high, profile.Version, 90);
        await ScoreAsync(db, mid, profile.Version, 60);
        await using var services = BuildServices(db, profile);
        var before = DateTimeOffset.UtcNow;

        var digest = await services.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None);

        var after = DateTimeOffset.UtcNow;
        Assert.Equal([$"{digest.DigestId} 3 {profile.Version}"], await DigestRowsAsync(db));
        Assert.Equal(
            digest.Items.Select(i => $"{i.DigestItemId} {digest.DigestId} {i.OfferId} {i.Position} {i.Score}"),
            await DigestItemRowsAsync(db));
        Assert.Equal(
            [$"{high.OfferId} 1 90", $"{mid.OfferId} 2 60", $"{low.OfferId} 3 30"],
            digest.Items.Select(i => $"{i.OfferId} {i.Position} {i.Score}"));
        await using var context = PostgresContainerFixture.NewContext(db);
        var stored = await context.Digests.AsNoTracking().SingleAsync();
        Assert.Equal(TimeSpan.Zero, stored.ComposedAt.Offset);
        Assert.InRange(stored.ComposedAt, before.AddSeconds(-1), after.AddSeconds(1));
        Assert.Equal(digest.ComposedAt, stored.ComposedAt);
    }

    // ---- AC9: hostile values are encoded in HTML and verbatim in text --------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MarkupInOfferFieldsIsEncodedInHtmlAndVerbatimInText()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        const string title = "<script>alert(1)</script> Engineer \"quoted\" & co";
        const string company = "\"><script>alert(2)</script> & Sons";
        const string reason = "Fits <b>well</b> & \"truly\" <script>alert(3)</script>";
        const string gap = "<img src=x onerror=alert(4)>";
        const string contract = "<script>B2B</script>\"&";
        const string queryUrl = "https://example.test/o?a=1&b=\"x\"";
        const string scriptUrl = "javascript:alert(1)";
        var hostile = await SeedAsync(
            db, "hostile", title: title, company: company, url: queryUrl,
            salaries: [new SalaryRange(contract, 100m, 120m, "PLN", SalaryPeriod.Hour)]);
        var scripted = await SeedAsync(db, "scripted", url: scriptUrl);
        await ScoreAsync(db, hostile, profile.Version, 90, reason, [gap, "Python"]);
        await ScoreAsync(db, scripted, profile.Version, 80);
        await using var services = BuildServices(db, profile);

        var digest = await services.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None);

        var html = digest.HtmlBody;
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<b>", html, StringComparison.OrdinalIgnoreCase);
        // With the renderer's own tags removed, no raw markup character is left: nothing broke out of text or an attribute.
        var dynamicText = StripKnownMarkup(html);
        Assert.DoesNotContain('<', dynamicText);
        Assert.DoesNotContain('>', dynamicText);
        Assert.DoesNotContain('"', dynamicText);
        var rendered = HtmlOffers(html);
        Assert.Equal(2, rendered.Count);
        var first = rendered[0];
        Assert.Equal(title, first.Title);
        Assert.Equal(company, first.Company);
        Assert.Equal($"{contract} 100–120 PLN/hour", first.Salary);
        Assert.Equal(queryUrl, first.Url);
        Assert.Equal(queryUrl, first.OfferHref);
        Assert.Equal(reason, first.Reason);
        Assert.Equal($"Missing: {gap}, Python", first.Gaps);
        var second = rendered[1];
        Assert.Equal(scriptUrl, second.Url);
        Assert.Null(second.OfferHref);
        Assert.Contains($"<p class=\"url\">{WebUtility.HtmlEncode(scriptUrl)}</p>", html, StringComparison.Ordinal);
        Assert.DoesNotContain(AllHrefs(html), href => href.Contains("javascript", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(5, AllHrefs(html).Count);

        var text = TextOffers(digest.TextBody);
        Assert.Equal(
            (title, company, $"{contract} 100–120 PLN/hour", queryUrl, reason, $"Missing: {gap}, Python"),
            (text[0].Title, text[0].Company, text[0].Salary, text[0].Url, text[0].Reason, text[0].Gaps));
        Assert.Equal(scriptUrl, text[1].Url);
    }

    // ---- #65 AC5: blank link settings still compose, record snapshots and render no feedback href --------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("Digest:LinkSigningKey")]
    [InlineData("Digest:FeedbackBaseUrl")]
    [InlineData("both")]
    public async Task ABlankLinkSettingStillComposesAndRecordsTheDigestWithSnapshotsButNoFeedbackHref(string blank)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedAsync(db, "ready");
        await ScoreAsync(db, offer, profile.Version, 80, "Fits the platform work.", ["Rust"]);
        await using var services = BuildServices(
            db,
            profile,
            signer: blank is "Digest:LinkSigningKey" or "both" ? "" : Signer,
            baseUrl: blank is "Digest:FeedbackBaseUrl" or "both" ? " " : BaseUrl);

        var digest = await services.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal([offer.OfferId], digest.Items.Select(i => i.OfferId));
        Assert.Equal([$"{digest.DigestId} 1 {profile.Version}"], await DigestRowsAsync(db));
        Assert.Equal([$"{offer.Title}|Fits the platform work.|{{Rust}}"], await SnapshotTextAsync(db));
        Assert.Equal([offer.Url], AllHrefs(digest.HtmlBody));
        Assert.DoesNotContain("token=", digest.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("token=", digest.TextBody, StringComparison.Ordinal);
        Assert.DoesNotContain("👍", digest.TextBody, StringComparison.Ordinal);
        Assert.Contains("Fits the platform work.", digest.TextBody, StringComparison.Ordinal);
    }

    // ---- #65 AC2: each item stores its snapshot in the digest's transaction ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EachItemStoresTheOffersTitleCompanyUrlOrderedExactSalariesAndTheScoresReasonAndGaps()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var paid = await SeedAsync(
            db,
            "paid",
            company: "Acme Synthetic",
            salaries: [new SalaryRange("B2B", 180.125m, 220.4999m, "PLN", SalaryPeriod.Hour), new SalaryRange("UoP", 15000m, null, "EUR", SalaryPeriod.Month)]);
        var bare = await SeedAsync(db, "bare", company: null);
        await ScoreAsync(db, paid, profile.Version, 80, "Strong fit for retrieval work.", ["LangGraph", "Python"]);
        await ScoreAsync(db, bare, profile.Version, 60, "Partial fit.", []);
        await using var services = BuildServices(db, profile);

        var digest = await services.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal([paid.OfferId, bare.OfferId], digest.Items.Select(i => i.OfferId));
        var rows = await QueryAsync(db, connection => new NpgsqlCommand(
            """
            SELECT title || '|' || coalesce(company, '<null>') || '|' || url || '|' || salary_ranges::text || '|' || reason || '|' || gaps::text
            FROM digest_items ORDER BY position
            """,
            connection));
        Assert.Equal(
            [
                $"{paid.Title}|Acme Synthetic|{paid.Url}|"
                    + """[{"max": 220.4999, "min": 180.125, "period": "Hour", "currency": "PLN", "contractType": "B2B"}, {"max": null, "min": 15000, "period": "Month", "currency": "EUR", "contractType": "UoP"}]"""
                    + "|Strong fit for retrieval work.|{LangGraph,Python}",
                $"{bare.Title}|<null>|{bare.Url}|[]|Partial fit.|{{}}",
            ],
            rows);
        var types = await QueryAsync(db, connection => new NpgsqlCommand(
            "SELECT jsonb_typeof(r->'min') || ' ' || jsonb_typeof(r->'max') FROM digest_items i, jsonb_array_elements(i.salary_ranges) r ORDER BY i.position",
            connection));
        Assert.Equal(["number number", "number null"], types);
    }

    // ---- #65 AC3: a failure before the commit leaves neither the digest nor its items -------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFailureAfterTheRowsAreSavedButBeforeTheCommitLeavesNoDigestAndNoItem()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedAsync(db, "ready");
        await ScoreAsync(db, offer, profile.Version, 80);
        var commit = new FailingCommitInterceptor();
        await using var services = BuildServices(db, profile, interceptor: commit);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => services.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None));

        Assert.True(commit.SawSavedItems, "the commit was attempted before the digest_items rows were written");
        await using var fresh = PostgresContainerFixture.NewContext(db);
        Assert.Equal(0, await fresh.Digests.CountAsync());
        Assert.Equal(0, await fresh.DigestItems.CountAsync());
    }

    // ---- #63 AC5: a closed private-data guard stops a direct call before any profile or database access ----

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheGuardClosedADirectComposeThrowsTheLockWithItsReasonAndTouchesNoProfileOrDatabase()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedAsync(db, "ready");
        await ScoreAsync(db, offer, profile.Version, 80);
        var commands = new CountingCommandInterceptor();
        await using var services = BuildServices(db, profile, open: false, interceptor: commands);

        var error = await Assert.ThrowsAsync<PrivateDataLockedException>(
            () => services.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None));

        Assert.Equal(PrivateDataLockReason.Production, error.Reason);
        Assert.Equal(0, commands.Count);
        Assert.Empty(await DigestRowsAsync(db));
        Assert.Empty(await DigestItemRowsAsync(db));
    }

    // ---- #63 review: local Development is bound to the database the composer's context actually uses ----

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InLocalDevelopmentAComposerContextOnANonLocalDatabaseIsRefusedBeforeAnyCommand()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedAsync(db, "ready");
        await ScoreAsync(db, offer, profile.Version, 80);
        // The guard reads a local target, while the context the composer resolves targets a remote one (TEST-NET).
        var remote = new NpgsqlConnectionStringBuilder(db) { Host = "192.0.2.10", Timeout = 1 }.ConnectionString;
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobRadar"] = "Host=localhost;Database=jobradar",
            ["Digest:LinkSigningKey"] = Signer,
            ["Digest:FeedbackBaseUrl"] = BaseUrl,
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var opened = new CountingConnectionInterceptor();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders());
        services.AddDbContext<OfferDbContext>(options => options.UseNpgsql(remote).AddInterceptors(opened));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new NamedHostEnvironment(Environments.Development));
        services.AddSingleton<IEnvironmentVariableReader>(new FixedEnvironmentVariables());
        services.AddJobRadarDigest(configuration);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        Assert.Equal(PrivateDataMode.LocalDevelopment, provider.GetRequiredService<PrivateDataGuard>().Evaluate().Mode);

        var error = await Assert.ThrowsAsync<PrivateDataLockedException>(
            () => provider.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None));

        Assert.Equal(PrivateDataLockReason.ConflictingSignals, error.Reason);
        Assert.Equal(0, opened.OpeningsTo("192.0.2.10"));
        Assert.Empty(await DigestRowsAsync(db));
    }

    // ---- AC12: logs carry only ids and counts ---------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LogsCarryTheDigestIdAndCountsButNoTokenKeyOfferTextReasonOrProfileText()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var reasonSentinel = $"reason-sentinel-{Guid.NewGuid():N}";
        var gapSentinel = $"gap-sentinel-{Guid.NewGuid():N}";
        var a = await SeedAsync(db, "a");
        var b = await SeedAsync(db, "b");
        await ScoreAsync(db, a, profile.Version, 80, $"Fits. {reasonSentinel}", [gapSentinel]);
        await ScoreAsync(db, b, profile.Version, 70);
        var logs = new CollectingLoggerProvider();
        await using var services = BuildServices(db, profile, logs: logs);

        var digest = await services.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None);

        var entries = logs.Entries.Where(e => e.Category.StartsWith("JobRadar", StringComparison.Ordinal)).ToList();
        var entry = Assert.Single(entries);
        // Exactly the digest id and the count, apart from the message template the logging framework adds.
        Assert.Equal(
            ["DigestId", "OfferCount"],
            entry.State.Where(p => p.Key != "{OriginalFormat}").Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Contains(entry.State, p => p.Key == "DigestId" && Equals(p.Value, digest.DigestId));
        Assert.Contains(entry.State, p => p.Key == "OfferCount" && Equals(p.Value, 2));
        Assert.DoesNotContain(profile.Version, entry.Message, StringComparison.Ordinal);
        var tokens = HtmlOffers(digest.HtmlBody).SelectMany(o => new[] { Token(Present(o.UpLink)), Token(Present(o.DownLink)) }).ToList();
        var forbidden = tokens
            .Concat([Signer, a.Title, b.Title, a.Url, reasonSentinel, gapSentinel, profile.Sentinel])
            .Concat(profile.NonBlankLines)
            .ToList();
        foreach (var text in logs.Entries.SelectMany(e => e.AllText()))
        {
            foreach (var value in forbidden)
            {
                Assert.DoesNotContain(value, text, StringComparison.Ordinal);
            }
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------------

    private sealed record TestProfile(string Path, string Version, string Sentinel, IReadOnlyList<string> NonBlankLines, ProfileSnapshot Snapshot);

    private sealed record Seeded(long OfferId, long RawOfferId, string Title, string Url, string ContentHash);

    /// <summary>One offer as a body shows it; the links and the offer anchor's href are null when absent.</summary>
    private sealed record RenderedOffer(
        string Title, string Company, string Salary, string Url, string Reason, string Gaps, string? UpLink, string? DownLink)
    {
        public string? OfferHref { get; init; }
    }

    [GeneratedRegex("^https://feedback\\.example\\.test/digest/feedback\\?token=[A-Za-z0-9_-]+$")]
    private static partial Regex TokenLink();

    [GeneratedRegex("<a href=\"([^\"]*)\">([^<]*)</a>")]
    private static partial Regex Anchor();

    [GeneratedRegex("<(h2|p) class=\"([a-z]+)\">(.*?)</(h2|p)>", RegexOptions.Singleline)]
    private static partial Regex Field();

    private static void AssertEmptyDigest(ComposedDigest digest)
    {
        Assert.Empty(digest.Items);
        Assert.Contains(EmptyMessage, digest.HtmlBody, StringComparison.Ordinal);
        Assert.Contains(EmptyMessage, digest.TextBody, StringComparison.Ordinal);
        Assert.DoesNotContain("token=", digest.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("token=", digest.TextBody, StringComparison.Ordinal);
        Assert.DoesNotContain(BaseUrl, digest.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain(BaseUrl, digest.TextBody, StringComparison.Ordinal);
        Assert.Empty(AllHrefs(digest.HtmlBody));
    }

    /// <summary>A link the parser found; fails the test when it is missing.</summary>
    private static string Present(string? link)
    {
        Assert.NotNull(link);
        return link;
    }

    private static string Token(string link) => link[(BaseUrl + "?token=").Length..];

    private static List<string> AllHrefs(string html) =>
        Anchor().Matches(html).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).ToList();

    /// <summary>The HTML body with the markup the renderer itself writes removed, so only dynamic text is left.</summary>
    private static string StripKnownMarkup(string html) => Regex.Replace(html, "<[a-z0-9]+( [a-z]+=\"[^\"<>]*\")*>|</[a-z0-9]+>|<!DOCTYPE html>", string.Empty);

    /// <summary>Parses each offer of the HTML body: decoded field texts, the offer anchor's href and the two feedback hrefs.</summary>
    private static List<RenderedOffer> HtmlOffers(string html)
    {
        var blocks = html.Split("<li class=\"offer\">")[1..];
        return blocks.Select(block =>
        {
            block = block[..block.IndexOf("</li>", StringComparison.Ordinal)];
            var fields = Field().Matches(block).ToDictionary(m => m.Groups[2].Value, m => m.Groups[3].Value);
            var urlAnchors = Anchor().Matches(fields["url"]);
            var feedback = Anchor().Matches(fields["feedback"]);
            Assert.Equal(2, feedback.Count);
            Assert.Equal("👍", feedback[0].Groups[2].Value);
            Assert.Equal("👎", feedback[1].Groups[2].Value);
            var urlText = urlAnchors.Count == 1 ? urlAnchors[0].Groups[2].Value : fields["url"];
            return new RenderedOffer(
                WebUtility.HtmlDecode(fields["title"]),
                WebUtility.HtmlDecode(fields["company"]),
                WebUtility.HtmlDecode(fields["salary"]),
                WebUtility.HtmlDecode(urlText),
                WebUtility.HtmlDecode(fields["reason"]),
                WebUtility.HtmlDecode(fields["gaps"]),
                WebUtility.HtmlDecode(feedback[0].Groups[1].Value),
                WebUtility.HtmlDecode(feedback[1].Groups[1].Value))
            {
                OfferHref = urlAnchors.Count == 1 ? WebUtility.HtmlDecode(urlAnchors[0].Groups[1].Value) : null,
            };
        }).ToList();
    }

    /// <summary>Parses each offer of the plain-text body: a numbered title line, then six indented lines and the two links.</summary>
    private static List<RenderedOffer> TextOffers(string text)
    {
        var blocks = text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)[1..];
        return blocks.Select((block, index) =>
        {
            var lines = block.Split('\n');
            Assert.Equal(8, lines.Length);
            var prefix = $"{index + 1}. ";
            Assert.StartsWith(prefix, lines[0], StringComparison.Ordinal);
            string Line(int i, string start = "   ")
            {
                Assert.StartsWith(start, lines[i], StringComparison.Ordinal);
                return lines[i][start.Length..];
            }

            return new RenderedOffer(
                lines[0][prefix.Length..], Line(1), Line(2), Line(3), Line(4), Line(5), Line(6, "   👍 "), Line(7, "   👎 "));
        }).ToList();
    }

    /// <summary>Writes a fictional profile with a unique sentinel to a new temp file; the version is the SHA-256 of its bytes.</summary>
    private TestProfile WriteProfile()
    {
        var sentinel = $"profile-sentinel-{Guid.NewGuid():N}";
        var text = $"""
            ## CV summary
            Wilhelmina Quarry (fictional) catalogues imaginary lighthouses. {sentinel}

            ## Must-haves
            - Ranking work on large text collections

            ## Deal-breakers
            - skill: COBOL

            ## Preferences
            - Small teams

            """;
        var bytes = Encoding.UTF8.GetBytes(text);
        var path = Path.Combine(_directory, $"profile-{Guid.NewGuid():N}.md");
        File.WriteAllBytes(path, bytes);
        var version = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return new TestProfile(path, version, sentinel, lines, ProfileSnapshot.FromFile(ProfileParser.Parse(text), version));
    }

    private static ServiceProvider BuildServices(
        string connectionString,
        TestProfile profile,
        int? maxOffers = null,
        string? signer = null,
        string? baseUrl = null,
        CollectingLoggerProvider? logs = null,
        bool open = true,
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null)
    {
        var settings = PrivateDataTestSettings.Open();
        settings["Digest:LinkSigningKey"] = signer ?? Signer;
        settings["Digest:FeedbackBaseUrl"] = baseUrl ?? BaseUrl;
        if (maxOffers is { } max)
        {
            settings["Digest:MaxOffers"] = max.ToString(CultureInfo.InvariantCulture);
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(logs ?? new CollectingLoggerProvider()).SetMinimumLevel(LogLevel.Trace));
        services.AddDbContext<OfferDbContext>(options =>
        {
            options.UseNpgsql(connectionString);
            if (interceptor is not null)
            {
                options.AddInterceptors(interceptor);
            }
        });
        services.AddSingleton(TimeProvider.System);
        // What a host supplies, and the substituted process environment: staging opens the guard, production keeps it closed.
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new NamedHostEnvironment(Environments.Production));
        services.AddSingleton<IEnvironmentVariableReader>(open ? FixedEnvironmentVariables.Staging() : FixedEnvironmentVariables.Production());
        services.AddJobRadarDigest(configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>
    /// Seeds a raw offer, its extracted offer (in its own dedup group unless told otherwise) and a Succeeded
    /// extraction for the raw offer's current content hash, as the ranking storage tests do.
    /// </summary>
    private static async Task<Seeded> SeedAsync(
        string connectionString,
        string label,
        Guid? group = null,
        bool setGroup = true,
        string? title = null,
        string? company = "Acme Synthetic",
        string? url = null,
        SalaryRange[]? salaries = null,
        string source = Source)
    {
        var externalId = $"{label}-{Guid.NewGuid():N}";
        var payload = $$"""{ "externalId": "{{externalId}}", "content": "Made-up offer for tests." }""";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        title ??= $"Synthetic Engineer {label} {Guid.NewGuid():N}";
        url ??= $"https://example.test/offers/{externalId}";
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var raw = new RawOffer(source, externalId, DateTimeOffset.UtcNow, payload, hash);
        await new RawOfferStore(context).SaveAsync(raw, CancellationToken.None);
        var offer = new Offer(title, url, raw.Id)
        {
            Company = company,
            ContractTypes = ["B2B"],
            RequiredSkills = ["C#"],
            SalaryRanges = salaries ?? [],
            DedupGroupId = setGroup ? group ?? Guid.NewGuid() : null,
        };
        context.Offers.Add(offer);
        context.OfferExtractions.Add(new OfferExtraction(raw.Id, hash, ExtractionStatus.Succeeded, 1, null, 0.001m, DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
        return new Seeded(offer.Id, raw.Id, title, url, hash);
    }

    /// <summary>Stores a score row; a null score stores a Failed row. The content hash defaults to the raw offer's current one.</summary>
    private static async Task ScoreAsync(
        string connectionString, Seeded offer, string profileVersion, int? score, string reason = "Fits.", string[]? gaps = null, string? contentHash = null)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        context.OfferScores.Add(score is { } value
            ? new OfferScore(offer.OfferId, profileVersion, contentHash ?? offer.ContentHash, ScoreStatus.Succeeded, value, reason, gaps ?? [], 1, null, 0.001m, DateTimeOffset.UtcNow)
            : new OfferScore(offer.OfferId, profileVersion, contentHash ?? offer.ContentHash, ScoreStatus.Failed, null, null, null, 2, "answer_not_json", 0.002m, DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
    }

    /// <summary>Stores a Rejected row for the offer's current content, as the cascade's screening does.</summary>
    private static async Task RejectAsync(string connectionString, Seeded offer, string profileVersion)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        context.OfferScores.Add(new OfferScore(offer.OfferId, profileVersion, offer.ContentHash, ScoreStatus.Rejected, null, null, null, 1, null, 0.0001m, DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
    }

    /// <summary>Stores a Cut row for the offer's current content, as the vector prefilter does.</summary>
    private static async Task CutAsync(string connectionString, Seeded offer, string profileVersion)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        context.OfferScores.Add(new OfferScore(offer.OfferId, profileVersion, offer.ContentHash, ScoreStatus.Cut, null, null, null, 0, null, null, DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
    }

    private static async Task SetGroupAsync(string connectionString, Seeded offer, Guid group)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var stored = await context.Offers.SingleAsync(o => o.Id == offer.OfferId);
        stored.DedupGroupId = group;
        await context.SaveChangesAsync();
    }

    private static Task<List<string>> DigestRowsAsync(string connectionString) => QueryAsync(
        connectionString,
        connection => new NpgsqlCommand("SELECT id || ' ' || offer_count || ' ' || profile_version FROM digests ORDER BY id", connection));

    private static Task<List<string>> DigestItemRowsAsync(string connectionString) => QueryAsync(
        connectionString,
        connection => new NpgsqlCommand(
            "SELECT id || ' ' || digest_id || ' ' || offer_id || ' ' || position || ' ' || score FROM digest_items ORDER BY digest_id, position",
            connection));

    private static Task<List<string>> SnapshotTextAsync(string connectionString) => QueryAsync(
        connectionString,
        connection => new NpgsqlCommand("SELECT title || '|' || reason || '|' || gaps::text FROM digest_items ORDER BY digest_id, position", connection));

    /// <summary>
    /// Throws when the composer's transaction is about to commit, after checking (on the same connection, inside the
    /// transaction) that its digest_items rows were already written.
    /// </summary>
    private sealed class FailingCommitInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public bool SawSavedItems { get; private set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> TransactionCommittingAsync(
            System.Data.Common.DbTransaction transaction,
            Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            var connection = transaction.Connection ?? throw new InvalidOperationException("The transaction has no connection.");
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT count(*) FROM digest_items WHERE title IS NOT NULL";
            SawSavedItems = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0;
            throw new InvalidOperationException("Synthetic failure before the commit.");
        }
    }

    private static async Task<List<string>> QueryAsync(string connectionString, Func<NpgsqlConnection, NpgsqlCommand> createCommand)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = createCommand(connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}
