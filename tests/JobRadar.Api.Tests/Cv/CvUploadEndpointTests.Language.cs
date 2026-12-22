using System.Net;
using System.Text;
using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.PrivateData;

namespace JobRadar.Api.Tests.Cv;

/// <summary>/cv in Polish and in English (#232): the page's own texts, the size and the date follow the owner's language; the CV itself does not.</summary>
public sealed partial class CvUploadEndpointTests
{
    private static readonly string[] EnglishRefusalTexts =
    [
        "Not PDF or DOCX", "Not stored: this file is not a PDF or DOCX",
        "Over 5 MB", "Not stored: this file is over 5 MB",
        "Can't be opened", "Not stored: this file can't be opened",
        "No text", "Not stored: this file has no readable text",
        "Took too long", "Not stored: reading this file took longer than 10 seconds",
    ];

    // ---- #232 AC1: the empty page in Polish ---------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishTheEmptyCvPageShowsPolishTextsAndNoEnglishOnes()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var host = await CvHost.StartAsync(db, google);
        await SetLanguageAsync(db, "pl");

        var (status, html) = await PageAsync(host, "/cv");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("<html lang=\"pl\">", html, StringComparison.Ordinal);
        Assert.Contains("CV · Jeszcze nie przesłane</p>", html, StringComparison.Ordinal);
        Assert.Contains("<h1>Pokaż radarowi <em>swoje CV.</em></h1>", html, StringComparison.Ordinal);
        Assert.Contains("Prześlij plik PDF lub DOCX.", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"panel-label\">Obecne CV</span>", html, StringComparison.Ordinal);
        Assert.Contains(">Brak CV.</h2>", html, StringComparison.Ordinal);
        Assert.Contains(">Wybierz swoje CV</label>", html, StringComparison.Ordinal);
        Assert.Contains("Tekstowy PDF lub dokument Word.", html, StringComparison.Ordinal);
        Assert.Contains("<strong>PDF lub DOCX</strong> · do 5 MB · tekst, nie skany", html, StringComparison.Ordinal);
        Assert.Contains("type=\"submit\">Prześlij CV</button>", html, StringComparison.Ordinal);
        Assert.Contains(">Co dzieje się z plikiem</span>", html, StringComparison.Ordinal);
        Assert.Contains("<dt>Prywatność</dt>", html, StringComparison.Ordinal);
        foreach (var english in new[] { "Give the radar", "No CV on file.", "Upload CV", "Choose your CV", "What happens to the file", ">Current CV<", "up to 5 MB" })
        {
            Assert.DoesNotContain(english, html, StringComparison.Ordinal);
        }
    }

    // ---- #232 AC2: a stored PDF in Polish: '1,2 MB' and a Polish month ------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishAStoredCvShowsPolishLabelsADecimalCommaSizeAndAPolishMonth()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var host = await CvHost.StartAsync(db, google);
        await SetLanguageAsync(db, "pl");
        var uploadedAt = new DateTimeOffset(2026, 12, 22, 9, 15, 0, TimeSpan.Zero);
        await SeedThroughSqlAsync(db, "fictional-cv.pdf", sizeBytes: 1_258_291, uploadedAt: uploadedAt);

        var (status, html) = await PageAsync(host, "/cv?stored=1");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("<strong>Zapisano.</strong> To CV zastąpiło poprzednie.", html, StringComparison.Ordinal);
        Assert.Contains(">fictional-cv.pdf</h2>", html, StringComparison.Ordinal);
        Assert.Contains("<dt>Typ</dt><dd>PDF</dd>", html, StringComparison.Ordinal);
        Assert.Contains("<dt>Rozmiar</dt><dd>1,2 MB</dd>", html, StringComparison.Ordinal);
        Assert.Contains(uploadedAt.UtcDateTime.ToString("d MMM yyyy, HH:mm", Polish) + " UTC</time>", html, StringComparison.Ordinal);
        Assert.Contains("22 gru 2026, 09:15 UTC</time>", html, StringComparison.Ordinal);
        Assert.Contains("<time datetime=\"2026-12-22T09:15:00Z\">", html, StringComparison.Ordinal);
        Assert.Contains(">Zastąp CV</label>", html, StringComparison.Ordinal);
        Assert.Contains("Nowy plik zajmie miejsce obecnego", html, StringComparison.Ordinal);
        foreach (var english in new[] { "Stored.", "<dt>Size</dt>", "<dt>Uploaded</dt>", "1.2 MB", "Dec 2026", "Replace the CV" })
        {
            Assert.DoesNotContain(english, html, StringComparison.Ordinal);
        }
    }

    // ---- #232 AC3: a refused notes.txt in Polish ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishAWrongFileTypeIsStill422AndTheReloadedPageExplainsItInPolish()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var host = await CvHost.StartAsync(db, google);
        await SetLanguageAsync(db, "pl");
        await SeedThroughSqlAsync(db, "kept.pdf");
        var before = await RowJsonAsync(db);

        using var upload = await host.UploadAsync("notes.txt", Encoding.UTF8.GetBytes("Plain fictional text."));
        var body = await upload.Content.ReadAsStringAsync();
        var (status, html) = await PageAsync(host, "/cv?refused=unsupported_type");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, upload.StatusCode);
        Assert.Equal("unsupported_type", JsonDocument.Parse(body).RootElement.GetProperty("reason").GetString());
        Assert.Equal(before, await RowJsonAsync(db));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("CV · Przesyłanie odrzucone</p>", html, StringComparison.Ordinal);
        Assert.Contains(
            "<strong>Nie zapisano: ten plik nie jest plikiem PDF ani DOCX albo jego zawartość nie pasuje do rozszerzenia.</strong> Twoje obecne CV się nie zmieniło.",
            html,
            StringComparison.Ordinal);
        Assert.Contains("<span>To nie PDF ani DOCX.</span>", html, StringComparison.Ordinal);
        Assert.Contains("</span>Nadal używane</span>", html, StringComparison.Ordinal);
        Assert.Contains(">Dlaczego plik jest odrzucany</span>", html, StringComparison.Ordinal);
        Assert.Contains("<dt>Za długo</dt>", html, StringComparison.Ordinal);
        Assert.Contains(">kept.pdf</h2>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Not stored: this file is not a PDF or DOCX", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Still in use", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Why a file is refused", html, StringComparison.Ordinal);
    }

    // ---- #232 AC4: each other refusal code in Polish, and an unknown code --------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("too_large", "Ponad 5 MB.", "Nie zapisano: ten plik ma ponad 5 MB.")]
    [InlineData("malformed", "Nie da się otworzyć.", "Nie zapisano: tego pliku nie da się otworzyć.")]
    [InlineData("no_text", "Brak tekstu.", "Nie zapisano: ten plik nie zawiera czytelnego tekstu.")]
    [InlineData("timeout", "Za długo.", "Nie zapisano: odczyt tego pliku trwał dłużej niż 10 sekund.")]
    public async Task InPolishEachRefusalCodeShowsItsPolishAlertAndShortMessage(string code, string shortText, string alertStart)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var host = await CvHost.StartAsync(db, google);
        await SetLanguageAsync(db, "pl");
        await SeedThroughSqlAsync(db);

        var (status, html) = await PageAsync(host, "/cv?refused=" + code);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("role=\"alert\"", html, StringComparison.Ordinal);
        Assert.Contains("<strong>" + alertStart, html, StringComparison.Ordinal);
        Assert.Contains("<span>" + shortText + "</span>", html, StringComparison.Ordinal);
        foreach (var english in EnglishRefusalTexts)
        {
            Assert.DoesNotContain(english, html, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishAnUnknownRefusalCodeShowsNoRefusalNotice()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var host = await CvHost.StartAsync(db, google);
        await SetLanguageAsync(db, "pl");
        await SeedThroughSqlAsync(db);

        var (status, html) = await PageAsync(host, "/cv?refused=bogus");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain("role=\"alert\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Nie zapisano", html, StringComparison.Ordinal);
        Assert.Contains("CV · Zapisane</p>", html, StringComparison.Ordinal);
    }

    // ---- #232 AC5: the locked page in Polish ----------------------------------------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("production", true)]
    [InlineData("staging", false)]
    public async Task InPolishWithTheGuardClosedCvIs503WithPolishLockedTextsAndNoMetadata(string railwayEnvironment, bool enabled)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        var railway = new FixedEnvironmentVariables(new Dictionary<string, string> { [PrivateDataGuard.EnvironmentNameVariable] = railwayEnvironment });
        await using var host = await CvHost.StartAsync(db, google, railway: railway, privateDataEnabled: enabled);
        await SeedThroughSqlAsync(db, "hidden.pdf");
        await SetLanguageAsync(db, "pl");

        var (status, html) = await PageAsync(host, "/cv");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Contains("CV · Niedostępne</p>", html, StringComparison.Ordinal);
        Assert.Contains("<h1>Twoje CV nie jest dostępne w tym środowisku.</h1>", html, StringComparison.Ordinal);
        Assert.Contains("Prywatne dane są odczytywane i zapisywane tylko lokalnie", html, StringComparison.Ordinal);
        Assert.Contains("<h2 id=\"locked-title\">Nie jest tu pokazywane.</h2>", html, StringComparison.Ordinal);
        Assert.Contains("<div class=\"locked-box\">CV ukryte · przesyłanie odrzucane</div>", html, StringComparison.Ordinal);
        Assert.Contains(">Wróć na stronę główną</a>", html, StringComparison.Ordinal);
        Assert.Contains(">Dlaczego jest zablokowane</span>", html, StringComparison.Ordinal);
        Assert.Contains("<dt>Produkcja</dt>", html, StringComparison.Ordinal);
        foreach (var english in new[] { "Your CV is not available in this environment.", "Not shown here.", "CV hidden · uploads refused", "Back to home", "Why it's locked" })
        {
            Assert.DoesNotContain(english, html, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("hidden.pdf", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<dt>Typ</dt>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<time", html, StringComparison.Ordinal);
        Assert.DoesNotContain("type=\"file\"", html, StringComparison.Ordinal);
    }

    // ---- #232 AC6: the script's messages in Polish ----------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishThePageCarriesThePolishScriptMessagesAndNoEnglishOnes()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var host = await CvHost.StartAsync(db, google);
        await SetLanguageAsync(db, "pl");

        var (_, html) = await PageAsync(host, "/cv");

        Assert.Contains("data-msg-busy=\"Trwa inne przesyłanie. Spróbuj za chwilę. Twoje obecne CV się nie zmieniło.\"", html, StringComparison.Ordinal);
        Assert.Contains("data-msg-refused=\"Przesyłanie zostało odrzucone. Odśwież stronę i spróbuj ponownie. Twoje obecne CV się nie zmieniło.\"", html, StringComparison.Ordinal);
        Assert.Contains("data-msg-failed=\"Przesyłanie nie zostało ukończone. Spróbuj ponownie. Twoje obecne CV się nie zmieniło.\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Another upload is in progress", html, StringComparison.Ordinal);
        Assert.DoesNotContain("The upload was refused. Reload", html, StringComparison.Ordinal);
        Assert.DoesNotContain("The upload did not complete", html, StringComparison.Ordinal);
    }

    // ---- #232 AC7: English stays today's English ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InEnglishTheEmptyStoredAndRefusedPagesShowTodaysEnglishTexts()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var host = await CvHost.StartAsync(db, google);
        await SetLanguageAsync(db, "en");

        var (_, empty) = await PageAsync(host, "/cv");
        await SeedThroughSqlAsync(db, "small.pdf", sizeBytes: 512, uploadedAt: new DateTimeOffset(2026, 12, 22, 9, 15, 0, TimeSpan.Zero));
        var (_, stored) = await PageAsync(host, "/cv?stored=1");
        var (_, refused) = await PageAsync(host, "/cv?refused=unsupported_type");

        Assert.Contains("<h1>Give the radar <em>your CV.</em></h1>", empty, StringComparison.Ordinal);
        Assert.Contains(">No CV on file.</h2>", empty, StringComparison.Ordinal);
        Assert.Contains("data-msg-busy=\"Another upload is in progress. Try again in a moment. Your current CV is unchanged.\"", empty, StringComparison.Ordinal);
        Assert.Contains("<strong>Stored.</strong> This CV replaced the previous one.", stored, StringComparison.Ordinal);
        Assert.Contains("<dt>Size</dt><dd>512 bytes</dd>", stored, StringComparison.Ordinal);
        Assert.Contains("22 Dec 2026, 09:15 UTC</time>", stored, StringComparison.Ordinal);
        Assert.Contains("<strong>Not stored: this file is not a PDF or DOCX, or its content doesn't match its extension.</strong> Your current CV is unchanged.", refused, StringComparison.Ordinal);
        Assert.Contains("<span>Not PDF or DOCX.</span>", refused, StringComparison.Ordinal);
        Assert.Contains("</span>Still in use</span>", refused, StringComparison.Ordinal);
        foreach (var polish in new[] { "Pokaż radarowi", "Zapisano.", "Nie zapisano", "Nadal używane" })
        {
            Assert.DoesNotContain(polish, empty + stored + refused, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InEnglishAStoredMegabyteCvShowsADecimalPoint()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var host = await CvHost.StartAsync(db, google);
        await SetLanguageAsync(db, "en");
        await SeedThroughSqlAsync(db, "fictional-cv.pdf", sizeBytes: 1_258_291);

        var (_, html) = await PageAsync(host, "/cv");

        Assert.Contains("<dt>Size</dt><dd>1.2 MB</dd>", html, StringComparison.Ordinal);
    }

    // ---- #232 AC9: the CV itself is shown and kept as written ------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishAnEnglishDocxNameIsShownVerbatimAndViewingLeavesTheRowUnchanged()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var host = await CvHost.StartAsync(db, google);
        await SetLanguageAsync(db, "pl");
        await SeedThroughSqlAsync(db, "Made-up second version.docx", contentType: "Docx", text: "Made-up second version with imaginary skills");
        var before = await RowJsonAsync(db);

        var (status, html) = await PageAsync(host, "/cv");
        await SetLanguageAsync(db, "en");
        var (_, english) = await PageAsync(host, "/cv");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains(">Made-up second version.docx</h2>", html, StringComparison.Ordinal);
        Assert.Contains(">Made-up second version.docx</h2>", english, StringComparison.Ordinal);
        Assert.Contains("<dt>Typ</dt><dd>DOCX</dd>", html, StringComparison.Ordinal);
        Assert.Equal(before, await RowJsonAsync(db));
    }
}
