using System.Text;

namespace JobRadar.Core.Ranking;

/// <summary>Caps the CV text a ranking request carries.</summary>
public static class CvCap
{
    /// <summary>
    /// <paramref name="text"/> cut at the last whole character whose UTF-8 bytes end at or under
    /// <paramref name="maxBytes"/>; text at or under the cap is returned unchanged, and nothing is ever padded.
    /// </summary>
    public static string Apply(string text, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var bytes = 0;
        var end = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > maxBytes)
            {
                break;
            }

            bytes += rune.Utf8SequenceLength;
            end += rune.Utf16SequenceLength;
        }

        return text[..end];
    }
}
