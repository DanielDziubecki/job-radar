using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace JobRadar.Core.Storage;

/// <summary>Why a preferences text can't be saved: a fixed reason code, never the text.</summary>
public enum PreferencesRejection
{
    /// <summary>The text is valid.</summary>
    None,

    /// <summary>The text is empty or whitespace only.</summary>
    Blank,

    /// <summary>The text is longer than <see cref="OwnerProfile.MaxPreferencesLength"/> characters (after CRLF→LF).</summary>
    TooLong,
}

/// <summary>
/// The owner's profile in the database (<c>owner_profile</c>): the one row (<see cref="SingletonId"/>) with the
/// free-text preferences the ranking model reads, the structured hard filters (a JSON array, <c>[]</c> until M1-T9
/// edits them) and the version: the lowercase SHA-256 hex of the UTF-8 canonical JSON
/// <c>{"preferences":&lt;text&gt;,"hardFilters":&lt;stored JSON&gt;}</c>. Saving the same content keeps the version.
/// </summary>
public sealed class OwnerProfile
{
    /// <summary>The id of the only row.</summary>
    public const int SingletonId = 1;

    /// <summary>The longest preferences text, in .NET characters after CRLF→LF.</summary>
    public const int MaxPreferencesLength = 8000;

    /// <summary>The stored hard filters while none are set.</summary>
    public const string NoHardFilters = "[]";

    private OwnerProfile(string preferences, string hardFilters, string version, DateTimeOffset updatedAt)
    {
        Id = SingletonId;
        Preferences = preferences;
        HardFilters = hardFilters;
        Version = version;
        UpdatedAt = updatedAt;
    }

    /// <summary>Always <see cref="SingletonId"/>.</summary>
    public int Id { get; private set; }

    /// <summary>The free-text preferences (LF line endings).</summary>
    public string Preferences { get; private set; }

    /// <summary>The hard filters as a JSON array.</summary>
    public string HardFilters { get; private set; }

    /// <summary>The SHA-256 of the canonical content.</summary>
    public string Version { get; private set; }

    /// <summary>When the row was last saved, in UTC.</summary>
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>The first row, with <paramref name="preferences"/> (validated) and no hard filters.</summary>
    public static OwnerProfile Create(string preferences, DateTimeOffset updatedAt)
    {
        var text = Validated(preferences);
        return new OwnerProfile(text, NoHardFilters, ComputeVersion(text, NoHardFilters), Truncate(updatedAt));
    }

    /// <summary>Replaces the preferences (validated), and recomputes the version and the update time.</summary>
    public void SetPreferences(string preferences, DateTimeOffset updatedAt)
    {
        var text = Validated(preferences);
        Preferences = text;
        Version = ComputeVersion(text, HardFilters);
        UpdatedAt = Truncate(updatedAt);
    }

    /// <summary>
    /// Replaces the hard filters with <paramref name="hardFiltersJson"/> (a JSON array), and recomputes the version and
    /// the update time.
    /// </summary>
    public void SetHardFilters(string hardFiltersJson, DateTimeOffset updatedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hardFiltersJson);
        HardFilters = hardFiltersJson;
        Version = ComputeVersion(Preferences, hardFiltersJson);
        UpdatedAt = Truncate(updatedAt);
    }

    /// <summary>CRLF→LF: the form the text is stored, counted and hashed in.</summary>
    public static string Normalize(string preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return preferences.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>Why <paramref name="preferences"/> (normalized) can't be saved, or <see cref="PreferencesRejection.None"/>.</summary>
    public static PreferencesRejection Check(string? preferences)
    {
        if (string.IsNullOrWhiteSpace(preferences))
        {
            return PreferencesRejection.Blank;
        }

        return Normalize(preferences).Length > MaxPreferencesLength ? PreferencesRejection.TooLong : PreferencesRejection.None;
    }

    /// <summary>The lowercase SHA-256 hex of the UTF-8 canonical JSON of the content.</summary>
    public static string ComputeVersion(string preferences, string hardFiltersJson)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentException.ThrowIfNullOrWhiteSpace(hardFiltersJson);
        using var filters = JsonDocument.Parse(hardFiltersJson);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("preferences", preferences);
            writer.WritePropertyName("hardFilters");
            filters.RootElement.WriteTo(writer);
            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }

    private static string Validated(string preferences)
    {
        var rejection = Check(preferences);
        if (rejection != PreferencesRejection.None)
        {
            throw new ArgumentException($"The preferences can't be saved ({rejection}).", nameof(preferences));
        }

        return Normalize(preferences);
    }

    /// <summary>To whole microseconds in UTC, as Postgres stores it.</summary>
    private static DateTimeOffset Truncate(DateTimeOffset at)
    {
        var utc = at.ToUniversalTime();
        return utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerMicrosecond));
    }
}
