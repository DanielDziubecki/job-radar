using System.Globalization;
using JobRadar.Api.Pages;

namespace JobRadar.Api.Tests.Cv;

/// <summary>The size on the /cv card follows the request culture: a decimal comma and 'B' in Polish, a point and 'bytes' in English.</summary>
public sealed class CvSizeFormatTests
{
    [Theory]
    [InlineData(512L, "512 B")]
    [InlineData(2048L, "2 KB")]
    [InlineData(1_258_291L, "1,2 MB")]
    public void PolishSizesUseBAndADecimalComma(long bytes, string expected) =>
        Assert.Equal(expected, CvModel.FormatSize(bytes, CultureInfo.GetCultureInfo("pl-PL"), "B"));

    [Theory]
    [InlineData(512L, "512 bytes")]
    [InlineData(2048L, "2 KB")]
    [InlineData(1_258_291L, "1.2 MB")]
    public void EnglishSizesUseBytesAndADecimalPoint(long bytes, string expected) =>
        Assert.Equal(expected, CvModel.FormatSize(bytes, CultureInfo.GetCultureInfo("en-GB"), "bytes"));
}
