using System.Text;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.TrueType;
using UglyToad.PdfPig.Fonts.TrueType.Parser;
using UglyToad.PdfPig.Writer;

namespace JobRadar.Api.Cv;

/// <summary>
/// Renders approved CV text as an A4 PDF, in memory: one embedded Unicode font (Liberation Sans, SIL OFL 1.1) at 11 pt,
/// 50 pt margins, word wrapping on measured glyph widths and as many pages as the text needs. Line breaks start a new
/// line and an empty line leaves a paragraph gap. Nothing but the supplied text is drawn, and no metadata is set.
/// </summary>
public sealed class CvPdfRenderer
{
    private const string FontResource = "JobRadar.Api.Cv.Fonts.LiberationSans-Regular.ttf";
    private const string UnsupportedCharacterMessage = "The CV text contains a character the PDF font cannot draw.";
    private const double Margin = 50;
    private const double FontSize = 11;
    private const double LineHeight = 1.4 * FontSize;
    private const double Ascent = FontSize;
    private const double Descent = 0.25 * FontSize;

    private static readonly Lazy<EmbeddedFont> Font = new(EmbeddedFont.Load);

    /// <summary>The PDF of <paramref name="text"/>; refuses null, blank text and characters the font has no glyph for.</summary>
    public byte[] Render(string? text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = Normalize(text);
        if (lines.All(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("The CV text is empty.", nameof(text));
        }

        var font = Font.Value;
        var laidOut = Layout(lines, font);

        using var builder = new PdfDocumentBuilder();
        var added = builder.AddTrueTypeFont(font.Bytes);
        PdfPageBuilder? page = null;
        double baseline = 0;
        foreach (var line in laidOut)
        {
            if (page is null || baseline - LineHeight < Margin + Descent)
            {
                page = builder.AddPage(PageSize.A4);
                baseline = page.PageSize.Top - Margin - Ascent;
            }
            else
            {
                baseline -= LineHeight;
            }

            if (line.Length == 0)
            {
                continue;
            }

            try
            {
                page.AddText(line, FontSize, new PdfPoint(Margin, baseline), added);
            }
            catch (InvalidOperationException)
            {
                // The writer refuses a glyph it cannot encode; its message may quote the text, so it is not kept.
                throw new ArgumentException(UnsupportedCharacterMessage, nameof(text));
            }
        }

        return builder.Build();
    }

    /// <summary>Line breaks split lines; tabs become a space; other control characters are dropped; outer blank lines go.</summary>
    private static List<string> Normalize(string text)
    {
        var cleaned = new StringBuilder(text.Length);
        foreach (var c in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'))
        {
            if (c is '\n')
            {
                cleaned.Append(c);
            }
            else if (c is '\t')
            {
                cleaned.Append(' ');
            }
            else if (!char.IsControl(c))
            {
                cleaned.Append(c);
            }
        }

        var lines = cleaned.ToString().Split('\n').Select(line => line.TrimEnd()).ToList();
        while (lines.Count > 0 && lines[0].Length == 0)
        {
            lines.RemoveAt(0);
        }

        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    /// <summary>Every printed line, in order; an empty string is a blank line (a paragraph gap).</summary>
    private static List<string> Layout(List<string> lines, EmbeddedFont font)
    {
        var width = PageWidth() - 2 * Margin;
        var output = new List<string>();
        foreach (var line in lines)
        {
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                output.Add(string.Empty);
                continue;
            }

            var current = new StringBuilder();
            foreach (var word in words)
            {
                var candidate = current.Length == 0 ? word : current + " " + word;
                if (font.Width(candidate) <= width)
                {
                    current.Clear().Append(candidate);
                    continue;
                }

                if (current.Length > 0)
                {
                    output.Add(current.ToString());
                    current.Clear();
                }

                foreach (var c in word)
                {
                    if (current.Length > 0 && font.Width(current.ToString() + c) > width)
                    {
                        output.Add(current.ToString());
                        current.Clear();
                    }

                    current.Append(c);
                }
            }

            output.Add(current.ToString());
        }

        return output;
    }

    private static double PageWidth()
    {
        using var builder = new PdfDocumentBuilder();
        return builder.AddPage(PageSize.A4).PageSize.Width;
    }

    /// <summary>The font's bytes, read once from the assembly, and its parsed tables for glyph lookup and widths.</summary>
    private sealed class EmbeddedFont
    {
        private readonly TrueTypeFont _parsed;
        private readonly double _unitsPerEm;

        private EmbeddedFont(byte[] bytes)
        {
            Bytes = bytes;
            _parsed = TrueTypeFontParser.Parse(new TrueTypeDataBytes(bytes));
            _unitsPerEm = _parsed.GetUnitsPerEm();
        }

        public byte[] Bytes { get; }

        public static EmbeddedFont Load()
        {
            using var resource = typeof(CvPdfRenderer).Assembly.GetManifestResourceStream(FontResource)
                ?? throw new InvalidOperationException("The embedded CV font is missing.");
            using var buffer = new MemoryStream();
            resource.CopyTo(buffer);
            return new EmbeddedFont(buffer.ToArray());
        }

        /// <summary>The advance width of <paramref name="text"/> at the body size, in points.</summary>
        public double Width(string text)
        {
            double units = 0;
            foreach (var c in text)
            {
                if (char.IsSurrogate(c) || !_parsed.TryGetAdvanceWidth(c, out var advance) || !HasGlyph(c))
                {
                    throw new ArgumentException(UnsupportedCharacterMessage, nameof(text));
                }

                units += advance;
            }

            return units * FontSize / _unitsPerEm;
        }

        private bool HasGlyph(char c) =>
            _parsed.WindowsUnicodeCMap is { } cmap && cmap.CharacterCodeToGlyphIndex(c) != 0;
    }
}
