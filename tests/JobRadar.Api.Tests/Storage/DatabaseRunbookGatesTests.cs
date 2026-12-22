using System.Text.RegularExpressions;

namespace JobRadar.Api.Tests.Storage;

public sealed partial class DatabaseRunbookGatesTests
{
    private const string Material = "## The owner's material: `owner_material`";
    private const string FullRevert = "## Reverting all offer migrations";
    private const string Shared = "### The rollback procedure";
    private const string Restore = "## Restoring the data";

    [Fact]
    public void CvRollbackStartsBothWritersOnlyAfterCvSchedulerAndMaterialChecks()
    {
        var section = Section(Revert("AddOwnerCv"));
        var ending = section[section.IndexOf("When this is a prerequisite", StringComparison.Ordinal)..];

        InOrder(ending,
            "restore `owner_cv` from its backup while both writers are stopped",
            "check its `file_name`, `size_bytes` and `sha256`",
            "restore and verify the recorded scheduler pause",
            "If any step of this rollback, including a prerequisite revert, dropped `owner_material`",
            "restore it from the scratch-verified archive, run the `coalesce`-based `setval`, and match the count and `max(id)` against the pre-revert record",
            "Start the worker and the API only after the CV, scheduler and any required material restore and checks have passed.",
            "only after startup");
        Assert.DoesNotContain("/cv", ending[..ending.IndexOf("Start the worker and the API", StringComparison.Ordinal)], StringComparison.Ordinal);
    }

    [Fact]
    public void CallingSnapshotRestoreReturnsWithBothWritersStoppedAndBackupsIntact()
    {
        var snapshot = Section(Revert("AddDigestItemSnapshots"));
        InOrder(snapshot,
            "4. **Restore and check snapshots only**",
            "The count must equal the recorded snapshot count.",
            "If another rollback called this step, return to that procedure with the worker and the API still stopped. Do not restore other tables, delete backups or start writers here.",
            "5. **Finish a standalone snapshot rollback only.**",
            "If any step of this rollback, including a prerequisite revert, dropped `owner_material` or `owner_cv`, finish through steps 5–6 of \"The rollback procedure\" instead.",
            "start the worker and the API only after the snapshot check passes");
        InOrder(Section(Shared),
            "restore `owner_cv` from its backup and check it against step 2",
            "run only the snapshot restore and check in step 4",
            "return here with both writers still stopped",
            "**Restore the scheduler pause**",
            "6. **Start the writers**");
    }

    [Fact]
    public void FullDumpIsScratchRestoredAndComparedBeforeAnyDown()
    {
        InOrder(Section(FullRevert),
            "1. **Stop every offer writer**: the worker and the API, every instance",
            "2. **Take a dump** of the database into the private backup directory",
            "3. **Prove the dump restores** into a scratch database",
            "pg_restore --no-owner --exit-on-error --dbname=\"postgresql://jobradar@127.0.0.1:5432/$SCRATCH\"",
            "count(*), max(id) FROM owner_material;",
            "the `owner_material` count and `max(id)` must be equal for both databases",
            "If any command fails or the values differ, stop: do not revert",
            "4. **Only then revert**");
    }

    [Fact]
    public void SharedProcedureProvesMaterialBackupBeforePrerequisitesAndChecksRestoreBeforeStartup()
    {
        var section = Section(Shared);
        InOrder(section,
            "1. **Stop every writer and take the one dump**, verified, at that schema (steps 1–3 of \"Reverting all offer migrations\"), before any `Down`",
            "2. **Save what the restores need, still before any `Down`**",
            "back up `owner_material`",
            "prove the backup restores (its scratch restore, or the verified one dump of step 1, which holds the same rows)",
            "SELECT count(*), max(id) FROM owner_material;",
            "3. **Prerequisite reverts**",
            "4. **Revert the migration itself.**",
            "restore `owner_material` from the archive that was scratch-verified, run the `coalesce`-based `setval` and check its count and `max(id)` against step 2",
            "6. **Start the writers** (the worker and the API) only when every restore of step 5 succeeded, every check passed");
        InOrder(Section(Restore),
            "with writers still stopped",
            "restore `owner_material` from the archive that was scratch-verified",
            "the `pg_restore` must succeed, the `coalesce`-based `setval` must run, and its count and `max(id)` must equal the ones recorded before the revert",
            "Start the worker and the API again only when");
    }

