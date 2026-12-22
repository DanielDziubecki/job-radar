using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace JobRadar.Core.Grounding;

/// <summary>Where a chunk of the owner's material comes from.</summary>
public enum MaterialSourceKind
{
    /// <summary>The CV's extracted text (<c>owner_cv</c>; source id is <see cref="Storage.OwnerCv.SingletonId"/>).</summary>
    Cv,

    /// <summary>The body of one project or note (<c>owner_material</c>; source id is its id).</summary>
    Material,
}

/// <summary>
/// One chunk of a source: the source reference, its 0-based position in the source, its text and the lowercase
/// SHA-256 hex of that text. Private data: never logged.
/// </summary>
public sealed record SourceChunk(MaterialSourceKind SourceKind, long SourceId, int Ordinal, string Text, string TextHash);

/// <summary>
/// Cuts a source's text into stable chunks of at most <see cref="MaxChunkLength"/> characters. Pure and
/// deterministic: CRLF→LF, paragraphs split on blank lines and trimmed, whitespace-only paragraphs dropped, then
/// whole paragraphs packed in order (joined by a blank line). A paragraph longer than the cap is split at the last
/// whitespace at or before the cap, or hard-cut at the cap when there is none.
/// </summary>
public static partial class SourceChunker
{
    /// <summary>The longest chunk, in .NET characters.</summary>
    public const int MaxChunkLength = 800;

    private const string ParagraphSeparator = "\n\n";

    /// <summary>The chunks of <paramref name="text"/>, ordinals from 0; none for an empty or whitespace-only text.</summary>
    public static IReadOnlyList<SourceChunk> Chunk(MaterialSourceKind kind, long sourceId, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var pieces = new List<string>();
        var current = new StringBuilder();

        foreach (var paragraph in Paragraphs(text))
        {
            if (paragraph.Length > MaxChunkLength)
            {
                Flush(pieces, current);
                var remaining = paragraph;
                while (remaining.Length > MaxChunkLength)
                {
                    var cut = LastWhitespaceAtOrBefore(remaining, MaxChunkLength);
                    var take = cut > 0 ? cut : MaxChunkLength;
                    pieces.Add(remaining[..take].TrimEnd());
                    remaining = remaining[take..].TrimStart();
                }

                current.Append(remaining);
                continue;
            }

            if (current.Length > 0 && current.Length + ParagraphSeparator.Length + paragraph.Length > MaxChunkLength)
            {
                Flush(pieces, current);
            }

            if (current.Length > 0)
            {
                current.Append(ParagraphSeparator);
            }

            current.Append(paragraph);
        }

        Flush(pieces, current);
        return pieces.Select((piece, ordinal) => new SourceChunk(kind, sourceId, ordinal, piece, Hash(piece))).ToList();
    }

    /// <summary>The lowercase SHA-256 hex of <paramref name="text"/>'s UTF-8 bytes.</summary>
    public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static IEnumerable<string> Paragraphs(string text) =>
        BlankLine().Split(text.Replace("\r\n", "\n", StringComparison.Ordinal))
            .Select(p => p.Trim())
            .Where(p => p.Length > 0);

    private static int LastWhitespaceAtOrBefore(string text, int index)
    {
        for (var i = Math.Min(index, text.Length - 1); i > 0; i--)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static void Flush(List<string> pieces, StringBuilder current)
    {
        if (current.Length > 0)
        {
            pieces.Add(current.ToString());
            current.Clear();
        }
    }

    [GeneratedRegex(@"\n[^\S\n]*\n\s*")]
    private static partial Regex BlankLine();
}
