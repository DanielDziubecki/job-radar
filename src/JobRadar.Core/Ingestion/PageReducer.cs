using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// Turns a fetched page into a compact text for a model: generic, with no board-specific rules. HTML loses scripts,
/// styles, SVG, comments and the attributes CSS selectors don't need; it keeps text, links and embedded JSON (as compact
/// JSON). JSON (standalone or embedded) has long arrays shortened to their first <see cref="FirstFew"/> items and a count
/// of the rest. A page still over the target then loses boilerplate (header, nav, footer, cookie banners), then runs of
/// repeated sibling items beyond the first few (with a count; linked items, each an <c>a[href]</c> or holding one, match
/// by tag and the tag path to their first link as well as by class; class-less siblings match only when their children
/// have the same shape, one's set of child tag+class keys containing the other's), and as a last resort whole trailing elements, lines
/// or items (with a count). The whole first items of the outermost linked runs are kept through that last step, so
/// filters and other markup go before the offer list. It never cuts at a fixed character offset. Other text (feeds, robots.txt) passes through unless
/// it is over the target, when whole trailing lines are dropped. Parsing has no loader and no scripting.
/// </summary>
public static class PageReducer
{
    /// <summary>How many items of a long array or a repeated run are kept.</summary>
    public const int FirstFew = 3;

    /// <summary>An array or a run of siblings is shortened when it has more than this many items.</summary>
    public const int LongRun = 5;

    private static readonly string[] KeptAttributes =
        ["id", "class", "href", "role", "rel", "type", "name", "datetime", "aria-label", "itemprop", "itemscope", "itemtype"];

