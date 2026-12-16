using Microsoft.Extensions.AI;

namespace JobRadar.Core.Llm;

/// <summary>
/// The per-request marker for calls that carry profile data (CV, profile). A marked call is sent with
/// <c>provider.zdr = true</c> and <c>provider.data_collection = "deny"</c>; the marker itself is never sent.
/// </summary>
public static class LlmProfileData
{
    /// <summary>The key of the marker in <c>AdditionalProperties</c>; stripped before the request is built.</summary>
    public const string MarkerKey = "jobradar.profile_data";

    /// <summary>Marks <paramref name="options"/> as carrying profile data and returns it.</summary>
    public static ChatOptions WithProfileData(this ChatOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.AdditionalProperties ??= [];
        options.AdditionalProperties[MarkerKey] = true;
        return options;
    }

    /// <summary>Marks <paramref name="options"/> as carrying profile data and returns it.</summary>
    public static EmbeddingGenerationOptions WithProfileData(this EmbeddingGenerationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.AdditionalProperties ??= [];
        options.AdditionalProperties[MarkerKey] = true;
        return options;
    }

    /// <summary>Whether <paramref name="options"/> carry the profile-data marker.</summary>
    public static bool CarriesProfileData(this ChatOptions? options) => IsMarked(options?.AdditionalProperties);

    /// <summary>Whether <paramref name="options"/> carry the profile-data marker.</summary>
    public static bool CarriesProfileData(this EmbeddingGenerationOptions? options) => IsMarked(options?.AdditionalProperties);

    private static bool IsMarked(AdditionalPropertiesDictionary? properties) =>
        properties is not null && properties.TryGetValue(MarkerKey, out var value) && value is true;
}
