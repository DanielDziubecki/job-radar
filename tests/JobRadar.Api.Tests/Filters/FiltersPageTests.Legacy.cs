using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Filters;

/// <summary>#365: a sentence edit on /filters skips a legacy JustJoinIt row that uses the filter; removal stays refused.</summary>
public sealed partial class FiltersPageTests
{
    [Fact]
    public async Task CheckingANewSentenceListsOnlyTheBoardRowWhileTheUsedByListStillShowsTheLegacyRow()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        await SeedSourceAsync(db, "Fictional legacy JJIT", id, OfferSource.JustJoinItKind);
        await SeedSourceAsync(db, "Fictional board", id, OfferSource.BoardKind);
        var before = await SourceRowsAsync(db);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: EditModel());
        var browser = await SignInAsync(factory, google);

        using var list = await browser.GetAsync("/filters");
        var used = Assert.Single(FilterEntries().Matches(await list.Content.ReadAsStringAsync()).Select(m => WebUtility.HtmlDecode(m.Value)),
            e => e.Contains(">Fictional remote B2B</h3>", StringComparison.Ordinal));
        var token = await EditTokenAsync(browser, id);
        using var check = await browser.PostFormAsync("/filters?handler=CheckSentence", CheckFields(token, id, NewSentence));
        var confirm = WebUtility.HtmlDecode(ConfirmForm(await check.Content.ReadAsStringAsync()));

        Assert.Contains("<li>Fictional legacy JJIT</li>", used, StringComparison.Ordinal);
        Assert.Contains("<li>Fictional board</li>", used, StringComparison.Ordinal);
        Assert.Contains("This change reaches <em>1 source</em>", confirm, StringComparison.Ordinal);
        Assert.Contains("<span class=\"reach-name\">Fictional board</span>", confirm, StringComparison.Ordinal);
        Assert.DoesNotContain("Fictional legacy JJIT", confirm, StringComparison.Ordinal);
        Assert.Equal(RemoteSentence, Assert.Single(await FiltersAsync(db)).Filter.Sentence);
        Assert.Equal(Snapshot(before), Snapshot(await SourceRowsAsync(db)));
    }

    [Fact]
    public async Task ConfirmingANewSentenceUpdatesOnlyTheBoardRowAndLeavesTheLegacyRowAndTheFilterCannotBeRemoved()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        var legacy = await SeedSourceAsync(db, "Fictional legacy JJIT", id, OfferSource.JustJoinItKind);
        var board = await SeedSourceAsync(db, "Fictional board", id, OfferSource.BoardKind);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var runAt = new DateTimeOffset(2026, 12, 20, 6, 0, 0, TimeSpan.Zero);
            foreach (var source in await store.ListAsync(default))
            {
                await store.RecordFetchResultAsync(source.ArchiveKey, new(runAt, OfferSourceFetchStatus.Succeeded, 12, null), default);
            }
        }

        var before = await SourceRowsAsync(db);
        var usesBefore = await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter);
        var model = EditModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var (token, criteria) = await CheckAsync(browser, id, NewSentence);

        // AC8: only the Board row gets the new sentence; the legacy row is not touched and costs nothing.
        using var response = await browser.PostFormAsync("/filters?handler=ConfirmSentence", ConfirmFields(token, id, NewSentence, NewSentence, criteria));
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("New sentence saved in the filter and in 1 source.", page, StringComparison.Ordinal);
        var applied = Regex.Match(page, "<ul class=\"applied\".*?</ul>", RegexOptions.Singleline).Value;
        Assert.Contains("Fictional board", applied, StringComparison.Ordinal);
        Assert.DoesNotContain("Fictional legacy JJIT", applied, StringComparison.Ordinal);
        Assert.Equal(0, BoardFieldCalls(model));
        Assert.Equal(usesBefore + 1, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
        var filter = Assert.Single(await FiltersAsync(db));
        Assert.Equal(NewSentence, filter.Filter.Sentence);
        Assert.Equal(Confirmed, SourceCriteria.FromJson(filter.Filter.Criteria));
        var after = await SourceRowsAsync(db);
        Assert.Equal(Snapshot(before.Where(s => s.Id == legacy)), Snapshot(after.Where(s => s.Id == legacy)));
        var boardBefore = before.Single(s => s.Id == board);
        var boardAfter = after.Single(s => s.Id == board);
        Assert.Equal((NewSentence, id), (boardAfter.Filter, boardAfter.FilterId));
        Assert.Equal(Confirmed, SourceCriteria.FromJson(boardAfter.Criteria!));
        Assert.NotEqual(boardBefore.ArchiveKey, boardAfter.ArchiveKey);
        Assert.Null(boardAfter.LastRunAt);

        // AC9: the legacy row still uses the filter, so removing it is refused and names that row.
        var deleteToken = await DeleteTokenAsync(browser);
        using var refused = await browser.PostFormAsync("/filters?handler=Delete", IdFields(deleteToken, id));
        var refusal = WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        var notice = Regex.Match(refusal, "<div class=\"notice notice-stop\" role=\"alert\">.*?</ul>", RegexOptions.Singleline).Value;
        Assert.Contains("Fictional remote B2B wasn't removed.", notice, StringComparison.Ordinal);
        Assert.Contains("<li>Fictional legacy JJIT</li>", notice, StringComparison.Ordinal);
        Assert.Equal(id, Assert.Single(await FiltersAsync(db)).Filter.Id);
    }
}
