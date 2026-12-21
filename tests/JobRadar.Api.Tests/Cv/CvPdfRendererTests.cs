using System.Diagnostics;
using System.Text;
using JobRadar.Api.Cv;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace JobRadar.Api.Tests.Cv;

/// <summary>
/// CvPdfRenderer turns approved CV text into an A4 PDF in memory. Every test reads the bytes back with PdfPig's
/// reader: the letters, their positions, the pages and the document information.
/// </summary>
[Collection(CvPdfRendererGroup.Name)]
public sealed class CvPdfRendererTests
{
    private const double Margin = 50;
    private const double Tolerance = 1;

    // ---- AC1: Polish diacritics and English survive -----------------------------------------------------------------

    [Fact]
    public void KeepsEveryPolishDiacriticInBothCasesAndTheEnglishLine()
    {
        const string lower = "Zażółć gęślą jaźń";
        const string upper = "ZAŻÓŁĆ GĘŚLĄ JAŹŃ";
        const string english = "Synthetic sample CV for a .NET engineer";

        using var pdf = PdfDocument.Open(new CvPdfRenderer().Render($"{lower}\n{upper}\n{english}"));

        var lines = ReadLines(pdf);
        Assert.Equal([lower, upper, english], lines);
    }

    // ---- AC2: wrapping inside the margins ---------------------------------------------------------------------------

    [Fact]
    public void WrapsALongParagraphAndAnOverlongTokenInsideTheMargins()
    {
        var prefix = Enumerable.Repeat("Syntetyczny opis projektu w zespole platformowym", 12).SelectMany(phrase => phrase.Split(' ')).ToArray();
        var longToken = "https://example.test/" + new string('w', 220);
        string[] inputWords = [.. prefix, longToken, "Podsumowanie"];

        using var pdf = PdfDocument.Open(new CvPdfRenderer().Render(string.Join(' ', inputWords)));

        AssertAllLettersInsideMargins(pdf);
        Assert.True(ReadLines(pdf).Count > 3, "The paragraph should wrap onto several lines.");
        var readWords = pdf.GetPages().SelectMany(page => page.GetWords()
                .Select(word => (word.Text, Line: (page.Number, Baseline: Math.Round(word.Letters[0].StartBaseLine.Y, 1)))))
            .ToArray();
        var fragments = readWords[prefix.Length..^1];
        Assert.True(fragments.Length > 1, "The overlong token should break across lines.");
        for (var i = 1; i < fragments.Length; i++)
        {
            Assert.NotEqual(fragments[i - 1].Line, fragments[i].Line);
        }

        string[] reconstructed = [.. readWords.Take(prefix.Length).Select(word => word.Text),
            string.Concat(fragments.Select(fragment => fragment.Text)), readWords[^1].Text];
        Assert.Equal(inputWords, reconstructed);
    }

    // ---- AC3: pagination ------------------------------------------------------------------------------------------

    [Fact]
    public void SplitsLongTextAcrossAtLeastThreePagesWithoutLosingALine()
    {
        var input = MultipageText(lines: 160);

        using var pdf = PdfDocument.Open(new CvPdfRenderer().Render(input));

        Assert.True(pdf.NumberOfPages >= 3, $"Expected at least three pages, got {pdf.NumberOfPages}.");
        AssertAllLettersInsideMargins(pdf);
        var readBack = string.Join(' ', pdf.GetPages().SelectMany(page => page.GetWords()).Select(word => word.Text));
        Assert.Equal(Normalize(input), readBack);
    }

    // ---- AC4: nothing added ---------------------------------------------------------------------------------------

    [Fact]
    public void AddsNoTextAndNoDocumentInformationOfItsOwn()
    {
        const string input = "Anna Przykładowa\nSenior .NET engineer, Kraków\n\nZbudowała syntetyczny system rezerwacji.";

        using var pdf = PdfDocument.Open(new CvPdfRenderer().Render(input));

        var readBack = string.Join(' ', pdf.GetPages().SelectMany(page => page.GetWords()).Select(word => word.Text));
        Assert.Equal(Normalize(input), readBack);
        Assert.Null(pdf.Information.Title);
        Assert.Null(pdf.Information.Author);
        Assert.Null(pdf.Information.Subject);
        Assert.Null(pdf.Information.Keywords);
    }

