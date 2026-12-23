using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using JobRadar.Worker.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>
/// An in-memory raw offer store with the same insert / update / unchanged rules as the real one, the not-fully-read
/// marker, in-place upgrades and one criteria check per row.
/// </summary>
public sealed class InMemoryRawOfferStore : IRawOfferStore
{
    private readonly ConcurrentDictionary<(string Source, string ExternalId), RawOffer> _rows = new();
    private readonly ConcurrentDictionary<long, OfferCriteriaCheck> _checks = new();
    private long _nextId;

    public IReadOnlyCollection<RawOffer> Rows => _rows.Values.ToArray();

    public IReadOnlyCollection<OfferCriteriaCheck> Checks => _checks.Values.ToArray();

    public Task<RawOfferSaveResult> SaveAsync(RawOffer offer, CancellationToken cancellationToken) =>
        Task.FromResult(Save(offer, keepMarker: false));

    public Task<StoredRawOffer?> FindAsync(string source, string externalId, CancellationToken cancellationToken) =>
        Task.FromResult(_rows.TryGetValue((source, externalId), out var row)
            ? new StoredRawOffer(row.Id, row.ContentHash, row.NotFullyReadSince is not null)
            : null);

    public Task<RawOfferSaveResult> SaveListingAsync(RawOffer offer, CancellationToken cancellationToken) =>
        Task.FromResult(Save(offer, keepMarker: true));

    public Task UpgradeAsync(long id, string payload, string contentHash, DateTimeOffset fetchedAt, CancellationToken cancellationToken)
    {
        var (key, row) = _rows.Single(p => p.Value.Id == id);
        _rows[key] = new RawOffer(row.Source, row.ExternalId, fetchedAt, payload, contentHash) { Id = id };
        return Task.CompletedTask;
    }

    public Task ClearMarkerAsync(long id, CancellationToken cancellationToken)
    {
        _rows.Values.Single(r => r.Id == id).NotFullyReadSince = null;
        return Task.CompletedTask;
    }

    public Task<CriteriaCheckOutcome?> FindCheckAsync(long id, string contentHash, CancellationToken cancellationToken) =>
        Task.FromResult(_checks.TryGetValue(id, out var check) && check.ContentHash == contentHash ? check.Outcome : (CriteriaCheckOutcome?)null);

    public Task SaveCheckAsync(OfferCriteriaCheck check, CancellationToken cancellationToken)
    {
        _checks[check.RawOfferId] = check;
        return Task.CompletedTask;
    }

    private RawOfferSaveResult Save(RawOffer offer, bool keepMarker)
    {
        var key = (offer.Source, offer.ExternalId);
        if (_rows.TryGetValue(key, out var existing))
        {
            offer.Id = existing.Id;
            if (existing.ContentHash == offer.ContentHash)
            {
                return RawOfferSaveResult.Unchanged;
            }

            if (keepMarker && existing.NotFullyReadSince is { } since)
            {
                offer.NotFullyReadSince = since;
            }

            _rows[key] = offer;
            return RawOfferSaveResult.Updated;
        }

        offer.Id = Interlocked.Increment(ref _nextId);
        _rows[key] = offer;
        return RawOfferSaveResult.Inserted;
    }
}

/// <summary>A feed fetch boundary that records requests and returns a canned body or failure.</summary>
internal sealed class FakeFeedFetcher(Func<Task<string>> response)
{
    public List<Uri> Requests { get; } = [];

    public Task<string> FetchAsync(OfferSourceSettings settings, Uri uri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Add(uri);
        return response();
    }
}

/// <summary>A synthetic No Fluff Jobs fetch boundary; requests to any other endpoint fail.</summary>
internal sealed class FakeNoFluffJobsFetcher(Func<Uri, Task<string>> respond)
{
    public List<Uri> Requests { get; } = [];

    public Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Assert.Equal("https://nofluffjobs.com/api/posting", uri.GetLeftPart(UriPartial.Path));
        Requests.Add(uri);
        return respond(uri);
    }
}

/// <summary>Records the adapter's requests and answers them only with synthetic responses.</summary>
internal sealed class RecordingPublicSourceFetcher(Func<Uri, string> response) : IPublicSourceFetcher
{
    public List<Uri> Requests { get; } = [];

    public Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Add(uri);
        return Task.FromResult(response(uri));
    }

    public void Dispose() { }
}

/// <summary>A source kind whose sources record the settings they got and yield canned offers.</summary>
public sealed class RecordingSourceFactory(string kind, Func<OfferSourceSettings, IReadOnlyList<SourceOffer>> offers) : IOfferSourceFactory
{
    public ConcurrentBag<OfferSourceSettings> Created { get; } = [];

    public ConcurrentBag<OfferSourceSettings> Fetched { get; } = [];

    public string Kind { get; } = kind;

    public IOfferSource Create(OfferSourceSettings settings)
    {
        Created.Add(settings);
        return new Source(settings, this, offers(settings));
    }

    private sealed class Source(OfferSourceSettings settings, RecordingSourceFactory owner, IReadOnlyList<SourceOffer> offers) : IOfferSource
    {
        public OfferSourceSettings Settings { get; } = settings;

        public async IAsyncEnumerable<SourceItem> FetchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            owner.Fetched.Add(Settings);
            foreach (var offer in offers)
            {
                await Task.Yield();
                yield return SourceItem.Fetched(offer);
            }
        }
    }
}

/// <summary>A source kind whose factory always throws, as a misconfigured or broken adapter would.</summary>
public sealed class ThrowingSourceFactory(string kind) : IOfferSourceFactory
{
    public string Kind { get; } = kind;

