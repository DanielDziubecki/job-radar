using JobRadar.Core.Profile;
using JobRadar.Core.Storage;
using ParsedProfile = JobRadar.Core.Profile.Profile;

namespace JobRadar.Worker.Tests.Profile;

/// <summary>The profile.md format (docs/PROFILE.md), through <see cref="ProfileParser"/>.</summary>
public sealed class ProfileParserTests
{
    private static readonly string Example =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Profile", "profile.example.md"));

    [Fact]
    public void TheCommittedExampleParsesIntoAllFourSectionsWithEveryDealBreakerValue()
    {
        var profile = ProfileParser.Parse(Example);

        Assert.Equal(
            "Marisol Quenneby (fictional) has eleven years building lighthouse-keeping rota planners\n" +
            "for the imaginary Dunwhistle Harbour Authority, most recently as a staff engineer\n" +
            "moving a barnacle-survey archive onto an event-sourced ledger.",
            profile.CvSummary);
        Assert.Equal(
            [
                "Retrieval and ranking work on large text collections",
                "At least half of the week spent on hands-on engineering",
                "A written design culture with async reviews",
            ],
            profile.MustHaves);
        Assert.Equal(
            [
                new DealBreaker(DealBreakerKind.WorkMode, ["on-site", "hybrid"], null),
                new DealBreaker(DealBreakerKind.Seniority, ["junior", "intern"], null),
                new DealBreaker(DealBreakerKind.Company, ["Gloomharrow Kelp Brokers"], null),
                new DealBreaker(DealBreakerKind.Skill, ["COBOL"], null),
                new DealBreaker(DealBreakerKind.SalaryBelow, [], new SalaryFloor(180.50m, "PLN", SalaryPeriod.Hour)),
            ],
            profile.DealBreakers);
        Assert.Equal(
            [
                "Teams of five to nine engineers",
                "Pairing sessions twice a week on the hardest tickets",
                "Quarterly offsite near the Tessaly Fjord",
            ],
            profile.Preferences);
    }

    [Fact]
    public void AnEmptyDealBreakersSectionStarBulletsAndCrlfLineEndingsParse()
    {
        var text = string.Join(
            "\r\n",
            "## CV summary",
            "Builds weather-balloon telemetry dashboards.  ",
            "",
            "## Must-haves",
            "*   Quiet focus mornings  ",
            "- Small teams",
            "## Deal-breakers",
            "",
            "## Preferences",
            "* Fenland cycling trips",
            "");

        var profile = ProfileParser.Parse(text);

        Assert.Equal("Builds weather-balloon telemetry dashboards.", profile.CvSummary);
        Assert.Equal(["Quiet focus mornings", "Small teams"], profile.MustHaves);
        Assert.Empty(profile.DealBreakers);
        Assert.Equal(["Fenland cycling trips"], profile.Preferences);
    }

    [Fact]
    public void AStarBulletDealBreakerParses()
    {
        var text = "## CV summary\nCurates moss samples.\n## Must-haves\n## Deal-breakers\n* work-mode: remote\n## Preferences\n";

        var profile = ProfileParser.Parse(text);

        Assert.Equal([new DealBreaker(DealBreakerKind.WorkMode, ["remote"], null)], profile.DealBreakers);
        Assert.Empty(profile.MustHaves);
        Assert.Empty(profile.Preferences);
    }

    [Fact]
    public void SectionHeadingsAreCaseInsensitiveAndLinesBeforeTheFirstAreIgnored()
    {
        var text = "# Title line\nintro text\n## cv SUMMARY\nRepairs clocktowers.\n## MUST-HAVES\n## deal-breakers\n## preferences\n";

        var profile = ProfileParser.Parse(text);

        Assert.Equal(new ParsedProfile("Repairs clocktowers.", [], [], []), profile);
    }

