using System.Globalization;
using System.Net;
using JobRadar.Api.Sources;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Sources;

/// <summary>/sources in Polish: the page's own texts, plurals, dates and numbers follow pl-PL; stored values don't change.</summary>
public sealed partial class SourcesPageTests
{
    private static readonly CultureInfo PolishCulture = CultureInfo.GetCultureInfo("pl-PL");

    [Fact]
    public async Task InPolishTheEmptyBoardAndAddFormShowPolishTextsAndNoEnglishOnes()
    {
        var db = await PolishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        var main = MainContent(page);
        Assert.Contains("<title>Źródła · Job Radar</title>", page, StringComparison.Ordinal);
        foreach (var text in new[]
        {
            "Źródła · Jeszcze nic",
            "<h1>Skieruj radar <em>na portal z ofertami.</em></h1>",
            "Wybierz portal z ofertami i napisz jednym zdaniem, czego szukasz.",
            "Twoje źródła · <strong>0</strong>",
            "<h3>Jeszcze nie masz źródeł.</h3>",
            "Dodaj poniżej wyszukiwanie z justjoin.it albo No Fluff Jobs.",
            "<h2 class=\"form-title\">Dodaj źródło</h2>",
            "<span class=\"panel-label\">Nowe źródło</span>",
            "<legend>Portal</legend>",
            ">Nazwa</label>",
            "Do <strong>100</strong> znaków",
            "Czego szukasz <span class=\"opt\">(opcjonalnie, po polsku lub angielsku)</span>",
            "placeholder=\"np. Zdalnie .NET, B2B\"",
            "placeholder=\"np. tylko zdalnie, B2B od 150 zł za godzinę, senior .NET z odrobiną AI\"",
            "Sprawdź filtr</button>",
            "Ustaw i odczytaj próbnie</button>",
            "Nowy filtr",
            "Bez filtra",
            "Jedno krótkie wywołanie modelu odczyta go jako kryteria.",
            ">Włączone</strong>",
            "Codzienny przebieg czyta tylko włączone źródła.",
            ">Uruchom teraz</strong>",
            "Pobierz to źródło zaraz po zapisie. Wymaga włączenia.",
            "Twoje zdanie nigdy nie trafia do logów",
            ">Dodaj źródło</button>",
            "Jak działa źródło",
            "Starsze kanały zostają na liście.",
        })
        {
            Assert.Contains(text, main, StringComparison.Ordinal);
        }

        foreach (var english in new[] { "No sources yet.", "Add a source", "Check filter", "Add source", "Enabled", "Run now", "How a source works", "characters", "Set up and test-read", "New filter", "No filter" })
        {
            Assert.DoesNotContain(english, VisibleText(main), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task InPolishTheRunAgainButtonReadsPonowAndARefusedOneShowsThePolishMessage()
    {
        var db = await PolishDatabaseAsync();
        long disabledId;
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            await store.AddAsync("Fikcyjne wlaczone zrodlo", OfferSource.JustJoinItKind, "https://justjoin.it/api/offers/search", null, true, default);
            disabledId = (await store.AddAsync("Fikcyjne wylaczone zrodlo", OfferSource.JustJoinItKind, "https://justjoin.it/api/offers/search", null, false, default)).Id;
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var list = await browser.GetAsync("/sources");
        var page = WebUtility.HtmlDecode(await list.Content.ReadAsStringAsync());
        var form = Assert.Single(Forms().Matches(SourceRow(page, "Fikcyjne wlaczone zrodlo")), m => m.Groups["action"].Value == RunNowAction).Groups["body"].Value;
        Assert.Contains("aria-label=\"Ponów źródło: Fikcyjne wlaczone zrodlo\"", form, StringComparison.Ordinal);
        Assert.Contains("Ponów</button>", form, StringComparison.Ordinal);
        Assert.DoesNotContain("Run again", form, StringComparison.Ordinal);

        using var refused = await browser.PostFormAsync(RunNowAction, [new("__RequestVerificationToken", Token(form)), new("Id", disabledId.ToString(CultureInfo.InvariantCulture))]);

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        var refusedPage = WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync());
        Assert.Contains("To źródło jest wyłączone, więc nie zlecono uruchomienia. Najpierw je włącz, potem ponów.", refusedPage, StringComparison.Ordinal);
        Assert.DoesNotContain("This source is disabled", refusedPage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InPolishRunNowTimeoutAndRunNowFailedRowsExplainTheReasonInPolish()
    {
        var db = await PolishDatabaseAsync();
        var at = new DateTimeOffset(2031, 1, 2, 3, 4, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var timedOut = await store.AddAsync("Fikcyjny przerwany kanal", OfferSource.RssKind, FeedUrl, null, true, default);
            var crashed = await store.AddAsync("Fikcyjny nieudany kanal", OfferSource.RssKind, "https://feeds.example.test/crashed.xml", null, true, default);
            var failed = await store.AddAsync("Fikcyjny zwykly kanal", OfferSource.RssKind, "https://feeds.example.test/failed.xml", null, true, default);
            await store.RecordFetchResultAsync(timedOut.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 0, "run_now_timeout"), default);
            await store.RecordFetchResultAsync(crashed.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 0, "run_now_failed"), default);
            await store.RecordFetchResultAsync(failed.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 0, "source_failed"), default);
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var response = await browser.GetAsync("/sources");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();

        const string timeoutSentence = "Uruchomienie trwało dłużej niż limit czasu dla „Uruchom teraz” i zostało przerwane. Zleć nowe uruchomienie, by spróbować ponownie.";
        const string failedSentence = "Uruchomienie przerwał nieoczekiwany błąd, zanim się zakończyło. Zleć nowe uruchomienie, by spróbować ponownie.";
        var timeout = WebUtility.HtmlDecode(SourceRow(page, "Fikcyjny przerwany kanal"));
        Assert.Contains("Ostatnie pobranie nieudane", timeout, StringComparison.Ordinal);
        Assert.Contains("<code class=\"fetch-code\">run_now_timeout</code>", timeout, StringComparison.Ordinal);
        Assert.Contains(timeoutSentence, timeout, StringComparison.Ordinal);
        Assert.DoesNotContain("run-now time limit", timeout, StringComparison.Ordinal);
        var crash = WebUtility.HtmlDecode(SourceRow(page, "Fikcyjny nieudany kanal"));
        Assert.Contains("Ostatnie pobranie nieudane", crash, StringComparison.Ordinal);
        Assert.Contains("<code class=\"fetch-code\">run_now_failed</code>", crash, StringComparison.Ordinal);
        Assert.Contains(failedSentence, crash, StringComparison.Ordinal);
        var other = WebUtility.HtmlDecode(SourceRow(page, "Fikcyjny zwykly kanal"));
        Assert.Contains("<code class=\"fetch-code\">source_failed</code>", other, StringComparison.Ordinal);
        Assert.DoesNotContain(timeoutSentence, other, StringComparison.Ordinal);
        Assert.DoesNotContain(failedSentence, other, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InPolishTheBoardShowsPolishStatesAndDatesAndTheStoredNamesUrlsAndFiltersAsWritten()
    {
        var db = await PolishDatabaseAsync();
        const string boardName = "Zażółć gęślą jaźń";
        const string feedName = "Fictional English feed & co";
        var at = new DateTimeOffset(2031, 1, 2, 3, 4, 0, TimeSpan.Zero);
        var criteria = new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Remote only"), new SourceCriterion("c2", SourceCriterionKind.Contract, "B2B contract")]);
        long boardId;
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            boardId = (await store.AddAsync(boardName, "JustJoinIt", "https://justjoin.it/api/offers/search", PolishFilter, criteria.ToJson(), true, default)).Id;
            await store.RequestRunAsync(boardId, default);
            await store.AddAsync(feedName, "Rss", FeedUrl, null, false, default);
            var successful = await store.AddAsync("Fictional successful feed", "Rss", FeedUrl, null, true, default);
            var failed = await store.AddAsync("Fictional throttled feed", "Rss", FeedUrl, null, true, default);
            await store.AddAsync("Fictional unfetched board", "NoFluffJobs", "https://nofluffjobs.com/api/posting", null, null, true, default);
            await store.RecordFetchResultAsync(successful.ArchiveKey, new(at, OfferSourceFetchStatus.Succeeded, 27, null), default);
            await store.RecordFetchResultAsync(failed.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 0, "http-status-429"), default);
        }

        var stored = (await RowsAsync(db)).Single(s => s.Id == boardId);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        var main = MainContent(page);
        Assert.Contains("Źródła · włączone: 4 z 5", main, StringComparison.Ordinal);
        Assert.Contains("<h1>Gdzie radar <em>patrzy co rano.</em></h1>", main, StringComparison.Ordinal);

        var board = SourceRow(page, boardName);
        var requested = Assert.NotNull(stored.RunRequestedAt).UtcDateTime;
        Assert.Contains(">Włączone</span>", board, StringComparison.Ordinal);
        Assert.Contains($"<p class=\"filter-quote\">{PolishFilter}</p>", board, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Potwierdzone kryteria\"", board, StringComparison.Ordinal);
        Assert.Contains("<li class=\"chip\">Remote only</li>", board, StringComparison.Ordinal);
        Assert.Contains("<li class=\"chip\">B2B contract</li>", board, StringComparison.Ordinal);
        Assert.Contains("W toku…", board, StringComparison.Ordinal);
        Assert.Contains($"Zlecono <time datetime=\"{requested.ToString("O", CultureInfo.InvariantCulture)}\">{requested.ToString("d MMM yyyy, HH:mm", PolishCulture)} UTC</time>", board, StringComparison.Ordinal);
        Assert.Contains($"aria-label=\"Edytuj źródło: {boardName}\"", board, StringComparison.Ordinal);
        Assert.Contains(">Edytuj</a>", board, StringComparison.Ordinal);
        Assert.Contains($"aria-label=\"Usuń źródło: {boardName}\"", board, StringComparison.Ordinal);
        Assert.Contains(">Usuń</button>", board, StringComparison.Ordinal);

        var feed = SourceRow(page, feedName);
        Assert.Contains(">Wyłączone</span>", feed, StringComparison.Ordinal);
        Assert.Contains("· starsze źródło, bez edycji", feed, StringComparison.Ordinal);
        Assert.Contains($"<dt>Adres</dt><dd>{FeedUrl}</dd>", feed, StringComparison.Ordinal);
        Assert.Contains("Jeszcze nie pobrano", feed, StringComparison.Ordinal);
        Assert.Contains($"aria-label=\"Włącz źródło: {feedName}\"", feed, StringComparison.Ordinal);
        Assert.Contains(">Włącz</button>", feed, StringComparison.Ordinal);

        var success = SourceRow(page, "Fictional successful feed");
        Assert.Contains(">Ostatnie pobranie</span>", success, StringComparison.Ordinal);
        Assert.Contains("<time datetime=\"2031-01-02T03:04:00.0000000Z\">2 sty 2031, 03:04 UTC</time>", success, StringComparison.Ordinal);
        Assert.Contains("<strong>27</strong> przeczytanych ofert", success, StringComparison.Ordinal);
        Assert.Contains(">Wyłącz</button>", success, StringComparison.Ordinal);

        var failure = SourceRow(page, "Fictional throttled feed");
        Assert.Contains(">Ostatnie pobranie nieudane</span>", failure, StringComparison.Ordinal);
        Assert.Contains("2 sty 2031, 03:04 UTC", failure, StringComparison.Ordinal);
        Assert.Contains("Powód <code class=\"fetch-code\">http-status-429</code>", failure, StringComparison.Ordinal);

        var unfetched = SourceRow(page, "Fictional unfetched board");
        Assert.Contains("Bez filtra · cały portal", unfetched, StringComparison.Ordinal);
        Assert.Contains("Odczyt przy najbliższym codziennym przebiegu", unfetched, StringComparison.Ordinal);

        foreach (var english in new[] { "Last fetch", "Never fetched", "offers read", "Requested", "Enabled", "Disabled", "Jan" })
        {
            Assert.DoesNotContain(english, VisibleText(main), StringComparison.Ordinal);
        }

        using var boardResponse = await browser.GetAsync("/sources?handler=Board");

        Assert.Equal(HttpStatusCode.OK, boardResponse.StatusCode);
        var fragment = WebUtility.HtmlDecode(await boardResponse.Content.ReadAsStringAsync());
        Assert.Contains("data-run-pending=\"true\"", fragment, StringComparison.Ordinal);
        var fragmentRow = SourceRow(fragment, boardName);
        Assert.Contains("W toku…", fragmentRow, StringComparison.Ordinal);
        Assert.Contains("Zlecono", fragmentRow, StringComparison.Ordinal);
        foreach (var english in new[] { "Running", "Requested", "Never fetched" })
        {
            Assert.DoesNotContain(english, VisibleText(fragment), StringComparison.Ordinal);
        }

        using var edit = await browser.GetAsync($"/sources?edit={boardId}");

        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        var editPage = WebUtility.HtmlDecode(await edit.Content.ReadAsStringAsync());
        Assert.Contains("<title>Edytuj źródło · Źródła · Job Radar</title>", editPage, StringComparison.Ordinal);
        var form = EditorForm(editPage);
        Assert.Contains("<h2 class=\"form-title\">Edytuj źródło</h2>", form, StringComparison.Ordinal);
        Assert.Contains($"Ostatni zapis {stored.UpdatedAt.UtcDateTime.ToString("d MMM yyyy", PolishCulture)}</span>", form, StringComparison.Ordinal);
        Assert.Contains($"value=\"{boardName}\"", form, StringComparison.Ordinal);
        Assert.Contains(PolishFilter + "</textarea>", form, StringComparison.Ordinal);
        Assert.Contains("Zmiana filtra zeruje historię pobrań", form, StringComparison.Ordinal);
        Assert.Contains(">Anuluj</a>", form, StringComparison.Ordinal);
        Assert.Contains(">Zapisz zmiany</button>", form, StringComparison.Ordinal);
        Assert.Contains("Źródła · Edycja źródła", MainContent(editPage), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("blank_name", "Wpisz nazwę.")]
    [InlineData("name_too_long", "Nazwa jest dłuższa niż 100 znaków.")]
    [InlineData("unknown_website", "Wybierz justjoin.it, No Fluff Jobs albo portal po adresie.")]
    [InlineData("blank_filter", "Napisz, czego szukasz, albo zostaw filtr pusty.")]
    [InlineData("filter_too_long", "Filtr jest dłuższy niż 2\u00A0000 znaków.")]
    [InlineData("unchecked_filter", "Sprawdź ten filtr i potwierdź jego kryteria przed zapisem.")]
    [InlineData("filter_changed", "Filtr zmienił się po sprawdzeniu. Sprawdź go ponownie i potwierdź.")]
    [InlineData("invalid_criteria", "Sprawdź ten filtr i potwierdź jego kryteria przed zapisem.")]
    [InlineData("run_now_disabled", "„Uruchom teraz” wymaga włączenia źródła. Włącz je albo wyłącz „Uruchom teraz”.")]
    [InlineData("legacy_source", "Starszego źródła RSS / Atom nie można edytować. Włącz je, wyłącz albo usuń na liście.")]
    public async Task InPolishARefusedSaveShowsThePolishMessageStoresNothingAndLogsTheSameEnglishReason(string reason, string message)
    {
        var db = await PolishDatabaseAsync();
        long? legacyId = reason == "legacy_source" ? await SeedAsync(db) : null;
        var before = await RowsAsync(db);
        var logs = new CollectingLoggerProvider();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, logs: logs, model: FilterModel());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        var fields = reason switch
        {
            "blank_name" => Fields(token, "   ", "JustJoinIt", ""),
            "name_too_long" => Fields(token, new string('n', 101), "JustJoinIt", ""),
            "unknown_website" => Fields(token, "Fictional board", "Fixture", ""),
            "blank_filter" => Fields(token, "Fictional board", "JustJoinIt", "   "),
            "filter_too_long" => Fields(token, "Fictional board", "JustJoinIt", new string('f', 2001)),
            "unchecked_filter" => Fields(token, "Fictional board", "JustJoinIt", PolishFilter),
            "invalid_criteria" => Fields(token, "Fictional board", "JustJoinIt", PolishFilter, checkedFilter: PolishFilter, criteria: "{\"criteria\":[{\"id\":\"c1\"}]}"),
            "run_now_disabled" => Fields(token, "Fictional board", "JustJoinIt", "", enabled: false, runNow: true),
            "legacy_source" => Fields(token, "Fictional board", "JustJoinIt", "", id: legacyId),
            _ => null,
        };
        if (reason == "filter_changed")
        {
            using var check = await browser.PostFormAsync("/sources?handler=Check", Fields(token, "Fictional board", "JustJoinIt", PolishFilter));
            fields = ConfirmFields(EditorForm(await check.Content.ReadAsStringAsync()), "Fictional board", "JustJoinIt", PolishFilter + " i senior");
        }

        using var save = await browser.PostFormAsync("/sources", Assert.IsType<List<KeyValuePair<string, string>>>(fields));

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var page = WebUtility.HtmlDecode(await save.Content.ReadAsStringAsync());
        Assert.Contains($"<span>{message}</span>", page, StringComparison.Ordinal);
        Assert.Contains("<strong>Nic nie zostało zapisane.</strong>", page, StringComparison.Ordinal);
        Assert.Contains("Źródła · Nie zapisano", page, StringComparison.Ordinal);
        Assert.Contains("<title>Nie zapisano · Źródła · Job Radar</title>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was saved.", page, StringComparison.Ordinal);
        if (reason == "filter_too_long")
        {
            Assert.Contains("Wysłano <strong>2\u00A0001</strong> z 2\u00A0000 dozwolonych znaków", page, StringComparison.Ordinal);
        }

        var after = await RowsAsync(db);
        Assert.Equal(before.Select(s => (s.Id, s.UpdatedAt)), after.Select(s => (s.Id, s.UpdatedAt)));
        var rejection = Assert.Single(logs.Entries, e => e.Message.StartsWith("source save rejected: " + reason + ", name length ", StringComparison.Ordinal));
        Assert.Contains(rejection.State, p => p.Key == "Reason" && (string?)p.Value == reason);
    }

    [Fact]
    public async Task InPolishACheckShowsThePolishReadingWithPluralsAndAspectLabelsAndSavesNothing()
    {
        var db = await PolishDatabaseAsync();
        var model = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""
            {"criteria":[
              {"kind":"WorkMode","description":"Remote only","salary":null,"board_field":null},
              {"kind":"Contract","description":"B2B contract","salary":null,"board_field":null},
              {"kind":"SalaryFloor","description":"At least 100 PLN per hour","salary":{"amount":100,"currency":"PLN","period":"Hour"},"board_field":null}
            ],"unusable":["fajny zespół"]}
            """));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", Fields(token, "Fictional remote", "JustJoinIt", PolishFilter + ", fajny zespół"));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var page = WebUtility.HtmlDecode(await check.Content.ReadAsStringAsync());
        Assert.Contains("<title>Sprawdź swój filtr · Źródła · Job Radar</title>", page, StringComparison.Ordinal);
        var form = EditorForm(page);
        foreach (var text in new[]
        {
            "Krok 2 z 2 · potwierdź",
            "Radar odczytał <em>3 kryteria</em>",
            "<span class=\"desc\">Remote only</span><span class=\"aspect\">Tryb pracy</span>",
            "<span class=\"desc\">B2B contract</span><span class=\"aspect\">Umowa</span>",
            "<span class=\"desc\">At least 100 PLN per hour</span><span class=\"aspect\">Minimalna stawka</span>",
            "Jeszcze nie zapisano",
            "Nie do użycia · 1 fragment",
            "<li>fajny zespół</li>",
            "Ten fragment zostanie pominięty.",
            "Sprawdź ponownie</button>",
            "Nie do końca? Popraw zdanie i sprawdź ponownie.",
            "Zapisze zdanie i te kryteria: <strong>3</strong>",
            ">Anuluj</a>",
            ">Potwierdź i zapisz</button>",
            "<strong>16</strong> z 100 znaków",
        })
        {
            Assert.Contains(text, form, StringComparison.Ordinal);
        }

        foreach (var english in new[] { "criteria</em>", "Not saved yet", "Couldn't use", "Check again", "Confirm and save", "Work mode", "Salary floor" })
        {
            Assert.DoesNotContain(english, form, StringComparison.Ordinal);
        }

        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task InPolishAFailedCheckShowsThePolishNoticeAndSavesNothing()
    {
        var db = await PolishDatabaseAsync();
        var model = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(new LlmRequestFailedException(503, "synthetic failure")));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", Fields(token, "Fictional failing", "NoFluffJobs", PolishFilter));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var page = WebUtility.HtmlDecode(await check.Content.ReadAsStringAsync());
        Assert.Contains("<strong>Nie udało się sprawdzić filtra.</strong> Nic nie zostało zapisane.", page, StringComparison.Ordinal);
        Assert.Contains("Źródła · Nie sprawdzono", page, StringComparison.Ordinal);
        Assert.Contains("<title>Nie sprawdzono · Źródła · Job Radar</title>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("The filter could not be checked.", page, StringComparison.Ordinal);
        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task InPolishSavingTogglingAndRemovingShowPolishNotices()
    {
        var db = await PolishDatabaseAsync();
        var feedId = await SeedAsync(db);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        using var check = await browser.PostFormAsync("/sources?handler=Check", Fields(token, "Fictional run now", "JustJoinIt", PolishFilter, runNow: true));
        var checkedForm = EditorForm(await check.Content.ReadAsStringAsync());
        KeyValuePair<string, string>[] idFields = [new("__RequestVerificationToken", token), new("Id", feedId.ToString(CultureInfo.InvariantCulture))];

        using var runNow = await browser.PostFormAsync("/sources", ConfirmFields(checkedForm, "Fictional run now", "JustJoinIt", PolishFilter, runNow: true));
        using var enabled = await browser.PostFormAsync("/sources", Fields(token, "Fictional enabled", "NoFluffJobs", ""));
        using var disabled = await browser.PostFormAsync("/sources", Fields(token, "Fictional disabled", "NoFluffJobs", "", enabled: false));
        using var toggle = await browser.PostFormAsync("/sources?handler=Toggle", idFields);
        using var remove = await browser.PostFormAsync("/sources?handler=Delete", idFields);

        var expected = new (HttpResponseMessage Response, string Notice)[]
        {
            (runNow, "<strong>Zapisano i uruchomiono.</strong> Worker pobierze to źródło jako następne; ta strona odświeża się sama, aż skończy."),
            (enabled, "<strong>Zapisano.</strong> Źródło jest na liście. Zostanie odczytane przy najbliższym codziennym przebiegu."),
            (disabled, "<strong>Zapisano.</strong> Źródło jest na liście. Jest wyłączone."),
            (toggle, "<strong>Zapisano.</strong> Ustawienia i archiwum źródła zostają."),
            (remove, "<strong>Usunięto.</strong> Wcześniej zarchiwizowane oferty zostają."),
        };
        foreach (var (response, notice) in expected)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            Assert.Contains(notice, page, StringComparison.Ordinal);
            Assert.DoesNotContain("Saved.", page, StringComparison.Ordinal);
            Assert.DoesNotContain("Removed.", page, StringComparison.Ordinal);
        }

        Assert.Equal(3, (await RowsAsync(db)).Count);
    }

    /// <summary>The text a reader sees: the markup without its tags, so form field names like 'Enabled' don't count.</summary>
    [Fact]
    public async Task InPolishAScriptedCheckAndAFailedOneShowThePolishTextsAndNoEnglishOnes()
    {
        var db = await PolishDatabaseAsync();
        var calls = 0;
        var model = new ScriptedChatClient().Respond(_ => ++calls == 1
            ? ScriptedAnswer.Reply("""
                {"criteria":[{"kind":"WorkMode","description":"Remote only","salary":null,"board_field":null},
                  {"kind":"Contract","description":"B2B contract","salary":null,"board_field":null},
                  {"kind":"SalaryFloor","description":"At least 100 PLN per hour","salary":{"amount":100,"currency":"PLN","period":"Hour"},"board_field":null}],"unusable":[]}
                """)
            : ScriptedAnswer.Reply("not json"));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var success = await PostFragmentCheckAsync(browser, Fields(token, "Fictional remote", "JustJoinIt", PolishFilter));
        using var failed = await PostFragmentCheckAsync(browser, Fields(token, "Fictional remote", "JustJoinIt", PolishFilter));

        var reading = WebUtility.HtmlDecode(await success.Content.ReadAsStringAsync());
        foreach (var text in new[]
        {
            "Radar odczytał <em>3 kryteria</em>",
            "<span class=\"aspect\">Tryb pracy</span>",
            "<span class=\"aspect\">Umowa</span>",
            "<span class=\"aspect\">Minimalna stawka</span>",
            "Jeszcze nie zapisano",
        })
        {
            Assert.Contains(text, reading, StringComparison.Ordinal);
        }

        var failure = WebUtility.HtmlDecode(await failed.Content.ReadAsStringAsync());
        Assert.Contains("Nie udało się sprawdzić filtra.", failure, StringComparison.Ordinal);
        foreach (var english in new[] { "The radar read", "criteria", "Work mode", "Contract", "Salary floor", "Not saved yet" })
        {
            Assert.DoesNotContain(english, VisibleText(reading), StringComparison.Ordinal);
        }

        foreach (var english in new[] { "could not be checked", "Nothing was saved", "try again" })
        {
            Assert.DoesNotContain(english, VisibleText(failure), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task InPolishTheBoardPreviewShowsPolishTextsAndNoEnglishOnes()
    {
        var db = await PolishDatabaseAsync();
        var setup = new FakeBoardSetup { Warnings = [new BoardSetupWarning(BoardSetupWarning.RobotsDisallowsListing)] };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fikcyjny portal", BoardAddress, BoardFilter));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var main = MainContent(WebUtility.HtmlDecode(await check.Content.ReadAsStringAsync()));
        foreach (var text in new[]
        {
            "Portal z ofertami (po adresie)",
            ">Adres portalu</label>",
            "Odczyt próbny znalazł <em>3 oferty</em>",
            "robots.txt zabrania czytania listy ofert tego portalu",
            "Przykładowe oferty",
            "Stosuje portal",
            "Oceniane po odczycie",
            "sprawdź regulamin portalu i jego robots.txt",
            "Potwierdź i zapisz</button>",
        })
        {
            Assert.Contains(text, main, StringComparison.Ordinal);
        }

        foreach (var english in new[] { "Job board (by address)", "Board address", "The test read found", "Sample offers", "Applied by the board", "Judged after reading", "Before you confirm", "Confirm and save" })
        {
            Assert.DoesNotContain(english, VisibleText(main), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task InPolishTheBoardPreviewShowsTheFieldMarksTheNotCheckedReasonsAndTheOfferPagesNotice()
    {
        var db = await PolishDatabaseAsync();
        var setup = new FakeBoardSetup
        {
            Answer = (_, _) => FieldChecked(OfferPagesStatus.NotUsed, [
            new BoardFieldCheck(false, null, null, FieldMark.Found, FieldMark.NotFound, FieldMark.Found),
            BoardFieldCheck.NotChecked(false, null, BoardTestRead.ExtractionFailedReason),
            BoardFieldCheck.NotChecked(false, null, BoardTestRead.CostLimitReason),
        ])
        };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fikcyjny portal", BoardAddress, BoardFilter));

        var main = MainContent(WebUtility.HtmlDecode(await check.Content.ReadAsStringAsync()));
        Assert.Equal(
            ["Wynagrodzenie:Znalezione", "Rodzaj umowy:Nieznalezione", "Wymagania:Znalezione",
             "Wynagrodzenie:Niesprawdzone", "Rodzaj umowy:Niesprawdzone", "Wymagania:Niesprawdzone",
             "Wynagrodzenie:Niesprawdzone", "Rodzaj umowy:Niesprawdzone", "Wymagania:Niesprawdzone"],
            FieldMarks(main));
        foreach (var text in new[] { "Strony ofert", "Nieużywane", "Z listy ofert", "Odczyt pól nie udał się tym razem. <code>extraction_failed</code>", "Limit kosztu konfiguracji został osiągnięty" })
        {
            Assert.Contains(text, main, StringComparison.Ordinal);
        }

        foreach (var english in new[] { "Offer pages", "Not used", "From the listing", "Pay", "Contract type", "Requirements", "Not checked", "Found" })
        {
            Assert.DoesNotContain(english, VisibleText(main), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task InPolishABoardPreviewWhoseOfferPagesDontWorkSaysSoInPolish()
    {
        var db = await PolishDatabaseAsync();
        var setup = new FakeBoardSetup
        {
            Answer = (_, _) => FieldChecked(OfferPagesStatus.NotWorking, [
            BoardFieldCheck.NotChecked(true, BoardOfferPageReader.FetchFailedReason, null),
        ])
        };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fikcyjny portal", BoardAddress, BoardFilter));

        var main = MainContent(WebUtility.HtmlDecode(await check.Content.ReadAsStringAsync()));
        Assert.Contains("Nie udało się odczytać żadnej przykładowej strony oferty", main, StringComparison.Ordinal);
        Assert.Contains("Strona oferty nieodczytana <code>fetch_failed</code>", main, StringComparison.Ordinal);
        Assert.Contains("Potwierdź i zapisz</button>", main, StringComparison.Ordinal);
        Assert.DoesNotContain("No sample offer page could be read", main, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InPolishTheEditorCarriesThePolishScriptMessages()
    {
        var db = await PolishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");

        var tag = WebUtility.HtmlDecode(EditorFormTag(await response.Content.ReadAsStringAsync()));
        Assert.Contains("data-msg-checking=\"Sprawdzam filtr…\"", tag, StringComparison.Ordinal);
        Assert.Contains("data-msg-failed=\"Nie udało się sprawdzić filtra.\"", tag, StringComparison.Ordinal);
        Assert.Contains("data-msg-timeout=\"Sprawdzanie trwało za długo.\"", tag, StringComparison.Ordinal);
        Assert.Contains("data-msg-changed=\"Tekst zmienił się od sprawdzenia.\"", tag, StringComparison.Ordinal);
        Assert.DoesNotContain("Checking your filter", tag, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InPolishARefusedBoardShowsThePolishMessageAndNoEnglishOne()
    {
        var db = await PolishDatabaseAsync();
        var setup = new FakeBoardSetup { Answer = (_, _) => BoardSetupOutcome.Refuse(BoardSetupRefusals.SignInRequired) };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fikcyjny portal", BoardAddress, BoardFilter));

        var main = MainContent(WebUtility.HtmlDecode(await check.Content.ReadAsStringAsync()));
        Assert.Contains("Nie da się dodać tego portalu", main, StringComparison.Ordinal);
        Assert.Contains("Ten portal pokazuje oferty dopiero po zalogowaniu.", main, StringComparison.Ordinal);
        Assert.Contains("Powód: <code>sign_in_required</code>", main, StringComparison.Ordinal);
        Assert.DoesNotContain("This board shows its offers only after a sign-in.", main, StringComparison.Ordinal);
        Assert.DoesNotContain("can't be added", main, StringComparison.Ordinal);
        Assert.Empty(await RowsAsync(db));
    }

    private static string VisibleText(string html) => System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " ");

    [Fact]
    public async Task InPolishTheFilterChoiceTheFilterNameAndTheJudgedAfterTheFetchMessageArePolish()
    {
        var db = await PolishDatabaseAsync();
        var used = await SeedSavedFilterAsync(db, "Fictional A");
        await SeedFilteredSourceAsync(db, "Fictional JJIT", used);
        await SeedSavedFilterAsync(db, "Fictional B");
        var model = SavedFilterModel(ScriptedAnswer.Throw(new LlmRequestFailedException(503, "made-up failure")));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");
        var form = WebUtility.HtmlDecode(EditorForm(await response.Content.ReadAsStringAsync()));
        using var save = await browser.PostFormAsync("/sources", PickFields(Token(form), "Fictional NFJ", "NoFluffJobs", used));
        var saved = WebUtility.HtmlDecode(MainContent(await save.Content.ReadAsStringAsync()));

        foreach (var text in new[]
        {
            "<legend>Filtr</legend>", "Zapisane filtry · 2", "Używa: <strong>Fictional JJIT</strong>", "Nie używa go żadne źródło",
            "Nowy filtr</span>", "Napisz go tutaj; zostanie zapisany do ponownego użycia.", "Bez filtra</span>", "Czytaj cały portal.",
            ">Nazwa filtra</label>", "Wzięta z nazwy źródła. Możesz ją zmienić.",
        })
        {
            Assert.Contains(text, form, StringComparison.Ordinal);
        }

        Assert.Contains("Nie udało się ustalić pól wyszukiwania portalu dla tego źródła.", saved, StringComparison.Ordinal);
        Assert.Contains("jego oferty są oceniane po pobraniu", saved, StringComparison.Ordinal);
        foreach (var english in new[] { "Saved filters", "New filter", "No filter", "Filter name", "Used by", "judged after the fetch" })
        {
            Assert.DoesNotContain(english, form + saved, StringComparison.Ordinal);
        }
    }
}
