using System.Globalization;
using JobRadar.Api.Auth;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Localization;

/// <summary>
/// The app's two cultures and how a request picks one. The signed-in owner gets the language stored in
/// <c>app_settings</c>; anyone else gets the <see cref="CookieName"/> cookie. Polish when neither says otherwise, and
/// when the owner's read fails (only the exception type is logged). An anonymous request never reads the database.
/// </summary>
public static partial class AppCulture
{
    /// <summary>The cookie that holds an anonymous browser's language ('pl' or 'en').</summary>
    public const string CookieName = "JobRadar.Language";

    /// <summary>Polish, the default.</summary>
    public const string Polish = "pl-PL";

    /// <summary>English.</summary>
    public const string English = "en-GB";

    private const string LoggerCategory = "JobRadar.Api.Localization." + nameof(AppCulture);

    /// <summary>The culture name for <paramref name="language"/>.</summary>
    public static string CultureName(AppLanguage language) => language == AppLanguage.En ? English : Polish;

    /// <summary>Registers resources under Resources/ and the request culture rules (both culture and UI culture).</summary>
    public static IServiceCollection AddAppLocalization(this IServiceCollection services)
    {
        services.AddLocalization(options => options.ResourcesPath = "Resources");
        services.Configure<RequestLocalizationOptions>(options =>
        {
            CultureInfo[] cultures = [new(Polish), new(English)];
            options.DefaultRequestCulture = new RequestCulture(Polish);
            options.SupportedCultures = cultures;
            options.SupportedUICultures = cultures;
            options.RequestCultureProviders.Clear();
            options.RequestCultureProviders.Add(new CustomRequestCultureProvider(ResolveAsync));
        });
        return services;
    }

    private static async Task<ProviderCultureResult?> ResolveAsync(HttpContext context)
    {
        var owner = context.RequestServices.GetRequiredService<IOptionsMonitor<AuthOptions>>().CurrentValue.OwnerEmail;
        if (!OwnerAuthentication.IsOwner(context.User, owner))
        {
            var language = AppSettingsStore.FromCode(context.Request.Cookies[CookieName]) ?? AppLanguage.Pl;
            return new ProviderCultureResult(CultureName(language));
        }

        try
        {
            var store = context.RequestServices.GetRequiredService<AppSettingsStore>();
            var stored = await store.GetLanguageAsync(context.RequestAborted).ConfigureAwait(false);
            return new ProviderCultureResult(CultureName(stored ?? AppLanguage.Pl));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !context.RequestAborted.IsCancellationRequested)
        {
            LogReadFailed(context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory), ContentFreeLogging.ExceptionTypeName(exception));
            return new ProviderCultureResult(Polish);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "language read failed: {ExceptionType}")]
    private static partial void LogReadFailed(ILogger logger, string exceptionType);
}
