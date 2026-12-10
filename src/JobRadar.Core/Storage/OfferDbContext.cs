using System.Text;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Storage;

/// <summary>The offer tables: raw_offers, offers and offer_salary_ranges.</summary>
public sealed class OfferDbContext(DbContextOptions<OfferDbContext> options) : DbContext(options)
{
    /// <summary>Raw offers as fetched.</summary>
    public DbSet<RawOffer> RawOffers => Set<RawOffer>();

    /// <summary>Normalized offers.</summary>
    public DbSet<Offer> Offers => Set<Offer>();

    /// <summary>Salary ranges of normalized offers.</summary>
    public DbSet<SalaryRange> SalaryRanges => Set<SalaryRange>();

    /// <inheritdoc />
    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        NumberSalaryRanges();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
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

        modelBuilder.Entity<RawOffer>(raw =>
        {
            raw.ToTable("raw_offers");
            raw.HasKey(r => r.Id);
            raw.Property(r => r.Source).HasMaxLength(100);
            raw.Property(r => r.ExternalId).HasMaxLength(200);
            raw.Property(r => r.FetchedAt).HasColumnType("timestamp with time zone");
            raw.Property(r => r.Payload).HasColumnType("text");
            raw.Property(r => r.ContentHash).HasMaxLength(64).IsFixedLength();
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

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(ToSnakeCase(property.Name));
            }
        }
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
