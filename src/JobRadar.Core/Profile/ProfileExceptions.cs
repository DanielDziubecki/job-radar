namespace JobRadar.Core.Profile;

/// <summary>
/// The profile text breaks the documented format. The message names only the section label (or
/// <see cref="ProfileParser.UnknownSectionHeading"/>), a 1-based line number for a single-line fault, and a
/// fixed reason: never any text from the file.
/// </summary>
public sealed class ProfileFormatException : FormatException
{
    /// <summary>Creates the exception for a fault in <paramref name="section"/>.</summary>
    public ProfileFormatException(string section, int? lineNumber, string reason)
        : base(lineNumber is { } line
            ? $"Profile section '{section}', line {line}: {reason}"
            : $"Profile section '{section}': {reason}")
    {
        Section = section;
        LineNumber = lineNumber;
        Reason = reason;
    }

    /// <summary>The section label, or <see cref="ProfileParser.UnknownSectionHeading"/>.</summary>
    public string Section { get; }

    /// <summary>The 1-based line at fault, or null when the fault is not one line.</summary>
    public int? LineNumber { get; }

    /// <summary>The fixed reason.</summary>
    public string Reason { get; }
}

/// <summary>
/// The profile could not be loaded: <c>Profile:Path</c> is not set, or the file is missing, unreadable or
/// malformed. The message holds the setting name, the resolved path and fixed text only, never file content.
/// </summary>
public sealed class ProfileLoadException : Exception
{
    /// <summary>Creates the exception for <paramref name="resolvedPath"/> (null when no path is set).</summary>
    public ProfileLoadException(string? resolvedPath, string reason, ProfileFormatException? format = null)
        : base(BuildMessage(resolvedPath, reason, format), format)
    {
        ResolvedPath = resolvedPath;
        Reason = reason;
    }

    /// <summary>The resolved profile path, or null when none is set.</summary>
    public string? ResolvedPath { get; }

    /// <summary>The fixed reason.</summary>
    public string Reason { get; }

    private static string BuildMessage(string? path, string reason, ProfileFormatException? format)
    {
        if (path is null)
        {
            return $"The profile is not configured: {ProfileOptions.PathSetting} is not set.";
        }

        var detail = format is null ? reason : $"{reason} ({format.Message})";
        return $"The profile could not be loaded from {ProfileOptions.PathSetting} '{path}': {detail}.";
    }
}