    [Fact]
    public void WholeDatabaseRestoreKeepsBothWritersStoppedUntilMaterialChecksPass()
    {
        var section = Section(Restore);
        var start = section.IndexOf("To restore the whole database instead", StringComparison.Ordinal);
        Assert.True(start >= 0, "No whole-database restore option in docs/runbooks/database-rollback.md");

        InOrder(section[start..],
            "Keep the worker and the API stopped",
            "Use only the full archive scratch-verified in step 3 of \"Reverting all offer migrations\"",
            "pg_restore --no-owner --exit-on-error",
            "$HOME/jobradar-backups/jobradar-before-revert.dump",
            "do not reload its rows",
            "run the `coalesce`-based `setval` and query `count(*)` and `max(id)` on the target",
            "match the pre-revert record",
            "If the whole restore, sequence reset or comparison fails, do not start either writer");
    }

    [Fact]
    public void ListingIsNotProofAndScratchFailureOrMismatchBlocksDown()
    {
        Assert.Single(PgRestoreList().Matches(Runbook()));
        InOrder(Section(Material),
            "Listing the archive (`pg_restore --list`) is not proof",
            "Restore the table dump into a scratch database and compare",
            "count(*), max(id) FROM owner_material;",
            "If the scratch `pg_restore` fails or the scratch count or `max(id)` differs from the pre-revert record, stop: no `Down` runs");
    }

    [Fact]
    public void TargetRestoreResetOrMismatchFailureSeparatelyBlocksBothWriters()
    {
        InOrder(Section(Material),
            "restore the rows from the archive you scratch-verified",
            "setval(pg_get_serial_sequence('owner_material','id'), coalesce(max(id),0)+1, false)",
            "SELECT count(*), max(id) FROM owner_material;",
            "If the target restore fails, the `setval` fails, or the target count or `max(id)` does not match the pre-revert record, do not start the worker or the API");
    }

    [Fact]
    public void OwnerMaterialRevertProvesBackupBeforeDownAndChecksRestoreBeforeStartup()
    {
        InOrder(Section(Revert("AddOwnerMaterial")),
            "1. **Stop every writer**",
            "2. **Back up `owner_material` and prove the backup restores**",
            "scratch-restore the dump with a matching count and `max(id)` — or reuse the verified one dump",
            "3. **Revert**",
            "restore `owner_material` from the archive that was scratch-verified, run the `coalesce`-based `setval` and check the count and `max(id)` against the record of step 2, and only then start the writers");
    }

    [Theory]
    [InlineData("AddPipelineSchedulerLastRun")]
    [InlineData("AddPgvectorStorage")]
    [InlineData("AddOfferSearchIndexes")]
    [InlineData("AddPipelineScheduler")]
    [InlineData("AddOwnerCv")]
    [InlineData("AddDigestItemSnapshots")]
    [InlineData("AddOwnerProfile")]
    [InlineData("AddCostApprovals")]
    public void MidChainRevertsRequireTheSharedBackupAndProofBeforeAnyDown(string migration)
    {
        InOrder(Section(Revert(migration)),
            "Before any `Down` in a rollback that can drop `owner_material`, complete steps 1–2 of \"The rollback procedure\"",
            "dotnet ef database update");
    }

    [Theory]
    [InlineData("AddPipelineSchedulerLastRun")]
    [InlineData("AddPgvectorStorage")]
    [InlineData("AddOfferSearchIndexes")]
    [InlineData("AddPipelineScheduler")]
    public void RevertEndingsKeepBothWritersStoppedUntilTheWholeRollbackMaterialGatePasses(string migration)
    {
        var section = Section(Revert(migration));
        const string gate = "If any step of this rollback, including a prerequisite revert, dropped `owner_material`";
        InOrder(section, "When this is a prerequisite", gate,
            "restore it from the scratch-verified archive, run the `coalesce`-based `setval`, and match the count and `max(id)` against the pre-revert record",
            "Keep the worker and the API stopped until all these checks pass.");
        Assert.EndsWith("Keep the worker and the API stopped until all these checks pass.", section.TrimEnd(), StringComparison.Ordinal);
        Assert.DoesNotContain("when the EF command also dropped", section, StringComparison.OrdinalIgnoreCase);
        if (migration == "AddPgvectorStorage")
        {
            InOrder(section, "`profile_embeddings` itself needs no restore", gate);
        }
    }

