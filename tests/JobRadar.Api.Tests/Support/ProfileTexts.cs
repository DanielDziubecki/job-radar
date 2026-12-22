using System.Globalization;
using System.Resources;
using Npgsql;

namespace JobRadar.Api.Tests.Support;

/// <summary>
/// The texts of /profile as its resources hold them (src/JobRadar.Api/Resources/Pages/Profile*.resx), and the owner's
/// stored language. Polish is the app's default, so a test that expects English stores 'en' first.
/// </summary>
public static class ProfileTexts
{
    private static readonly ResourceManager Resources = new("JobRadar.Api.Resources.Pages.Profile", typeof(Program).Assembly);

    /// <summary>The Polish culture the app uses.</summary>
    public static CultureInfo Polish { get; } = CultureInfo.GetCultureInfo("pl-PL");

    /// <summary>The English culture the app uses.</summary>
    public static CultureInfo English { get; } = CultureInfo.GetCultureInfo("en-GB");

    /// <summary>The Polish text of <paramref name="key"/>, formatted with <paramref name="args"/>.</summary>
    public static string Pl(string key, params object[] args) => Text(key, Polish, args);

    /// <summary>The English text of <paramref name="key"/>, formatted with <paramref name="args"/>.</summary>
    public static string En(string key, params object[] args) => Text(key, English, args);

    private static string Text(string key, CultureInfo culture, object[] args)
    {
        var value = Resources.GetString(key, culture) ?? throw new InvalidOperationException($"No resource '{key}'.");
        return args.Length == 0 ? value : string.Format(culture, value, args);
    }

    /// <summary>Stores <paramref name="code"/> ('pl' or 'en') as the owner's language in app_settings.</summary>
    public static async Task StoreLanguageAsync(string db, string code)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO app_settings (id, language, updated_at) VALUES (1, @code, now()) ON CONFLICT (id) DO UPDATE SET language = EXCLUDED.language",
            connection);
        command.Parameters.AddWithValue("code", code);
        await command.ExecuteNonQueryAsync();
    }
}
