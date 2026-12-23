using System.Globalization;
using System.Net;
using System.Text;

namespace JobRadar.Api.Tests.Localization;

/// <summary>
/// Every .cshtml under src/JobRadar.Api/Pages shows its text through a localizer or the model. The scanner reads the
/// markup of each page and reports each literal run of element text, and each literal part of a user-visible attribute
/// (title, aria-label, placeholder, alt), that contains a letter once its Razor expressions are taken out. Any Razor
/// expression counts as localized (@L[...], @T[...], @Model.X, @(...)); C# code and its string literals are not scanned.
/// </summary>
public sealed class PageTextLocalizationTests
{
    /// <summary>Strings that are not language, matched exactly after trimming.</summary>
    private static readonly HashSet<string> NotLanguage = new(StringComparer.Ordinal)
    {
        "Job Radar",     // the product's brand name (_Layout)
        "justjoin.it",   // a job board's name (_SourceKind)
        "No Fluff Jobs", // a job board's name (_SourceKind)
        "RSS / Atom",    // a feed format's name (_SourceKind)
        "CV",            // the document's name, the same in English and Polish (_Digest, Cv)
        "PDF",           // a file format's name (_Digest)
        "PL",            // the language switch's code for Polish (_Layout)
        "EN",            // the language switch's code for English (_Layout)
        "Polski",        // the name of Polish in Polish, the same in every UI language (_Layout)
        "English",       // the name of English in English, the same in every UI language (_Layout)
        "UTC",           // the time zone's code after a time stamp (Cv)
    };