    [Theory]
    [InlineData("AddOwnerProfile")]
    [InlineData("AddCostApprovals")]
    public void ProfileAndCostRevertsUseSharedRestoreAndStartupWhenPrerequisitesDroppedMaterial(string migration)
    {
        InOrder(Section(Revert(migration)), "dotnet ef database update",
            "If any step of this rollback, including a prerequisite revert, dropped `owner_material`, finish through steps 5–6 of \"The rollback procedure\"");
    }

    [Theory]
    [InlineData("AddDigestFeedback")]
    [InlineData("AddDigests")]
    public void DigestRevertsUseTheVerifiedFullDumpAndSharedStartupGate(string migration)
    {
        InOrder(Section(Revert(migration)),
            "Stop the worker and the API first (every instance)",
            "Take and verify the dump (steps 1–3 of \"Reverting all offer migrations\")",
            "before any revert",
            "save `owner_material`",
            "**Prerequisite reverts:",
            "dotnet ef database update",
            "`owner_material` from the archive that was scratch-verified (the `coalesce`-based `setval`, its count and `max(id)` checked against step 2 of \"The rollback procedure\")",
            "Start writers only through step 6 of \"The rollback procedure\"");
    }

    [Theory]
    [InlineData("## Reverting `AddOfferScores` (deliberate rollback)")]
    [InlineData("## Reverting `AddOfferEmbeddings` (deliberate rollback)")]
    [InlineData("### Combined path: from the latest schema")]
    public void OlderCombinedPathsProveTheFullDumpBeforeRevertAndCheckMaterialBeforeStartup(string heading)
    {
        InOrder(Section(heading),
            "Stop the worker and the API (every instance) and take and verify the dump at the latest schema (steps 1–3 of \"Reverting all offer migrations\"), before any table is dropped",
            "save `owner_material`",
            "**Prerequisite reverts:",
            "dotnet ef database update",
            "`owner_material` from the archive that was scratch-verified (the `coalesce`-based `setval`, its count and `max(id)` checked against step 2 of \"The rollback procedure\")",
            "restore and check `owner_cv` if dropped",
            "Start the worker and the API only when all of this holds",
            "Do not start either while any restore has failed or any check has not passed");
    }

    [GeneratedRegex("pg_restore --list")]
    private static partial Regex PgRestoreList();

    private static string Revert(string migration) => $"## Reverting `{migration}` (deliberate rollback)";

    private static void InOrder(string section, params string[] clauses)
    {
        foreach (var clause in clauses)
        {
            var index = section.IndexOf(clause, StringComparison.Ordinal);
            Assert.True(index >= 0, $"Missing or out-of-order clause: {clause}");
            section = section[(index + clause.Length)..];
        }
    }

    private static string Section(string heading)
    {
        var lines = Runbook().Split('\n');
        var level = heading.TakeWhile(c => c == '#').Count();
        var start = Array.FindIndex(lines, line => line.TrimEnd('\r') == heading);
        Assert.True(start >= 0, $"No section {heading} in docs/runbooks/database-rollback.md");

        var inFence = false;
        for (var i = start + 1; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
            }
            else if (!inFence && line.StartsWith('#'))
            {
                var hashes = line.TakeWhile(c => c == '#').Count();
                if (hashes <= level && line.Length > hashes && line[hashes] == ' ')
                {
                    return Normalize(string.Join('\n', lines[start..i]));
                }
            }
        }

        return Normalize(string.Join('\n', lines[start..]));
    }

    private static string Runbook()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "JobRadar.slnx")))
            {
                return File.ReadAllText(Path.Combine(dir.FullName, "docs", "runbooks", "database-rollback.md"));
            }
        }

        throw new InvalidOperationException("JobRadar.slnx not found above the test output directory");
    }

    private static string Normalize(string text) => Whitespace().Replace(text, " ");

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
