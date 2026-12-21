using System.Text;
using JobRadar.Core.Cv;
using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Cv;

/// <summary>Each accepted upload of the owner's CV gets its own identity (#176), so a CV version can name the upload it came from.</summary>
public sealed class OwnerCvIdentityTests
{
    private static readonly DateTimeOffset UploadedAt = new(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CreatingTheCvAssignsANonEmptyUploadId()
    {
        var cv = OwnerCv.Create(Encoding.UTF8.GetBytes("fictional bytes"), "fictional.pdf", CvContentType.Pdf, "Fictional text A.", UploadedAt);

        Assert.NotEqual(Guid.Empty, cv.UploadId);
    }

    [Fact]
    public void ReplacingTheCvAssignsAFreshUploadIdEvenForIdenticalBytes()
    {
        var bytes = Encoding.UTF8.GetBytes("fictional bytes");
        var cv = OwnerCv.Create(bytes, "fictional.pdf", CvContentType.Pdf, "Fictional text A.", UploadedAt);
        var first = cv.UploadId;

        cv.Replace(bytes, "fictional.pdf", CvContentType.Pdf, "Fictional text A.", UploadedAt);

        Assert.NotEqual(Guid.Empty, cv.UploadId);
        Assert.NotEqual(first, cv.UploadId);
    }

    [Fact]
    public void ReplacingTheCvStoresTheNewUploadsExtractedText()
    {
        var cv = OwnerCv.Create(Encoding.UTF8.GetBytes("fictional A"), "a.pdf", CvContentType.Pdf, "Fictional text A.", UploadedAt);

        cv.Replace(Encoding.UTF8.GetBytes("fictional B"), "b.docx", CvContentType.Docx, "Fictional text B.", UploadedAt.AddDays(1));

        Assert.Equal("Fictional text B.", cv.ExtractedText);
    }
}
