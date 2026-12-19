using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace JobRadar.Core.Cv;

/// <summary>The type of a stored CV.</summary>
public enum CvContentType
{
    /// <summary>A PDF.</summary>
    Pdf,

    /// <summary>A Word document (Office Open XML).</summary>
    Docx,
}

/// <summary>The outcome of one extraction: the text and type, or a fixed refusal code (never a parser message).</summary>
public sealed record CvExtraction(CvContentType? ContentType, string? Text, string? Refusal)
{
    /// <summary>True when the text was read.</summary>
    public bool Succeeded => Refusal is null;

    /// <summary>A successful extraction.</summary>
    public static CvExtraction Of(CvContentType type, string text) => new(type, text, null);

    /// <summary>A refusal with a fixed code.</summary>
    public static CvExtraction Refused(string code) => new(null, null, code);
}

/// <summary>Reads the text of an uploaded CV in memory: the seam tests replace.</summary>
public interface ICvTextExtractor
{
    /// <summary>The text of <paramref name="content"/>, named <paramref name="fileName"/>, or a fixed refusal code.</summary>
    CvExtraction Extract(string fileName, byte[] content);
}

/// <summary>Checks the bytes against the extension, then reads a PDF (PdfPig) or DOCX (Open XML SDK) in memory.</summary>
public sealed class CvTextExtractor : ICvTextExtractor
{
    /// <summary>Not a PDF or DOCX, or the bytes don't match the extension.</summary>
    public const string UnsupportedType = "unsupported_type";

    /// <summary>The bytes look right but the file can't be parsed.</summary>
    public const string Malformed = "malformed";

    /// <summary>The file parsed but holds no text (blank, image-only, whitespace only).</summary>
    public const string NoText = "no_text";

    private const string DocumentPart = "word/document.xml";

    private static readonly byte[] PdfSignature = "%PDF-"u8.ToArray();
    private static readonly byte[] ZipSignature = [0x50, 0x4B, 0x03, 0x04];

    /// <inheritdoc />
    public CvExtraction Extract(string fileName, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(content);
        var extension = Path.GetExtension(fileName);
        if (string.Equals(extension, ".pdf", StringComparison.OrdinalIgnoreCase) && content.AsSpan().StartsWith(PdfSignature))
        {
            return Read(CvContentType.Pdf, () => PdfText(content));
        }

        if (string.Equals(extension, ".docx", StringComparison.OrdinalIgnoreCase) && content.AsSpan().StartsWith(ZipSignature))
        {
            return HoldsDocumentPart(content) switch
            {
                true => Read(CvContentType.Docx, () => DocxText(content)),
                false => CvExtraction.Refused(UnsupportedType),
                null => CvExtraction.Refused(Malformed),
            };
        }

        return CvExtraction.Refused(UnsupportedType);
    }

    /// <summary>Runs a parser; any failure is <see cref="Malformed"/> (its message is dropped), blank text is <see cref="NoText"/>.</summary>
    private static CvExtraction Read(CvContentType type, Func<string> parse)
    {
        string text;
        try
        {
            text = parse();
        }
        // A parser can fail in many ways on a hostile file; every one of them is the same fixed code.
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return CvExtraction.Refused(Malformed);
        }

        return string.IsNullOrWhiteSpace(text) ? CvExtraction.Refused(NoText) : CvExtraction.Of(type, text);
    }

    /// <summary>True when the ZIP holds the Word document part, false when it doesn't, null when it isn't a readable ZIP.</summary>
    private static bool? HoldsDocumentPart(byte[] content)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read);
            return zip.Entries.Any(e => string.Equals(e.FullName, DocumentPart, StringComparison.Ordinal));
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static string PdfText(byte[] content)
    {
        using var document = PdfDocument.Open(content, new ParsingOptions { UseLenientParsing = false });
        var text = new StringBuilder();
        foreach (var page in document.GetPages())
        {
            text.AppendLine(ContentOrderTextExtractor.GetText(page));
        }

        return text.ToString();
    }

    private static string DocxText(byte[] content)
    {
        using var document = WordprocessingDocument.Open(new MemoryStream(content, writable: false), isEditable: false);
        var body = document.MainDocumentPart?.Document?.Body ?? throw new InvalidDataException("No document body.");
        var text = new StringBuilder();
        foreach (var paragraph in body.Descendants<DocumentFormat.OpenXml.Wordprocessing.Paragraph>())
        {
            text.AppendLine(paragraph.InnerText);
        }

        return text.ToString();
    }
}
