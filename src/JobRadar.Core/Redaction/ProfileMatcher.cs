using System.Text;

namespace JobRadar.Core.Redaction;

/// <summary>
/// Decides whether a telemetry value carries profile text. A value matches when, whitespace-normalized
/// (each whitespace run collapsed to one space, then trimmed), it equals the whole profile or one of its
/// non-blank lines, or contains any <see cref="WindowLength"/>-char window of the normalized profile; or when
/// its original text contains any <see cref="WindowLength"/>-char window of the original profile text.
/// Comparisons are ordinal. A blank profile matches nothing.
/// </summary>
public sealed class ProfileMatcher
{
    /// <summary>The shortest run of profile text that counts as a leak inside another value.</summary>
    public const int WindowLength = 20;

    private readonly HashSet<string> _wholeValues = new(StringComparer.Ordinal);
    private readonly HashSet<string> _normalizedWindows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rawWindows = new(StringComparer.Ordinal);

    public ProfileMatcher(string? profileText)
    {
        var normalized = Normalize(profileText ?? string.Empty);
        if (normalized.Length == 0)
        {
            return;
        }

        var raw = profileText!;
        _wholeValues.Add(normalized);
        // StringReader.ReadLine ends a line at LF, CR or CRLF, so every profile line counts whatever its line ending.
        using (var reader = new StringReader(raw))
        {
            while (reader.ReadLine() is { } line)
            {
                var normalizedLine = Normalize(line);
                if (normalizedLine.Length > 0)
                {
                    _wholeValues.Add(normalizedLine);
                }
            }
        }

        AddWindows(_normalizedWindows, normalized);
        AddWindows(_rawWindows, raw);
    }

    /// <summary>True when there is profile text to look for.</summary>
    public bool IsActive => _wholeValues.Count > 0;

    /// <summary>True when <paramref name="value"/> carries profile text by the rules above.</summary>
    public bool Matches(string? value)
    {
        if (value is null || !IsActive)
        {
            return false;
        }

        var normalized = Normalize(value);
        return _wholeValues.Contains(normalized)
            || ContainsWindow(_normalizedWindows, normalized)
            || ContainsWindow(_rawWindows, value);
    }

    /// <summary>Collapses each whitespace run to one space and trims.</summary>
    public static string Normalize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    private static void AddWindows(HashSet<string> windows, string text)
    {
        for (var start = 0; start + WindowLength <= text.Length; start++)
        {
            windows.Add(text.Substring(start, WindowLength));
        }
    }

    private static bool ContainsWindow(HashSet<string> windows, string text)
    {
        if (windows.Count == 0)
        {
            return false;
        }

        var lookup = windows.GetAlternateLookup<ReadOnlySpan<char>>();
        for (var start = 0; start + WindowLength <= text.Length; start++)
        {
            if (lookup.Contains(text.AsSpan(start, WindowLength)))
            {
                return true;
            }
        }

        return false;
    }
}