    private static readonly HashSet<string> VisibleAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "title", "aria-label", "placeholder", "alt",
    };

    private static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr",
    };

    private static readonly HashSet<string> ControlKeywords = new(StringComparer.Ordinal)
    {
        "if", "foreach", "for", "while", "switch", "lock", "try", "do",
    };

    private static readonly HashSet<string> LineDirectives = new(StringComparer.Ordinal)
    {
        "page", "model", "using", "inject", "namespace", "addTagHelper", "removeTagHelper", "tagHelperPrefix",
        "layout", "inherits", "implements", "attribute", "preservewhitespace",
    };

    [Fact]
    public void EveryPageUnderPagesShowsItsTextThroughALocalizer()
    {
        var api = Path.Combine(FindRepoRoot(), "src", "JobRadar.Api");
        Assert.True(Directory.Exists(Path.Combine(api, "Pages")), $"{api}/Pages is missing");

        var (scanned, findings) = OwnText(api);

        Assert.NotEmpty(scanned);
        Assert.Contains(Path.Combine("Pages", "Digests", "_Digest.cshtml"), scanned);
        Assert.Contains(Path.Combine("Pages", "_SourcesBoard.cshtml"), scanned);
        Assert.Contains(Path.Combine("Pages", "Shared", "_Layout.cshtml"), scanned);
        Assert.True(findings.Count == 0, "Pages show own text without a localizer:\n" + string.Join('\n', findings));
    }

    [Fact]
    public void ALiteralTextOrUserVisibleAttributeIsReportedByFileAndText()
    {
        var folder = Directory.CreateTempSubdirectory("page-text-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "Pages"));
            File.WriteAllText(Path.Combine(folder, "Pages", "Sample.cshtml"), """
                @page "/sample"
                <h1>Nothing prepared here.</h1>
                <a href="/cv">← Check your CV</a>
                """);
            File.WriteAllText(Path.Combine(folder, "Pages", "Attributes.cshtml"), """
                <ul class="dot dot-on" id="fit-title" aria-label="Confirmed criteria"></ul>
                <span title="Not checked"></span>
                <input placeholder="Ask a question" />
                <img alt="Radar" src="/radar.png">
                <a href="/sources/edit"></a>
                <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M5.5 4L2.5 8l3 4" fill="none"/></svg>
                """);

            var (_, findings) = OwnText(folder);

            var attributes = Path.Combine("Pages", "Attributes.cshtml");
            var sample = Path.Combine("Pages", "Sample.cshtml");
            Assert.Equal(
                [
                    $"{attributes}: \"Confirmed criteria\"",
                    $"{attributes}: \"Not checked\"",
                    $"{attributes}: \"Ask a question\"",
                    $"{attributes}: \"Radar\"",
                    $"{sample}: \"Nothing prepared here.\"",
                    $"{sample}: \"← Check your CV\"",
                ],
                findings);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void APageWhoseTextComesFromLocalizersModelOrAllowListIsNotReported()
    {
        var folder = Directory.CreateTempSubdirectory("page-text-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "Pages"));
            var page = Path.Combine(folder, "Pages", "Localized.cshtml");
            const string localized = """
                @page "/localized"
                @model SampleModel
                @using System.Globalization
                @inject Microsoft.AspNetCore.Mvc.Localization.IViewLocalizer L
                @* a comment with words in it *@
                @{
                    ViewData["Title"] = L["Title"].Value;
                    var T = Model.Text;
                    var flag = Model.Count > 2;
                    static string Key(int n) => n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? "Few" : "Many";
                    void Row(string text, bool wrap)
                    {
                        <li>
                          @if (wrap)
                          {
                            @:<div>
                          }
                          <p>@text</p>
                        </li>
                    }
                }
                @functions {
                    private static string Stamp(DateTimeOffset at)
                    {
                        try { return at.ToString("d MMM yyyy", CultureInfo.InvariantCulture) + " UTC"; }
                        catch (FormatException) { return "never"; }
                    }
                }
                <style>.lead { content: "Some words"; }</style>
                <h1>@L["Headline"]</h1>
                <ul aria-label="@L["CausesLabel"]" class="causes"></ul>
                <p>@T["NoneYet"]</p>
                <p>@Model.Text["EmptyText"] @item.Title</p>
                <span>@(flag ? L["A"] : L["B"])</span>
                <p>@L["Left"] · @L["Right"]</p>
                @switch (Model.Kind)
                {
                  case SampleKind.Board:
                    <span>@L["Board"]</span>
                    break;
                  default:
                    <span>@L["Other"]</span>
                    break;
                }
                @foreach (var item in Model.Items)
                {
                  <span aria-hidden="true">→</span>
                  <span class="part-num">01</span>
                }
                <a class="brand">Job Radar</a>
                <span>PDF</span>
                """;
            File.WriteAllText(page, localized);

            Assert.Empty(OwnText(folder).Findings);

            File.WriteAllText(page, localized + "\n<span>Download PDF</span>\n");

            Assert.Equal([$"{Path.Combine("Pages", "Localized.cshtml")}: \"Download PDF\""], OwnText(folder).Findings);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// Scans every .cshtml under <paramref name="root"/>/Pages. Returns the scanned files and one line
    /// <c>relative-path: "text"</c> per own text, both relative to <paramref name="root"/>.
    /// </summary>
    private static (List<string> Scanned, List<string> Findings) OwnText(string root)
    {
        var files = Directory.GetFiles(Path.Combine(root, "Pages"), "*.cshtml", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f))
            .Order(StringComparer.Ordinal)
            .ToList();
        var findings = new List<string>();
        foreach (var relative in files)
        {
            var texts = new RazorTextScanner(File.ReadAllText(Path.Combine(root, relative))).Scan();
            findings.AddRange(texts.Where(t => !NotLanguage.Contains(t)).Select(t => $"{relative}: \"{t}\""));
        }

        return (files, findings);
    }

    /// <summary>
    /// A small Razor reader: markup mode collects literal text and visible attribute values; code mode (@{ }, @functions,
    /// control-flow bodies) skips C# and enters markup only where Razor does (a tag at a statement's start, @: and @&lt;).
    /// </summary>
    private sealed class RazorTextScanner(string source)
    {
        private enum Until { EndOfFile, ElementClosed, EndOfLine }

        private readonly List<string> texts = [];
        private int pos;

        public List<string> Scan()
        {
            Markup(Until.EndOfFile);
            return texts;
        }

        private char At(int i) => i < source.Length ? source[i] : '\0';

        private bool StartsWith(string s) => string.CompareOrdinal(source, pos, s, 0, s.Length) == 0;

        private void Markup(Until until)
        {
            var text = new StringBuilder();
            var depth = 0;
            while (pos < source.Length)
            {
                var c = source[pos];
                if (until == Until.EndOfLine && c == '\n')
                {
                    pos++;
                    break;
                }

                if (c == '@' && (pos == 0 || !char.IsLetterOrDigit(source[pos - 1])))
                {
                    if (At(pos + 1) == '@')
                    {
                        text.Append('@');
                        pos += 2;
                        continue;
                    }

                    Flush(text);
                    Transition();
                    text.Append(' ');
                    continue;
                }

                if (c == '<' && (char.IsLetter(At(pos + 1)) || At(pos + 1) is '/' or '!'))
                {
                    Flush(text);
                    var change = Tag();
                    depth += change;
                    if (until == Until.ElementClosed && depth <= 0)
                    {
                        break;
                    }

                    continue;
                }

                text.Append(c);
                pos++;
            }

            Flush(text);
        }

        /// <summary>Reads one tag at <c>&lt;</c>; returns +1 for an opened element, -1 for a closed one, 0 otherwise.</summary>
        private int Tag()
        {
            if (StartsWith("<!--"))
            {
                SkipPast("-->");
                return 0;
            }

            if (At(pos + 1) == '!')
            {
                SkipPast(">");
                return 0;
            }

            var closing = At(pos + 1) == '/';
            pos += closing ? 2 : 1;
            var name = ReadWhile(ch => char.IsLetterOrDigit(ch) || ch is '-' or ':' or '.');
            var selfClosing = Attributes();
            if (closing)
            {
                return -1;
            }

            if (selfClosing || VoidElements.Contains(name))
            {
                return 0;
            }

            if (name.Equals("style", StringComparison.OrdinalIgnoreCase) || name.Equals("script", StringComparison.OrdinalIgnoreCase))
            {
                var end = source.IndexOf("</" + name, pos, StringComparison.OrdinalIgnoreCase);
                pos = end < 0 ? source.Length : end;
                SkipPast(">");
                return 0;
            }

            return 1;
        }

        /// <summary>Reads attributes up to the tag's end; reports literal visible values. Returns whether it ended with /&gt;.</summary>
        private bool Attributes()
        {
            while (pos < source.Length)
            {
                var c = source[pos];
                if (c == '>')
                {
                    pos++;
                    return false;
                }

                if (c == '/' && At(pos + 1) == '>')
                {
                    pos += 2;
                    return true;
                }

                if (c == '@')
                {
                    Transition();
                    continue;
                }

                if (char.IsWhiteSpace(c))
                {
                    pos++;
                    continue;
                }

                var name = ReadWhile(ch => !char.IsWhiteSpace(ch) && ch is not '=' and not '>' and not '/');
                if (name.Length == 0)
                {
                    pos++;
                    continue;
                }

                SkipWhitespace();
                if (At(pos) != '=')
                {
                    continue;
                }

                pos++;
                SkipWhitespace();
                var value = AttributeValue();
                if (VisibleAttributes.Contains(name))
                {
                    Flush(value);
                }
            }

            return false;
        }

        private StringBuilder AttributeValue()
        {
            var value = new StringBuilder();
            var quote = At(pos) is '"' or '\'' ? source[pos++] : '\0';
            while (pos < source.Length)
            {
                var c = source[pos];
                if (quote == '\0' ? char.IsWhiteSpace(c) || c == '>' : c == quote)
                {
                    if (quote != '\0')
                    {
                        pos++;
                    }

                    break;
                }

                if (c == '@')
                {
                    Transition();
                    value.Append(' ');
                    continue;
                }

                value.Append(c);
                pos++;
            }

            return value;
        }

        /// <summary>At an <c>@</c> outside code: skips a comment, a code block, a directive, a statement or an expression.</summary>
        private void Transition()
        {
            pos++;
            var c = At(pos);
            if (c == '*')
            {
                SkipPast("*@");
                return;
            }

            if (c == '{')
            {
                pos++;
                CodeBlock();
                return;
            }

            if (c == '(')
            {
                Balanced('(', ')');
                return;
            }

            if (c == ':')
            {
                pos++;
                Markup(Until.EndOfLine);
                return;
            }

            if (c == '<')
            {
                Markup(Until.ElementClosed);
                return;
            }

            var word = ReadWhile(ch => char.IsLetterOrDigit(ch) || ch == '_');
            if (word is "functions" or "code")
            {
                SkipTo('{');
                pos++;
                CodeBlock();
            }
            else if (ControlKeywords.Contains(word) || (word == "using" && NextNonWhitespace() == '('))
            {
                Statement();
            }
            else if (LineDirectives.Contains(word))
            {
                SkipPast("\n");
            }
            else if (word == "await")
            {
                SkipWhitespace();
                ImplicitExpression();
            }
            else
            {
                ImplicitExpression();
            }
        }

        /// <summary>The rest of an implicit expression after its first identifier: members, indexers and calls.</summary>
        private void ImplicitExpression()
        {
            ReadWhile(ch => char.IsLetterOrDigit(ch) || ch == '_');
            while (pos < source.Length)
            {
                var c = source[pos];
                if (c == '[')
                {
                    Balanced('[', ']');
                }
                else if (c == '(')
                {
                    Balanced('(', ')');
                }
                else if (c == '.' && (char.IsLetter(At(pos + 1)) || At(pos + 1) == '_'))
                {
                    pos++;
                    ReadWhile(ch => char.IsLetterOrDigit(ch) || ch == '_');
                }
                else if (c == '?' && At(pos + 1) is '.' or '[')
                {
                    pos++;
                }
                else
                {
                    return;
                }
            }
        }

        /// <summary>A control-flow statement from its header: each { } body is code; else, catch and finally continue it.</summary>
        private void Statement()
        {
            while (pos < source.Length)
            {
                SkipTo('{');
                pos++;
                CodeBlock();
                var save = pos;
                SkipWhitespace();
                var next = ReadWhile(char.IsLetter);
                if (next is "else" or "catch" or "finally")
                {
                    continue;
                }

                if (next == "while")
                {
                    SkipPast(";");
                    return;
                }

                pos = save;
                return;
            }
        }

        /// <summary>C# after an opening brace, up to and past its matching closing brace.</summary>
        private void CodeBlock()
        {
            var depth = 1;
            while (pos < source.Length)
            {
                var c = source[pos];
                if (SkipCSharpLiteralOrComment())
                {
                    continue;
                }

                if (c == '@' && At(pos + 1) == '*')
                {
                    SkipPast("*@");
                }
                else if (c == '@' && At(pos + 1) == ':')
                {
                    pos += 2;
                    Markup(Until.EndOfLine);
                }
                else if (c == '@' && At(pos + 1) == '<')
                {
                    pos++;
                    Markup(Until.ElementClosed);
                }
                else if (c == '<' && char.IsLetter(At(pos + 1)) && AtStatementStart())
                {
                    Markup(Until.ElementClosed);
                }
                else if (c == '{')
                {
                    depth++;
                    pos++;
                }
                else if (c == '}')
                {
                    pos++;
                    if (--depth == 0)
                    {
                        return;
                    }
                }
                else
                {
                    pos++;
                }
            }
        }

        private bool AtStatementStart()
        {
            for (var i = pos - 1; i >= 0; i--)
            {
                if (!char.IsWhiteSpace(source[i]))
                {
                    // '>' ends an element just closed on the same line, as in <svg>…</svg><text>…</text>.
                    return source[i] is '{' or '}' or ';' or ':' or '>';
                }
            }

            return true;
        }

        /// <summary>Skips a C# string, char literal or comment at the position; false when there is none.</summary>
        private bool SkipCSharpLiteralOrComment()
        {
            var c = At(pos);
            if (c == '/' && At(pos + 1) == '/')
            {
                SkipPast("\n");
                return true;
            }

            if (c == '/' && At(pos + 1) == '*')
            {
                SkipPast("*/");
                return true;
            }

            var verbatim = false;
            var start = pos;
            while (At(start) is '$' or '@')
            {
                verbatim |= At(start) == '@';
                start++;
            }

            if (At(start) is not ('"' or '\''))
            {
                return false;
            }

            if (start > pos && At(start) == '\'')
            {
                return false;
            }

            var quote = At(start);
            pos = start + 1;
            while (pos < source.Length)
            {
                var ch = source[pos];
                if (!verbatim && ch == '\\')
                {
                    pos += 2;
                    continue;
                }

                if (ch == quote)
                {
                    if (verbatim && At(pos + 1) == quote)
                    {
                        pos += 2;
                        continue;
                    }

                    pos++;
                    break;
                }

                pos++;
            }

            return true;
        }

        /// <summary>Skips from an opening bracket past its match, over C# strings inside.</summary>
        private void Balanced(char open, char close)
        {
            var depth = 0;
            while (pos < source.Length)
            {
                if (SkipCSharpLiteralOrComment())
                {
                    continue;
                }

                var c = source[pos++];
                if (c == open)
                {
                    depth++;
                }
                else if (c == close && --depth == 0)
                {
                    return;
                }
            }
        }

        /// <summary>Moves to the next <paramref name="target"/> outside C# strings and parentheses.</summary>
        private void SkipTo(char target)
        {
            while (pos < source.Length && source[pos] != target)
            {
                if (SkipCSharpLiteralOrComment())
                {
                    continue;
                }

                if (source[pos] == '(')
                {
                    Balanced('(', ')');
                    continue;
                }

                pos++;
            }
        }

        private void SkipPast(string end)
        {
            var at = source.IndexOf(end, pos, StringComparison.Ordinal);
            pos = at < 0 ? source.Length : at + end.Length;
        }

        private void SkipWhitespace() => ReadWhile(char.IsWhiteSpace);

        private char NextNonWhitespace()
        {
            var i = pos;
            while (i < source.Length && char.IsWhiteSpace(source[i]))
            {
                i++;
            }

            return At(i);
        }

        private string ReadWhile(Func<char, bool> accept)
        {
            var start = pos;
            while (pos < source.Length && accept(source[pos]))
            {
                pos++;
            }

            return source[start..pos];
        }

        /// <summary>Records the collected literal text when it has a letter, whitespace collapsed and trimmed.</summary>
        private void Flush(StringBuilder text)
        {
            var decoded = WebUtility.HtmlDecode(text.ToString());
            text.Clear();
            var collapsed = string.Join(' ', decoded.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (collapsed.Any(ch => char.IsLetter(ch) || CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.LetterNumber))
            {
                texts.Add(collapsed);
            }
        }
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "JobRadar.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (JobRadar.slnx) was not found.");
    }
}