    // ---- AC5: line breaks and paragraph gaps ------------------------------------------------------------------------

    [Fact]
    public void StartsEachInputLineOnANewLineAndLeavesAGapBetweenParagraphs()
    {
        const string input = "Doświadczenie\r\nPlatforma płatności\n\nEducation\nSynthetic University";

        using var pdf = PdfDocument.Open(new CvPdfRenderer().Render(input));

        var page = Assert.Single(pdf.GetPages());
        var lines = LinesOf(page);
        Assert.Equal(["Doświadczenie", "Platforma płatności", "Education", "Synthetic University"], lines.Select(line => line.Text));
        Assert.All(lines, line => Assert.InRange(line.Left, Margin - Tolerance, Margin + Tolerance));
        var lineHeight = lines[0].Baseline - lines[1].Baseline;
        Assert.True(lineHeight > 0, "Consecutive lines should go down the page.");
        Assert.Equal(lineHeight, lines[2].Baseline - lines[3].Baseline, precision: 1);
        Assert.True(lines[1].Baseline - lines[2].Baseline > lineHeight + Tolerance, "The second paragraph should start below a gap.");
    }

    // ---- AC6: in memory, no files, no network -----------------------------------------------------------------------

    [Fact]
    public void RendersInMemoryWithoutCreatingFilesOrMakingHttpRequests()
    {
        var watched = Directory.CreateTempSubdirectory("cv-pdf-renderer-");
        var originalDirectory = Directory.GetCurrentDirectory();
        var originalTmp = Environment.GetEnvironmentVariable("TMPDIR");
        var fileEvents = new List<string>();
        using var watcher = new FileSystemWatcher(watched.FullName) { IncludeSubdirectories = true };
        watcher.Created += (_, e) => { lock (fileEvents) { fileEvents.Add(e.Name ?? "?"); } };
        watcher.Changed += (_, e) => { lock (fileEvents) { fileEvents.Add(e.Name ?? "?"); } };
        watcher.Renamed += (_, e) => { lock (fileEvents) { fileEvents.Add(e.Name ?? "?"); } };
        using var http = new HttpRequestCounter();
        try
        {
            Environment.SetEnvironmentVariable("TMPDIR", watched.FullName);
            Directory.SetCurrentDirectory(watched.FullName);
            watcher.EnableRaisingEvents = true;

            var bytes = new CvPdfRenderer().Render(MultipageText(lines: 120));

            Thread.Sleep(200);
            using var pdf = PdfDocument.Open(bytes);
            Assert.True(pdf.NumberOfPages >= 2);
        }
        finally
        {
            watcher.EnableRaisingEvents = false;
            Directory.SetCurrentDirectory(originalDirectory);
            Environment.SetEnvironmentVariable("TMPDIR", originalTmp);
        }

        try
        {
            lock (fileEvents)
            {
                Assert.Empty(fileEvents);
            }

            Assert.Empty(watched.EnumerateFileSystemInfos("*", SearchOption.AllDirectories));
            Assert.Equal(0, http.Requests);
        }
        finally
        {
            watched.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TheHttpRequestCounterSeesAnOutgoingRequest()
    {
        // Control for AC6: the same listener does observe a request, so its zero count above means something.
        using var http = new HttpRequestCounter();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync(new Uri("http://127.0.0.1:1/")));

        Assert.True(http.Requests > 0);
    }

    // ---- AC7: no text, no PDF ---------------------------------------------------------------------------------------

    [Fact]
    public void RefusesNullText()
    {
        string? missing = null;

        Assert.Throws<ArgumentNullException>(() => new CvPdfRenderer().Render(missing));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" \r\n\t\n ")]
    public void RefusesEmptyOrWhitespaceOnlyText(string text)
    {
        var error = Assert.Throws<ArgumentException>(() => new CvPdfRenderer().Render(text));
        Assert.IsNotType<ArgumentNullException>(error);
    }

