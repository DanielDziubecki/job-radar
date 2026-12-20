using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Pgvector;

namespace JobRadar.Api.Tests.Storage;

/// <summary>
/// #115 AC6: VectorQueries.NearestOfferIdsAsync over the pgvector search column, with embeddings at known
/// cosine distances from the query vector. Rows are seeded out of distance order, so an id-ordered or
/// Euclidean-ordered query cannot produce the expected order.
/// </summary>
public sealed class VectorQueryTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string ModelA = "fake/embed-a";
    private const string ModelB = "fake/embed-b";
    private static readonly DateTimeOffset FetchedAt = new(2026, 12, 10, 6, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset EmbeddedAt = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALimitBelowTheEligibleCountReturnsTheNearestOffersFirst()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var seeded = await SeedAsync(connectionString);

        var nearest = await NearestAsync(connectionString, Unit(0), limit: 2);

        Assert.Equal([seeded.Nearest, seeded.Slight], nearest);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALimitAboveTheEligibleCountReturnsEveryEligibleRowAndNeverNullOrOtherModelRows()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var seeded = await SeedAsync(connectionString);

        var nearest = await NearestAsync(connectionString, Unit(0), limit: 100);

        // Cosine order, not id order (seed order) and not Euclidean order (which puts Orthogonal before Far).
        Assert.Equal([seeded.Nearest, seeded.Slight, seeded.Far, seeded.Orthogonal, seeded.Opposite], nearest);
        Assert.DoesNotContain(seeded.NullEmbedding, nearest);
        Assert.DoesNotContain(seeded.OtherModel, nearest);
    }

    private sealed record Seeded(long Nearest, long Slight, long Far, long Orthogonal, long Opposite, long NullEmbedding, long OtherModel);

    /// <summary>
    /// Seeds five fake/embed-a rows at strictly increasing positive cosine distance from Unit(0)
    /// (1-1/√1.01, 1-1/√1.25, 1-1/√5, 1, 1+1/√2), one fake/embed-a row whose 2-element vector leaves
    /// embedding NULL, and one fake/embed-b row at distance 0 — strictly closer than every eligible row.
    /// Ids ascend in seed order, the reverse of the distance order.
    /// </summary>
    private static async Task<Seeded> SeedAsync(string connectionString)
    {
        var opposite = await AddOfferWithEmbeddingAsync(connectionString, ModelA, Sum(Scaled(Unit(0), -1f), Unit(1)));
        var orthogonal = await AddOfferWithEmbeddingAsync(connectionString, ModelA, Unit(1));
        var far = await AddOfferWithEmbeddingAsync(connectionString, ModelA, Sum(Unit(0), Scaled(Unit(1), 2f)));
        var slight = await AddOfferWithEmbeddingAsync(connectionString, ModelA, Sum(Unit(0), Scaled(Unit(1), 0.5f)));
        var nearest = await AddOfferWithEmbeddingAsync(connectionString, ModelA, Sum(Unit(0), Scaled(Unit(1), 0.1f)));
        var nullEmbedding = await AddOfferWithEmbeddingAsync(connectionString, ModelA, [0.5f, 0.25f]);
        var otherModel = await AddOfferWithEmbeddingAsync(connectionString, ModelB, Unit(0));
        return new Seeded(nearest, slight, far, orthogonal, opposite, nullEmbedding, otherModel);
    }

    private static async Task<IReadOnlyList<long>> NearestAsync(string connectionString, float[] query, int limit)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await context.NearestOfferIdsAsync(ModelA, new Vector(query), limit);
    }

    private static float[] Unit(int axis)
    {
        var vector = new float[OfferEmbedding.SearchDimensions];
        vector[axis] = 1f;
        return vector;
    }

    private static float[] Scaled(float[] vector, float factor) => vector.Select(x => x * factor).ToArray();

    private static float[] Sum(float[] a, float[] b) => a.Zip(b, (x, y) => x + y).ToArray();

    /// <summary>Creates a raw offer, its normalized offer and an embedding row, through EF.</summary>
    private static async Task<long> AddOfferWithEmbeddingAsync(string connectionString, string model, float[] vector)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var raw = new RawOffer("fixture", $"ext-{Guid.NewGuid():N}", FetchedAt, "Made-up payload", new string('a', 64));
        context.RawOffers.Add(raw);
        await context.SaveChangesAsync();
        var offer = new Offer("Fictional Offer", $"https://example.test/{Guid.NewGuid():N}", raw.Id);
        context.Offers.Add(offer);
        await context.SaveChangesAsync();
        context.OfferEmbeddings.Add(new OfferEmbedding(offer.Id, model, new string('b', 64), vector, EmbeddedAt));
        await context.SaveChangesAsync();
        return offer.Id;
    }
}
