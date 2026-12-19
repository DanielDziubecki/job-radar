using System.Text;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Cv;

namespace JobRadar.Worker.Tests.Cv;

/// <summary>
/// CvTextExtractor on synthetic files built in code: the text of a good PDF and DOCX, and the fixed refusal code of
/// each bad file. No real CV data.
/// </summary>
public sealed class CvTextExtractorTests
{
    private readonly CvTextExtractor _extractor = new();

    [Fact]
    public void ATextPdfGivesItsTextAndThePdfType()
    {
        var pdf = CvFixtures.Pdf("Fictional engineer builds synthetic pipelines");

        var result = _extractor.Extract("cv.pdf", pdf);

        Assert.True(result.Succeeded);
        Assert.Equal(CvContentType.Pdf, result.ContentType);
        Assert.Contains("Fictional engineer builds synthetic pipelines", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ADocxGivesItsTextAndTheDocxType()
    {
        var docx = CvFixtures.Docx("Made-up developer with imaginary skills");

        var result = _extractor.Extract("cv.DOCX", docx);

        Assert.True(result.Succeeded);
        Assert.Equal(CvContentType.Docx, result.ContentType);
        Assert.Contains("Made-up developer with imaginary skills", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ATextFileIsAnUnsupportedType()
    {
        var result = _extractor.Extract("cv.txt", Encoding.UTF8.GetBytes("Plain fictional text."));

        Assert.Equal(CvTextExtractor.UnsupportedType, result.Refusal);
    }

    [Fact]
    public void APngIsAnUnsupportedType()
    {
        var result = _extractor.Extract("cv.png", CvFixtures.Png());

        Assert.Equal(CvTextExtractor.UnsupportedType, result.Refusal);
    }

    [Fact]
    public void AnExecutableRenamedToPdfIsAnUnsupportedType()
    {
        var result = _extractor.Extract("cv.pdf", CvFixtures.Executable());

        Assert.Equal(CvTextExtractor.UnsupportedType, result.Refusal);
    }

    [Fact]
    public void ADocxRenamedToPdfIsAnUnsupportedType()
    {
        var result = _extractor.Extract("cv.pdf", CvFixtures.Docx("Fictional text."));

        Assert.Equal(CvTextExtractor.UnsupportedType, result.Refusal);
    }

    [Fact]
    public void APdfRenamedToDocxIsAnUnsupportedType()
    {
        var result = _extractor.Extract("cv.docx", CvFixtures.Pdf("Fictional text."));

        Assert.Equal(CvTextExtractor.UnsupportedType, result.Refusal);
    }

    [Fact]
    public void ATruncatedPdfIsMalformed()
    {
        var pdf = CvFixtures.Pdf("Fictional engineer builds synthetic pipelines");

        var result = _extractor.Extract("cv.pdf", pdf.AsSpan(0, 40).ToArray());

        Assert.Equal(CvTextExtractor.Malformed, result.Refusal);
    }

    [Fact]
    public void APdfHeaderFollowedByGarbageIsMalformed()
    {
        var result = _extractor.Extract("cv.pdf", Encoding.ASCII.GetBytes("%PDF-1.7\nthis is not a real pdf body at all"));

        Assert.Equal(CvTextExtractor.Malformed, result.Refusal);
    }

    [Fact]
    public void ADocxZipWithoutTheDocumentPartIsAnUnsupportedType()
    {
        var result = _extractor.Extract("cv.docx", CvFixtures.ZipWithout("word/document.xml"));

        Assert.Equal(CvTextExtractor.UnsupportedType, result.Refusal);
    }

    [Fact]
    public void ACorruptDocxIsMalformed()
    {
        var result = _extractor.Extract("cv.docx", CvFixtures.CorruptDocx("Fictional text."));

        Assert.Equal(CvTextExtractor.Malformed, result.Refusal);
    }

    [Fact]
    public void ABlankPdfHasNoText()
    {
        var result = _extractor.Extract("cv.pdf", CvFixtures.BlankPdf());

        Assert.Equal(CvTextExtractor.NoText, result.Refusal);
    }

    [Fact]
    public void ADocxWithOnlyWhitespaceHasNoText()
    {
        var result = _extractor.Extract("cv.docx", CvFixtures.Docx("   \t  "));

        Assert.Equal(CvTextExtractor.NoText, result.Refusal);
    }

    [Fact]
    public void AnEmptyFileIsAnUnsupportedType()
    {
        var result = _extractor.Extract("cv.pdf", []);

        Assert.Equal(CvTextExtractor.UnsupportedType, result.Refusal);
    }
}
