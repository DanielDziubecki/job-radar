using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit.Sdk;

namespace JobRadar.Api.Tests.Material;

/// <summary>
/// GET and POST /material through the app's real routes against Postgres: owner sign-in, both open guard modes,
/// the add/edit/delete round trips through the rendered forms, restart persistence, rejected and unknown-id saves,
/// the locked and not-ready states, auth, the nav link, and content-free telemetry. All text is fictional.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class MaterialPageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string EmptyShelf = "No projects or notes yet.";
    private const string SavedNotice = "<div class=\"notice\" role=\"status\">";
    private const string LockedHeadline = "Your material is not available in this environment.";
    private const string TitleTooLongMessage = "The title is longer than 200 characters. It was cleared; write a shorter one.";
    private const string BodyTooLongMessage = "The description is longer than 20,000 characters. It was cleared; write a shorter one.";

    // A fixed clock far from any real run: a stored updated_at equal to it proves the page used TimeProvider,
    // and the sub-microsecond ticks prove the truncation to what Postgres stores.
    private static readonly DateTimeOffset FixedStart = new DateTimeOffset(2031, 1, 2, 3, 4, 5, 123, TimeSpan.Zero).AddTicks(4567);
    private static readonly DateTime FixedStartStored = new DateTime(2031, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234560);

    // ---- AC3: both open modes add a project and a note and list them --------------------------------------------

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    [Trait("Category", "Integration")]
    public async Task TheOwnerAddsAProjectAndANoteAndSeesThemListedNewestFirst(string mode)
    {
        var db = await EnglishDatabaseAsync();
        var time = new FakeTimeProvider(FixedStart);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, mode: mode, time: time);
        Assert.Equal(
            mode == "Development" ? PrivateDataMode.LocalDevelopment : PrivateDataMode.Staging,
            factory.Services.GetRequiredService<PrivateDataGuard>().Evaluate().Mode);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var first = await browser.GetAsync("/material");
        var firstPage = await first.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Contains(EmptyShelf, firstPage, StringComparison.Ordinal);
        Assert.Contains("name=\"Title\"", firstPage, StringComparison.Ordinal);
        Assert.DoesNotContain(SavedNotice, firstPage, StringComparison.Ordinal);

        // The add form carries its own antiforgery token; the saves use it, not a token from another page.
        var token = EditorFormToken(firstPage);
        const string projectBody = "A fictional project.\r\nSecond line.";
        using var addProject = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", "project"), new("Title", "Fictional payments worker"), new("Body", projectBody)]);
        var projectPage = await addProject.Content.ReadAsStringAsync();
        time.Advance(TimeSpan.FromMinutes(1));
        using var addNote = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", "note"), new("Title", "Fictional mentoring note"), new("Body", "Fictional note body.")]);
        Assert.Equal(HttpStatusCode.OK, addProject.StatusCode);
        Assert.Equal(HttpStatusCode.OK, addNote.StatusCode);
        Assert.Equal([("Project", "Fictional payments worker")], KindTitleRows(projectPage));

        var rows = await RowsAsync(db);
        Assert.Equal(2, rows.Count);
        var project = Assert.Single(rows, r => r.Kind == "Project");
        Assert.Equal("Fictional payments worker", project.Title);
        Assert.Equal("A fictional project.\nSecond line.", project.Body);
        Assert.Equal(FixedStartStored, project.UpdatedAt);
        var note = Assert.Single(rows, r => r.Kind == "Note");
        Assert.Equal("Fictional mentoring note", note.Title);
        Assert.Equal("Fictional note body.", note.Body);
        Assert.Equal(FixedStartStored.AddMinutes(1), note.UpdatedAt);

        using var second = await browser.GetAsync("/material");
        var secondPage = await second.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.DoesNotContain(EmptyShelf, secondPage, StringComparison.Ordinal);
        Assert.Equal(
            [("Note", "Fictional mentoring note"), ("Project", "Fictional payments worker")],
            KindTitleRows(secondPage));
    }

    // ---- AC4: edit fills the form and saves the same row in place ------------------------------------------------

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    [Trait("Category", "Integration")]
    public async Task TheOwnerEditsAProjectInPlaceWithALaterUpdatedAt(string mode)
    {
        var db = await EnglishDatabaseAsync();
        var time = new FakeTimeProvider(FixedStart);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, mode: mode, time: time);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser, "/material");
        using var add = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", "project"), new("Title", "Fictional first title"), new("Body", "Fictional first body.")]);
        Assert.Equal(HttpStatusCode.OK, add.StatusCode);
        var before = Assert.Single(await RowsAsync(db));
        Assert.Equal(FixedStartStored, before.UpdatedAt);

        using var edit = await browser.GetAsync($"/material?edit={before.Id}");
        var editPage = await edit.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        Assert.Contains("value=\"Fictional first title\"", editPage, StringComparison.Ordinal);
        Assert.Contains("Fictional first body.", editPage, StringComparison.Ordinal);
        Assert.Contains("Save changes", editPage, StringComparison.Ordinal);

        // The save posts through the rendered edit form: its action, its hidden Id and its own token.
        var (action, formId, editToken) = EditorFormFor(editPage);
        Assert.NotNull(formId);
        Assert.Equal(before.Id, formId.Value);

        // A rejected edit keeps the edit state: the same hidden Id, Save changes and Cancel, and no row changes.
        using var rejected = await browser.PostFormAsync(action, [new("__RequestVerificationToken", editToken), new("Id", formId.Value.ToString(CultureInfo.InvariantCulture)), new("Kind", "project"), new("Title", ""), new("Body", "Fictional first body.")]);
        var rejectedPage = await rejected.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Contains("Write a title.", rejectedPage, StringComparison.Ordinal);
        Assert.Contains("Nothing was saved.", rejectedPage, StringComparison.Ordinal);
        Assert.Contains("Edit project", rejectedPage, StringComparison.Ordinal);
        Assert.Contains("Save changes", rejectedPage, StringComparison.Ordinal);
        Assert.Contains("Cancel", rejectedPage, StringComparison.Ordinal);
        var unchanged = Assert.Single(await RowsAsync(db));
        Assert.Equal((before.Id, before.Kind, before.Title, before.Body, before.UpdatedAt), (unchanged.Id, unchanged.Kind, unchanged.Title, unchanged.Body, unchanged.UpdatedAt));

        // Correcting the rejected form updates the original row in place, through that form's own action, Id and token.
        var (rejectedAction, rejectedId, rejectedToken) = EditorFormFor(rejectedPage);
        Assert.NotNull(rejectedId);
        Assert.Equal(before.Id, rejectedId.Value);
        time.Advance(TimeSpan.FromMinutes(5));
        using var save = await browser.PostFormAsync(rejectedAction, [new("__RequestVerificationToken", rejectedToken), new("Id", rejectedId.Value.ToString(CultureInfo.InvariantCulture)), new("Kind", "project"), new("Title", "Fictional edited title"), new("Body", "Fictional edited body.\r\nWith a second line.")]);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);

        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal(before.Id, after.Id);
        Assert.Equal("Fictional edited title", after.Title);
        Assert.Equal("Fictional edited body.\nWith a second line.", after.Body);
        Assert.Equal(FixedStartStored.AddMinutes(5), after.UpdatedAt);
        Assert.True(after.UpdatedAt > before.UpdatedAt, "the edited row's updated_at is not later");
    }

    // ---- AC5: delete removes only the deleted item ---------------------------------------------------------------

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    [Trait("Category", "Integration")]
    public async Task TheOwnerDeletesANoteAndTheProjectStaysUnchanged(string mode)
    {
        var db = await EnglishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, mode: mode);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser, "/material");
        using var addProject = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", "project"), new("Title", "Fictional kept project"), new("Body", "Fictional kept body.")]);
        using var addNote = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", "note"), new("Title", "Fictional deleted note"), new("Body", "Fictional deleted body.")]);
        Assert.Equal(HttpStatusCode.OK, addProject.StatusCode);
        Assert.Equal(HttpStatusCode.OK, addNote.StatusCode);
        var project = Assert.Single(await RowsAsync(db), r => r.Kind == "Project");
        var note = Assert.Single(await RowsAsync(db), r => r.Kind == "Note");

        // The delete posts through the note row's own rendered form: its action, its Id and its own token.
        var listPage = await addNote.Content.ReadAsStringAsync();
        var (action, formId, deleteToken) = DeleteFormFor(listPage, note.Id);
        using var delete = await browser.PostFormAsync(action, [new("__RequestVerificationToken", deleteToken), new("Id", formId.ToString(CultureInfo.InvariantCulture))]);
        var page = await delete.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal((project.Id, project.Kind, project.Title, project.Body, project.UpdatedAt), (after.Id, after.Kind, after.Title, after.Body, after.UpdatedAt));
        Assert.Equal([("Project", "Fictional kept project")], KindTitleRows(page));
        Assert.DoesNotContain("Fictional deleted note", page, StringComparison.Ordinal);
    }

    // ---- AC6: items survive a restart of the app host -------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ItemsSavedThroughOneHostAreListedAndEditableThroughTheNextHostOnTheSameDatabase()
    {
        var db = await EnglishDatabaseAsync();
        long projectId;
        await using (var google = new FakeGoogle())
        await using (var first = CreateFactory(db, google))
        {
            var browser = new TestBrowser(CreateClient(first));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            var token = await AntiforgeryTokenAsync(browser, "/material");
            using var addProject = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", "project"), new("Title", "Fictional restart project"), new("Body", "Fictional restart body.")]);
            using var addNote = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", "note"), new("Title", "Fictional restart note"), new("Body", "Fictional restart note body.")]);
            Assert.Equal(HttpStatusCode.OK, addProject.StatusCode);
            Assert.Equal(HttpStatusCode.OK, addNote.StatusCode);
            projectId = Assert.Single(await RowsAsync(db), r => r.Kind == "Project").Id;
        }

        await using var google2 = new FakeGoogle();
        await using var second = CreateFactory(db, google2);
        var browser2 = new TestBrowser(CreateClient(second));
        await GoogleSignIn.SignInOwnerAsync(browser2, google2);

        using var list = await browser2.GetAsync("/material");
        var listPage = await list.Content.ReadAsStringAsync();
        using var edit = await browser2.GetAsync($"/material?edit={projectId}");
        var editPage = await edit.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(
            [("Note", "Fictional restart note"), ("Project", "Fictional restart project")],
            KindTitleRows(listPage));
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        Assert.Contains("value=\"Fictional restart project\"", editPage, StringComparison.Ordinal);
        Assert.Contains("Fictional restart body.", editPage, StringComparison.Ordinal);
    }

    // ---- AC7: rejected saves keep every row, show a fixed message and never echo an overlong value ----------------

    [Theory]
    [InlineData("", "Fictional body.", "Write a title.", "blank_title", "project", 0, 15)]
    [InlineData("Fictional title.", " \r\n\t ", "Write a description.", "blank_body", "project", 16, 0)]
    [InlineData("TTTT", "Fictional body.", TitleTooLongMessage, "title_too_long", "project", 201, 15)]
    [InlineData("Fictional title.", "BBBB", BodyTooLongMessage, "body_too_long", "project", 16, 20001)]
    [InlineData("Fictional title.", "Fictional body.", "Choose project or note.", "unknown_kind", "other", 16, 15)]
    [InlineData("TTTT", "Fictional body.", "Choose project or note.", "unknown_kind", "other", 201, 15)]
    [InlineData("TTTT", "BBBB", TitleTooLongMessage, "title_too_long", "project", 201, 20001)]
    [InlineData("", "BBBB", "Write a title.", "blank_title", "project", 0, 20001)]
    [Trait("Category", "Integration")]
    public async Task ARejectedSaveAnswers200WithItsFixedMessageAndChangesNoRow(string title, string body, string message, string reason, string kind, int titleLength, int bodyLength)
    {
        // TTTT/BBBB stand for overlong values, built here so the inline data stays readable.
        var submittedTitle = title == "TTTT" ? new string('t', 201) : title;
        var submittedBody = body == "BBBB" ? new string('b', 20001) : body;
        var db = await EnglishDatabaseAsync();
        var seeded = await SeedAsync(db, "Project", "Fictional stored title", "Fictional stored body.");
        var logs = new CollectingLoggerProvider();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, logs: logs);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser, "/material");

        using var save = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", kind), new("Title", submittedTitle), new("Body", submittedBody)]);
        var page = await save.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        Assert.Contains(message, page, StringComparison.Ordinal);
        Assert.Contains("Nothing was saved.", page, StringComparison.Ordinal);
        if (reason == "body_too_long")
        {
            Assert.Contains("<strong>20,001</strong> of 20,000 characters sent", page, StringComparison.Ordinal);
        }

        if (titleLength > 200)
        {
            Assert.DoesNotContain(submittedTitle, page, StringComparison.Ordinal);
        }

        if (bodyLength > 20000)
        {
            Assert.DoesNotContain(submittedBody, page, StringComparison.Ordinal);
        }

        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal(seeded, after.Id);
        Assert.Equal(("Project", "Fictional stored title", "Fictional stored body."), (after.Kind, after.Title, after.Body));

        // Exactly one content-free rejection event: a reason code and the submitted lengths, never the text.
        var rejected = Assert.Single(logs.Entries, e => e.Message.StartsWith("material save rejected", StringComparison.Ordinal));
        Assert.Equal(
            [("BodyLength", bodyLength.ToString(CultureInfo.InvariantCulture)), ("Reason", reason), ("TitleLength", titleLength.ToString(CultureInfo.InvariantCulture))],
            rejected.State.Where(p => p.Key != "{OriginalFormat}").OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, Convert.ToString(p.Value, CultureInfo.InvariantCulture) ?? string.Empty)).ToList());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUnknownIdOnEditSaveOrDeleteAnswers404AndChangesNoRow()
    {
        var db = await EnglishDatabaseAsync();
        var seeded = await SeedAsync(db, "Note", "Fictional stored note", "Fictional stored body.");
        var before = Assert.Single(await RowsAsync(db));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser, "/material");
        const long unknown = 999999;

        using var edit = await browser.GetAsync($"/material?edit={unknown}");
        using var save = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Id", unknown.ToString(CultureInfo.InvariantCulture)), new("Kind", "note"), new("Title", "Fictional replacement"), new("Body", "Fictional replacement body.")]);
        using var delete = await browser.PostFormAsync("/material?handler=Delete", [new("__RequestVerificationToken", token), new("Id", unknown.ToString(CultureInfo.InvariantCulture))]);

        // An invalid submission for an item deleted while its edit form was open is still an unknown id: 404, not a 200 add form.
        using var invalidSave = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Id", unknown.ToString(CultureInfo.InvariantCulture)), new("Kind", "note"), new("Title", ""), new("Body", "Fictional replacement body.")]);

        Assert.Equal(HttpStatusCode.NotFound, edit.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, save.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, invalidSave.StatusCode);
        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal(seeded, after.Id);
        Assert.Equal((before.Kind, before.Title, before.Body, before.UpdatedAt), (after.Kind, after.Title, after.Body, after.UpdatedAt));
    }

    // ---- AC12: the nav link after CV, aria-current on /material ---------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheNavShowsMaterialAfterCvAndMarksItCurrentOnTheMaterialPage()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var latest = await browser.GetAsync("/digests/latest");
        var latestPage = await latest.Content.ReadAsStringAsync();
        using var material = await browser.GetAsync("/material");
        var materialPage = await material.Content.ReadAsStringAsync();

        var cv = latestPage.IndexOf(">CV</a>", StringComparison.Ordinal);
        var link = latestPage.IndexOf("href=\"/material\"", StringComparison.Ordinal);
        Assert.True(cv >= 0, "the top bar has no CV link");
        Assert.True(link > cv, "the Material link is not after CV");
        Assert.Contains("<a href=\"/material\" aria-current=\"page\">Materiały</a>", WebUtility.HtmlDecode(materialPage), StringComparison.Ordinal);
    }

    // ---- AC8: a closed guard shows the locked page, refuses writes and never queries owner_material ---------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheGuardClosedTheOwnerSeesTheLockedPageWith503AndSavesAndDeletesAreRefusedWith403()
    {
        var db = await EnglishDatabaseAsync();
        var canary = TelemetryCanary.Create();
        var id = await SeedAsync(db, "Project", $"Fictional title {canary}", $"Fictional body {canary}");
        var before = Assert.Single(await RowsAsync(db));
        var sql = new OwnerMaterialSqlRecorder();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql, railway: FixedEnvironmentVariables.Production());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser, "/digests/latest");

        using var get = await browser.GetAsync("/material");
        var page = await get.Content.ReadAsStringAsync();
        using var save = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", "project"), new("Title", "Fictional replacement"), new("Body", "Fictional replacement body.")]);
        var refusedSave = await save.Content.ReadAsStringAsync();
        using var delete = await browser.PostFormAsync("/material?handler=Delete", [new("__RequestVerificationToken", token), new("Id", id.ToString(CultureInfo.InvariantCulture))]);
        var refusedDelete = await delete.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, get.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, save.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        foreach (var locked in new[] { page, refusedSave, refusedDelete })
        {
            Assert.Contains(LockedHeadline, locked, StringComparison.Ordinal);
            Assert.DoesNotContain(canary.Value, locked, StringComparison.Ordinal);
            Assert.DoesNotContain("<form class=\"material-form\"", locked, StringComparison.Ordinal);
            Assert.DoesNotContain("action=\"/material?handler=Delete\"", locked, StringComparison.Ordinal);
            Assert.DoesNotContain("name=\"Title\"", locked, StringComparison.Ordinal);
            Assert.DoesNotContain("name=\"Body\"", locked, StringComparison.Ordinal);
            Assert.DoesNotContain("Your material ·", locked, StringComparison.Ordinal);
        }

        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal((before.Id, before.Kind, before.Title, before.Body, before.UpdatedAt), (after.Id, after.Kind, after.Title, after.Body, after.UpdatedAt));
        Assert.Empty(sql.Commands);
    }

    // ---- AC9: before AddOwnerMaterial is applied, /material answers 503 without querying owner_material -----------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnADatabaseWithoutAddOwnerMaterialMaterialAnswers503WithoutQueryingOwnerMaterial()
    {
        // At AddPipelineSchedulerLastRun every migration but AddOwnerMaterial is applied: only owner_material is missing.
        var db = await postgres.CreateDatabaseMigratedToAsync("AddPipelineSchedulerLastRun");
        var sql = new OwnerMaterialSqlRecorder();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser, "/digests/latest");

        using var get = await browser.GetAsync("/material");
        using var post = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", "project"), new("Title", "Fictional title"), new("Body", "Fictional body.")]);
        using var health = await browser.GetAsync("/health");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, get.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, post.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);
        Assert.Empty(sql.Commands);
    }

    // ---- AC10: without the owner's sign-in, /material redirects and owner_material is never queried ---------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnAnonymousRequestIsSentToSignInAndANonOwnerIsDeniedWithoutQueryingOwnerMaterial()
    {
        var db = await EnglishDatabaseAsync();
        var canary = TelemetryCanary.Create();
        await SeedAsync(db, "Project", $"Fictional title {canary}", $"Fictional body {canary}");
        var sql = new OwnerMaterialSqlRecorder();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql);
        var anonymous = new TestBrowser(CreateClient(factory));
        var stranger = new TestBrowser(CreateClient(factory));
        var run = await GoogleSignIn.RunAsync(stranger, google, "stranger@example.test");
        using var callback = run.Callback;

        using var anonymousGet = await anonymous.GetAsync("/material");
        using var anonymousPost = await anonymous.PostFormAsync("/material", [new("Kind", "project"), new("Title", "Fictional replacement"), new("Body", "Fictional replacement body.")]);
        using var strangerGet = await stranger.GetAsync("/material");
        using var strangerPost = await stranger.PostFormAsync("/material", [new("Kind", "project"), new("Title", "Fictional replacement"), new("Body", "Fictional replacement body.")]);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/denied", callback.Headers.Location?.OriginalString);
        Assert.False(stranger.Cookies.ContainsKey("JobRadar.Auth"), "the non-owner's sign-in issued the auth cookie");
        Assert.DoesNotContain(stranger.SetCookieHeaders, h => h.StartsWith("JobRadar.Auth=", StringComparison.Ordinal) && !h.StartsWith("JobRadar.Auth=;", StringComparison.Ordinal));
        foreach (var response in new[] { anonymousGet, anonymousPost, strangerGet, strangerPost })
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/signin?ReturnUrl=%2Fmaterial", response.Headers.Location?.OriginalString);
            Assert.DoesNotContain(canary.Value, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        Assert.Empty(sql.Commands);
    }

    // ---- AC11 + AC7: the request sequence exports its spans and one rejected log, and never the canary ------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MaterialRequestsExportTheirServerSpansAndTheOneRejectedLogAndNeverTheCanary()
    {
        var db = await EnglishDatabaseAsync();
        var canary = TelemetryCanary.Create();
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        HttpResponseMessage addProject;
        HttpResponseMessage addNote;
        HttpResponseMessage editGet;
        HttpResponseMessage editSave;
        HttpResponseMessage delete;
        HttpResponseMessage rejected;
        string rejectedPage;
        var overlongTitle = canary.Value + new string('x', 201);
        long projectId;
        long noteId;
        using var output = new CapturedConsole();
        await using (var factory = CreateFactory(db, google, otlp: otlp))
        {
            var browser = new TestBrowser(CreateClient(factory));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            // The token comes from another route, so the only GET /material of this test is the edit GET below:
            // the GET span asserted after the sequence can only be that request's.
            var token = await AntiforgeryTokenAsync(browser, "/digests/latest");

            addProject = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", "project"), new("Title", $"Fictional project {canary}"), new("Body", $"Fictional project body {canary}")]);
            addNote = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", "note"), new("Title", $"Fictional note {canary}"), new("Body", $"Fictional note body {canary}")]);
            var rows = await RowsAsync(db);
            projectId = Assert.Single(rows, r => r.Kind == "Project").Id;
            noteId = Assert.Single(rows, r => r.Kind == "Note").Id;

            editGet = await browser.GetAsync($"/material?edit={projectId}");
            editSave = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Id", projectId.ToString(CultureInfo.InvariantCulture)), new("Kind", "project"), new("Title", $"Fictional edited project {canary}"), new("Body", $"Fictional edited body {canary}")]);
            delete = await browser.PostFormAsync("/material?handler=Delete", [new("__RequestVerificationToken", token), new("Id", noteId.ToString(CultureInfo.InvariantCulture))]);
            rejected = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", "note"), new("Title", overlongTitle), new("Body", "Fictional body.")]);
            rejectedPage = await rejected.Content.ReadAsStringAsync();
        }

        using (addProject)
        using (addNote)
        using (editGet)
        using (editSave)
        using (delete)
        using (rejected)
        {
            Assert.Equal(HttpStatusCode.OK, addProject.StatusCode);
            Assert.Equal(HttpStatusCode.OK, addNote.StatusCode);
            Assert.Equal(HttpStatusCode.OK, editGet.StatusCode);
            Assert.Equal(HttpStatusCode.OK, editSave.StatusCode);
            Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            Assert.Contains(TitleTooLongMessage, rejectedPage, StringComparison.Ordinal);
            Assert.DoesNotContain(overlongTitle, rejectedPage, StringComparison.Ordinal);
        }

        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal(projectId, after.Id);
        Assert.Equal($"Fictional edited project {canary}", after.Title);
        Assert.Equal($"Fictional edited body {canary}", after.Body);

        Assert.True(
            await otlp.WaitUntilAsync(r =>
            {
                var spans = Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Where(IsMaterialServerSpan).ToList();
                return spans.Count(s => s.Attributes["http.request.method"] == "GET") == 1
                    && spans.Count(s => s.Attributes["http.request.method"] == "POST") >= 5;
            }),
            "the /material server spans (the edit GET and 5 POSTs) never reached OTLP");
        Assert.True(
            await otlp.WaitUntilAsync(r => RejectedLogs(r).Any()),
            "the 'material save rejected' log never reached OTLP");
        var rejectedLog = Assert.Single(RejectedLogs(otlp.Requests));
        Assert.Equal("title_too_long", rejectedLog.Attributes["Reason"].Text);
        Assert.Equal(
            ["BodyLength", "Reason", "TitleLength"],
            rejectedLog.Attributes.Keys.Where(k => k != "{OriginalFormat}").Order(StringComparer.Ordinal));
        Assert.Equal((canary.Value.Length + 201).ToString(CultureInfo.InvariantCulture), rejectedLog.Attributes["TitleLength"].Text);
        Assert.Equal("15", rejectedLog.Attributes["BodyLength"].Text);

        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
    }

    // ---- #233: /material in Polish ----------------------------------------------------------------------------------

    private static readonly CultureInfo PolishCulture = new("pl-PL");

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishTheEmptyPageShowsPolishTextsAndNoEnglishOnes()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await StoreLanguageAsync(db, "pl");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var response = await browser.GetAsync("/material");
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        foreach (var polish in new[]
        {
            "Materiały · Jeszcze nic", "Pokaż radarowi <em>swoje projekty.</em>", "Projekty i notatki, na które asystent zgłoszeń może się powołać",
            "Dodaj materiał", "Nowa pozycja", "<legend>Rodzaj</legend>", "Projekt</span>", "Notatka</span>", ">Tytuł</label>", ">Opis</label>",
            "placeholder=\"np. Usługa deduplikacji ofert\"", "placeholder=\"Czego dotyczył",
            "Do <strong>200</strong> znaków", $"Do <strong>{20000.ToString("N0", PolishCulture)}</strong> znaków",
            "Zapisywane w twojej bazie · nigdy w logach", ">Dodaj pozycję</button>", "Twoje materiały · <strong>0</strong>",
            "Nie ma jeszcze projektów ani notatek.", "Zacznij od projektu", "Do czego służą materiały", "Kto korzysta", "Prywatność",
        })
        {
            Assert.Contains(polish, page, StringComparison.Ordinal);
        }

        var main = MainContent(page);
        foreach (var english in new[] { "No projects or notes yet.", "Add item", "What material is for", "Add material", "Up to", "characters", "Description", "Privacy", "Material ·" })
        {
            Assert.DoesNotContain(english, main, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishTheListAndTheEditFormShowPolishTextsDatesAndGroupingAndTheStoredMaterialAsWritten()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await StoreLanguageAsync(db, "pl");
        var updated = new DateTime(2026, 12, 18, 17, 2, 0, DateTimeKind.Utc);
        const string projectTitle = "Zażółć gęślą jaźń: fikcyjny projekt & co";
        var projectBody = string.Concat(Enumerable.Repeat("Fikcyjny opis łąki. ", 70));
        const string noteTitle = "Fictional English note kept as written";
        const string noteBody = "Fictional note body.";
        var projectId = await SeedAsync(db, "Project", projectTitle, projectBody, updated);
        await SeedAsync(db, "Note", noteTitle, noteBody, updated.AddDays(-16));
        Assert.True(projectBody.Length >= 1234);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var list = await browser.GetAsync("/material");
        var listPage = WebUtility.HtmlDecode(await list.Content.ReadAsStringAsync());
        using var edit = await browser.GetAsync($"/material?edit={projectId}");
        var editPage = WebUtility.HtmlDecode(await edit.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal([("Projekt", projectTitle), ("Notatka", noteTitle)], KindTitleRows(listPage));
        var length = projectBody.Length.ToString("N0", PolishCulture);
        Assert.Contains("\u00A0", length, StringComparison.Ordinal);
        foreach (var polish in new[]
        {
            "Materiały · pozycje: 2", "Twoje projekty, <em>twoimi słowami.</em>", "Twoje materiały · <strong>2</strong>",
            $"Zaktualizowano <time datetime=\"2026-12-18T17:02:00Z\">{updated.ToString("d MMM yyyy, HH:mm", PolishCulture)} UTC</time> · znaki: <span class=\"n\">{length}</span>",
            $"aria-label=\"Edytuj projekt: {projectTitle}\"", $"aria-label=\"Usuń projekt: {projectTitle}\"",
            $"aria-label=\"Edytuj notatkę: {noteTitle}\"", $"aria-label=\"Usuń notatkę: {noteTitle}\"",
        })
        {
            Assert.Contains(polish, listPage, StringComparison.Ordinal);
        }

        Assert.Contains("18 gru 2026, 17:02 UTC", listPage, StringComparison.Ordinal);
        Assert.Matches(@"</svg> Edytuj</a>", listPage);
        Assert.Matches(@"</svg> Usuń</button>", listPage);
        Assert.DoesNotContain("Updated", MainContent(listPage), StringComparison.Ordinal);
        Assert.DoesNotContain("1,4", MainContent(listPage), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        foreach (var polish in new[]
        {
            "Materiały · Edycja projektu", ">Edytuj projekt</h2>", $"Ostatni zapis {updated.ToString("d MMM yyyy", PolishCulture)}",
            "Zapis zastępuje tę pozycję · to samo id", ">Anuluj</a>", ">Zapisz zmiany</button>", "Projekt · edytowany powyżej",
            ">Edycja</span>", "Ta sama pozycja", "Zapis aktualizuje ten projekt w miejscu",
            $"value=\"{projectTitle}\"", $">{projectBody}</textarea>",
            $"<strong>{projectTitle.Length.ToString("N0", PolishCulture)}</strong> z 200 znaków",
            $"<strong>{length}</strong> z {20000.ToString("N0", PolishCulture)} znaków",
        })
        {
            Assert.Contains(polish, editPage, StringComparison.Ordinal);
        }

        foreach (var english in new[] { "Edit project", "Last saved", "Save changes", "Cancel", "editing above", "Same item" })
        {
            Assert.DoesNotContain(english, MainContent(editPage), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("", "Fictional body.", "Wpisz tytuł.", "blank_title", "project", 0, 15)]
    [InlineData("Fictional title.", " \r\n\t ", "Wpisz opis.", "blank_body", "project", 16, 0)]
    [InlineData("TTTT", "Fictional body.", "Tytuł jest dłuższy niż 200 znaków. Został wyczyszczony; napisz krótszy.", "title_too_long", "project", 201, 15)]
    [InlineData("Fictional title.", "BBBB", "Opis jest dłuższy niż 20\u00A0000 znaków. Został wyczyszczony; napisz krótszy.", "body_too_long", "project", 16, 20001)]
    [InlineData("Fictional title.", "Fictional body.", "Wybierz projekt albo notatkę.", "unknown_kind", "other", 16, 15)]
    [Trait("Category", "Integration")]
    public async Task InPolishARejectedSaveShowsThePolishMessageCounterAndAsideAndLogsTheSameEvent(string title, string body, string message, string reason, string kind, int titleLength, int bodyLength)
    {
        var submittedTitle = title == "TTTT" ? new string('t', 201) : title;
        var submittedBody = body == "BBBB" ? new string('b', 20001) : body;
        var db = await postgres.CreateMigratedDatabaseAsync();
        await StoreLanguageAsync(db, "pl");
        var seeded = await SeedAsync(db, "Project", "Fictional stored title", "Fictional stored body.");
        var logs = new CollectingLoggerProvider();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, logs: logs);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser, "/material");

        using var save = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", kind), new("Title", submittedTitle), new("Body", submittedBody)]);
        var page = WebUtility.HtmlDecode(await save.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        // A kind error has no field of its own: its message is the quoted one in the aside.
        Assert.Contains(reason == "unknown_kind" ? $"„{message}”" : $"<span>{message}</span>", page, StringComparison.Ordinal);
        Assert.Contains("Materiały · Nie zapisano", page, StringComparison.Ordinal);
        Assert.Contains("<strong>Nic nie zostało zapisane.</strong>", page, StringComparison.Ordinal);
        Assert.Contains(">Czego wymaga zapis</span>", page, StringComparison.Ordinal);
        Assert.Contains("„Wpisz tytuł.” Do 200 znaków.", page, StringComparison.Ordinal);
        if (reason == "body_too_long")
        {
            Assert.Contains($"Wysłano <strong>{20001.ToString("N0", PolishCulture)}</strong> z {20000.ToString("N0", PolishCulture)} dozwolonych znaków", page, StringComparison.Ordinal);
        }

        if (reason == "title_too_long")
        {
            Assert.Contains("Wysłano <strong>201</strong> z 200 dozwolonych znaków", page, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("Nothing was saved", page, StringComparison.Ordinal);
        Assert.DoesNotContain("What a save needs", page, StringComparison.Ordinal);
        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal(seeded, after.Id);
        Assert.Equal(("Project", "Fictional stored title", "Fictional stored body."), (after.Kind, after.Title, after.Body));
        var rejected = Assert.Single(logs.Entries, e => e.Message.StartsWith("material save rejected", StringComparison.Ordinal));
        Assert.Equal(
            [("BodyLength", bodyLength.ToString(CultureInfo.InvariantCulture)), ("Reason", reason), ("TitleLength", titleLength.ToString(CultureInfo.InvariantCulture))],
            rejected.State.Where(p => p.Key != "{OriginalFormat}").OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, Convert.ToString(p.Value, CultureInfo.InvariantCulture) ?? string.Empty)).ToList());
        Assert.Equal(
            $"material save rejected: {reason}, title length {titleLength.ToString(CultureInfo.InvariantCulture)}, body length {bodyLength.ToString(CultureInfo.InvariantCulture)}",
            rejected.Message);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishASaveAndADeleteShowThePolishSavedNoticeWithThePolishList()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await StoreLanguageAsync(db, "pl");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser, "/material");

        using var save = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", "note"), new("Title", "Fikcyjna notatka o mentoringu"), new("Body", "Fikcyjna treść.")]);
        var savedPage = WebUtility.HtmlDecode(await save.Content.ReadAsStringAsync());
        var id = Assert.Single(await RowsAsync(db)).Id;
        var (action, formId, deleteToken) = DeleteFormFor(savedPage, id);
        using var delete = await browser.PostFormAsync(action, [new("__RequestVerificationToken", deleteToken), new("Id", formId.ToString(CultureInfo.InvariantCulture))]);
        var deletedPage = WebUtility.HtmlDecode(await delete.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        Assert.Contains("<strong>Zapisano.</strong> Lista poniżej pokazuje zapisane materiały.", savedPage, StringComparison.Ordinal);
        Assert.Equal([("Notatka", "Fikcyjna notatka o mentoringu")], KindTitleRows(savedPage));
        Assert.Contains("Materiały · pozycje: 1", savedPage, StringComparison.Ordinal);
        Assert.DoesNotContain("Saved.", savedPage, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        Assert.Contains("<strong>Zapisano.</strong>", deletedPage, StringComparison.Ordinal);
        Assert.Contains("Nie ma jeszcze projektów ani notatek.", deletedPage, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishWithTheGuardClosedTheLockedPageIsPolishWith503And403AndShowsNoStoredMaterial()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await StoreLanguageAsync(db, "pl");
        var canary = TelemetryCanary.Create();
        var id = await SeedAsync(db, "Project", $"Fictional title {canary}", $"Fictional body {canary}");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, railway: FixedEnvironmentVariables.Production());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser, "/digests/latest");

        using var get = await browser.GetAsync("/material");
        using var save = await browser.PostFormAsync("/material", [new("__RequestVerificationToken", token), new("Kind", "project"), new("Title", "Fictional replacement"), new("Body", "Fictional replacement body.")]);
        using var delete = await browser.PostFormAsync("/material?handler=Delete", [new("__RequestVerificationToken", token), new("Id", id.ToString(CultureInfo.InvariantCulture))]);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, get.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, save.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        foreach (var response in new[] { get, save, delete })
        {
            var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            foreach (var polish in new[]
            {
                "Materiały · Niedostępne", "<h1>Twoje materiały nie są dostępne w tym środowisku.</h1>", "Prywatne dane są czytane i zapisywane tylko lokalnie",
                ">Projekty i notatki</span>", "Nie pokazujemy ich tutaj.", "Strona nie odczytała twoich materiałów",
                "Materiały ukryte · zapis i usuwanie odrzucane", ">Wróć na stronę główną</a>", "Dlaczego zablokowane", "Gdzie działa", "Produkcja",
            })
            {
                Assert.Contains(polish, page, StringComparison.Ordinal);
            }

            Assert.DoesNotContain(LockedHeadline, page, StringComparison.Ordinal);
            Assert.DoesNotContain("Back to home", page, StringComparison.Ordinal);
            Assert.DoesNotContain(canary.Value, page, StringComparison.Ordinal);
        }
    }

    /// <summary>The page's own main content, without the shared layout (whose texts belong to #229).</summary>
    private static string MainContent(string page)
    {
        var start = page.IndexOf("<main", StringComparison.Ordinal);
        var end = page.IndexOf("</main>", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "the page has no <main>");
        return page[start..end];
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    /// <summary>A migrated database whose stored language is English, so the page shows its English texts.</summary>
    private async Task<string> EnglishDatabaseAsync()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await StoreLanguageAsync(db, "en");
        return db;
    }

    private static async Task StoreLanguageAsync(string db, string language)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("INSERT INTO app_settings (id, language, updated_at) VALUES (1, @language, now());", connection);
        command.Parameters.AddWithValue("language", language);
        await command.ExecuteNonQueryAsync();
    }

    // Razor Pages export their route without the leading slash: the /material page's server spans carry http.route 'material'.
    private static bool IsMaterialServerSpan(Otlp.Span span) =>
        span.Kind == Otlp.SpanKindServer
        && span.Attributes.GetValueOrDefault("http.route") == "material"
        && span.Attributes.ContainsKey("http.request.method");

    private static IEnumerable<Otlp.DetailedLog> RejectedLogs(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedLogs(requests.Where(r => r.Path == "/v1/logs"))
            .Where(l => l.Body.StartsWith("material save rejected", StringComparison.Ordinal));

    /// <summary>The visible kind label and title of each shelf row, in page order.</summary>
    private static List<(string Kind, string Title)> KindTitleRows(string page) =>
        KindTitleRow().Matches(page).Select(m => (m.Groups["kind"].Value, m.Groups["title"].Value)).ToList();

    [GeneratedRegex("item-kind\">(?<kind>Project|Note|Projekt|Notatka)(?: · editing above| · edytowany powyżej)?</span>\\s*<h3 class=\"item-title\">(?<title>[^<]*)</h3>", RegexOptions.Singleline)]
    private static partial Regex KindTitleRow();

    /// <summary>The add/edit form's own antiforgery token, proving the rendered form carries one.</summary>
    private static string EditorFormToken(string page)
    {
        var form = EditorForm().Match(page);
        Assert.True(form.Success, "the page has no add/edit form");
        var token = AntiforgeryToken(form.Groups["body"].Value);
        Assert.False(string.IsNullOrEmpty(token), "the editor form carries no antiforgery token of its own");
        return token;
    }

    [GeneratedRegex("<form class=\"material-form\" id=\"editor\" method=\"post\" action=\"(?<action>[^\"]+)\"[^>]*>(?<body>.*?)</form>", RegexOptions.Singleline)]
    private static partial Regex EditorForm();

    /// <summary>The rendered add/edit form: its action, its hidden Id (null when the form adds) and its own token.</summary>
    private static (string Action, long? Id, string Token) EditorFormFor(string page)
    {
        var form = EditorForm().Match(page);
        Assert.True(form.Success, "the page has no add/edit form");
        var body = form.Groups["body"].Value;
        var id = FormId().Match(body) is { Success: true } idMatch
            ? long.Parse(idMatch.Groups["id"].Value, CultureInfo.InvariantCulture)
            : (long?)null;
        var token = AntiforgeryToken(body);
        Assert.False(string.IsNullOrEmpty(token), "the editor form carries no antiforgery token of its own");
        return (form.Groups["action"].Value, id, token);
    }

    /// <summary>The rendered delete form of the item <paramref name="id"/>: its action, its Id and its own token.</summary>
    private static (string Action, long Id, string Token) DeleteFormFor(string page, long id)
    {
        foreach (Match form in DeleteForm().Matches(page))
        {
            var body = form.Groups["body"].Value;
            var formId = long.Parse(FormId().Match(body).Groups["id"].Value, CultureInfo.InvariantCulture);
            if (formId == id)
            {
                var token = AntiforgeryToken(body);
                Assert.False(string.IsNullOrEmpty(token), $"the delete form for item {id} carries no antiforgery token");
                return ("/material?handler=Delete", formId, token);
            }
        }

        throw new XunitException($"the page has no delete form for item {id}");
    }

    [GeneratedRegex("<form method=\"post\" action=\"/material\\?handler=Delete\">(?<body>.*?)</form>", RegexOptions.Singleline)]
    private static partial Regex DeleteForm();

    [GeneratedRegex("name=\"Id\" value=\"(?<id>\\d+)\"")]
    private static partial Regex FormId();

    private sealed record Row(long Id, string Kind, string Title, string Body, DateTime UpdatedAt);

    private static async Task<List<Row>> RowsAsync(string db)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT id, kind, title, body, updated_at FROM owner_material ORDER BY id", connection);
        var rows = new List<Row>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new Row(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetDateTime(4)));
        }

        return rows;
    }

    private static Task<long> SeedAsync(string db, string kind, string title, string body) =>
        SeedAsync(db, kind, title, body, null);

    private static async Task<long> SeedAsync(string db, string kind, string title, string body, DateTime? updatedAt)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES (@kind, @title, @body, COALESCE(@updated, now())) RETURNING id;",
            connection);
        command.Parameters.Add(new NpgsqlParameter("updated", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = (object?)updatedAt ?? DBNull.Value });
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("title", title);
        command.Parameters.AddWithValue("body", body);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    private static async Task<string> AntiforgeryTokenAsync(TestBrowser browser, string path)
    {
        using var response = await browser.GetAsync(path);
        var token = AntiforgeryToken(await response.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(token), $"{path} carries no antiforgery token");
        return token;
    }

    private static string AntiforgeryToken(string page) =>
        AntiforgeryField().Match(page) is { Success: true } match ? WebUtility.HtmlDecode(match.Groups["value"].Value) : string.Empty;

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });

    /// <summary>
    /// The API with the guard open for <paramref name="mode"/>: 'Development' is local Development with no Railway
    /// markers and the loopback database; 'Production' is the deployed environment with substituted staging markers
    /// and the flag. Optionally recording owner_material SQL, exporting to OTLP, capturing logs and replacing the clock.
    /// </summary>
    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        FakeGoogle google,
        OwnerMaterialSqlRecorder? sql = null,
        FixedEnvironmentVariables? railway = null,
        OtlpTestReceiver? otlp = null,
        string mode = "Production",
        TimeProvider? time = null,
        CollectingLoggerProvider? logs = null)
    {
        var development = mode == "Development";
        if (development)
        {
            // The guard's local mode needs a loopback host; keep the container's mapped port.
            connectionString = new NpgsqlConnectionStringBuilder(connectionString) { Host = "127.0.0.1" }.ConnectionString;
        }

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(development ? "Development" : "Production");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = connectionString;
            settings[TelemetryTestSettings.OtlpEndpoint] = otlp?.BaseUrl ?? string.Empty;
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
            builder.ConfigureLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Information);
                if (logs is not null)
                {
                    logging.AddProvider(logs);
                }
            });
            builder.ConfigureTestServices(services =>
            {
                google.AttachTo(services);
                services.AddSingleton<IEnvironmentVariableReader>(railway ?? (development ? new FixedEnvironmentVariables() : FixedEnvironmentVariables.Staging()));
                if (sql is not null)
                {
                    services.ConfigureDbContext<OfferDbContext>(options => options.AddInterceptors(sql));
                }

                if (time is not null)
                {
                    services.AddSingleton(time);
                }
            });
        });
    }

    /// <summary>Records every database command an OfferDbContext runs that references owner_material.</summary>
    private sealed class OwnerMaterialSqlRecorder : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> _commands = new();

        public IReadOnlyCollection<string> Commands => _commands.ToArray();

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        private void Record(DbCommand command)
        {
            if (command.CommandText.Contains("owner_material", StringComparison.Ordinal))
            {
                _commands.Enqueue(command.CommandText);
            }
        }
    }
}
