using System.Text;

namespace JobRadar.Core.Grounding;

/// <summary>One retrieved chunk of the owner's material: its opaque id and its text.</summary>
public sealed record GroundingSource(string ChunkId, string Text);

/// <summary>
/// The outcome of <see cref="GroundingValidator.Validate"/>: the kept claims in answer order, and the counts
/// of kept and removed claims, with the removed count per reason.
/// </summary>
public sealed record GroundingResult(
    HelperAnswer KeptAnswer,
    int TotalCount,
    int KeptCount,
    int RemovedCount,
    IReadOnlyDictionary<string, int> RemovedCounts);

/// <summary>
/// Removes every claim that is not grounded in the retrieved chunks. Pure: no I/O, no logging of claim or chunk text.
/// </summary>
public static class GroundingValidator
{
    /// <summary>Validates <paramref name="answer"/> against the retrieved <paramref name="sources"/>.</summary>
    public static GroundingResult Validate(HelperAnswer answer, IReadOnlyList<GroundingSource> sources)
    {
        var chunks = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            chunks[source.ChunkId] = source.Text;
        }

        var kept = new List<GroundedClaim>();
        var removedCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["no_citation"] = 0,
            ["unknown_chunk"] = 0,
            ["no_overlap"] = 0,
            ["multiple_sentences"] = 0,
            ["cover_letter_incomplete"] = 0,
        };

        // The first rule a claim fails is its removal reason; cover letters are all-or-nothing on top of that.
        var reasons = new string?[answer.Claims.Count];
        var coverLetterFailed = false;
        for (var i = 0; i < answer.Claims.Count; i++)
        {
            reasons[i] = RemovalReason(answer.Claims[i], chunks);
            if (answer.Claims[i].Section == ClaimSection.CoverLetter && reasons[i] is not null)
            {
                coverLetterFailed = true;
            }
        }

        for (var i = 0; i < answer.Claims.Count; i++)
        {
            var reason = reasons[i];
            if (reason is null && answer.Claims[i].Section == ClaimSection.CoverLetter && coverLetterFailed)
            {
                reason = "cover_letter_incomplete";
            }

            if (reason is null)
            {
                kept.Add(answer.Claims[i]);
            }
            else
            {
                removedCounts[reason]++;
            }
        }

        var total = answer.Claims.Count;
        return new GroundingResult(new HelperAnswer(kept), total, kept.Count, total - kept.Count, removedCounts);
    }

    /// <summary>The first grounding rule the claim fails, or null when it passes them all.</summary>
    private static string? RemovalReason(GroundedClaim claim, Dictionary<string, string> chunks)
    {
        if (claim.CitedChunkIds.Count == 0)
        {
            return "no_citation";
        }

        if (claim.CitedChunkIds.Any(id => !chunks.ContainsKey(id)))
        {
            return "unknown_chunk";
        }

        var claimTokens = Tokens(claim.Text);
        if (claim.CitedChunkIds.Any(id => !claimTokens.Overlaps(Tokens(chunks[id]))))
        {
            return "no_overlap";
        }

        if (claim.Section == ClaimSection.CoverLetter && HasMultipleSentences(claim.Text))
        {
            return "multiple_sentences";
        }

        return null;
    }

    /// <summary>
    /// True when a terminal punctuation mark, optional closing quotes or brackets, whitespace and more text follow:
    /// more than one sentence. Fails closed on abbreviations like 'e.g. ' (the MVP decision).
    /// </summary>
    private static bool HasMultipleSentences(string text)
    {
        var trimmed = text.Trim();
        for (var i = 0; i < trimmed.Length; i++)
        {
            if (trimmed[i] is not ('.' or '!' or '?'))
            {
                continue;
            }

            var j = i + 1;
            while (j < trimmed.Length && IsClosingQuoteOrBracket(trimmed[j]))
            {
                j++;
            }

            if (j >= trimmed.Length || !char.IsWhiteSpace(trimmed[j]))
            {
                continue;
            }

            while (j < trimmed.Length && char.IsWhiteSpace(trimmed[j]))
            {
                j++;
            }

            if (j < trimmed.Length)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsClosingQuoteOrBracket(char c) => c is '"' or '\'' or '”' or '’' or '»' or ')' or ']';

    /// <summary>The maximal runs of letters or digits of at least four runes, lowercased invariantly, diacritics kept.</summary>
    private static HashSet<string> Tokens(string text)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var start = 0;
        var offset = 0;
        var runeCount = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                runeCount++;
            }
            else
            {
                AddToken();
                runeCount = 0;
                start = offset + rune.Utf16SequenceLength;
            }

            offset += rune.Utf16SequenceLength;
        }

        AddToken();
        return tokens;

        void AddToken()
        {
            if (runeCount >= 4)
            {
                tokens.Add(text[start..offset].ToLowerInvariant());
            }
        }
    }
}