    private static readonly string[] DroppedElements = ["script", "style", "svg", "noscript", "template", "iframe", "object", "embed", "canvas", "meta", "base"];

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        // Escapes HTML-sensitive characters (so JSON can sit inside a script element) but keeps letters of any script.
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        WriteIndented = false,
    };

    /// <summary>Reduces <paramref name="text"/> to at most <paramref name="targetChars"/> characters where it can.</summary>
    public static string Reduce(string text, int targetChars)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(targetChars, 200);
        var trimmed = text.Trim();
        if (TryParseJson(trimmed) is { } json)
        {
            return ReduceJson(json, targetChars);
        }

        if (IsFeed(trimmed) || !IsHtml(trimmed))
        {
            return text.Length <= targetChars ? text : FitLines(text, targetChars);
        }

        return ReduceHtml(text, targetChars);
    }

    private static bool IsFeed(string text) =>
        text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase)
        || text.StartsWith("<rss", StringComparison.OrdinalIgnoreCase)
        || text.StartsWith("<feed", StringComparison.OrdinalIgnoreCase);

    private static bool IsHtml(string text) =>
        text.StartsWith('<')
        || text.Contains("<html", StringComparison.OrdinalIgnoreCase)
        || text.Contains("<body", StringComparison.OrdinalIgnoreCase);

    private static JsonNode? TryParseJson(string text)
    {
        if (text.Length == 0 || (text[0] != '{' && text[0] != '['))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ---- JSON ----------------------------------------------------------------------------------------------

    private static string ReduceJson(JsonNode root, int targetChars)
    {
        ShortenArrays(root);
        return FitJson(root, targetChars);
    }

    private static void ShortenArrays(JsonNode? node)
    {
        switch (node)
        {
            case JsonArray array:
                if (array.Count > LongRun)
                {
                    var dropped = array.Count - FirstFew;
                    while (array.Count > FirstFew)
                    {
                        array.RemoveAt(array.Count - 1);
                    }

                    array.Add(JsonValue.Create(string.Create(CultureInfo.InvariantCulture, $"[… {dropped} more items omitted]")));
                }

                foreach (var item in array)
                {
                    ShortenArrays(item);
                }

                break;
            case JsonObject obj:
                foreach (var property in obj)
                {
                    ShortenArrays(property.Value);
                }

                break;
        }
    }

    /// <summary>Drops whole trailing items or properties (deepest last first) until the compact JSON fits, with one note.</summary>
    private static string FitJson(JsonNode root, int targetChars)
    {
        var text = root.ToJsonString(CompactJson);
        if (text.Length <= targetChars || root is not (JsonArray or JsonObject))
        {
            return text;
        }

        var dropped = 0;
        var excess = text.Length - targetChars + 64;
        while (true)
        {
            while (excess > 0 && RemoveLastJson(root, excess) is { } removed)
            {
                dropped++;
                excess -= removed;
            }

            var note = string.Create(CultureInfo.InvariantCulture, $"[… {dropped} more items omitted]");
            var withNote = root.DeepClone();
            if (withNote is JsonArray array)
            {
                array.Add(JsonValue.Create(note));
            }
            else if (withNote is JsonObject obj)
            {
                obj["omitted"] = note;
            }

            text = withNote.ToJsonString(CompactJson);
            if (text.Length <= targetChars || !HasChildren(root))
            {
                return text;
            }

            excess = text.Length - targetChars;
        }
    }

    private static bool HasChildren(JsonNode node) => node is JsonArray { Count: > 0 } or JsonObject { Count: > 0 };

    /// <summary>Removes the last item or property at the right depth; returns its approximate size, or null when nothing is left.</summary>
    private static int? RemoveLastJson(JsonNode root, int excess)
    {
        var container = root;
        while (true)
        {
            var (last, size) = container switch
            {
                JsonArray { Count: > 0 } a => (a[^1], Size(a[^1]) + 1),
                JsonObject { Count: > 0 } o => (o.Last().Value, Size(o.Last().Value) + o.Last().Key.Length + 4),
                _ => (null, 0),
            };
            if (size == 0)
            {
                return null;
            }

            if (size > excess && last is not null && HasChildren(last))
            {
                container = last;
                continue;
            }

            if (container is JsonArray array)
            {
                array.RemoveAt(array.Count - 1);
            }
            else if (container is JsonObject obj)
            {
                obj.Remove(obj.Last().Key);
            }

            return size;
        }
    }

    private static int Size(JsonNode? node) => node is null ? 4 : node.ToJsonString(CompactJson).Length;

    // ---- text ----------------------------------------------------------------------------------------------

    /// <summary>Keeps whole leading lines that fit, with one note of how many were dropped.</summary>
    private static string FitLines(string text, int targetChars)
    {
        var lines = text.Split('\n');
        var builder = new StringBuilder();
        var kept = 0;
        const int noteRoom = 48;
        foreach (var line in lines)
        {
            if (builder.Length + line.Length + 1 > targetChars - noteRoom)
            {
                break;
            }

            builder.Append(line).Append('\n');
            kept++;
        }

        if (kept == 0)
        {
            builder.Append(CutAtWord(lines[0], targetChars - noteRoom)).Append('\n');
        }

        builder.Append(CultureInfo.InvariantCulture, $"[… {lines.Length - kept} more lines omitted]");
        return builder.ToString();
    }

    private static string CutAtWord(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        var space = text.LastIndexOf(' ', Math.Max(0, max - 1));
        return space > 0 ? text[..space] : text[..max];
    }

    // ---- HTML ----------------------------------------------------------------------------------------------

    private static string ReduceHtml(string html, int targetChars)
    {
        // A parser without a browsing context of its own: no loader, no scripting, no CSS resources.
        var document = new HtmlParser().ParseDocument(html);
        var root = document.DocumentElement;
        Clean(root, targetChars);
        if (root.OuterHtml.Length <= targetChars)
        {
            return root.OuterHtml;
        }

        DropBoilerplate(document);
        if (root.OuterHtml.Length <= targetChars)
        {
            return root.OuterHtml;
        }

        var keep = CollapseRuns(root, targetChars);
        return FitHtml(document, targetChars, keep);
    }

    private static void Clean(IElement root, int targetChars)
    {
        var nodes = new List<INode>();
        Collect(root, nodes);
        foreach (var node in nodes)
        {
            switch (node)
            {
                case IComment:
                    node.RemoveFromParent();
                    break;
                case IText text when text.ParentElement?.LocalName is not ("script" or "pre" or "textarea"):
                    text.Data = CollapseWhitespace(text.Data);
                    break;
                case IElement element:
                    CleanElement(element, targetChars);
                    break;
            }
        }
    }

    private static void Collect(INode node, List<INode> into)
    {
        foreach (var child in node.ChildNodes.ToList())
        {
            into.Add(child);
            Collect(child, into);
        }
    }

    private static void CleanElement(IElement element, int targetChars)
    {
        if (element.Parent is null)
        {
            return;
        }

        var name = element.LocalName;
        if (name == "script" && EmbeddedJson(element) is { } json)
        {
            var id = element.GetAttribute("id");
            var type = element.GetAttribute("type");
            KeepOnly(element, []);
            if (type is not null)
            {
                element.SetAttribute("type", type);
            }

            if (id is not null)
            {
                element.SetAttribute("id", id);
            }

            element.TextContent = ReduceJson(json, targetChars / 2);
            return;
        }

        if (DroppedElements.Contains(name)
            || (name == "link" && !IsKeptLink(element)))
        {
            element.RemoveFromParent();
            return;
        }

        KeepOnly(element, KeptAttributes);
    }

    private static bool IsKeptLink(IElement link) =>
        (link.GetAttribute("rel") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(r => r.Equals("alternate", StringComparison.OrdinalIgnoreCase) || r.Equals("next", StringComparison.OrdinalIgnoreCase));

    private static JsonNode? EmbeddedJson(IElement script)
    {
        var type = script.GetAttribute("type")?.Trim().ToLowerInvariant();
        var jsonType = type is "application/ld+json" or "application/json" || (type?.EndsWith("+json", StringComparison.Ordinal) ?? false);
        if (!jsonType && script.GetAttribute("id") is null)
        {
            return null;
        }

        return TryParseJson(script.TextContent.Trim());
    }

    private static void KeepOnly(IElement element, string[] kept)
    {
        foreach (var attribute in element.Attributes.ToList())
        {
            var name = attribute.Name;
            if (!kept.Contains(name, StringComparer.OrdinalIgnoreCase) && !name.StartsWith("data-", StringComparison.OrdinalIgnoreCase))
            {
                element.RemoveAttribute(name);
            }
        }
    }

    private static string CollapseWhitespace(string text)
    {
        var builder = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                space = true;
                continue;
            }

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            builder.Append(c);
        }

        if (space)
        {
            builder.Append(' ');
        }

        return builder.ToString();
    }

    private static void DropBoilerplate(IDocument document)
    {
        foreach (var element in document.QuerySelectorAll("header, nav, footer, [role=banner], [role=navigation], [role=contentinfo]").ToList())
        {
            element.RemoveFromParent();
        }

        foreach (var element in document.All.Where(IsCookieBanner).ToList())
        {
            if (element.LocalName is not ("html" or "body" or "head"))
            {
                element.RemoveFromParent();
            }
        }
    }

    private static bool IsCookieBanner(IElement element)
    {
        var marks = (element.Id ?? string.Empty) + " " + (element.ClassName ?? string.Empty);
        return marks.Contains("cookie", StringComparison.OrdinalIgnoreCase) || marks.Contains("consent", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Collapses every run of more than <see cref="LongRun"/> similar sibling elements to the first few and a note, and
    /// returns the nodes <see cref="FitHtml"/> must keep: the kept items of the outermost linked runs and their notes, in
    /// document order while they fit within most of <paramref name="targetChars"/>. A kept item that doesn't fit is dropped
    /// whole and counted in its note, so no kept item is cut in the middle.
    /// </summary>
    private static HashSet<INode> CollapseRuns(IElement root, int targetChars)
    {
        var keep = new HashSet<INode>();
        var room = targetChars * 4 / 5;
        foreach (var parent in new[] { root }.Concat(root.QuerySelectorAll("*")).ToList())
        {
            if (parent != root && !root.Contains(parent))
            {
                continue;
            }

            var children = parent.Children.ToList();
            var start = 0;
            for (var i = 1; i <= children.Count; i++)
            {
                if (i < children.Count && Similar(children[start], children[i]))
                {
                    continue;
                }

                var length = i - start;
                if (length > LongRun)
                {
                    var kept = FirstFew;
                    var guarded = LinkPath(children[start]) is not null && !keep.Any(k => k.Contains(parent));
                    if (guarded)
                    {
                        kept = 0;
                        while (kept < FirstFew && children[start + kept].OuterHtml.Length is var size && size <= room)
                        {
                            room -= size;
                            keep.Add(children[start + kept]);
                            kept++;
                        }

                        kept = Math.Max(kept, 1);
                    }

                    var note = parent.Owner!.CreateTextNode(string.Create(CultureInfo.InvariantCulture, $"[… {length - kept} more similar items omitted]"));
                    children[start + kept - 1].After(note);
                    if (guarded)
                    {
                        keep.Add(note);
                        room -= note.Data.Length;
                    }

                    for (var j = start + kept; j < i; j++)
                    {
                        children[j].RemoveFromParent();
                    }
                }

                start = i;
            }
        }

        return keep;
    }

    /// <summary>
    /// The same tag and either the same class (any items) or, for linked items, the same tag path to the first link: cards
    /// with generated per-item classes or an extra badge still form one run. Two class-less siblings match only by the
    /// shape of their children: both have none, or one's set of child tag+class keys contains the other's, so rows with
    /// an optional child or a missing cell still form a run while unrelated class-less blocks don't.
    /// </summary>
    private static bool Similar(IElement a, IElement b)
    {
        if (a.LocalName != b.LocalName)
        {
            return false;
        }

        if (ClassOf(a).Length == 0 && ClassOf(b).Length == 0)
        {
            return SameChildShape(a, b);
        }

        return SameKind(a, b) || (LinkPath(a) is { } path && path == LinkPath(b));
    }

    private static string ClassOf(IElement element) => element.GetAttribute("class") ?? string.Empty;

    private static bool SameChildShape(IElement a, IElement b)
    {
        var left = ChildKeys(a);
        var right = ChildKeys(b);
        if (left.Count == 0 || right.Count == 0)
        {
            return left.Count == right.Count;
        }

        return left.IsSubsetOf(right) || right.IsSubsetOf(left);
    }

    private static HashSet<string> ChildKeys(IElement element) =>
        element.Children.Select(c => c.LocalName + "." + ClassOf(c)).ToHashSet(StringComparer.Ordinal);

    private static bool SameKind(IElement a, IElement b) =>
        a.LocalName == b.LocalName && string.Equals(ClassOf(a), ClassOf(b), StringComparison.Ordinal);

    /// <summary>The tag names from <paramref name="item"/> down to its first <c>a[href]</c> ("" when it is one), or null when it has none.</summary>
    private static string? LinkPath(IElement item)
    {
        if (item.LocalName == "a" && item.HasAttribute("href"))
        {
            return string.Empty;
        }

        if (item.QuerySelector("a[href]") is not { } link)
        {
            return null;
        }

        var path = new List<string>();
        for (var node = link; node is not null && node != item; node = node.ParentElement)
        {
            path.Add(node.LocalName);
        }

        path.Reverse();
        return string.Join('>', path);
    }

    /// <summary>
    /// The last resort: drops whole trailing nodes (deepest last first, body before head) until the page fits, with one
    /// note. The <paramref name="keep"/> nodes and the elements holding them stay; when nothing else is left to drop,
    /// they lose that protection.
    /// </summary>
    private static string FitHtml(IDocument document, int targetChars, HashSet<INode> keep)
    {
        var root = document.DocumentElement;
        var html = root.OuterHtml;
        if (html.Length <= targetChars)
        {
            return html;
        }

        var note = document.CreateTextNode(string.Empty);
        var container = (INode?)document.Body ?? root;
        container.AppendChild(note);
        var dropped = 0;
        var excess = html.Length - targetChars + 64;
        while (true)
        {
            var progress = false;
            while (excess > 0 && RemoveLastHtml(document, note, excess, keep) is { } removed)
            {
                dropped++;
                excess -= removed;
                progress = true;
            }

            note.Data = string.Create(CultureInfo.InvariantCulture, $"[… {dropped} more elements omitted]");
            html = root.OuterHtml;
            if (html.Length <= targetChars)
            {
                return html;
            }

            if (!progress)
            {
                if (keep.Count == 0)
                {
                    return html;
                }

                keep.Clear();
            }

            excess = html.Length - targetChars;
        }
    }

    private static int? RemoveLastHtml(IDocument document, INode note, int excess, HashSet<INode> keep) =>
        (document.Body is { } body ? RemoveLast(body, note, excess, keep) : null)
        ?? (document.Head is { } head ? RemoveLast(head, note, excess, keep) : null);

    /// <summary>Removes the last removable node under <paramref name="parent"/>; returns its approximate size, or null when there is none.</summary>
    private static int? RemoveLast(INode parent, INode note, int excess, HashSet<INode> keep)
    {
        foreach (var child in parent.ChildNodes.Reverse().ToList())
        {
            if (child == note || keep.Contains(child))
            {
                continue;
            }

            switch (child)
            {
                case IElement element:
                    var holds = keep.Any(element.Contains);
                    if (holds || (element.OuterHtml.Length > excess && element.HasChildNodes && element.LocalName is not ("script" or "title")))
                    {
                        if (RemoveLast(element, note, excess, keep) is { } inner)
                        {
                            return inner;
                        }

                        if (holds)
                        {
                            continue;
                        }
                    }

                    var outer = element.OuterHtml.Length;
                    element.RemoveFromParent();
                    return outer;
                case IText text when text.Data.Length > excess + 16:
                    var cut = CutAtWord(text.Data, text.Data.Length - excess - 16);
                    var saved = text.Data.Length - cut.Length;
                    text.Data = cut;
                    return Math.Max(saved, 1);
                default:
                    var length = child.TextContent?.Length ?? 0;
                    child.RemoveFromParent();
                    return Math.Max(length, 1);
            }
        }

        return null;
    }
}
