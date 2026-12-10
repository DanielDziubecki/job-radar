using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace JobRadar.Core.Storage;

/// <summary>
/// Lets <c>dotnet ef migrations add</c> build the model without a running app. It never connects:
/// the connection string is a placeholder with no credentials.
/// </summary>
public sealed class OfferDbContextDesignTimeFactory : IDesignTimeDbContextFactory<OfferDbContext>
{
    /// <inheritdoc />
    public OfferDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<OfferDbContext>().UseNpgsql("Host=localhost;Database=jobradar").Options);
}
