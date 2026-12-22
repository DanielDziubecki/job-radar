using System.Security.Cryptography;
using System.Text;
using JobRadar.Core.Grounding;

namespace JobRadar.Worker.Tests.Grounding;

/// <summary>#137 AC1, AC2: the pure chunker of the CV and owner material, without a database or an LLM.</summary>
public sealed class SourceChunkerTests
{
    private static readonly string ShortParagraph = "Fictional Anna led a payments team of five engineers for two years.";
    private static readonly string SecondShortParagraph = "She moved a fictional monolith to event-driven services on Kubernetes.";

    // 1,100 characters of words: over the 800 cap, so it must be split at whitespace.
    private static readonly string LongParagraph = string.Join(' ', Enumerable.Range(0, 100).Select(i => $"word{i:D5}"));

    // 1,000 characters with no whitespace: must be hard-cut at 800.
    private static readonly string UnbrokenParagraph = new('x', 1000);

    private static string FictionalText() =>
        string.Join("\n\n", ShortParagraph, SecondShortParagraph, LongParagraph, "   ", UnbrokenParagraph, "Closing fictional note.");

    [Fact]
    public void ChunkingTheSameTextTwiceReturnsIdenticalChunks()
    {
        var first = SourceChunker.Chunk(MaterialSourceKind.Material, 7, FictionalText());
        var second = SourceChunker.Chunk(MaterialSourceKind.Material, 7, FictionalText());

        Assert.Equal(first, second);
    }

    [Fact]
    public void EveryChunkCarriesTheSourceReferenceAndOrdinalsInTextOrder()
    {
        var chunks = SourceChunker.Chunk(MaterialSourceKind.Material, 7, FictionalText());

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk => Assert.Equal(MaterialSourceKind.Material, chunk.SourceKind));
        Assert.All(chunks, chunk => Assert.Equal(7L, chunk.SourceId));
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.Ordinal));
    }

    [Fact]
    public void EveryChunkHashIsTheLowercaseSha256HexOfItsText()
    {
        var chunks = SourceChunker.Chunk(MaterialSourceKind.Material, 7, FictionalText());

        Assert.All(chunks, chunk => Assert.Equal(
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(chunk.Text))), chunk.TextHash));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            SourceChunker.Chunk(MaterialSourceKind.Cv, 1, "abc").Single().TextHash);
    }

    [Fact]
    public void NoChunkIsLongerThan800CharactersOrBlank()
    {
        var chunks = SourceChunker.Chunk(MaterialSourceKind.Material, 7, FictionalText());

        Assert.All(chunks, chunk => Assert.InRange(chunk.Text.Length, 1, SourceChunker.MaxChunkLength));
        Assert.All(chunks, chunk => Assert.False(string.IsNullOrWhiteSpace(chunk.Text)));
        Assert.Equal(800, SourceChunker.MaxChunkLength);
    }

    [Fact]
    public void ParagraphsThatFitAreNeverSplitAcrossChunks()
    {
        var chunks = SourceChunker.Chunk(MaterialSourceKind.Material, 7, FictionalText());

        Assert.Contains(chunks, c => c.Text.Contains(ShortParagraph, StringComparison.Ordinal));
        Assert.Contains(chunks, c => c.Text.Contains(SecondShortParagraph, StringComparison.Ordinal));
        Assert.Contains(chunks, c => c.Text.Contains("Closing fictional note.", StringComparison.Ordinal));
        // The two short paragraphs fit together, so they share the first chunk.
        Assert.Contains(ShortParagraph, chunks[0].Text, StringComparison.Ordinal);
        Assert.Contains(SecondShortParagraph, chunks[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOversizeParagraphIsSplitAtWhitespaceAndOneWithoutWhitespaceIsHardCutAt800()
    {
        var chunks = SourceChunker.Chunk(MaterialSourceKind.Material, 7, FictionalText());

        // No word of the long paragraph is cut in two.
        var words = chunks.SelectMany(c => c.Text.Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries))
            .Where(w => w.StartsWith("word", StringComparison.Ordinal)).ToList();
        Assert.Equal(LongParagraph.Split(' '), words);
        Assert.Contains(chunks, c => c.Text == new string('x', 800));
        Assert.Contains(chunks, c => c.Text.StartsWith(new string('x', 200), StringComparison.Ordinal) && !c.Text.Contains(new string('x', 201), StringComparison.Ordinal));
    }

    [Fact]
    public void TheChunksJoinedInOrderHoldEveryNonWhitespaceCharacterOfTheInput()
    {
        var text = FictionalText();
        var chunks = SourceChunker.Chunk(MaterialSourceKind.Material, 7, text);

        Assert.Equal(NonWhitespace(text), NonWhitespace(string.Concat(chunks.Select(c => c.Text))));
    }

    [Fact]
    public void CrlfInputChunksLikeTheSameTextWithLf()
    {
        var lf = FictionalText();
        var crlf = lf.Replace("\n", "\r\n", StringComparison.Ordinal);

        Assert.Equal(
            SourceChunker.Chunk(MaterialSourceKind.Cv, 1, lf),
            SourceChunker.Chunk(MaterialSourceKind.Cv, 1, crlf));
        Assert.All(SourceChunker.Chunk(MaterialSourceKind.Cv, 1, crlf), c => Assert.DoesNotContain('\r', c.Text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\n \t \r\n\r\n")]
    public void AnEmptyOrWhitespaceOnlyTextHasNoChunks(string text)
    {
        Assert.Empty(SourceChunker.Chunk(MaterialSourceKind.Material, 7, text));
    }

    private static string NonWhitespace(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
}
