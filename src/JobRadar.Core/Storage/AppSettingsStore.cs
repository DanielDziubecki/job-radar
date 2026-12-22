using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Storage;

/// <summary>
/// Reads and writes the app's language (<c>app_settings</c>, one row). Not private data, so not behind the
/// private-data guard; the API and the worker can both read it.
/// </summary>
public sealed class AppSettingsStore(OfferDbContext context)
{
    /// <summary>The stored language, or null when no row exists (which means Polish).</summary>
    public async Task<AppLanguage?> GetLanguageAsync(CancellationToken cancellationToken)
    {
        var code = await context.AppSettings.AsNoTracking()
            .Where(s => s.Id == AppSettings.SingletonId)
            .Select(s => s.Language)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return code is null ? null : FromCode(code);
    }

    /// <summary>Stores <paramref name="language"/> in the one row, creating it on first use.</summary>
    public async Task SetLanguageAsync(AppLanguage language, CancellationToken cancellationToken)
    {
        var code = ToCode(language);
        var now = DateTimeOffset.UtcNow;
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO app_settings (id, language, updated_at) VALUES ({AppSettings.SingletonId}, {code}, {now}) ON CONFLICT (id) DO UPDATE SET language = EXCLUDED.language, updated_at = EXCLUDED.updated_at",
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The two-letter code stored for <paramref name="language"/>.</summary>
    public static string ToCode(AppLanguage language) => language == AppLanguage.En ? "en" : "pl";

    /// <summary>The language for a stored or posted code, any case; null when it is neither 'pl' nor 'en'.</summary>
    public static AppLanguage? FromCode(string? code) =>
        string.Equals(code, "pl", StringComparison.OrdinalIgnoreCase) ? AppLanguage.Pl
        : string.Equals(code, "en", StringComparison.OrdinalIgnoreCase) ? AppLanguage.En
        : null;
}
