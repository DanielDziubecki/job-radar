namespace JobRadar.Core.Ingestion;

/// <summary>
/// A deterministic robots.txt reader: the group for the app's product token (else <c>*</c>) and longest-match
/// Allow/Disallow, with Allow winning a tie. <c>*</c> in a rule matches any run of characters and a trailing <c>$</c>
/// anchors the end. No rules (an empty or missing file) allows everything.
/// </summary>
public sealed class RobotsTxt
{
    private readonly IReadOnlyList<Group> _groups;

    private RobotsTxt(IReadOnlyList<Group> groups) => _groups = groups;

    /// <summary>A robots.txt with no rules.</summary>
    public static RobotsTxt Empty { get; } = new([]);

    /// <summary>The product token of a user agent: the text before the first '/' or space.</summary>
    public static string ProductToken(string userAgent)
    {
        ArgumentNullException.ThrowIfNull(userAgent);
        var trimmed = userAgent.Trim();
        var end = trimmed.IndexOfAny(['/', ' ']);
        return end < 0 ? trimmed : trimmed[..end];
    }

    /// <summary>Parses <paramref name="text"/>; unknown lines are ignored.</summary>
    public static RobotsTxt Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Empty;
        }

        var groups = new List<Group>();
        Group? current = null;
        var lastWasAgent = false;
        foreach (var rawLine in text.Split('\n'))
        {
            var hash = rawLine.IndexOf('#', StringComparison.Ordinal);
            var line = (hash < 0 ? rawLine : rawLine[..hash]).Trim();
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();
            switch (key)
            {
                case "user-agent":
                    if (current is null || !lastWasAgent)
                    {
                        current = new Group();
                        groups.Add(current);
                    }

                    current.Agents.Add(value.ToLowerInvariant());
                    lastWasAgent = true;
                    break;
                case "allow" or "disallow":
                    lastWasAgent = false;
                    if (current is not null && value.Length > 0)
                    {
                        current.Rules.Add(new Rule(key == "allow", value));
                    }

                    break;
                default:
                    lastWasAgent = false;
                    break;
            }
        }

        return new RobotsTxt(groups);
    }

    /// <summary>Whether <paramref name="pathAndQuery"/> may be read by <paramref name="productToken"/>.</summary>
    public bool IsAllowed(string productToken, string pathAndQuery)
    {
        ArgumentNullException.ThrowIfNull(productToken);
        ArgumentNullException.ThrowIfNull(pathAndQuery);
        var token = productToken.ToLowerInvariant();
        var rules = _groups.Where(g => g.Agents.Contains(token)).SelectMany(g => g.Rules).ToList();
        if (rules.Count == 0 && !_groups.Any(g => g.Agents.Contains(token)))
        {
            rules = _groups.Where(g => g.Agents.Contains("*")).SelectMany(g => g.Rules).ToList();
        }

        Rule? best = null;
        foreach (var rule in rules.Where(r => Matches(r.Path, pathAndQuery)))
        {
            if (best is null || rule.Path.Length > best.Path.Length || (rule.Path.Length == best.Path.Length && rule.Allow))
            {
                best = rule;
            }
        }

        return best?.Allow ?? true;
    }

    private static bool Matches(string pattern, string path)
    {
        var anchored = pattern.EndsWith('$');
        var body = anchored ? pattern[..^1] : pattern;
        return Match(body, 0, path, 0, anchored);
    }

    private static bool Match(string pattern, int p, string path, int s, bool anchored)
    {
        while (p < pattern.Length)
        {
            if (pattern[p] == '*')
            {
                for (var next = s; next <= path.Length; next++)
                {
                    if (Match(pattern, p + 1, path, next, anchored))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (s >= path.Length || pattern[p] != path[s])
            {
                return false;
            }

            p++;
            s++;
        }

        return !anchored || s == path.Length;
    }

    private sealed class Group
    {
        public HashSet<string> Agents { get; } = new(StringComparer.Ordinal);

        public List<Rule> Rules { get; } = [];
    }

    private sealed record Rule(bool Allow, string Path);
}
