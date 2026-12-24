using System;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using NpgsqlTypes;
using Pgvector;

namespace JobRadar.Core.Storage.Migrations;

[DbContext(typeof(OfferDbContext))]
[Migration("20270109090000_AddExtractionRetries")]
partial class AddExtractionRetries
{
    /// <inheritdoc />
    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        modelBuilder
            .HasAnnotation("ProductVersion", "10.0.15")
            .HasAnnotation("Relational:MaxIdentifierLength", 63);

        NpgsqlModelBuilderExtensions.HasPostgresExtension(modelBuilder, "vector");
        NpgsqlModelBuilderExtensions.UseIdentityByDefaultColumns(modelBuilder);

        modelBuilder.Entity("JobRadar.Core.Storage.AppSettings", b =>
            {
                b.Property<int>("Id")
                    .HasColumnType("integer")
                    .HasColumnName("id");

                b.Property<string>("Language")
                    .IsRequired()
                    .HasMaxLength(2)
                    .HasColumnType("character varying(2)")
                    .HasColumnName("language");

                b.Property<DateTimeOffset>("UpdatedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("updated_at");

                b.HasKey("Id");

                b.ToTable("app_settings", null, t =>
                    {
                        t.HasCheckConstraint("CK_app_settings_language", "language IN ('pl', 'en')");

                        t.HasCheckConstraint("CK_app_settings_single_row", "id = 1");
                    });
            });

        modelBuilder.Entity("JobRadar.Core.Storage.ApplicationHelperSubmit", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("bigint")
                    .HasColumnName("id");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                b.Property<string>("Kind")
                    .IsRequired()
                    .ValueGeneratedOnAdd()
                    .HasColumnType("text")
                    .HasDefaultValue("application_helper")
                    .HasColumnName("kind");

                b.Property<DateTimeOffset>("SubmittedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("submitted_at");

                b.HasKey("Id");

                b.HasIndex("SubmittedAt");

                b.ToTable("application_helper_submits", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.CostApproval", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("bigint")
                    .HasColumnName("id");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                b.Property<long?>("ApplicationHelperSubmitsPerMonth")
                    .HasColumnType("bigint")
                    .HasColumnName("application_helper_submits_per_month");

                b.Property<string>("AssumptionsHash")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character(64)")
                    .HasColumnName("assumptions_hash")
                    .IsFixedLength();

                b.Property<string>("Breakdown")
                    .IsRequired()
                    .HasColumnType("jsonb")
                    .HasColumnName("breakdown");

                b.Property<DateTimeOffset>("CreatedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("created_at");

                b.Property<string>("Environment")
                    .IsRequired()
                    .HasMaxLength(100)
                    .HasColumnType("character varying(100)")
                    .HasColumnName("environment");

                b.Property<DateTimeOffset>("ExpiresAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("expires_at");

                b.Property<long?>("MarketQuestionsPerMonth")
                    .HasColumnType("bigint")
                    .HasColumnName("market_questions_per_month");

                b.Property<decimal>("ProjectedMonthlyUsd")
                    .HasColumnType("numeric")
                    .HasColumnName("projected_monthly_usd");

                b.Property<long?>("SourceFilterCallsPerMonth")
                    .HasColumnType("bigint")
                    .HasColumnName("source_filter_calls_per_month");

                b.Property<bool>("Warning")
                    .HasColumnType("boolean")
                    .HasColumnName("warning");

                b.HasKey("Id");

                b.HasIndex("Environment", "AssumptionsHash");

                b.ToTable("cost_approvals", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.CvTailoringAttempt", b =>
            {
                b.Property<long>("OfferId")
                    .HasColumnType("bigint")
                    .HasColumnName("offer_id");

                b.Property<Guid>("UploadId")
                    .HasColumnType("uuid")
                    .HasColumnName("upload_id");

                b.Property<int>("Attempt")
                    .HasColumnType("integer")
                    .HasColumnName("attempt");

                b.Property<DateTimeOffset>("ReservedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("reserved_at");

                b.HasKey("OfferId", "UploadId", "Attempt");

                b.HasIndex("ReservedAt");

                b.ToTable("cv_tailoring_attempts", null, t =>
                    {
                        t.HasCheckConstraint("CK_cv_tailoring_attempts_attempt", "attempt BETWEEN 1 AND 3");
                    });
            });

        modelBuilder.Entity("JobRadar.Core.Storage.CvVersion", b =>
            {
                b.Property<long>("OfferId")
                    .HasColumnType("bigint")
                    .HasColumnName("offer_id");

                b.Property<Guid>("UploadId")
                    .HasColumnType("uuid")
                    .HasColumnName("upload_id");

                b.Property<int>("Attempts")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("integer")
                    .HasDefaultValue(0)
                    .HasColumnName("attempts");

                b.Property<string>("Evidence")
                    .HasColumnType("jsonb")
                    .HasColumnName("evidence");

                b.Property<string>("FailureReason")
                    .HasMaxLength(100)
                    .HasColumnType("character varying(100)")
                    .HasColumnName("failure_reason");

                b.Property<DateTimeOffset?>("NextAttemptAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("next_attempt_at");

                b.Property<DateTimeOffset>("QueuedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("queued_at");

                b.Property<string>("ResultText")
                    .HasColumnType("text")
                    .HasColumnName("result_text");

                b.Property<string>("SourceText")
                    .HasColumnType("text")
                    .HasColumnName("source_text");

                b.Property<string>("Status")
                    .IsRequired()
                    .HasMaxLength(10)
                    .HasColumnType("character varying(10)")
                    .HasColumnName("status");

                b.HasKey("OfferId", "UploadId");

                b.ToTable("cv_versions", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.Digest", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("bigint")
                    .HasColumnName("id");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                b.Property<DateTimeOffset>("ComposedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("composed_at");

                b.Property<int>("OfferCount")
                    .HasColumnType("integer")
                    .HasColumnName("offer_count");

                b.Property<string>("ProfileVersion")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character(64)")
                    .HasColumnName("profile_version")
                    .IsFixedLength();

                b.HasKey("Id");

                b.ToTable("digests", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.DigestFeedback", b =>
            {
                b.Property<long>("DigestItemId")
                    .HasColumnType("bigint")
                    .HasColumnName("digest_item_id");

                b.Property<DateTimeOffset>("RecordedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("recorded_at");

                b.Property<string>("Vote")
                    .IsRequired()
                    .HasMaxLength(4)
                    .HasColumnType("character varying(4)")
                    .HasColumnName("vote");

                b.HasKey("DigestItemId");

                b.ToTable("digest_feedback", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.DigestItem", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("bigint")
                    .HasColumnName("id");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                b.Property<string>("Company")
                    .HasColumnType("text")
                    .HasColumnName("company");

                b.Property<string>("CriteriaMarks")
                    .HasColumnType("jsonb")
                    .HasColumnName("criteria_marks");

                b.Property<long>("DigestId")
                    .HasColumnType("bigint")
                    .HasColumnName("digest_id");

                b.PrimitiveCollection<string[]>("Gaps")
                    .HasColumnType("text[]")
                    .HasColumnName("gaps");

                b.Property<long>("OfferId")
                    .HasColumnType("bigint")
                    .HasColumnName("offer_id");

                b.Property<int>("Position")
                    .HasColumnType("integer")
                    .HasColumnName("position");

                b.Property<string>("Reason")
                    .HasColumnType("text")
                    .HasColumnName("reason");

                b.Property<string>("SalaryRanges")
                    .HasColumnType("jsonb")
                    .HasColumnName("salary_ranges");

                b.Property<int>("Score")
                    .HasColumnType("integer")
                    .HasColumnName("score");

                b.Property<string>("Title")
                    .HasColumnType("text")
                    .HasColumnName("title");

                b.Property<string>("Url")
                    .HasColumnType("text")
                    .HasColumnName("url");

                b.HasKey("Id");

                b.HasIndex("OfferId");

                b.HasIndex("DigestId", "Position")
                    .IsUnique();

                b.ToTable("digest_items", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.MaterialChunk", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("bigint")
                    .HasColumnName("id");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                b.Property<DateTimeOffset>("EmbeddedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("embedded_at");

                b.Property<string>("Model")
                    .IsRequired()
                    .HasColumnType("text")
                    .HasColumnName("model");

                b.Property<int>("Ordinal")
                    .HasColumnType("integer")
                    .HasColumnName("ordinal");

                b.Property<long>("SourceId")
                    .HasColumnType("bigint")
                    .HasColumnName("source_id");

                b.Property<string>("SourceKind")
                    .IsRequired()
                    .HasMaxLength(10)
                    .HasColumnType("character varying(10)")
                    .HasColumnName("source_kind");

                b.Property<string>("Text")
                    .IsRequired()
                    .HasColumnType("text")
                    .HasColumnName("text");

                b.Property<string>("TextHash")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character(64)")
                    .HasColumnName("text_hash")
                    .IsFixedLength();

                b.PrimitiveCollection<float[]>("Vector")
                    .IsRequired()
                    .HasColumnType("real[]")
                    .HasColumnName("embedding");

                b.HasKey("Id");

                b.HasIndex("SourceKind", "SourceId", "Ordinal")
                    .IsUnique();

                b.ToTable("material_chunks", null, t =>
                    {
                        t.HasCheckConstraint("CK_material_chunks_source_kind", "source_kind IN ('Cv', 'Material')");
                    });
            });

        modelBuilder.Entity("JobRadar.Core.Storage.Offer", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("bigint")
                    .HasColumnName("id");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                b.Property<string>("Company")
                    .HasColumnType("text")
                    .HasColumnName("company");

                b.PrimitiveCollection<string[]>("ContractTypes")
                    .IsRequired()
                    .HasColumnType("text[]")
                    .HasColumnName("contract_types");

                b.Property<Guid?>("DedupGroupId")
                    .HasColumnType("uuid")
                    .HasColumnName("dedup_group_id");

                b.PrimitiveCollection<string[]>("Locations")
                    .IsRequired()
                    .HasColumnType("text[]")
                    .HasColumnName("locations");

                b.PrimitiveCollection<string[]>("NiceToHaveSkills")
                    .IsRequired()
                    .HasColumnType("text[]")
                    .HasColumnName("nice_to_have_skills");

                b.Property<DateOnly?>("PostedDate")
                    .HasColumnType("date")
                    .HasColumnName("posted_date");

                b.Property<long>("RawOfferId")
                    .HasColumnType("bigint")
                    .HasColumnName("raw_offer_id");

                b.PrimitiveCollection<string[]>("RequiredSkills")
                    .IsRequired()
                    .HasColumnType("text[]")
                    .HasColumnName("required_skills");

                b.Property<NpgsqlTsVector>("SearchVector")
                    .ValueGeneratedOnAddOrUpdate()
                    .HasColumnType("tsvector")
                    .HasColumnName("search_vector")
                    .HasComputedColumnSql("setweight(to_tsvector('simple', coalesce(title, '')), 'A') || setweight(to_tsvector('simple', coalesce(company, '')), 'B') || setweight(to_tsvector('simple', coalesce(offer_search_skills_text(required_skills), '')), 'C') || setweight(to_tsvector('simple', coalesce(offer_search_skills_text(nice_to_have_skills), '')), 'C')", true);

                b.Property<string>("Seniority")
                    .HasColumnType("text")
                    .HasColumnName("seniority");

                b.Property<string>("Title")
                    .IsRequired()
                    .HasColumnType("text")
                    .HasColumnName("title");

                b.Property<string>("Url")
                    .IsRequired()
                    .HasColumnType("text")
                    .HasColumnName("url");

                b.Property<string>("WorkMode")
                    .HasColumnType("text")
                    .HasColumnName("work_mode");

                b.HasKey("Id");

                b.HasIndex("DedupGroupId");

                b.HasIndex("RawOfferId")
                    .IsUnique();

                b.HasIndex("SearchVector");

                NpgsqlIndexBuilderExtensions.HasMethod(b.HasIndex("SearchVector"), "gin");

                b.ToTable("offers", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.OfferCriteriaCheck", b =>
            {
                b.Property<long>("RawOfferId")
                    .HasColumnType("bigint")
                    .HasColumnName("raw_offer_id");

                b.Property<DateTimeOffset>("CheckedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("checked_at");

                b.Property<string>("ContentHash")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character(64)")
                    .HasColumnName("content_hash")
                    .IsFixedLength();

                b.Property<decimal?>("CostUsd")
                    .HasColumnType("numeric")
                    .HasColumnName("cost_usd");

                b.Property<string>("Outcome")
                    .IsRequired()
                    .HasMaxLength(10)
                    .HasColumnType("character varying(10)")
                    .HasColumnName("outcome");

                b.Property<string>("ReasonCode")
                    .HasMaxLength(100)
                    .HasColumnType("character varying(100)")
                    .HasColumnName("reason_code");

                b.Property<string>("Verdicts")
                    .HasColumnType("jsonb")
                    .HasColumnName("verdicts");

                b.HasKey("RawOfferId");

                b.ToTable("offer_criteria_checks", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.OfferEmbedding", b =>
            {
                b.Property<long>("OfferId")
                    .HasColumnType("bigint")
                    .HasColumnName("offer_id");

                b.Property<DateTimeOffset>("EmbeddedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("embedded_at");

                b.Property<string>("Model")
                    .IsRequired()
                    .HasColumnType("text")
                    .HasColumnName("model");

                b.Property<string>("TextHash")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character(64)")
                    .HasColumnName("text_hash")
                    .IsFixedLength();

                b.PrimitiveCollection<float[]>("Vector")
                    .IsRequired()
                    .HasColumnType("real[]")
                    .HasColumnName("vector");

                b.HasKey("OfferId");

                b.ToTable("offer_embeddings", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.OfferExtraction", b =>
            {
                b.Property<long>("RawOfferId")
                    .HasColumnType("bigint")
                    .HasColumnName("raw_offer_id");

                b.Property<int>("Attempts")
                    .HasColumnType("integer")
                    .HasColumnName("attempts");

                b.Property<string>("ContentHash")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character(64)")
                    .HasColumnName("content_hash")
                    .IsFixedLength();

                b.Property<decimal?>("CostUsd")
                    .HasColumnType("numeric")
                    .HasColumnName("cost_usd");

                b.Property<int>("EmptyAnswerRetries")
                    .HasColumnType("integer")
                    .HasColumnName("empty_answer_retries");

                b.Property<DateTimeOffset>("ExtractedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("extracted_at");

                b.Property<string>("FailureReason")
                    .HasMaxLength(100)
                    .HasColumnType("character varying(100)")
                    .HasColumnName("failure_reason");

                b.Property<string>("Status")
                    .IsRequired()
                    .HasMaxLength(10)
                    .HasColumnType("character varying(10)")
                    .HasColumnName("status");

                b.HasKey("RawOfferId");

                b.ToTable("offer_extractions", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.OfferScore", b =>
            {
                b.Property<long>("OfferId")
                    .HasColumnType("bigint")
                    .HasColumnName("offer_id");

                b.Property<string>("ProfileVersion")
                    .HasMaxLength(64)
                    .HasColumnType("character(64)")
                    .HasColumnName("profile_version")
                    .IsFixedLength();

                b.Property<int>("Attempts")
                    .HasColumnType("integer")
                    .HasColumnName("attempts");

                b.Property<string>("ContentHash")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character(64)")
                    .HasColumnName("content_hash")
                    .IsFixedLength();

                b.Property<decimal?>("CostUsd")
                    .HasColumnType("numeric")
                    .HasColumnName("cost_usd");

                b.Property<string>("FailureReason")
                    .HasMaxLength(100)
                    .HasColumnType("character varying(100)")
                    .HasColumnName("failure_reason");

                b.PrimitiveCollection<string[]>("Gaps")
                    .HasColumnType("text[]")
                    .HasColumnName("gaps");

                b.Property<string>("Reason")
                    .HasColumnType("text")
                    .HasColumnName("reason");

                b.Property<int?>("Score")
                    .HasColumnType("integer")
                    .HasColumnName("score");

                b.Property<DateTimeOffset>("ScoredAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("scored_at");

                b.Property<string>("Status")
                    .IsRequired()
                    .HasMaxLength(10)
                    .HasColumnType("character varying(10)")
                    .HasColumnName("status");

                b.HasKey("OfferId", "ProfileVersion");

                b.ToTable("offer_scores", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.OfferSource", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("bigint")
                    .HasColumnName("id");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                b.Property<string>("ArchiveKey")
                    .IsRequired()
                    .HasMaxLength(100)
                    .HasColumnType("character varying(100)")
                    .HasColumnName("archive_key");

                b.Property<DateTimeOffset>("CreatedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("created_at");

                b.Property<string>("Criteria")
                    .HasColumnType("jsonb")
                    .HasColumnName("criteria");

                b.Property<string>("DisplayName")
                    .IsRequired()
                    .HasMaxLength(100)
                    .HasColumnType("character varying(100)")
                    .HasColumnName("display_name");

                b.Property<bool>("Enabled")
                    .HasColumnType("boolean")
                    .HasColumnName("enabled");

                b.Property<string>("FailureReason")
                    .HasMaxLength(100)
                    .HasColumnType("character varying(100)")
                    .HasColumnName("failure_reason");

                b.Property<string>("Filter")
                    .HasColumnType("text")
                    .HasColumnName("filter");

                b.Property<long?>("FilterId")
                    .HasColumnType("bigint")
                    .HasColumnName("filter_id");

                b.Property<string>("Kind")
                    .IsRequired()
                    .HasMaxLength(50)
                    .HasColumnType("character varying(50)")
                    .HasColumnName("kind");

                b.Property<DateTimeOffset?>("LastRunAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("last_run_at");

                b.Property<string>("LastStatus")
                    .HasMaxLength(10)
                    .HasColumnType("character varying(10)")
                    .HasColumnName("last_status");

                b.Property<int?>("OffersRead")
                    .HasColumnType("integer")
                    .HasColumnName("offers_read");

                b.Property<int?>("OffersSaved")
                    .HasColumnType("integer")
                    .HasColumnName("offers_saved");

                b.Property<int?>("OffersScanned")
                    .HasColumnType("integer")
                    .HasColumnName("offers_scanned");

                b.Property<int?>("PagesScanned")
                    .HasColumnType("integer")
                    .HasColumnName("pages_scanned");

                b.Property<int?>("PagesTotal")
                    .HasColumnType("integer")
                    .HasColumnName("pages_total");

                b.Property<DateTimeOffset?>("ProgressUpdatedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("progress_updated_at");

                b.Property<string>("ReadPlan")
                    .HasColumnType("jsonb")
                    .HasColumnName("read_plan");

                b.Property<DateTimeOffset?>("RunRequestedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("run_requested_at");

                b.Property<string>("RunStage")
                    .HasMaxLength(20)
                    .HasColumnType("character varying(20)")
                    .HasColumnName("run_stage");

                b.Property<DateTimeOffset?>("RunStartedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("run_started_at");

                b.Property<DateTimeOffset>("UpdatedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("updated_at");

                b.Property<string>("Url")
                    .IsRequired()
                    .HasColumnType("text")
                    .HasColumnName("url");

                b.HasKey("Id");

                b.HasIndex("ArchiveKey")
                    .IsUnique();

                b.HasIndex("FilterId");

                b.ToTable("offer_sources", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.OwnerCv", b =>
            {
                b.Property<int>("Id")
                    .HasColumnType("integer")
                    .HasColumnName("id");

                b.Property<byte[]>("Content")
                    .IsRequired()
                    .HasColumnType("bytea")
                    .HasColumnName("content");

                b.Property<string>("ContentType")
                    .IsRequired()
                    .HasMaxLength(10)
                    .HasColumnType("character varying(10)")
                    .HasColumnName("content_type");

                b.Property<string>("ExtractedText")
                    .IsRequired()
                    .HasColumnType("text")
                    .HasColumnName("extracted_text");

                b.Property<string>("FileName")
                    .IsRequired()
                    .HasColumnType("text")
                    .HasColumnName("file_name");

                b.Property<string>("Sha256")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character(64)")
                    .HasColumnName("sha256")
                    .IsFixedLength();

                b.Property<long>("SizeBytes")
                    .HasColumnType("bigint")
                    .HasColumnName("size_bytes");

                b.Property<Guid>("UploadId")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid")
                    .HasColumnName("upload_id")
                    .HasDefaultValueSql("gen_random_uuid()");

                b.Property<DateTimeOffset>("UploadedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("uploaded_at");

                b.HasKey("Id");

                b.ToTable("owner_cv", null, t =>
                    {
                        t.HasCheckConstraint("CK_owner_cv_single_row", "id = 1");
                    });
            });

        modelBuilder.Entity("JobRadar.Core.Storage.OwnerMaterial", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("bigint")
                    .HasColumnName("id");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                b.Property<string>("Body")
                    .IsRequired()
                    .HasColumnType("text")
                    .HasColumnName("body");

                b.Property<string>("Kind")
                    .IsRequired()
                    .HasMaxLength(10)
                    .HasColumnType("character varying(10)")
                    .HasColumnName("kind");

                b.Property<string>("Title")
                    .IsRequired()
                    .HasMaxLength(200)
                    .HasColumnType("character varying(200)")
                    .HasColumnName("title");

                b.Property<DateTimeOffset>("UpdatedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("updated_at");

                b.HasKey("Id");

                b.ToTable("owner_material", null, t =>
                    {
                        t.HasCheckConstraint("CK_owner_material_kind", "kind IN ('Project', 'Note')");
                    });
            });

        modelBuilder.Entity("JobRadar.Core.Storage.OwnerProfile", b =>
            {
                b.Property<int>("Id")
                    .HasColumnType("integer")
                    .HasColumnName("id");

                b.Property<string>("HardFilters")
                    .IsRequired()
                    .ValueGeneratedOnAdd()
                    .HasColumnType("jsonb")
                    .HasColumnName("hard_filters")
                    .HasDefaultValueSql("'[]'::jsonb");

                b.Property<string>("Preferences")
                    .IsRequired()
                    .HasMaxLength(8000)
                    .HasColumnType("character varying(8000)")
                    .HasColumnName("preferences");

                b.Property<DateTimeOffset>("UpdatedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("updated_at");

                b.Property<string>("Version")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character(64)")
                    .HasColumnName("version")
                    .IsFixedLength();

                b.HasKey("Id");

                b.ToTable("owner_profile", null, t =>
                    {
                        t.HasCheckConstraint("CK_owner_profile_single_row", "id = 1");
                    });
            });

        modelBuilder.Entity("JobRadar.Core.Storage.PipelineScheduler", b =>
            {
                b.Property<int>("Id")
                    .HasColumnType("integer")
                    .HasColumnName("id");

                b.Property<DateTimeOffset?>("LastRunStartedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("last_run_started_at");

                b.Property<bool>("Paused")
                    .HasColumnType("boolean")
                    .HasColumnName("paused");

                b.Property<DateTimeOffset>("UpdatedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("updated_at");

                b.HasKey("Id");

                b.ToTable("pipeline_scheduler", null, t =>
                    {
                        t.HasCheckConstraint("CK_pipeline_scheduler_single_row", "id = 1");
                    });
            });

        modelBuilder.Entity("JobRadar.Core.Storage.ProfileEmbedding", b =>
            {
                b.Property<string>("ProfileVersion")
                    .HasMaxLength(64)
                    .HasColumnType("character(64)")
                    .HasColumnName("profile_version")
                    .IsFixedLength();

                b.Property<string>("Model")
                    .HasColumnType("text")
                    .HasColumnName("model");

                b.Property<DateTimeOffset>("EmbeddedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("embedded_at");

                b.Property<Vector>("Embedding")
                    .IsRequired()
                    .HasColumnType("vector")
                    .HasColumnName("embedding");

                b.Property<string>("TextHash")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character(64)")
                    .HasColumnName("text_hash")
                    .IsFixedLength();

                b.HasKey("ProfileVersion", "Model");

                b.ToTable("profile_embeddings", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.RawOffer", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("bigint")
                    .HasColumnName("id");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                b.Property<string>("ContentHash")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character(64)")
                    .HasColumnName("content_hash")
                    .IsFixedLength();

                b.Property<string>("ExternalId")
                    .IsRequired()
                    .HasMaxLength(200)
                    .HasColumnType("character varying(200)")
                    .HasColumnName("external_id");

                b.Property<DateTimeOffset>("FetchedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("fetched_at");

                b.Property<DateTimeOffset?>("NotFullyReadSince")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("not_fully_read_since");

                b.Property<string>("Payload")
                    .IsRequired()
                    .HasColumnType("text")
                    .HasColumnName("payload");

                b.Property<string>("Source")
                    .IsRequired()
                    .HasMaxLength(100)
                    .HasColumnType("character varying(100)")
                    .HasColumnName("source");

                b.HasKey("Id");

                b.HasIndex("Source", "ExternalId")
                    .IsUnique();

                b.ToTable("raw_offers", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.SalaryRange", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("bigint")
                    .HasColumnName("id");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                b.Property<string>("ContractType")
                    .IsRequired()
                    .HasMaxLength(50)
                    .HasColumnType("character varying(50)")
                    .HasColumnName("contract_type");

                b.Property<string>("Currency")
                    .IsRequired()
                    .HasMaxLength(3)
                    .HasColumnType("character(3)")
                    .HasColumnName("currency")
                    .IsFixedLength();

                b.Property<decimal?>("Max")
                    .HasColumnType("numeric")
                    .HasColumnName("max");

                b.Property<decimal>("Min")
                    .HasColumnType("numeric")
                    .HasColumnName("min");

                b.Property<long>("OfferId")
                    .HasColumnType("bigint")
                    .HasColumnName("offer_id");

                b.Property<string>("Period")
                    .IsRequired()
                    .HasMaxLength(10)
                    .HasColumnType("character varying(10)")
                    .HasColumnName("period");

                b.Property<int>("Position")
                    .HasColumnType("integer")
                    .HasColumnName("position");

                b.HasKey("Id");

                b.HasIndex("OfferId", "Position")
                    .IsUnique();

                b.ToTable("offer_salary_ranges", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.SourceFilter", b =>
            {
                b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("bigint")
                    .HasColumnName("id");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                b.Property<DateTimeOffset>("CreatedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("created_at");

                b.Property<string>("Criteria")
                    .IsRequired()
                    .HasColumnType("jsonb")
                    .HasColumnName("criteria");

                b.Property<string>("Name")
                    .IsRequired()
                    .HasMaxLength(100)
                    .HasColumnType("character varying(100)")
                    .HasColumnName("name");

                b.Property<string>("Sentence")
                    .IsRequired()
                    .HasColumnType("text")
                    .HasColumnName("sentence");

                b.Property<DateTimeOffset>("UpdatedAt")
                    .HasColumnType("timestamp with time zone")
                    .HasColumnName("updated_at");

                b.HasKey("Id");

                b.ToTable("source_filters", (string?)null);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.CvVersion", b =>
            {
                b.HasOne("JobRadar.Core.Storage.Offer", null)
                    .WithMany()
                    .HasForeignKey("OfferId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();
            });

        modelBuilder.Entity("JobRadar.Core.Storage.DigestFeedback", b =>
            {
                b.HasOne("JobRadar.Core.Storage.DigestItem", null)
                    .WithOne()
                    .HasForeignKey("JobRadar.Core.Storage.DigestFeedback", "DigestItemId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();
            });

        modelBuilder.Entity("JobRadar.Core.Storage.DigestItem", b =>
            {
                b.HasOne("JobRadar.Core.Storage.Digest", null)
                    .WithMany("Items")
                    .HasForeignKey("DigestId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.HasOne("JobRadar.Core.Storage.Offer", null)
                    .WithMany()
                    .HasForeignKey("OfferId")
                    .OnDelete(DeleteBehavior.Restrict)
                    .IsRequired();
            });

        modelBuilder.Entity("JobRadar.Core.Storage.Offer", b =>
            {
                b.HasOne("JobRadar.Core.Storage.RawOffer", null)
                    .WithOne()
                    .HasForeignKey("JobRadar.Core.Storage.Offer", "RawOfferId")
                    .OnDelete(DeleteBehavior.Restrict)
                    .IsRequired();
            });

        modelBuilder.Entity("JobRadar.Core.Storage.OfferCriteriaCheck", b =>
            {
                b.HasOne("JobRadar.Core.Storage.RawOffer", null)
                    .WithOne()
                    .HasForeignKey("JobRadar.Core.Storage.OfferCriteriaCheck", "RawOfferId")
                    .OnDelete(DeleteBehavior.Restrict)
                    .IsRequired();
            });

        modelBuilder.Entity("JobRadar.Core.Storage.OfferEmbedding", b =>
            {
                b.HasOne("JobRadar.Core.Storage.Offer", null)
                    .WithOne()
                    .HasForeignKey("JobRadar.Core.Storage.OfferEmbedding", "OfferId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();
            });

        modelBuilder.Entity("JobRadar.Core.Storage.OfferExtraction", b =>
            {
                b.HasOne("JobRadar.Core.Storage.RawOffer", null)
                    .WithOne()
                    .HasForeignKey("JobRadar.Core.Storage.OfferExtraction", "RawOfferId")
                    .OnDelete(DeleteBehavior.Restrict)
                    .IsRequired();
            });

        modelBuilder.Entity("JobRadar.Core.Storage.OfferScore", b =>
            {
                b.HasOne("JobRadar.Core.Storage.Offer", null)
                    .WithMany()
                    .HasForeignKey("OfferId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();
            });

        modelBuilder.Entity("JobRadar.Core.Storage.OfferSource", b =>
            {
                b.HasOne("JobRadar.Core.Storage.SourceFilter", null)
                    .WithMany()
                    .HasForeignKey("FilterId")
                    .OnDelete(DeleteBehavior.Restrict);
            });

        modelBuilder.Entity("JobRadar.Core.Storage.SalaryRange", b =>
            {
                b.HasOne("JobRadar.Core.Storage.Offer", null)
                    .WithMany("SalaryRanges")
                    .HasForeignKey("OfferId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();
            });

        modelBuilder.Entity("JobRadar.Core.Storage.Digest", b =>
            {
                b.Navigation("Items");
            });

        modelBuilder.Entity("JobRadar.Core.Storage.Offer", b =>
            {
                b.Navigation("SalaryRanges");
            });
    }
}