    // ---- AC8: a character the font can't draw -----------------------------------------------------------------------

    [Fact]
    public void RefusesACharacterWithoutAGlyphAndKeepsTheTextOutOfTheMessage()
    {
        const string canary = "Kanarek7731";
        const string emoji = "\U0001F680";

        var error = Assert.Throws<ArgumentException>(() => new CvPdfRenderer().Render($"Projekt {canary}{emoji} gotowy"));

        Assert.DoesNotContain(canary, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(emoji, error.Message, StringComparison.Ordinal);
    }

    // ---- AC9: the font ships in the assembly ------------------------------------------------------------------------

    [Fact]
    public void TheFontIsAnEmbeddedResourceOfTheApiAssembly()
    {
        var names = typeof(CvPdfRenderer).Assembly.GetManifestResourceNames();

        Assert.Contains("JobRadar.Api.Cv.Fonts.LiberationSans-Regular.ttf", names);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private static string MultipageText(int lines)
    {
        var text = new StringBuilder();
        for (var i = 1; i <= lines; i++)
        {
            text.Append(i % 2 == 0
                ? $"Wiersz {i}: zażółć gęślą jaźń, wdrożył usługę w Łodzi i Gdańsku."
                : $"Line {i}: built a synthetic booking service for a fictional company.");
            text.Append('\n');
        }

        return text.ToString();
    }

    private static string Normalize(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static List<string> ReadLines(PdfDocument pdf) =>
        pdf.GetPages().SelectMany(LinesOf).Select(line => line.Text).ToList();

    private static List<(string Text, double Baseline, double Left)> LinesOf(Page page) =>
        page.GetWords()
            .GroupBy(word => Math.Round(word.Letters[0].StartBaseLine.Y, 1))
            .OrderByDescending(group => group.Key)
            .Select(group =>
            {
                var ordered = group.OrderBy(word => word.BoundingBox.Left).ToList();
                return (string.Join(' ', ordered.Select(word => word.Text)), group.Key, ordered[0].BoundingBox.Left);
            })
            .ToList();

    private static void AssertAllLettersInsideMargins(PdfDocument pdf)
    {
        foreach (var page in pdf.GetPages())
        {
            Assert.NotEmpty(page.Letters);
            foreach (var letter in page.Letters)
            {
                var box = letter.BoundingBox;
                Assert.InRange(box.Left, Margin - Tolerance, page.Width - Margin + Tolerance);
                Assert.InRange(box.Right, Margin - Tolerance, page.Width - Margin + Tolerance);
                Assert.InRange(box.Bottom, Margin - Tolerance, page.Height - Margin + Tolerance);
                Assert.InRange(box.Top, Margin - Tolerance, page.Height - Margin + Tolerance);
            }
        }
    }

    /// <summary>Counts HttpClient requests through the System.Net.Http diagnostic listener while it is alive.</summary>
    private sealed class HttpRequestCounter : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly IDisposable _all;
        private readonly List<IDisposable> _subscriptions = [];
        private int _requests;

        public HttpRequestCounter() => _all = DiagnosticListener.AllListeners.Subscribe(this);

        public int Requests => Volatile.Read(ref _requests);

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "HttpHandlerDiagnosticListener")
            {
                lock (_subscriptions)
                {
                    _subscriptions.Add(value.Subscribe(this));
                }
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key is "System.Net.Http.Request" or "System.Net.Http.HttpRequestOut.Start")
            {
                Interlocked.Increment(ref _requests);
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            _all.Dispose();
            lock (_subscriptions)
            {
                _subscriptions.ForEach(subscription => subscription.Dispose());
            }
        }
    }
}

/// <summary>
/// The renderer tests move TMPDIR and the working directory and listen for HTTP requests process-wide, so they run on
/// their own, after the parallel classes.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CvPdfRendererGroup
{
    public const string Name = "CvPdfRenderer";
}
