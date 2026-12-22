namespace JobRadar.Core.Storage;

/// <summary>The language the app is shown in: Polish (the default) or English.</summary>
public enum AppLanguage
{
    /// <summary>Polish, the default when nothing is stored.</summary>
    Pl,

    /// <summary>English.</summary>
    En,
}

/// <summary>
/// The app's non-private settings (<c>app_settings</c>): the one row (<see cref="SingletonId"/>), not seeded by its
/// migration. A missing row means Polish. Not behind the private-data guard, so it works in production.
/// </summary>
public sealed class AppSettings
{
    /// <summary>The id of the only row.</summary>
    public const int SingletonId = 1;

    /// <summary>Creates the row with <paramref name="language"/> at <paramref name="updatedAt"/>.</summary>
    public AppSettings(string language, DateTimeOffset updatedAt)
    {
        Id = SingletonId;
        Language = language;
        UpdatedAt = updatedAt.ToUniversalTime();
    }

    /// <summary>Always <see cref="SingletonId"/>.</summary>
    public int Id { get; private set; }

    /// <summary>The two-letter language code, 'pl' or 'en' (checked).</summary>
    public string Language { get; private set; }

    /// <summary>When the language was last set, in UTC.</summary>
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Sets <paramref name="language"/> at <paramref name="updatedAt"/>.</summary>
    public void SetLanguage(string language, DateTimeOffset updatedAt)
    {
        Language = language;
        UpdatedAt = updatedAt.ToUniversalTime();
    }
}
