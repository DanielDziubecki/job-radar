using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Deduplication;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Core.Pipeline;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Ranking;
using JobRadar.Core.Redaction;
using JobRadar.Core.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace JobRadar.Worker.Tests.Redaction;

/// <summary>
/// Profile text in spans and logs never reaches Langfuse (receiver A) or the OTLP collector (receiver B):
/// the worker host's export pipeline replaces it with a length+hash marker, or withholds the span when the
/// text sits in an event or link attribute. Input is the fictional profile in Redaction/Fixtures, or the root
/// profile.example.md read lazily by an open pipeline run (#63).
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed class ProfileRedactionExportTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string TestCaseTag = "test.case";
    private const string TestCaseProperty = "TestCase";
    private const string LogCategory = "JobRadar.Worker.Tests.Redaction";

    private static readonly string Profile =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Redaction", "Fixtures", "profile.example.md"));

    // StringReader.ReadLine ends lines at LF, CR or CRLF, so no line keeps a trailing CR on a CRLF checkout.
    private static readonly List<string> FixtureLines = ReadNonBlankLines(Profile);

    private static List<string> ReadNonBlankLines(string text)
    {
        var lines = new List<string>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                lines.Add(line);
            }
        }

        return lines;
    }

    // AC3 (c): 19 consecutive chars from the middle of a 40+ char line without whitespace runs.
    private const string NineteenCharLine = "Prefers async written proposals over status meetings";
    private const string NineteenCharValue = "written proposals o";

    [Fact]
    public async Task ASpanCarryingTheFullProfileInNameStatusTagAndArrayIsExportedWithMarkersAtBothReceivers()
    {
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        await RunHostAsync(langfuse, otlp, new FixtureProfileSource(), (_, _) => EmitAc1());

        var arrived = await BothHaveSpans(langfuse, otlp, "ac1");

        Assert.True(arrived, "the AC1 span did not reach both receivers");
        foreach (var receiver in new[] { langfuse, otlp })
        {
            var span = Assert.Single(SpansAt(receiver, "ac1"));
            Assert.Equal(Marker(Profile), span.Name);
            Assert.Equal(Marker(Profile), span.StatusMessage);
            Assert.Equal(2UL, span.StatusCode); // STATUS_CODE_ERROR
            Assert.Equal(["ac1.array", "ac1.profile", TestCaseTag], span.Attributes.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(Marker(Profile), span.Attributes["ac1.profile"].Text);
            Assert.Equal(["first clean element", Marker(Profile), "third clean element"], span.Attributes["ac1.array"].Elements);
            Assert.Equal("ac1", span.Attributes[TestCaseTag].Text);
        }
    }

    [Fact]
    public async Task EveryRepeatedOccurrenceOfATagKeyIsRedactedOnItsOwnAndCleanOccurrencesStayUnchanged()
    {
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        await RunHostAsync(langfuse, otlp, new FixtureProfileSource(), (_, _) => EmitDuplicateTags());

        var arrived = await BothHaveSpans(langfuse, otlp, "dup");

        Assert.True(arrived, "the duplicate-tag span did not reach both receivers");
        foreach (var receiver in new[] { langfuse, otlp })
        {
            var span = Assert.Single(SpansAt(receiver, "dup"));
            Assert.Equal(
                [
                    (TestCaseTag, "dup"),
                    ("dup.value", "a clean first value"),
                    ("dup.value", Marker(Profile)),
                    ("dup.other", "another clean value"),
                    ("dup.value", Marker(Ac4TemplateLine)),
                ],
                span.AttributeEntries.Select(e => (e.Key, e.Value.Text)));
        }
    }

    [Fact]
    public async Task EveryFixtureLineAsASpanTagOrALogPropertyIsExportedAsTheMarkerOfThatLine()
    {
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        await RunHostAsync(langfuse, otlp, new FixtureProfileSource(), (_, logger) => EmitAc2(logger));

        var arrived = await BothHaveSpans(langfuse, otlp, "ac2")
            && await otlp.WaitUntilAsync(_ => LogsAt(otlp, "ac2").Count() == FixtureLines.Count);

        Assert.True(arrived, "the AC2 span and logs did not arrive");
        Assert.Contains(FixtureLines, line => line.Length < 20);
        foreach (var receiver in new[] { langfuse, otlp })
        {
            var span = Assert.Single(SpansAt(receiver, "ac2"));
            for (var i = 0; i < FixtureLines.Count; i++)
            {
                Assert.Equal(Marker(FixtureLines[i]), span.Attributes[$"ac2.line.{i}"].Text);
            }
        }

        var logged = LogsAt(otlp, "ac2").Select(log => log.Attributes["Line"]).ToList();
        Assert.Equal(FixtureLines.Select(Marker).Order(StringComparer.Ordinal), logged.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ProfileSubstringsInsideOtherTextAreRedactedWholeAndA19CharFragmentIsNot()
    {
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        await RunHostAsync(langfuse, otlp, new FixtureProfileSource(), (_, _) => EmitAc3());

        var arrived = await BothHaveSpans(langfuse, otlp, "ac3");

        Assert.True(arrived, "the AC3 span did not reach both receivers");
        foreach (var receiver in new[] { langfuse, otlp })
        {
            var span = Assert.Single(SpansAt(receiver, "ac3"));
            Assert.Equal(Marker(Ac3Substring), span.Attributes["ac3.a"].Text);
            Assert.Equal(Marker(Ac3AcrossLineBreak), span.Attributes["ac3.b"].Text);
            Assert.Equal(NineteenCharValue, span.Attributes["ac3.c"].Text);
        }
    }

    [Fact]
    public async Task LogBodiesAndPropertiesCarryingProfileTextAreExportedAsMarkersAndTheRestIsUnchanged()
    {
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        await RunHostAsync(langfuse, otlp, new FixtureProfileSource(), (_, logger) => EmitAc4(logger));

        var arrived = await otlp.WaitUntilAsync(_ =>
            LogsAt(otlp, "ac4.a").Any() && LogsAt(otlp, "ac4.b").Any() && LogsAt(otlp, "ac4.c").Any());

        Assert.True(arrived, "the AC4 logs did not arrive");
        var a = Assert.Single(LogsAt(otlp, "ac4.a"));
        Assert.Equal(Marker(Ac4TemplateLine), a.Body);
        Assert.Equal([TestCaseProperty], a.Attributes.Keys);

        var b = Assert.Single(LogsAt(otlp, "ac4.b"));
        Assert.Equal(Ac4CleanTemplate, b.Body);
        Assert.Equal(["Profile", TestCaseProperty], b.Attributes.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(Marker(Profile), b.Attributes["Profile"]);

        var c = Assert.Single(LogsAt(otlp, "ac4.c"));
        Assert.Equal(Ac4CleanTemplate2, c.Body);
        Assert.Equal(["Note", TestCaseProperty, "Tries"], c.Attributes.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(Marker(Ac4NoteWithSubstring), c.Attributes["Note"]);
        Assert.Equal("3", c.Attributes["Tries"]);
    }

    [Fact]
    public async Task LlmPromptAndCompletionCarryingProfileTextAreExportedAsLengthAndHashMarkers()
    {
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        await RunHostAsync(langfuse, otlp, new FixtureProfileSource(), (_, _) => EmitAc5());

        var arrived = await BothHaveSpans(langfuse, otlp, "ac5.1") && await BothHaveSpans(langfuse, otlp, "ac5.2");

        Assert.True(arrived, "the AC5 spans did not reach both receivers");
        var prompt = "Rank this offer for the candidate:\n" + Profile;
        var expectedPrompt = $"[REDACTED profile length={prompt.Length} sha256={Sha256Hex(prompt)}]";
        var expectedCompletion = $"[REDACTED profile length={Ac5Completion.Length} sha256={Sha256Hex(Ac5Completion)}]";
        foreach (var receiver in new[] { langfuse, otlp })
        {
            var withProfile = Assert.Single(SpansAt(receiver, "ac5.1"));
            Assert.Equal(expectedPrompt, withProfile.Attributes["gen_ai.prompt"].Text);
            Assert.Equal(expectedCompletion, withProfile.Attributes["gen_ai.completion"].Text);
            var clean = Assert.Single(SpansAt(receiver, "ac5.2"));
            Assert.Equal(Ac5CleanCompletion, clean.Attributes["gen_ai.completion"].Text);
        }
    }

    [Fact]
    public async Task SpansWithProfileTextInEventOrLinkAttributesAreWithheldAndACleanSiblingIsExportedUnchanged()
    {
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        await RunHostAsync(langfuse, otlp, new FixtureProfileSource(), (_, _) => EmitAc6());

        var siblingArrived = await BothHaveSpans(langfuse, otlp, "ac6.sibling");

        Assert.True(siblingArrived, "the clean sibling did not reach both receivers");
        foreach (var receiver in new[] { langfuse, otlp })
        {
            Assert.Empty(SpansAt(receiver, "ac6.a"));
            Assert.Empty(SpansAt(receiver, "ac6.b"));
            Assert.Empty(SpansAt(receiver, "ac6.c"));
            var sibling = Assert.Single(SpansAt(receiver, "ac6.sibling"));
            Assert.Equal("ac6 clean sibling", sibling.Name);
            Assert.Equal(["ac6.note", TestCaseTag], sibling.Attributes.Keys.Order(StringComparer.Ordinal));
            Assert.Equal("nothing private here", sibling.Attributes["ac6.note"].Text);
            var clean = Assert.Single(sibling.Events);
            Assert.Equal("ac6.clean.event", clean.Name);
            Assert.Equal("a clean event value", clean.Attributes["detail"].Text);
            var link = Assert.Single(sibling.Links);
            Assert.Equal("a clean link value", link["reason"].Text);
        }
    }

    [Fact]
    public async Task ATwentyCharRawWindowThatShrinksOnceWhitespaceIsCollapsedIsStillRedactedInSpansAndLogs()
    {
        var value = Ac7RawWindow();
        var normalized = ProfileMatcher.Normalize(value);
        Assert.Equal(20, value.Length);
        Assert.True(normalized.Length < 20, $"the AC7 window normalizes to {normalized.Length} chars");
        Assert.DoesNotContain(normalized, FixtureLines.Select(ProfileMatcher.Normalize));
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        await RunHostAsync(langfuse, otlp, new FixtureProfileSource(), (_, logger) => EmitAc7(logger));

        var arrived = await BothHaveSpans(langfuse, otlp, "ac7") && await otlp.WaitUntilAsync(_ => LogsAt(otlp, "ac7").Any());

        Assert.True(arrived, "the AC7 span and log did not arrive");
        foreach (var receiver in new[] { langfuse, otlp })
        {
            Assert.Equal(Marker(value), Assert.Single(SpansAt(receiver, "ac7")).Attributes["ac7.window"].Text);
        }

        Assert.Equal(Marker(value), Assert.Single(LogsAt(otlp, "ac7")).Attributes["Window"]);
    }

    [Fact]
    public async Task NoExportedSpanOrLogFromAllScenariosHoldsAnyProfileWindowOrLine()
    {
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        await RunHostAsync(langfuse, otlp, new FixtureProfileSource(), (_, logger) =>
        {
            EmitAc1();
            EmitAc2(logger);
            EmitAc3();
            EmitAc4(logger);
            EmitAc5();
            EmitAc6();
            EmitAc7(logger);
            EmitDuplicateTags();
            Log(logger, "Profile items {Items} for {TestCase}", ("Items", Ac8LogArray), (TestCaseProperty, "ac8.array"));
        });

        var arrived = true;
        foreach (var testCase in new[] { "ac1", "ac2", "ac3", "ac5.1", "ac5.2", "ac6.sibling", "ac7", "dup" })
        {
            arrived = arrived && await BothHaveSpans(langfuse, otlp, testCase);
        }

        string[] logCases = ["ac4.a", "ac4.b", "ac4.c", "ac7", "ac8.array"];
        arrived = arrived && await otlp.WaitUntilAsync(_ =>
            LogsAt(otlp, "ac2").Count() == FixtureLines.Count
            && logCases.All(testCase => LogsAt(otlp, testCase).Any()));

        Assert.True(arrived, "the scenarios did not reach both receivers");
        var arrayLog = Assert.Single(Otlp.DetailedLogs(otlp.On("/v1/logs")), log => log.Attributes.TryGetValue(TestCaseProperty, out var v) && v.Text == "ac8.array");
        Assert.Equal(
            [Ac8LogArray[0], Marker(Ac8LogArray[1]), Ac8LogArray[2]],
            arrayLog.Attributes["Items"].Elements);

        var decoded = new List<string>();
        foreach (var receiver in new[] { langfuse, otlp })
        {
            decoded.AddRange(Otlp.DetailedSpans(receiver.On("/v1/traces")).SelectMany(span => span.AllValues));
        }

        decoded.AddRange(Otlp.DetailedLogs(otlp.On("/v1/logs")).SelectMany(log => log.AllValues));
        Assert.Contains(NineteenCharValue, decoded);

        var normalizedProfile = ProfileMatcher.Normalize(Profile);
        var normalizedWindows = Windows(normalizedProfile);
        var rawWindows = Windows(Profile);
        var normalizedLines = FixtureLines.Select(ProfileMatcher.Normalize).ToHashSet(StringComparer.Ordinal);
        foreach (var value in decoded.Where(v => v != NineteenCharValue))
        {
            var normalized = ProfileMatcher.Normalize(value);
            Assert.DoesNotContain(normalizedWindows, window => normalized.Contains(window, StringComparison.Ordinal));
            Assert.DoesNotContain(rawWindows, window => value.Contains(window, StringComparison.Ordinal));
            Assert.DoesNotContain(normalized, normalizedLines);
        }

        var forbiddenBytes = FixtureLines.Where(line => line.Length >= 20).Prepend(Profile).Select(Encoding.UTF8.GetBytes).ToList();
        foreach (var request in langfuse.Requests.Concat(otlp.Requests))
        {
            Assert.DoesNotContain(forbiddenBytes, bytes => request.Body.AsSpan().IndexOf(bytes) >= 0);
        }
    }

    [Fact]
    public async Task SpansAndLogsWithoutProfileTextAreExportedExactlyAsEmitted()
    {
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        await RunHostAsync(langfuse, otlp, new FixtureProfileSource(), (time, logger) =>
        {
            time.Advance(TimeSpan.FromMinutes(1));
            using (var span = JobRadarActivitySources.ActivitySource.StartActivity(
                "ac9 clean span",
                ActivityKind.Internal,
                parentContext: default,
                tags: [new(TestCaseTag, "ac9"), new("ac9.note", "an ordinary value")],
                links: [new ActivityLink(OtherContext(), new ActivityTagsCollection { ["reason"] = "a clean link value" })]))
            {
                span?.AddEvent(new ActivityEvent("ac9.event", tags: new ActivityTagsCollection { ["detail"] = "a clean event value" }));
                span?.SetStatus(ActivityStatusCode.Error, "a clean failure description");
            }

            Log(logger, "Clean entry {Detail} for {TestCase}", ("Detail", "an ordinary detail"), (TestCaseProperty, "ac9"));
        }, WaitForHeartbeatLog);

        var arrived = await langfuse.WaitUntilAsync(r => Otlp.Spans(r).Any(s => s.Name == "worker.heartbeat"))
            && await otlp.WaitUntilAsync(r => Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Any(s => s.Name == "worker.heartbeat"))
            && await BothHaveSpans(langfuse, otlp, "ac9")
            && await otlp.WaitUntilAsync(_ => LogsAt(otlp, "ac9").Any());

        Assert.True(arrived, "the AC9 spans and log did not arrive");
        foreach (var receiver in new[] { langfuse, otlp })
        {
            var heartbeat = Assert.Single(Otlp.DetailedSpans(receiver.On("/v1/traces")), s => s.Name == "worker.heartbeat");
            Assert.Empty(heartbeat.AttributeEntries);
            Assert.Empty(heartbeat.Events);
            Assert.Empty(heartbeat.Links);
            Assert.Equal(string.Empty, heartbeat.StatusMessage);
            var span = Assert.Single(SpansAt(receiver, "ac9"));
            Assert.Equal("ac9 clean span", span.Name);
            Assert.Equal(2UL, span.StatusCode); // STATUS_CODE_ERROR
            Assert.Equal("a clean failure description", span.StatusMessage);
            Assert.Equal(
                [(TestCaseTag, "ac9"), ("ac9.note", "an ordinary value")],
                span.AttributeEntries.Select(e => (e.Key, e.Value.Text)));
            var spanEvent = Assert.Single(span.Events);
            Assert.Equal("ac9.event", spanEvent.Name);
            Assert.Equal([("detail", "a clean event value")], spanEvent.Attributes.Select(a => (a.Key, a.Value.Text)));
            Assert.Equal([("reason", "a clean link value")], Assert.Single(span.Links).Select(a => (a.Key, a.Value.Text)));
            Assert.DoesNotContain(heartbeat.AllValues.Concat(span.AllValues), IsMarker);
        }

        var log = Assert.Single(Otlp.DetailedLogs(otlp.On("/v1/logs")), l => l.Attributes.TryGetValue(TestCaseProperty, out var v) && v.Text == "ac9");
        Assert.Equal("Clean entry {Detail} for {TestCase}", log.Body);
        Assert.Equal(
            [("Detail", "an ordinary detail"), (TestCaseProperty, "ac9")],
            log.AttributeEntries.Select(e => (e.Key, e.Value.Text)));
        Assert.DoesNotContain(log.AllValues, IsMarker);
    }

    [Fact]
    public async Task WithoutASensitiveTextSourceNothingIsRedactedOrWithheldAndNoWarningIsLogged()
    {
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        var logs = await RunHostAsync(langfuse, otlp, source: null, (_, logger) =>
        {
            using (var tagged = JobRadarActivitySources.ActivitySource.StartActivity("ac10 tagged"))
            {
                tagged?.SetTag(TestCaseTag, "ac10.tag");
                tagged?.SetTag("ac10.profile", Profile);
            }

            using (var withEvent = JobRadarActivitySources.ActivitySource.StartActivity("ac10 event"))
            {
                withEvent?.SetTag(TestCaseTag, "ac10.event");
                withEvent?.AddEvent(new ActivityEvent("ac10.event", tags: new ActivityTagsCollection { ["profile"] = Profile }));
            }

            Log(logger, "Clean entry for {TestCase}", (TestCaseProperty, "ac10"));
        });

        var arrived = await BothHaveSpans(langfuse, otlp, "ac10.tag")
            && await BothHaveSpans(langfuse, otlp, "ac10.event")
            && await otlp.WaitUntilAsync(_ => LogsAt(otlp, "ac10").Any());

        Assert.True(arrived, "the AC10 spans and log did not arrive");
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Warning);
        foreach (var receiver in new[] { langfuse, otlp })
        {
            Assert.Equal(Profile, Assert.Single(SpansAt(receiver, "ac10.tag")).Attributes["ac10.profile"].Text);
            Assert.Equal(Profile, Assert.Single(Assert.Single(SpansAt(receiver, "ac10.event")).Events).Attributes["profile"].Text);
        }

        Assert.Equal("Clean entry for {TestCase}", Assert.Single(LogsAt(otlp, "ac10")).Body);
    }

    // ---- #63 AC8: an open run reads profile.md once and redacts before any profile-bearing export -------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOpenRunReadsTheConfiguredProfileOnceAndActivatesRedactionBeforeRankingSoEveryExportShowsOnlyMarkers()
    {
        var directory = Directory.CreateTempSubdirectory("job-radar-redaction-profile-").FullName;
        try
        {
            var path = Path.Combine(directory, "profile.md");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Profile", "profile.example.md"), path);
            var text = File.ReadAllText(path);
            var line = Assert.Single(ReadNonBlankLines(text), l => l.StartsWith("- Retrieval and ranking", StringComparison.Ordinal));
            await using var langfuse = new OtlpTestReceiver();
            await using var otlp = new OtlpTestReceiver();
            var reader = new CountingFileReader();
            var starts = new RankingStartProbe();
            var echo = new ProfileEchoingRankingClient(line, Answer(80, "Fits."));
            int? readsAfterStart = null;
            bool? activeAfterStart = null;

            var summary = await RunOpenPipelineAsync(langfuse, otlp, path, reader, starts, echo, afterStart: host =>
            {
                readsAfterStart = reader.Reads;
                activeAfterStart = host.Services.GetRequiredService<ProfileRedactionState>().Matcher.IsActive;
            });

            // The open host read nothing at startup: the run's first use is the one read.
            Assert.Equal(0, readsAfterStart);
            Assert.False(activeAfterStart);
            Assert.All(summary.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
            Assert.Equal(1, reader.Reads);
            Assert.NotEmpty(starts.MatcherActiveAtStart);
            Assert.All(starts.MatcherActiveAtStart, Assert.True);
            Assert.NotEmpty(echo.MatcherActiveAtCall);
            Assert.All(echo.MatcherActiveAtCall, Assert.True);
            var arrived = await BothHaveSpans(langfuse, otlp, "echo")
                && await otlp.WaitUntilAsync(_ => LogsAt(otlp, "echo").Any())
                && await langfuse.WaitUntilAsync(r => Otlp.Spans(r).Any(span => span.Name == RankingJob.SpanName));

            Assert.True(arrived, "the ranking spans and the echo log did not arrive");
            foreach (var receiver in new[] { langfuse, otlp })
            {
                Assert.Equal(Marker(line), Assert.Single(SpansAt(receiver, "echo")).Attributes["echo.line"].Text);
            }

            Assert.Equal(Marker(line), Assert.Single(LogsAt(otlp, "echo")).Attributes["Line"]);
            AssertNoProfileTextExported(text, langfuse, otlp);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // ---- M1-T5 AC11: with no owner_profile row, the snapshot source's file fallback feeds the redaction ---------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoSavedProfileTheFallbackFileReadByTheSnapshotRedactsASpanAndALogEmittedAfterTheRun()
    {
        var directory = Directory.CreateTempSubdirectory("job-radar-redaction-fallback-").FullName;
        try
        {
            var path = Path.Combine(directory, "profile.md");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Profile", "profile.example.md"), path);
            var text = File.ReadAllText(path);
            var line = Assert.Single(ReadNonBlankLines(text), l => l.StartsWith("- Retrieval and ranking", StringComparison.Ordinal));
            await using var langfuse = new OtlpTestReceiver();
            await using var otlp = new OtlpTestReceiver();
            var reader = new CountingFileReader();
            int? readsBeforeRun = null;
            long? savedRows = null;

            var summary = await RunOpenPipelineAsync(
                langfuse,
                otlp,
                path,
                reader,
                new RankingStartProbe(),
                echo: null,
                afterStart: _ => readsBeforeRun = reader.Reads,
                afterRunInHost: async (host, database) =>
                {
                    await using (var context = PostgresContainerFixture.NewContext(database))
                    {
                        savedRows = await context.OwnerProfiles.LongCountAsync();
                    }

                    using (var span = JobRadarActivitySources.ActivitySource.StartActivity("fallback line"))
                    {
                        Assert.NotNull(span);
                        span.SetTag(TestCaseTag, "fallback");
                        span.SetTag("fallback.line", line);
                    }

                    var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(LogCategory);
                    Log(logger, "Fallback line {Line} for {TestCase}", ("Line", line), (TestCaseProperty, "fallback"));
                });

            Assert.Equal(0, readsBeforeRun);
            Assert.Equal(0, savedRows);
            Assert.All(summary.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
            Assert.Equal(1, reader.Reads);
            var arrived = await BothHaveSpans(langfuse, otlp, "fallback") && await otlp.WaitUntilAsync(_ => LogsAt(otlp, "fallback").Any());

            Assert.True(arrived, "the fallback span and log did not arrive");
            foreach (var receiver in new[] { langfuse, otlp })
            {
                Assert.Equal(Marker(line), Assert.Single(SpansAt(receiver, "fallback")).Attributes["fallback.line"].Text);
            }

            Assert.Equal(Marker(line), Assert.Single(LogsAt(otlp, "fallback")).Attributes["Line"]);
            AssertNoProfileTextExported(text, langfuse, otlp);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // ---- #63 AC9: a malformed profile fails the open run's Ranking and is still redacted ----------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AMalformedProfileFailsTheOpenRunsRankingQuotesNothingAndIsStillRedactedFromExportedSpans()
    {
        const string Malformed =
            "## CV summary\nRestores Ombrecliff semaphore towers for the Pellingham coast guild.\n" +
            "## Must-haves\nThis line is not a bullet: Quillfeather drafting tables\n";
        const string Line = "Restores Ombrecliff semaphore towers for the Pellingham coast guild.";
        var directory = Directory.CreateTempSubdirectory("job-radar-redaction-malformed-").FullName;
        try
        {
            var path = Path.Combine(directory, "profile.md");
            File.WriteAllText(path, Malformed);
            await using var langfuse = new OtlpTestReceiver();
            await using var otlp = new OtlpTestReceiver();
            var reader = new CountingFileReader();

            var summary = await RunOpenPipelineAsync(langfuse, otlp, path, reader, new RankingStartProbe(), echo: null, afterRun: () =>
            {
                using var span = JobRadarActivitySources.ActivitySource.StartActivity("malformed line");
                Assert.NotNull(span);
                span.SetTag(TestCaseTag, "malformed");
                span.SetTag("malformed.line", Line);
            });

            Assert.Equal(PipelineStageStatus.Failed, summary[PipelineStage.Ranking].Status);
            Assert.Equal(nameof(ProfileLoadException), summary[PipelineStage.Ranking].ErrorType);
            Assert.Equal(PipelineStageStatus.NotRun, summary[PipelineStage.Digest].Status);
            Assert.Equal(PipelineStageStatus.NotRun, summary[PipelineStage.Delivery].Status);
            Assert.Equal(1, reader.Reads);
            var arrived = await BothHaveSpans(langfuse, otlp, "malformed")
                && await otlp.WaitUntilAsync(r => Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Any(span => span.Name == ProfileServiceCollectionExtensions.LoadSpanName));

            Assert.True(arrived, "the malformed-profile and profile.load spans did not reach the receivers");
            foreach (var receiver in new[] { langfuse, otlp })
            {
                Assert.Equal(Marker(Line), Assert.Single(SpansAt(receiver, "malformed")).Attributes["malformed.line"].Text);
            }

            var load = Assert.Single(Otlp.DetailedSpans(otlp.On("/v1/traces")), span => span.Name == ProfileServiceCollectionExtensions.LoadSpanName);
            Assert.Equal(2UL, load.StatusCode); // STATUS_CODE_ERROR
            Assert.Equal(FileProfileProvider.MalformedReason, load.StatusMessage);
            AssertNoProfileTextExported(Malformed, langfuse, otlp);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // --- Scenarios (shared by their own test and by the AC8 scan over all of them) ---

    // AC8: a log array whose 2nd element matches only once whitespace is normalized (its spacing differs from the fixture's).
    private static readonly string[] Ac8LogArray =
        ["a clean item", "see:  Remote-first   team with at\tmost two office  days", "another clean item"];

    private static void EmitAc1()
    {
        using var span = JobRadarActivitySources.ActivitySource.StartActivity("ac1");
        Assert.NotNull(span);
        span.DisplayName = Profile;
        span.SetStatus(ActivityStatusCode.Error, Profile);
        span.SetTag("ac1.profile", Profile);
        span.SetTag("ac1.array", new[] { "first clean element", Profile, "third clean element" });
        span.SetTag(TestCaseTag, "ac1");
    }

    private static void EmitDuplicateTags()
    {
        using var span = JobRadarActivitySources.ActivitySource.StartActivity("duplicate tag keys");
        Assert.NotNull(span);
        span.SetTag(TestCaseTag, "dup");
        span.AddTag("dup.value", "a clean first value");
        span.AddTag("dup.value", Profile);
        span.AddTag("dup.other", "another clean value");
        span.AddTag("dup.value", Ac4TemplateLine);
    }

    private static void EmitAc2(ILogger logger)
    {
        using (var span = JobRadarActivitySources.ActivitySource.StartActivity("ac2 lines"))
        {
            Assert.NotNull(span);
            span.SetTag(TestCaseTag, "ac2");
            for (var i = 0; i < FixtureLines.Count; i++)
            {
                span.SetTag($"ac2.line.{i}", FixtureLines[i]);
            }
        }

        foreach (var line in FixtureLines)
        {
            Log(logger, "Profile line {Line} for {TestCase}", ("Line", line), (TestCaseProperty, "ac2"));
        }
    }

    private const string Ac3Substring = "context: harbour report; Remote-first team with at most two; end";

    // "...status meetings" ends one fixture line and "Mentors: Ysolde..." starts the next.
    private const string Ac3AcrossLineBreak = "x: meetings Mentors: Ysol!";

    private static void EmitAc3()
    {
        Assert.Contains(NineteenCharLine, FixtureLines);
        Assert.Contains(NineteenCharValue, NineteenCharLine, StringComparison.Ordinal);
        Assert.Equal(19, NineteenCharValue.Length);
        using var span = JobRadarActivitySources.ActivitySource.StartActivity("ac3 substrings");
        Assert.NotNull(span);
        span.SetTag(TestCaseTag, "ac3");
        span.SetTag("ac3.a", Ac3Substring);
        span.SetTag("ac3.b", Ac3AcrossLineBreak);
        span.SetTag("ac3.c", NineteenCharValue);
    }

    private const string Ac4TemplateLine = "Teaches a weekend workshop on hand-bound field notebooks.";
    private const string Ac4CleanTemplate = "Profile loaded as {Profile} for {TestCase}";
    private const string Ac4CleanTemplate2 = "Note {Note} after {Tries} tries for {TestCase}";
    private const string Ac4NoteWithSubstring = "ranking hint (tide-table forecasting services) applied";

    private static void EmitAc4(ILogger logger)
    {
        Assert.Contains(Ac4TemplateLine, FixtureLines);
        Log(logger, Ac4TemplateLine, (TestCaseProperty, "ac4.a"));
        Log(logger, Ac4CleanTemplate, ("Profile", Profile), (TestCaseProperty, "ac4.b"));
        Log(logger, Ac4CleanTemplate2, ("Note", Ac4NoteWithSubstring), ("Tries", 3), (TestCaseProperty, "ac4.c"));
    }

    private const string Ac5Completion = "Good fit: the candidate led the migration of the Brindlewick parcel-routing ledger.";
    private const string Ac5CleanCompletion = "Good fit: strong match on retrieval work; no gaps found.";

    private static void EmitAc5()
    {
        using (var span = JobRadarActivitySources.ActivitySource.StartActivity("ac5 llm with profile"))
        {
            Assert.NotNull(span);
            span.SetTag(TestCaseTag, "ac5.1");
            span.SetTag("gen_ai.prompt", "Rank this offer for the candidate:\n" + Profile);
            span.SetTag("gen_ai.completion", Ac5Completion);
        }

        using (var span = JobRadarActivitySources.ActivitySource.StartActivity("ac5 llm clean"))
        {
            Assert.NotNull(span);
            span.SetTag(TestCaseTag, "ac5.2");
            span.SetTag("gen_ai.completion", Ac5CleanCompletion);
        }
    }

    private static void EmitAc6()
    {
        using (var a = JobRadarActivitySources.ActivitySource.StartActivity("ac6 event with profile"))
        {
            Assert.NotNull(a);
            a.SetTag(TestCaseTag, "ac6.a");
            a.AddEvent(new ActivityEvent("ac6.event", tags: new ActivityTagsCollection { ["detail"] = Profile }));
        }

        using (var b = JobRadarActivitySources.ActivitySource.StartActivity("ac6 event with line"))
        {
            Assert.NotNull(b);
            b.SetTag(TestCaseTag, "ac6.b");
            b.AddEvent(new ActivityEvent("ac6.event", tags: new ActivityTagsCollection { ["detail"] = "Kestrel-9" }));
        }

        using (var c = JobRadarActivitySources.ActivitySource.StartActivity(
            "ac6 link with substring",
            ActivityKind.Internal,
            parentContext: default,
            tags: [new(TestCaseTag, "ac6.c")],
            links: [new ActivityLink(OtherContext(), new ActivityTagsCollection { ["reason"] = "see Harbourgate Ferry Cooperative notes" })]))
        {
            Assert.NotNull(c);
        }

        using var sibling = JobRadarActivitySources.ActivitySource.StartActivity(
            "ac6 clean sibling",
            ActivityKind.Internal,
            parentContext: default,
            tags: [new(TestCaseTag, "ac6.sibling"), new("ac6.note", "nothing private here")],
            links: [new ActivityLink(OtherContext(), new ActivityTagsCollection { ["reason"] = "a clean link value" })]);
        Assert.NotNull(sibling);
        sibling.AddEvent(new ActivityEvent("ac6.clean.event", tags: new ActivityTagsCollection { ["detail"] = "a clean event value" }));
    }

    private static string Ac7RawWindow()
    {
        var line = Assert.Single(FixtureLines, l => l.StartsWith("Rate floor:", StringComparison.Ordinal));
        var start = line.IndexOf("floor:", StringComparison.Ordinal);
        return line.Substring(start, 20);
    }

    private static void EmitAc7(ILogger logger)
    {
        var value = Ac7RawWindow();
        using (var span = JobRadarActivitySources.ActivitySource.StartActivity("ac7 raw window"))
        {
            Assert.NotNull(span);
            span.SetTag(TestCaseTag, "ac7");
            span.SetTag("ac7.window", value);
        }

        Log(logger, "Rate window {Window} for {TestCase}", ("Window", value), (TestCaseProperty, "ac7"));
    }

    // --- Host and receivers ---

    /// <summary>
    /// Starts a worker host exporting to Langfuse (A) and OTLP (B), runs <paramref name="emit"/>, then stops
    /// and disposes the host, which flushes the batch exporters.
    /// </summary>
    private static async Task<CollectingLoggerProvider> RunHostAsync(
        OtlpTestReceiver langfuse,
        OtlpTestReceiver otlp,
        ISensitiveTextSource? source,
        Action<FakeTimeProvider, ILogger> emit,
        Func<CollectingLoggerProvider, Task>? beforeStop = null,
        string? profilePath = null)
    {
        var keys = SyntheticLangfuseKeys.Create("redaction");
        var logs = new CollectingLoggerProvider();
        var time = new FakeTimeProvider();
        var builder = WorkerHost.CreateBuilder(["--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            [TelemetryTestSettings.LangfusePublicKey] = keys.PublicValue,
            [TelemetryTestSettings.LangfuseSecretKey] = keys.SecretValue,
            [TelemetryTestSettings.LangfuseEndpoint] = langfuse.BaseUrl,
            [TelemetryTestSettings.OtlpEndpoint] = otlp.BaseUrl,
            [TelemetryTestSettings.ProfilePath] = profilePath ?? string.Empty,
        }));
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.Logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        if (source is not null)
        {
            builder.Services.AddSingleton(source);
        }

        using (var host = builder.Build())
        {
            await host.StartAsync();
            emit(time, host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(LogCategory));
            if (beforeStop is not null)
            {
                await beforeStop(logs);
            }

            await host.StopAsync();
        }

        return logs;
    }

    /// <summary>
    /// Runs the daily pipeline once in a worker host exporting to Langfuse (A) and OTLP (B), over a migrated database
    /// with one fixture offer that passes the example profile's hard filter, scripted extraction and embeddings, and
    /// <paramref name="echo"/> (or a plain scripted client) for ranking. The guard is open: substituted staging markers,
    /// the flag, a Production host. Stops and disposes the host, which flushes the exporters.
    /// </summary>
    private async Task<PipelineRunSummary> RunOpenPipelineAsync(
        OtlpTestReceiver langfuse,
        OtlpTestReceiver otlp,
        string profilePath,
        CountingFileReader reader,
        RankingStartProbe starts,
        ProfileEchoingRankingClient? echo,
        Action? afterRun = null,
        Action<IHost>? afterStart = null,
        Func<IHost, string, Task>? afterRunInHost = null)
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var root = Directory.CreateTempSubdirectory("job-radar-redaction-run-").FullName;
        try
        {
            var fixtures = Directory.CreateDirectory(Path.Combine(root, "fixtures")).FullName;
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Ingestion", "Fixtures", "offer-001.json"), Path.Combine(fixtures, "offer-001.json"));
            var delivery = Directory.CreateDirectory(Path.Combine(root, "delivery")).FullName;
            var keys = SyntheticLangfuseKeys.Create("redaction-run");
            var settings = PrivateDataTestSettings.Open();
            settings[TelemetryTestSettings.LangfusePublicKey] = keys.PublicValue;
            settings[TelemetryTestSettings.LangfuseSecretKey] = keys.SecretValue;
            settings[TelemetryTestSettings.LangfuseEndpoint] = langfuse.BaseUrl;
            settings[TelemetryTestSettings.OtlpEndpoint] = otlp.BaseUrl;
            settings[TelemetryTestSettings.ProfilePath] = profilePath;
            settings[TelemetryTestSettings.LlmEmbeddingModel] = "synthetic/embed-pinned";
            settings["ConnectionStrings:JobRadar"] = database;
            settings["Ingestion:Sources:fixture:Enabled"] = "true";
            settings["Ingestion:Sources:fixture:Directory"] = fixtures;
            settings["Digest:LinkSigningKey"] = string.Concat(Enumerable.Repeat("synthetic-redaction-signing-", 2)) + Guid.NewGuid().ToString("N");
            settings["Digest:FeedbackBaseUrl"] = "https://feedback.example.test/digest/feedback";
            settings["Digest:Delivery:Directory"] = delivery;
            // File delivery is opt-in (#65); this run exercises every stage, delivery included.
            settings["Digest:Delivery:Enabled"] = "true";
            var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
            builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
            builder.Services.AddSingleton<IEnvironmentVariableReader>(FixedEnvironmentVariables.Staging());
            builder.Services.AddSingleton<IProfileFileReader>(reader);
            builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Extraction, new ScriptedChatClient().On("synthetic-001", ScriptedAnswer.Reply(ExtractionAnswer())));
            builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Ranking, (provider, _) =>
            {
                if (echo is null)
                {
                    return new ScriptedChatClient().On("synthetic-001", ScriptedAnswer.Reply(Answer(80, "Fits.")));
                }

                echo.Attach(provider.GetRequiredService<ProfileRedactionState>(), provider.GetRequiredService<ILoggerFactory>().CreateLogger(LogCategory));
                return echo;
            });
            builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new ScriptedEmbeddingGenerator());
            // The prompt provider must never reach the real Langfuse: the fake answers 500, so the run keeps the embedded prompts.
            builder.Services.AddHttpClient(LangfusePromptProvider.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new RecordingHttpHandler
            {
                Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{}"),
            });
            builder.Services.ConfigureOpenTelemetryTracerProvider((provider, tracing) =>
                tracing.AddProcessor(starts.Attach(provider.GetRequiredService<ProfileRedactionState>())));
            builder.Logging.SetMinimumLevel(LogLevel.Trace);

            PipelineRunSummary summary;
            using (var host = builder.Build())
            {
                await host.StartAsync();
                afterStart?.Invoke(host);
                summary = await host.Services.GetRequiredService<IDailyPipeline>().RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
                afterRun?.Invoke();
                if (afterRunInHost is not null)
                {
                    await afterRunInHost(host, database);
                }

                await host.StopAsync();
            }

            return summary;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>No exported span or log at either receiver holds a line or a 20-char window of <paramref name="profile"/>.</summary>
    private static void AssertNoProfileTextExported(string profile, OtlpTestReceiver langfuse, OtlpTestReceiver otlp)
    {
        var decoded = new List<string>();
        foreach (var receiver in new[] { langfuse, otlp })
        {
            decoded.AddRange(Otlp.DetailedSpans(receiver.On("/v1/traces")).SelectMany(span => span.AllValues));
        }

        decoded.AddRange(Otlp.DetailedLogs(otlp.On("/v1/logs")).SelectMany(log => log.AllValues));
        Assert.NotEmpty(decoded);
        var normalizedWindows = Windows(ProfileMatcher.Normalize(profile));
        var rawWindows = Windows(profile);
        var normalizedLines = ReadNonBlankLines(profile).Select(ProfileMatcher.Normalize).ToHashSet(StringComparer.Ordinal);
        foreach (var value in decoded)
        {
            var normalized = ProfileMatcher.Normalize(value);
            Assert.DoesNotContain(normalizedWindows, window => normalized.Contains(window, StringComparison.Ordinal));
            Assert.DoesNotContain(rawWindows, window => value.Contains(window, StringComparison.Ordinal));
            Assert.DoesNotContain(normalized, normalizedLines);
        }
    }

    private static string ExtractionAnswer() => new JsonObject
    {
        ["title"] = "Synthetic Engineer 001",
        ["company"] = "Fictional Company 001",
        ["seniority"] = "senior",
        ["contractTypes"] = new JsonArray("B2B"),
        ["salaryRanges"] = new JsonArray(),
        ["workMode"] = "remote",
        ["locations"] = new JsonArray("Invented City 001"),
        ["requiredSkills"] = new JsonArray("C#"),
        ["niceToHaveSkills"] = new JsonArray(),
        ["postedDate"] = null,
        ["url"] = "https://example.test/offers/synthetic-001",
    }.ToJsonString();

    private static string Answer(int score, string reason) => new JsonObject
    {
        ["score"] = score,
        ["reason"] = reason,
        ["gaps"] = new JsonArray(),
    }.ToJsonString();

    /// <summary>The file-read seam of <see cref="ProfileFile"/>: counts every read of the profile file.</summary>
    private sealed class CountingFileReader : IProfileFileReader
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public byte[] ReadBounded(string path)
        {
            Interlocked.Increment(ref _reads);
            return new ProfileFileReader().ReadBounded(path);
        }
    }

    /// <summary>A span processor that records, as each <c>ranking.offer</c> span starts, whether redaction was active.</summary>
    private sealed class RankingStartProbe : BaseProcessor<Activity>
    {
        private readonly List<bool> _active = [];
        private readonly Lock _gate = new();
        private ProfileRedactionState? _state;

        public IReadOnlyList<bool> MatcherActiveAtStart
        {
            get
            {
                lock (_gate)
                {
                    return [.. _active];
                }
            }
        }

        public RankingStartProbe Attach(ProfileRedactionState state)
        {
            _state = state;
            return this;
        }

        public override void OnStart(Activity data)
        {
            if (data.OperationName == RankingJob.SpanName && _state is { } state)
            {
                lock (_gate)
                {
                    _active.Add(state.Matcher.IsActive);
                }
            }
        }
    }

    /// <summary>
    /// The ranking model stand-in: answers with <paramref name="answer"/>, and on each call emits a span and a log
    /// carrying <paramref name="line"/> from the profile, recording whether redaction was already active.
    /// </summary>
    private sealed class ProfileEchoingRankingClient(string line, string answer) : IChatClient
    {
        private readonly List<bool> _active = [];
        private readonly Lock _gate = new();
        private ProfileRedactionState? _state;
        private ILogger? _logger;

        public IReadOnlyList<bool> MatcherActiveAtCall
        {
            get
            {
                lock (_gate)
                {
                    return [.. _active];
                }
            }
        }

        public void Attach(ProfileRedactionState state, ILogger logger)
        {
            _state = state;
            _logger = logger;
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _active.Add(_state?.Matcher.IsActive == true);
            }

            using (var span = JobRadarActivitySources.ActivitySource.StartActivity("ranking fake echo"))
            {
                span?.SetTag(TestCaseTag, "echo");
                span?.SetTag("echo.line", line);
            }

            if (_logger is { } logger)
            {
                Log(logger, "Profile line {Line} for {TestCase}", ("Line", line), (TestCaseProperty, "echo"));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The echoing ranking client does not stream.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static async Task<bool> BothHaveSpans(OtlpTestReceiver langfuse, OtlpTestReceiver otlp, string testCase) =>
        await langfuse.WaitUntilAsync(_ => SpansAt(langfuse, testCase).Any())
        && await otlp.WaitUntilAsync(_ => SpansAt(otlp, testCase).Any());

    private static IEnumerable<Otlp.DetailedSpan> SpansAt(OtlpTestReceiver receiver, string testCase) =>
        Otlp.DetailedSpans(receiver.On("/v1/traces"))
            .Where(span => span.Attributes.TryGetValue(TestCaseTag, out var value) && value.Text == testCase);

    private static IEnumerable<Otlp.LogRecord> LogsAt(OtlpTestReceiver receiver, string testCase) =>
        Otlp.Logs(receiver.On("/v1/logs"))
            .Where(log => log.Attributes.TryGetValue(TestCaseProperty, out var value) && value == testCase);

    /// <summary>Logs a structured entry with <paramref name="template"/> as its message template.</summary>
    private static void Log(ILogger logger, string template, params (string Key, object? Value)[] properties)
    {
        var state = properties
            .Select(p => new KeyValuePair<string, object?>(p.Key, p.Value))
            .Append(new KeyValuePair<string, object?>("{OriginalFormat}", template))
            .ToList();
        logger.Log(LogLevel.Information, default, state, null, (_, _) => template);
    }

    private static async Task WaitForHeartbeatLog(CollectingLoggerProvider logs)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!logs.Entries.Any(e => e.Template == "Worker heartbeat at {Timestamp}"))
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), "no heartbeat in time");
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    private static ActivityContext OtherContext() =>
        new(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);

    private static string Marker(string value) =>
        $"[REDACTED profile length={value.Length} sha256={Sha256Hex(value)}]";

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool IsMarker(string value) => value.StartsWith("[REDACTED profile", StringComparison.Ordinal);

    private static HashSet<string> Windows(string text)
    {
        var windows = new HashSet<string>(StringComparer.Ordinal);
        for (var start = 0; start + 20 <= text.Length; start++)
        {
            windows.Add(text.Substring(start, 20));
        }

        return windows;
    }

    /// <summary>The fictional fixture profile, standing in for the real profile source of #16.</summary>
    private sealed class FixtureProfileSource : ISensitiveTextSource
    {
        public string? GetSensitiveText() => Profile;
    }
}
