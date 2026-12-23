using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pgvector.EntityFrameworkCore;

namespace JobRadar.Core.Storage;

/// <summary>
/// The offer tables (raw_offers, offers, offer_salary_ranges, offer_extractions, offer_criteria_checks, offer_embeddings
/// and offer_scores),
/// the digest tables (digests, digest_items and digest_feedback), cost_approvals, owner_profile, owner_cv,
/// owner_material, material_chunks, cv_versions, cv_tailoring_attempts, offer_sources, source_filters, pipeline_scheduler, profile_embeddings and app_settings.
/// </summary>
public sealed class OfferDbContext(DbContextOptions<OfferDbContext> options) : DbContext(options)
{
    /// <summary>
    /// The stored generated expression of <c>offers.search_vector</c>: title (weight A), company (B) and the
    /// required plus nice-to-have skills (C), in the 'simple' configuration (no stemming, lowercased), because
    /// offers mix Polish and English. <c>offer_search_skills_text</c> is the migration's IMMUTABLE helper that
    /// joins a text[] column; array_to_string itself is not immutable. AddOfferSearchIndexes keeps a frozen copy
    /// of this expression; changing it here requires a new migration that rebuilds the column.
    /// </summary>
    public const string SearchVectorSql =
        "setweight(to_tsvector('simple', coalesce(title, '')), 'A') || "
        + "setweight(to_tsvector('simple', coalesce(company, '')), 'B') || "
        + "setweight(to_tsvector('simple', coalesce(offer_search_skills_text(required_skills), '')), 'C') || "
        + "setweight(to_tsvector('simple', coalesce(offer_search_skills_text(nice_to_have_skills), '')), 'C')";

    /// <summary>Raw offers as fetched.</summary>
    public DbSet<RawOffer> RawOffers => Set<RawOffer>();

    /// <summary>Normalized offers.</summary>
    public DbSet<Offer> Offers => Set<Offer>();

    /// <summary>Salary ranges of normalized offers.</summary>
    public DbSet<SalaryRange> SalaryRanges => Set<SalaryRange>();

    /// <summary>The extraction outcome per raw offer.</summary>
    public DbSet<OfferExtraction> OfferExtractions => Set<OfferExtraction>();

    /// <summary>The criteria check per raw offer.</summary>
    public DbSet<OfferCriteriaCheck> OfferCriteriaChecks => Set<OfferCriteriaCheck>();

    /// <summary>The deduplication embedding per offer.</summary>
    public DbSet<OfferEmbedding> OfferEmbeddings => Set<OfferEmbedding>();

    /// <summary>The profile embedding per profile version and model, for the vector prefilter (#116).</summary>
    public DbSet<ProfileEmbedding> ProfileEmbeddings => Set<ProfileEmbedding>();

    /// <summary>The ranking outcome per offer and profile version.</summary>
    public DbSet<OfferScore> OfferScores => Set<OfferScore>();

    /// <summary>The composed digests.</summary>
    public DbSet<Digest> Digests => Set<Digest>();

    /// <summary>The offers each digest listed.</summary>
    public DbSet<DigestItem> DigestItems => Set<DigestItem>();

    /// <summary>The 👍/👎 rating per digest item.</summary>
    public DbSet<DigestFeedback> DigestFeedback => Set<DigestFeedback>();

    /// <summary>The recorded cost approvals.</summary>
    public DbSet<CostApproval> CostApprovals => Set<CostApproval>();

    /// <summary>The owner's profile: at most one row.</summary>
    public DbSet<OwnerProfile> OwnerProfiles => Set<OwnerProfile>();

    /// <summary>The owner's current CV: at most one row.</summary>
    public DbSet<OwnerCv> OwnerCvs => Set<OwnerCv>();

    /// <summary>The owner's projects and notes.</summary>
    public DbSet<OwnerMaterial> OwnerMaterials => Set<OwnerMaterial>();

    /// <summary>The embedded chunks of the CV and the owner's material (#137).</summary>
    public DbSet<MaterialChunk> MaterialChunks => Set<MaterialChunk>();

    /// <summary>The tailored CV versions: at most one per offer and CV upload.</summary>
    public DbSet<CvVersion> CvVersions => Set<CvVersion>();