    public IOfferSource Create(OfferSourceSettings settings) =>
        throw new InvalidOperationException($"The source '{settings.Name}' could not be created.");
}

/// <summary>A temp directory deleted on dispose; each test gets its own.</summary>
public sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"jobradar-ingestion-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    /// <summary>Copies the synthetic fixture offers shipped with the tests into the directory.</summary>
    public TempDirectory WithSyntheticFixtures()
    {
        foreach (var file in Directory.GetFiles(System.IO.Path.Combine(AppContext.BaseDirectory, "Ingestion", "Fixtures"), "*.json"))
        {
            File.Copy(file, System.IO.Path.Combine(Path, System.IO.Path.GetFileName(file)));
        }

        return this;
    }

    public string Write(string fileName, string content)
    {
        var path = System.IO.Path.Combine(Path, fileName);
        File.WriteAllText(path, content);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(Path))
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}

public static class IngestionServices
{
    /// <summary>A private-data guard opened explicitly, as in Railway staging with <c>PrivateData:Enabled=true</c>.</summary>
    public static PrivateDataGuard OpenGuard() => Guard("staging", PrivateDataTestSettings.Open());

    /// <summary>A private-data guard closed as in Railway production.</summary>
    public static PrivateDataGuard ClosedGuard() => Guard("production", PrivateDataTestSettings.Open());

    private static PrivateDataGuard Guard(string railwayName, Dictionary<string, string?> settings)
    {
        var railway = new FixedEnvironmentVariables();
        railway.Set(PrivateDataGuard.EnvironmentNameVariable, railwayName);
        return new PrivateDataGuard(railway, new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), new NamedHostEnvironment("Production"));
    }

    /// <summary>
    /// The worker's ingestion registration over in-memory configuration under <c>Ingestion</c>, with the
    /// given store, extra source factories and logger provider. The private-data guard is open unless the test
    /// passes another one: fixture sources read only while it is open.
    /// </summary>
    public static ServiceProvider Build(
        IDictionary<string, string?> ingestionSettings,
        IRawOfferStore store,
        CollectingLoggerProvider? logs = null,
        PrivateDataGuard? guard = null,
        params IOfferSourceFactory[] factories) =>
        BuildCore(ingestionSettings, store, logs, guard, factories, validated: true);

    internal static ServiceProvider Build(
        IDictionary<string, string?> ingestionSettings,
        IRawOfferStore store,
        FakeNoFluffJobsFetcher fetcher,
        CollectingLoggerProvider? logs = null,
        PrivateDataGuard? guard = null) =>
        BuildCore(ingestionSettings, store, logs, guard, [], validated: true, fetcher);

    /// <summary>
    /// The same registration without options validation: <see cref="IngestionOptions"/> is bound and supplied
    /// through <see cref="Options.Create"/>, so adapter-behavior tests can use external source kinds that startup
    /// validation rejects. Validation tests use <see cref="Build"/>.
    /// </summary>
    public static ServiceProvider BuildUnvalidated(
        IDictionary<string, string?> ingestionSettings,
        IRawOfferStore store,
        CollectingLoggerProvider? logs = null,
        PrivateDataGuard? guard = null,
        params IOfferSourceFactory[] factories) =>
        BuildCore(ingestionSettings, store, logs, guard, factories, validated: false);

    /// <summary>The unvalidated registration, plus extra services (a fake criteria judge, keyed chat clients).</summary>
    public static ServiceProvider BuildUnvalidated(
        IDictionary<string, string?> ingestionSettings,
        IRawOfferStore store,
        Action<IServiceCollection> configure,
        params IOfferSourceFactory[] factories) =>
        BuildCore(ingestionSettings, store, null, null, factories, validated: false, configure: configure);

    private static ServiceProvider BuildCore(
        IDictionary<string, string?> ingestionSettings,
        IRawOfferStore store,
        CollectingLoggerProvider? logs,
        PrivateDataGuard? guard,
        IOfferSourceFactory[] factories,
        bool validated,
        FakeNoFluffJobsFetcher? fetcher = null,
        Action<IServiceCollection>? configure = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(ingestionSettings.Select(p => new KeyValuePair<string, string?>($"Ingestion:{p.Key}", p.Value)))
            .Build();
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            logging.ClearProviders().SetMinimumLevel(LogLevel.Trace);
            if (logs is not null)
            {
                logging.AddProvider(logs);
            }
        });
        services.AddSingleton(guard ?? OpenGuard());
        if (validated)
        {
            services.AddJobRadarIngestion(configuration);
            if (fetcher is not null)
            {
                // Keep one real adapter factory of this kind, driving it at the fetch boundary.
                services.Remove(services.Single(s => s.ImplementationType == typeof(NoFluffJobsOfferSourceFactory)));
                services.AddSingleton<IOfferSourceFactory>(new NoFluffJobsOfferSourceFactory(fetcher.FetchAsync));
            }
        }
        else
        {
            var options = new IngestionOptions();
            configuration.GetSection(IngestionOptions.SectionName).Bind(options);
            services.AddSingleton(Options.Create(options));
            services.AddSingleton(TimeProvider.System);
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IOfferSourceFactory, FixtureOfferSourceFactory>());
            services.AddSingleton<OfferSourceRegistry>();
            services.AddSingleton<IIngestionJob, IngestionJob>();
        }

        services.AddSingleton(store);
        foreach (var factory in factories)
        {
            services.AddSingleton(factory);
        }

        configure?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
