using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace JobRadar.Core.Redaction;

/// <summary>The value that replaces a matched one: its length and hash, never its text.</summary>
public static class RedactionMarker
{
    /// <summary>
    /// <c>[REDACTED profile length=&lt;N&gt; sha256=&lt;hex&gt;]</c>: N is <paramref name="value"/>'s
    /// <see cref="string.Length"/>, hex the lowercase SHA-256 of its UTF-8 bytes.
    /// </summary>
    public static string For(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        return string.Create(CultureInfo.InvariantCulture, $"[REDACTED profile length={value.Length} sha256={hash}]");
    }
}