    /// <summary>Every committed tailoring attempt with its reservation time, counted against the monthly allowance.</summary>
    public DbSet<CvTailoringAttempt> CvTailoringAttempts => Set<CvTailoringAttempt>();

    /// <summary>The managed offer sources the owner edits in the app.</summary>
    public DbSet<OfferSource> OfferSources => Set<OfferSource>();

    /// <summary>The saved filters managed sources point to (#290).</summary>
    public DbSet<SourceFilter> SourceFilters => Set<SourceFilter>();

    /// <summary>The daily pipeline's scheduler state: at most one row.</summary>
    public DbSet<PipelineScheduler> PipelineSchedulers => Set<PipelineScheduler>();

    /// <summary>The app's non-private settings: one row holding the language.</summary>
    public DbSet<AppSettings> AppSettings => Set<AppSettings>();

    /// <summary>The counted uses of the paid actions with a monthly allowance, by kind.</summary>
    public DbSet<ApplicationHelperSubmit> ApplicationHelperSubmits => Set<ApplicationHelperSubmit>();

    /// <inheritdoc />
    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        NumberSalaryRanges();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Turns on pgvector support for every context, whoever built its options: the model maps
    /// <c>profile_embeddings.embedding</c> as a <c>vector</c> column, so even a context that never touches the
    /// table needs the plugin to validate its model. Equivalent to <c>UseNpgsql(…, o => o.UseVector())</c> at
    /// each call site, in the one place every <see cref="OfferDbContext"/> passes through.
    /// </summary>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(
            optionsBuilder.Options.FindExtension<VectorDbContextOptionsExtension>() ?? new VectorDbContextOptionsExtension());
    }

    /// <inheritdoc />
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        NumberSalaryRanges();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.HasPostgresExtension("vector");

        modelBuilder.Entity<RawOffer>(raw =>
        {
            raw.ToTable("raw_offers");
            raw.HasKey(r => r.Id);
            raw.Property(r => r.Source).HasMaxLength(100);
            raw.Property(r => r.ExternalId).HasMaxLength(200);
            raw.Property(r => r.FetchedAt).HasColumnType("timestamp with time zone");
            raw.Property(r => r.Payload).HasColumnType("text");
            raw.Property(r => r.ContentHash).HasMaxLength(64).IsFixedLength();
            raw.Property(r => r.NotFullyReadSince).HasColumnType("timestamp with time zone");
            raw.HasIndex(r => new { r.Source, r.ExternalId }).IsUnique();
        });

        modelBuilder.Entity<Offer>(offer =>
        {
            offer.ToTable("offers");
            offer.HasKey(o => o.Id);
            offer.Property(o => o.Title);
            offer.Property(o => o.Url);
            offer.PrimitiveCollection(o => o.ContractTypes).HasColumnType("text[]");
            offer.PrimitiveCollection(o => o.Locations).HasColumnType("text[]");
            offer.PrimitiveCollection(o => o.RequiredSkills).HasColumnType("text[]");
            offer.PrimitiveCollection(o => o.NiceToHaveSkills).HasColumnType("text[]");
            offer.HasOne<RawOffer>().WithOne().HasForeignKey<Offer>(o => o.RawOfferId).OnDelete(DeleteBehavior.Restrict);
            offer.HasIndex(o => o.DedupGroupId);
            offer.Property(o => o.SearchVector).HasColumnType("tsvector").HasComputedColumnSql(SearchVectorSql, stored: true);
            offer.HasIndex(o => o.SearchVector).HasMethod("gin");
            offer.HasMany(o => o.SalaryRanges).WithOne().HasForeignKey(r => r.OfferId).OnDelete(DeleteBehavior.Cascade);
            offer.Navigation(o => o.SalaryRanges).UsePropertyAccessMode(PropertyAccessMode.Property);
        });

        modelBuilder.Entity<SalaryRange>(range =>
        {
            range.ToTable("offer_salary_ranges");
            range.HasKey(r => r.Id);
            range.Property(r => r.ContractType).HasMaxLength(50);
            range.Property(r => r.Min).HasColumnType("numeric");
            range.Property(r => r.Max).HasColumnType("numeric");
            range.Property(r => r.Currency).HasMaxLength(3).IsFixedLength();
            range.Property(r => r.Period).HasConversion<string>().HasMaxLength(10);
            range.HasIndex(r => new { r.OfferId, r.Position }).IsUnique();
        });

        modelBuilder.Entity<OfferExtraction>(extraction =>
        {
            extraction.ToTable("offer_extractions");
            extraction.HasKey(e => e.RawOfferId);
            extraction.Property(e => e.RawOfferId).ValueGeneratedNever();
            extraction.Property(e => e.ContentHash).HasMaxLength(64).IsFixedLength();
            extraction.Property(e => e.Status).HasConversion<string>().HasMaxLength(10);
            extraction.Property(e => e.FailureReason).HasMaxLength(100);
            extraction.Property(e => e.CostUsd).HasColumnType("numeric");
            extraction.Property(e => e.ExtractedAt).HasColumnType("timestamp with time zone");
            extraction.HasOne<RawOffer>().WithOne().HasForeignKey<OfferExtraction>(e => e.RawOfferId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<OfferCriteriaCheck>(check =>
        {
            check.ToTable("offer_criteria_checks");
            check.HasKey(c => c.RawOfferId);
            check.Property(c => c.RawOfferId).ValueGeneratedNever();
            check.Property(c => c.ContentHash).HasMaxLength(64).IsFixedLength();
            check.Property(c => c.Outcome).HasConversion<string>().HasMaxLength(10);
            check.Property(c => c.Verdicts).HasColumnType("jsonb");
            check.Property(c => c.ReasonCode).HasMaxLength(100);
            check.Property(c => c.CostUsd).HasColumnType("numeric");
            check.Property(c => c.CheckedAt).HasColumnType("timestamp with time zone");
            check.HasOne<RawOffer>().WithOne().HasForeignKey<OfferCriteriaCheck>(c => c.RawOfferId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<OfferEmbedding>(embedding =>
        {
            embedding.ToTable("offer_embeddings");
            embedding.HasKey(e => e.OfferId);
            embedding.Property(e => e.OfferId).ValueGeneratedNever();
            embedding.Property(e => e.Model);
            embedding.Property(e => e.TextHash).HasMaxLength(64).IsFixedLength();
            embedding.PrimitiveCollection(e => e.Vector).HasColumnType("real[]");
            embedding.Property(e => e.EmbeddedAt).HasColumnType("timestamp with time zone");
            embedding.HasOne<Offer>().WithOne().HasForeignKey<OfferEmbedding>(e => e.OfferId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProfileEmbedding>(embedding =>
        {
            embedding.ToTable("profile_embeddings");
            embedding.HasKey(e => new { e.ProfileVersion, e.Model });
            embedding.Property(e => e.ProfileVersion).HasMaxLength(64).IsFixedLength();
            embedding.Property(e => e.Model);
            embedding.Property(e => e.TextHash).HasMaxLength(64).IsFixedLength();
            // Dimensionless: the embedding model is configuration, so profile storage must not pin a dimension
            // (the offer search column keeps #126's fixed vector(1536) and its HNSW index).
            embedding.Property(e => e.Embedding).HasColumnType("vector");
            embedding.Property(e => e.EmbeddedAt).HasColumnType("timestamp with time zone");
        });

        modelBuilder.Entity<OfferScore>(score =>
        {
            score.ToTable("offer_scores");
            score.HasKey(s => new { s.OfferId, s.ProfileVersion });
            score.Property(s => s.OfferId).ValueGeneratedNever();
            score.Property(s => s.ProfileVersion).HasMaxLength(64).IsFixedLength();
            score.Property(s => s.ContentHash).HasMaxLength(64).IsFixedLength();
            score.Property(s => s.Status).HasConversion<string>().HasMaxLength(10);
            score.Property(s => s.Reason).HasColumnType("text");
            score.PrimitiveCollection(s => s.Gaps).HasColumnType("text[]");
            score.Property(s => s.FailureReason).HasMaxLength(100);
            score.Property(s => s.CostUsd).HasColumnType("numeric");
            score.Property(s => s.ScoredAt).HasColumnType("timestamp with time zone");
            score.HasOne<Offer>().WithMany().HasForeignKey(s => s.OfferId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Digest>(digest =>
        {
            digest.ToTable("digests");
            digest.HasKey(d => d.Id);
            digest.Property(d => d.ComposedAt).HasColumnType("timestamp with time zone");
            digest.Property(d => d.ProfileVersion).HasMaxLength(64).IsFixedLength();
            digest.HasMany(d => d.Items).WithOne().HasForeignKey(i => i.DigestId).OnDelete(DeleteBehavior.Cascade);
            digest.Navigation(d => d.Items).UsePropertyAccessMode(PropertyAccessMode.Property);
        });

        modelBuilder.Entity<DigestItem>(item =>
        {
            item.ToTable("digest_items");
            item.HasKey(i => i.Id);
            item.Property(i => i.Title).HasColumnType("text");
            item.Property(i => i.Company).HasColumnType("text");
            item.Property(i => i.Url).HasColumnType("text");
            item.Property(i => i.SalaryRanges).HasColumnType("jsonb");
            item.Property(i => i.Reason).HasColumnType("text");
            item.PrimitiveCollection(i => i.Gaps).HasColumnType("text[]");
            item.Property(i => i.CriteriaMarks).HasColumnType("jsonb");
            item.HasOne<Offer>().WithMany().HasForeignKey(i => i.OfferId).OnDelete(DeleteBehavior.Restrict);
            item.HasIndex(i => new { i.DigestId, i.Position }).IsUnique();
        });

        modelBuilder.Entity<DigestFeedback>(feedback =>
        {
            feedback.ToTable("digest_feedback");
            feedback.HasKey(f => f.DigestItemId);
            feedback.Property(f => f.DigestItemId).ValueGeneratedNever();
            feedback.Property(f => f.Vote).HasConversion<string>().HasMaxLength(4);
            feedback.Property(f => f.RecordedAt).HasColumnType("timestamp with time zone");
            feedback.HasOne<DigestItem>().WithOne().HasForeignKey<DigestFeedback>(f => f.DigestItemId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CostApproval>(approval =>
        {
            approval.ToTable("cost_approvals");
            approval.HasKey(a => a.Id);
            approval.Property(a => a.Environment).HasMaxLength(100);
            approval.Property(a => a.AssumptionsHash).HasMaxLength(64).IsFixedLength();
            approval.Property(a => a.ProjectedMonthlyUsd).HasColumnType("numeric");
            approval.Property(a => a.Breakdown).HasColumnType("jsonb");
            approval.Property(a => a.CreatedAt).HasColumnType("timestamp with time zone");
            approval.Property(a => a.ExpiresAt).HasColumnType("timestamp with time zone");
            approval.HasIndex(a => new { a.Environment, a.AssumptionsHash });
        });

        modelBuilder.Entity<ApplicationHelperSubmit>(submit =>
        {
            submit.ToTable("application_helper_submits");
            submit.HasKey(s => s.Id);
            submit.Property(s => s.SubmittedAt).HasColumnType("timestamp with time zone");
            submit.Property(s => s.Kind).HasColumnType("text").HasDefaultValue(UsageKinds.ApplicationHelper);
            submit.HasIndex(s => s.SubmittedAt);
        });

        modelBuilder.Entity<OwnerProfile>(profile =>
        {
            profile.ToTable("owner_profile", table => table.HasCheckConstraint("CK_owner_profile_single_row", "id = 1"));
            profile.HasKey(p => p.Id);
            profile.Property(p => p.Id).ValueGeneratedNever();
            profile.Property(p => p.Preferences).HasMaxLength(OwnerProfile.MaxPreferencesLength);
            profile.Property(p => p.HardFilters).HasColumnType("jsonb").HasDefaultValueSql("'[]'::jsonb");
            profile.Property(p => p.Version).HasMaxLength(64).IsFixedLength();
            profile.Property(p => p.UpdatedAt).HasColumnType("timestamp with time zone");
        });

        modelBuilder.Entity<OwnerCv>(cv =>
        {
            cv.ToTable("owner_cv", table => table.HasCheckConstraint("CK_owner_cv_single_row", "id = 1"));
            cv.HasKey(c => c.Id);
            cv.Property(c => c.Id).ValueGeneratedNever();
            cv.Property(c => c.Content).HasColumnType("bytea");
            cv.Property(c => c.FileName).HasColumnType("text");
            cv.Property(c => c.ExtractedText).HasColumnType("text");
            cv.Property(c => c.ContentType).HasConversion<string>().HasMaxLength(10);
            cv.Property(c => c.Sha256).HasMaxLength(64).IsFixedLength();
            cv.Property(c => c.UploadedAt).HasColumnType("timestamp with time zone");
            // The database default keeps an insert that omits the column (an older API during a rollout) valid.
            cv.Property(c => c.UploadId).HasColumnType("uuid").HasDefaultValueSql("gen_random_uuid()");
        });

        modelBuilder.Entity<CvVersion>(version =>
        {
            version.ToTable("cv_versions");
            version.HasKey(v => new { v.OfferId, v.UploadId });
            version.Property(v => v.OfferId).ValueGeneratedNever();
            version.Property(v => v.UploadId).HasColumnType("uuid").ValueGeneratedNever();
            version.Property(v => v.Status).HasConversion<string>().HasMaxLength(10);
            version.Property(v => v.SourceText).HasColumnType("text");
            version.Property(v => v.ResultText).HasColumnType("text");
            version.Property(v => v.Evidence).HasColumnType("jsonb");
            version.Property(v => v.Attempts).HasDefaultValue(0);
            version.Property(v => v.FailureReason).HasMaxLength(100);
            version.Property(v => v.QueuedAt).HasColumnType("timestamp with time zone");
            version.Property(v => v.NextAttemptAt).HasColumnType("timestamp with time zone");
            version.HasOne<Offer>().WithMany().HasForeignKey(v => v.OfferId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CvTailoringAttempt>(attempt =>
        {
            // No foreign key: deleting an offer (and its versions) must not erase spent attempts from the allowance.
            attempt.ToTable("cv_tailoring_attempts", table => table.HasCheckConstraint("CK_cv_tailoring_attempts_attempt", "attempt BETWEEN 1 AND 3"));
            attempt.HasKey(a => new { a.OfferId, a.UploadId, a.Attempt });
            attempt.Property(a => a.OfferId).ValueGeneratedNever();
            attempt.Property(a => a.UploadId).HasColumnType("uuid").ValueGeneratedNever();
            attempt.Property(a => a.Attempt).ValueGeneratedNever();
            attempt.Property(a => a.ReservedAt).HasColumnType("timestamp with time zone");
            attempt.HasIndex(a => a.ReservedAt);
        });

        modelBuilder.Entity<OwnerMaterial>(material =>
        {
            material.ToTable("owner_material", table => table.HasCheckConstraint("CK_owner_material_kind", "kind IN ('Project', 'Note')"));
            material.HasKey(m => m.Id);
            material.Property(m => m.Kind).HasConversion<string>().HasMaxLength(10);
            material.Property(m => m.Title).HasMaxLength(OwnerMaterial.MaxTitleLength);
            material.Property(m => m.Body).HasColumnType("text");
            material.Property(m => m.UpdatedAt).HasColumnType("timestamp with time zone");
        });

        modelBuilder.Entity<MaterialChunk>(chunk =>
        {
            chunk.ToTable("material_chunks", table => table.HasCheckConstraint("CK_material_chunks_source_kind", "source_kind IN ('Cv', 'Material')"));
            chunk.HasKey(c => c.Id);
            chunk.Property(c => c.SourceKind).HasConversion<string>().HasMaxLength(10);
            chunk.Property(c => c.Text).HasColumnType("text");
            chunk.Property(c => c.TextHash).HasMaxLength(64).IsFixedLength();
            chunk.Property(c => c.Model).HasColumnType("text");
            chunk.PrimitiveCollection(c => c.Vector).HasColumnType("real[]");
            chunk.Property(c => c.EmbeddedAt).HasColumnType("timestamp with time zone");
            chunk.HasIndex(c => new { c.SourceKind, c.SourceId, c.Ordinal }).IsUnique();
        });

        modelBuilder.Entity<OfferSource>(source =>
        {
            source.ToTable("offer_sources");
            source.HasKey(s => s.Id);
            source.Property(s => s.DisplayName).HasMaxLength(OfferSource.MaxDisplayNameLength);
            source.Property(s => s.ArchiveKey).HasMaxLength(100);
            source.HasIndex(s => s.ArchiveKey).IsUnique();
            source.Property(s => s.Kind).HasMaxLength(50);
            source.Property(s => s.Url).HasColumnType("text");
            source.Property(s => s.Filter).HasColumnType("text");
            source.Property(s => s.Criteria).HasColumnType("jsonb");
            source.Property(s => s.ReadPlan).HasColumnType("jsonb");
            source.Property(s => s.RunRequestedAt).HasColumnType("timestamp with time zone");
            source.Property(s => s.CreatedAt).HasColumnType("timestamp with time zone");
            source.Property(s => s.UpdatedAt).HasColumnType("timestamp with time zone");
            source.Property(s => s.LastRunAt).HasColumnType("timestamp with time zone");
            source.Property(s => s.LastStatus).HasConversion<string>().HasMaxLength(10);
            source.Property(s => s.FailureReason).HasMaxLength(OfferSource.MaxFailureReasonLength);
            source.Property(s => s.RunStage).HasMaxLength(OfferSource.MaxRunStageLength);
            source.Property(s => s.RunStartedAt).HasColumnType("timestamp with time zone");
            source.Property(s => s.ProgressUpdatedAt).HasColumnType("timestamp with time zone");
            source.HasOne<SourceFilter>().WithMany().HasForeignKey(s => s.FilterId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SourceFilter>(filter =>
        {
            filter.ToTable("source_filters");
            filter.HasKey(f => f.Id);
            filter.Property(f => f.Name).HasMaxLength(SourceFilter.MaxNameLength);
            filter.Property(f => f.Sentence).HasColumnType("text");
            filter.Property(f => f.Criteria).HasColumnType("jsonb");
            filter.Property(f => f.CreatedAt).HasColumnType("timestamp with time zone");
            filter.Property(f => f.UpdatedAt).HasColumnType("timestamp with time zone");
        });

        modelBuilder.Entity<PipelineScheduler>(scheduler =>
        {
            scheduler.ToTable("pipeline_scheduler", table => table.HasCheckConstraint("CK_pipeline_scheduler_single_row", "id = 1"));
            scheduler.HasKey(p => p.Id);
            scheduler.Property(p => p.Id).ValueGeneratedNever();
            scheduler.Property(p => p.UpdatedAt).HasColumnType("timestamp with time zone");
            scheduler.Property(p => p.LastRunStartedAt).HasColumnType("timestamp with time zone");
        });

        modelBuilder.Entity<AppSettings>(settings =>
        {
            settings.ToTable("app_settings", table =>
            {
                table.HasCheckConstraint("CK_app_settings_single_row", "id = 1");
                table.HasCheckConstraint("CK_app_settings_language", "language IN ('pl', 'en')");
            });
            settings.HasKey(s => s.Id);
            settings.Property(s => s.Id).ValueGeneratedNever();
            settings.Property(s => s.Language).HasMaxLength(2);
            settings.Property(s => s.UpdatedAt).HasColumnType("timestamp with time zone");
        });

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(ToSnakeCase(property.Name));
            }
        }

        // After the snake-case pass: the vector column is named like offer_embeddings' search column.
        modelBuilder.Entity<MaterialChunk>().PrimitiveCollection(c => c.Vector).HasColumnName("embedding");
    }

    private void NumberSalaryRanges()
    {
        foreach (var entry in ChangeTracker.Entries<Offer>())
        {
            for (var i = 0; i < entry.Entity.SalaryRanges.Count; i++)
            {
                entry.Entity.SalaryRanges[i].Position = i;
            }
        }
    }

    private static string ToSnakeCase(string name)
    {
        var builder = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0)
                {
                    builder.Append('_');
                }

                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }
}