    [Fact]
    public void TheParsedProfileCannotBeChangedThroughItsLists()
    {
        var profile = ProfileParser.Parse(Example);

        Assert.Throws<NotSupportedException>(() => ((IList<string>)profile.MustHaves)[0] = "changed");
        Assert.Throws<NotSupportedException>(() => ((ICollection<string>)profile.Preferences).Add("added"));
        Assert.Throws<NotSupportedException>(() => ((ICollection<DealBreaker>)profile.DealBreakers).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<string>)profile.DealBreakers[0].Values)[0] = "changed");
    }

    private const string Valid =
        "## CV summary\nQuorvane plinth-weaver of the Zelbrisk marshes.\n" +
        "## Must-haves\n- Yarrowind tessellation drills every fortnight\n" +
        "## Deal-breakers\n- work-mode: Vothric lantern duty\n" +
        "## Preferences\n- Glimmerfen orchard picnics on Thursdays\n";

    public static TheoryData<string, string, string, int?, string> Faults() => new()
    {
        {
            "missing section",
            Valid.Replace("## Preferences\n- Glimmerfen orchard picnics on Thursdays\n", string.Empty, StringComparison.Ordinal),
            "Preferences", null, "section is missing"
        },
        {
            "repeated section",
            Valid + "## Must-haves\n- Brackenholt ferry timetables\n",
            "Must-haves", 9, "section appears more than once"
        },
        {
            "unknown heading",
            Valid + "## Zephyrine Hobbies\n- Spindlewood kite flying\n",
            ProfileParser.UnknownSectionHeading, 9, "level-2 heading is not a known section"
        },
        {
            "blank cv summary",
            "## CV summary\n   \n" + Valid[(Valid.IndexOf("## Must", StringComparison.Ordinal))..],
            "CV summary", null, "section is blank"
        },
        {
            "non-bullet line",
            Valid.Replace("- Yarrowind", "Yarrowind", StringComparison.Ordinal),
            "Must-haves", 4, "line is not a '- ' or '* ' bullet"
        },
        {
            "empty heading before the first section",
            "## \n" + Valid,
            ProfileParser.UnknownSectionHeading, 1, "level-2 heading is not a known section"
        },
        {
            "empty heading inside the cv summary",
            Valid.Replace("## Must-haves", "##\n## Must-haves", StringComparison.Ordinal),
            ProfileParser.UnknownSectionHeading, 3, "level-2 heading is not a known section"
        },
        {
            "unknown key",
            Valid.Replace("work-mode:", "harbour-mood:", StringComparison.Ordinal),
            "Deal-breakers", 6, "unknown deal-breaker key"
        },
        {
            "empty value",
            Valid.Replace("work-mode: Vothric lantern duty", "work-mode: Vothric lantern duty, ", StringComparison.Ordinal),
            "Deal-breakers", 6, "deal-breaker has an empty value"
        },
        {
            "salary amount",
            Valid.Replace("work-mode: Vothric lantern duty", "salary-below: Quindle PLN/hour", StringComparison.Ordinal),
            "Deal-breakers", 6, "salary-below amount is not a number of at least 0"
        },
        {
            "salary currency",
            Valid.Replace("work-mode: Vothric lantern duty", "salary-below: 120 Zorbl/hour", StringComparison.Ordinal),
            "Deal-breakers", 6, "salary-below currency is not 3 ASCII letters"
        },
        {
            "salary currency with a non-ASCII letter",
            Valid.Replace("work-mode: Vothric lantern duty", "salary-below: 120 Z\u00d8R/hour", StringComparison.Ordinal),
            "Deal-breakers", 6, "salary-below currency is not 3 ASCII letters"
        },
        {
            "salary period",
            Valid.Replace("work-mode: Vothric lantern duty", "salary-below: 120 PLN/fortnightish", StringComparison.Ordinal),
            "Deal-breakers", 6, "salary-below period is not hour, day, month or year"
        },
    };

    [Theory]
    [MemberData(nameof(Faults))]
    public void AMalformedProfileIsRejectedWithSectionLineAndFixedReasonButNoContent(
        string fault, string text, string section, int? line, string reason)
    {
        var error = Assert.Throws<ProfileFormatException>(() => ProfileParser.Parse(text));

        Assert.Equal(section, error.Section);
        Assert.Equal(line, error.LineNumber);
        Assert.Equal(reason, error.Reason);
        Assert.Contains($"'{section}'", error.Message, StringComparison.Ordinal);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        if (line is { } number)
        {
            Assert.Contains($"line {number}", error.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("line", error.Message, StringComparison.Ordinal);
        }

        AssertNoContent(text, error.Message, fault);
    }

    internal static void AssertNoContent(string text, string value, string because)
    {
        var lines = text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None).Where(l => !string.IsNullOrWhiteSpace(l));
        foreach (var contentLine in lines)
        {
            Assert.False(value.Contains(contentLine, StringComparison.Ordinal), $"{because}: a content line leaked");
        }

        for (var start = 0; start + 20 <= text.Length; start++)
        {
            Assert.False(value.Contains(text.Substring(start, 20), StringComparison.Ordinal), $"{because}: a 20-char window leaked");
        }
    }
}
