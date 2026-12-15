using System.Text;

namespace JobRadar.Api.Tests.Support;

/// <summary>
/// A Langfuse key pair made up at run time for one test: distinct public and secret values, never a
/// literal in source (the secret scan rejects key-shaped constants), plus the Basic auth value they encode to.
/// </summary>
public sealed record SyntheticLangfuseKeys(string PublicValue, string SecretValue)
{
    /// <summary>Builds a fresh pair from parts: a role prefix, "lf", a label and a random suffix.</summary>
    public static SyntheticLangfuseKeys Create(string label) =>
        new(Part("pk", label), Part("sk", label));

    /// <summary>base64(public:secret), the credential part of the Authorization header.</summary>
    public string EncodedCredentials => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{PublicValue}:{SecretValue}"));

    /// <summary>The full Authorization header value Langfuse expects.</summary>
    public string Authorization => "Basic " + EncodedCredentials;

    private static string Part(string role, string label) =>
        string.Join('-', role, "lf", "synthetic", label, Guid.NewGuid().ToString("N"));
}
