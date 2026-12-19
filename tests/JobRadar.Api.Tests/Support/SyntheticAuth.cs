namespace JobRadar.Api.Tests.Support;

/// <summary>The synthetic Auth settings every test host starts with; the client secret is built at run time.</summary>
public static class SyntheticAuth
{
    public const string OwnerEmailSetting = "Auth:OwnerEmail";
    public const string ClientIdSetting = "Auth:Google:ClientId";
    public const string ClientSecretSetting = "Auth:Google:ClientSecret";
    public const string KnownNetworksSetting = "ForwardedHeaders:KnownNetworks";

    public const string OwnerEmail = "owner@example.test";
    public const string ClientId = "job-radar-tests.apps.example.test";

    /// <summary>A synthetic client credential, unique per test run, never a real one.</summary>
    public static readonly string ClientCredential = string.Concat("synthetic-client-", Guid.NewGuid().ToString("N"));
}
