using System.Net;
using System.Security.Cryptography.X509Certificates;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using Microsoft.Extensions.Time.Testing;
using Reasons = JobRadar.Core.Ingestion.SourceFetchFailedException.Reasons;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>
/// The shared source fetcher against a loopback server: a strict resolver decides what each synthetic host "is", a
/// recording connector routes the vetted endpoint to the listener, and the fetcher's own vetting decides what is reached.
/// The test that sets HttpClient.DefaultProxy runs outside parallel collections.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed class PublicSourceFetcherTests
{
    private const string UserAgent = "JobRadarTest/1.0 (+https://example.test/bot)";
    private const string FeedHost = "feed.jobs.test";
    private const string FeedAddress = "93.184.216.34";
    private const string OtherHost = "mirror.jobs.test";
    private const string OtherAddress = "151.101.1.69";
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The URLs every policy case refuses, shared by the initial-URL, redirect and pagination tests: the URL (with
    /// {port} for the server's port), the reason, and whether the refusal comes before any lookup.
    /// </summary>
    public static TheoryData<string, string, bool> RefusedUrls => new()
    {
        { "http://loopback.jobs.test:{port}/feed", Reasons.NonPublic, false },
        { "http://private.jobs.test:{port}/feed", Reasons.NonPublic, false },
        { "http://mixed.jobs.test:{port}/feed", Reasons.NonPublic, false },
        { "http://127.0.0.1:{port}/feed", Reasons.NonPublic, true },
        { "http://10.0.0.8:{port}/feed", Reasons.NonPublic, true },
        { "http://[::1]:{port}/feed", Reasons.NonPublic, true },
        { "ftp://feed.jobs.test/feed", Reasons.BadScheme, true },
        { "file:///etc/hosts", Reasons.BadScheme, true },
        { "http://reader:example@feed.jobs.test:{port}/feed", Reasons.Credentials, true },
    };

    public static TheoryData<string, string> NonPublicAnswers => new()
    {
        { "loopback", "127.0.0.1" },
        { "loopback-v6", "::1" },
        { "rfc1918-10", "10.1.2.3" },
        { "rfc1918-172", "172.16.5.4" },
        { "rfc1918-192", "192.168.1.20" },
        { "link-local", "169.254.169.254" },
        { "ula", "fd12:3456:789a::1" },
        { "multicast", "224.0.0.251" },
        { "documentation", "192.0.2.10" },
        { "documentation-v6", "3fff:123::1" },
        { "mapped-loopback", "::ffff:127.0.0.1" },
        { "unspecified", "0.0.0.0" },
        { "mixed", $"{FeedAddress},10.0.0.1" },
    };

    [Fact]
    public async Task APublicHttpUrlIsFetchedWithTheUserAgentThroughOneLookupAndOneConnectionToTheVettedAddress()
    {
        await using var server = new LoopbackHttpServer(_ => ServedResponse.Ok("feed body"));
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        var connector = new RecordingConnector();
        using var fetcher = Fetcher(resolver, connector, TimeProvider.System);

        var body = await fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/feed?page=1"), CancellationToken.None);

        Assert.Equal("feed body", body);
        var request = Assert.Single(server.Requests);
        Assert.Equal(UserAgent, request.UserAgent);
        Assert.Equal("/feed?page=1", request.Target);
        Assert.Equal(1, resolver.LookupsOf(FeedHost));
        var call = Assert.Single(connector.Calls);
        Assert.Equal(new IPEndPoint(IPAddress.Parse(FeedAddress), server.Port), call);
    }

    [Fact]
    public async Task APublicHttpsUrlIsFetchedWithTheUserAgentThroughOneLookupAndOneConnectionToTheVettedAddress()
    {
        using var certificate = LoopbackHttpServer.SelfSignedCertificate(FeedHost);
        await using var server = new LoopbackHttpServer(_ => ServedResponse.Ok("secure feed body"), certificate);
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        var connector = new RecordingConnector();
        using var fetcher = new PublicSourceFetcher(
            Settings("tls-source", rateLimit: 60_000), resolver, TimeProvider.System, null, connector, null,
            (_, presented, _, _) => presented is not null && X509CertificateLoader.LoadCertificate(presented.GetRawCertData()).Thumbprint == certificate.Thumbprint);

        var body = await fetcher.FetchAsync(new Uri($"https://{FeedHost}:{server.Port}/feed"), CancellationToken.None);

        Assert.Equal("secure feed body", body);
        Assert.Equal(UserAgent, Assert.Single(server.Requests).UserAgent);
        Assert.Equal(1, resolver.LookupsOf(FeedHost));
        Assert.Equal(new IPEndPoint(IPAddress.Parse(FeedAddress), server.Port), Assert.Single(connector.Calls));
    }

    [Fact]
    public async Task ACrossHostRedirectIsFollowedPacedAndReVettedWithASecondConnectionToTheNewVettedAddress()
    {
        var clock = new FakeTimeProvider();
        var port = 0;
        await using var server = new LoopbackHttpServer(
            r => r.Path == "/start" ? ServedResponse.Redirect($"http://{OtherHost}:{port}/final") : ServedResponse.Ok("final body"),
            clock: clock);
        port = server.Port;
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress).Map(OtherHost, OtherAddress);
        var connector = new RecordingConnector();
        using var fetcher = Fetcher(resolver, connector, clock, rateLimit: 10);

        var body = await Paced(fetcher.FetchAsync(new Uri($"http://{FeedHost}:{port}/start"), CancellationToken.None), server, clock, TimeSpan.FromSeconds(6), 2);

        Assert.Equal("final body", body);
        Assert.Equal(["/start", "/final"], server.Requests.Select(r => r.Path));
        Assert.All(server.Requests, r => Assert.Equal(UserAgent, r.UserAgent));
        Assert.True(server.Requests[1].At - server.Requests[0].At >= TimeSpan.FromSeconds(6));
        Assert.Equal(1, resolver.LookupsOf(FeedHost));
        Assert.Equal(1, resolver.LookupsOf(OtherHost));
        Assert.Equal(
            [new IPEndPoint(IPAddress.Parse(FeedAddress), port), new IPEndPoint(IPAddress.Parse(OtherAddress), port)],
            connector.Calls);
    }

    [Fact]
    public async Task ASameHostRedirectIsFollowedPacedAndReVettedWhileReusingTheVettedConnection()
    {
        var clock = new FakeTimeProvider();
        await using var server = new LoopbackHttpServer(
            r => r.Path == "/start" ? ServedResponse.Redirect("/final") : ServedResponse.Ok("final body"),
            clock: clock);
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        var connector = new RecordingConnector();
        using var fetcher = Fetcher(resolver, connector, clock, rateLimit: 10);

        var body = await Paced(fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/start"), CancellationToken.None), server, clock, TimeSpan.FromSeconds(6), 2);

        Assert.Equal("final body", body);
        Assert.Equal(["/start", "/final"], server.Requests.Select(r => r.Path));
        Assert.All(server.Requests, r => Assert.Equal(UserAgent, r.UserAgent));
        Assert.True(server.Requests[1].At - server.Requests[0].At >= TimeSpan.FromSeconds(6));
        Assert.Equal(2, resolver.LookupsOf(FeedHost));
        Assert.Single(connector.Calls);
        Assert.Equal(1, server.Connections);
    }

    [Theory]
    [MemberData(nameof(NonPublicAnswers))]
    public async Task AHostResolvingToANonPublicAddressIsRefusedBeforeAnyConnection(string label, string addresses)
    {
        await using var server = new LoopbackHttpServer(_ => ServedResponse.Ok("must not be read"));
        var host = $"{label}.jobs.test";
        var resolver = new StrictHostResolver().Map(host, addresses.Split(','));
        var connector = new RecordingConnector();
        using var fetcher = Fetcher(resolver, connector, TimeProvider.System);

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(
            () => fetcher.FetchAsync(new Uri($"http://{host}:{server.Port}/feed"), CancellationToken.None));

        Assert.Equal(Reasons.NonPublic, failure.Reason);
        Assert.Empty(connector.Calls);
        Assert.Empty(server.Requests);
        AssertContentFree(failure, host, label, "must not be read", "/feed");
        Assert.All(addresses.Split(','), a => Assert.DoesNotContain(a, failure.Message, StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(RefusedUrls))]
    public async Task AnInitialUrlOutsideThePolicyIsRefusedWithItsReasonAndNeverConnected(string url, string reason, bool beforeLookup)
    {
        await using var server = new LoopbackHttpServer(_ => ServedResponse.Ok("must not be read"));
        var resolver = PolicyResolver();
        var connector = new RecordingConnector();
        using var fetcher = Fetcher(resolver, connector, TimeProvider.System);

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(
            () => fetcher.FetchAsync(new Uri(url.Replace("{port}", server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)), CancellationToken.None));

        Assert.Equal(reason, failure.Reason);
        Assert.Empty(connector.Calls);
        Assert.Empty(server.Requests);
        if (beforeLookup)
        {
            Assert.Empty(resolver.Lookups);
        }

        AssertContentFree(failure, "jobs.test", "reader", "example", "/feed", "must not be read");
    }

    [Theory]
    [MemberData(nameof(RefusedUrls))]
    public async Task ARedirectOutsideThePolicyIsRefusedWithItsReasonBeforeConnectingToTheTarget(string url, string reason, bool beforeLookup)
    {
        var port = 0;
        await using var server = new LoopbackHttpServer(r => r.Path == "/start"
            ? ServedResponse.Redirect(url.Replace("{port}", port.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal))
            : ServedResponse.Ok("must not be read"));
        port = server.Port;
        var resolver = PolicyResolver();
        var connector = new RecordingConnector();
        using var fetcher = Fetcher(resolver, connector, TimeProvider.System);

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(
            () => fetcher.FetchAsync(new Uri($"http://{FeedHost}:{port}/start"), CancellationToken.None));

        Assert.Equal(reason, failure.Reason);
        Assert.Equal(new IPEndPoint(IPAddress.Parse(FeedAddress), port), Assert.Single(connector.Calls));
        Assert.Equal("/start", Assert.Single(server.Requests).Path);
        Assert.Equal([FeedHost], beforeLookup ? resolver.Lookups : resolver.Lookups.Take(1));
        AssertContentFree(failure, "jobs.test", "reader", "example", "/feed", "must not be read");
    }

    [Theory]
    [MemberData(nameof(RefusedUrls))]
    public async Task ANextPageUrlOutsideThePolicyIsRefusedWithTheSameReasonAfterAGoodFirstPage(string url, string reason, bool beforeLookup)
    {
        await using var server = new LoopbackHttpServer(r => r.Path == "/page1" ? ServedResponse.Ok("page one") : ServedResponse.Ok("must not be read"));
        var resolver = PolicyResolver();
        var connector = new RecordingConnector();
        using var fetcher = Fetcher(resolver, connector, TimeProvider.System);
        Assert.Equal("page one", await fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/page1"), CancellationToken.None));

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(
            () => fetcher.FetchAsync(new Uri(url.Replace("{port}", server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)), CancellationToken.None));

        Assert.Equal(reason, failure.Reason);
        Assert.Single(connector.Calls);
        Assert.Equal("/page1", Assert.Single(server.Requests).Path);
        Assert.Equal([FeedHost], beforeLookup ? resolver.Lookups : resolver.Lookups.Take(1));
        AssertContentFree(failure, "jobs.test", "reader", "example", "/feed", "must not be read");
    }

    [Fact]
    public async Task AnAcceptedRequestGoesDirectEvenWhenADefaultProxyIsConfigured()
    {
        await using var server = new LoopbackHttpServer(_ => ServedResponse.Ok("direct body"));
        using var proxy = new RecordingTcpProxy();
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        var connector = new RecordingConnector();
        var previous = HttpClient.DefaultProxy;
        // Only requests to this server's port would go to the proxy, so other traffic in the process is unaffected.
        HttpClient.DefaultProxy = new OnlyPortProxy(proxy.Address, server.Port);
        try
        {
            using var fetcher = Fetcher(resolver, connector, TimeProvider.System);

            var body = await fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/feed"), CancellationToken.None);

            Assert.Equal("direct body", body);
        }
        finally
        {
            HttpClient.DefaultProxy = previous;
        }

        Assert.Equal(0, proxy.Connections);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task SuccessivePagesAndRedirectHopsOfOneSourceStartNoSoonerThanItsSpacing()
    {
        var clock = new FakeTimeProvider();
        await using var server = new LoopbackHttpServer(
            r => r.Path == "/page2" ? ServedResponse.Redirect("/page2-moved") : ServedResponse.Ok($"body of {r.Path}"),
            clock: clock);
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        using var fetcher = Fetcher(resolver, new RecordingConnector(), clock, rateLimit: 4);
        var spacing = TimeSpan.FromSeconds(15);

        var first = await fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/page1"), CancellationToken.None);
        var second = fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/page2"), CancellationToken.None);
        await AssertStaysAt(server, 1, second);
        clock.Advance(spacing - TimeSpan.FromTicks(1));
        await AssertStaysAt(server, 1, second);
        clock.Advance(TimeSpan.FromTicks(1));
        await WaitForRequests(server, 2);
        await AssertStaysAt(server, 2, second);
        clock.Advance(spacing);
        var secondBody = await second.WaitAsync(WaitLimit);

        Assert.Equal("body of /page1", first);
        Assert.Equal("body of /page2-moved", secondBody);
        var starts = server.Requests.Select(r => r.At).ToList();
        Assert.Equal(3, starts.Count);
        Assert.True(starts[1] - starts[0] >= spacing);
        Assert.True(starts[2] - starts[1] >= spacing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowFirstLookupDoesNotConsumeTheSpacingBeforeTheNextPageOrRedirect(bool redirect)
    {
        var clock = new FakeTimeProvider();
        var spacing = TimeSpan.FromSeconds(15);
        var lookupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackHttpServer(r => redirect && r.Path == "/first"
            ? ServedResponse.Redirect("/next") : ServedResponse.Ok(r.Path), clock: clock);
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress).HoldFirstLookup(lookupGate.Task);
        using var cancel = new CancellationTokenSource(WaitLimit);
        using var fetcher = Fetcher(resolver, new RecordingConnector(), clock, rateLimit: 4,
            limits: new SourceFetchLimits(TimeSpan.FromSeconds(20), 5));

        var first = fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/first"), cancel.Token);
        Assert.Single(resolver.Lookups);
        clock.Advance(spacing);
        lookupGate.SetResult();
        await WaitForRequests(server, 1);
        if (!redirect)
        {
            Assert.Equal("/first", await first.WaitAsync(WaitLimit));
        }

        var next = redirect ? first : fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/next"), cancel.Token);
        clock.Advance(spacing - TimeSpan.FromTicks(1));
        await AssertStaysAt(server, 1, next);
        clock.Advance(TimeSpan.FromTicks(1));

        Assert.Equal("/next", await next.WaitAsync(WaitLimit));
        Assert.Equal(spacing, server.Requests[1].At - server.Requests[0].At);
    }

    [Fact]
    public async Task AnotherSourcesFetcherIsNotDelayedByTheFirstSourcesSpacing()
    {
        var clock = new FakeTimeProvider();
        await using var server = new LoopbackHttpServer(r => ServedResponse.Ok($"body of {r.Path}"), clock: clock);
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        using var alpha = new PublicSourceFetcher(Settings("alpha", 1), resolver, clock, connector: new RecordingConnector());
        using var beta = new PublicSourceFetcher(Settings("beta", 1), resolver, clock, connector: new RecordingConnector());

        await alpha.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/alpha"), CancellationToken.None);
        var betaBody = await beta.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/beta"), CancellationToken.None).WaitAsync(WaitLimit);

        Assert.Equal("body of /beta", betaBody);
        Assert.Equal(2, server.Requests.Count);
    }

    [Theory]
    [InlineData(ServeMode.NeverAnswer)]
    [InlineData(ServeMode.StallBody)]
    public async Task AServerThatStallsFailsWithTimeoutOnlyAfterTheInjectedTimeout(ServeMode mode)
    {
        var clock = new FakeTimeProvider();
        await using var server = new LoopbackHttpServer(_ => new ServedResponse(200, "partial body", Mode: mode), clock: clock);
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        using var fetcher = Fetcher(resolver, new RecordingConnector(), clock, limits: new SourceFetchLimits(TimeSpan.FromSeconds(2), 5));

        var fetch = fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/slow?q=x"), CancellationToken.None);
        await WaitForRequests(server, 1);
        await AssertStaysAt(server, 1, fetch);
        clock.Advance(TimeSpan.FromSeconds(2) - TimeSpan.FromTicks(1));
        await AssertStaysAt(server, 1, fetch);
        clock.Advance(TimeSpan.FromTicks(1));

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(() => fetch.WaitAsync(WaitLimit));
        Assert.Equal(Reasons.Timeout, failure.Reason);
        AssertContentFree(failure, FeedHost, "/slow", "partial body", UserAgent);
    }

    [Fact]
    public async Task ABodyWithoutContentLengthThatPassesTheCapFailsWithResponseTooLargeWithoutWaitingForItsEnd()
    {
        var clock = new FakeTimeProvider();
        var body = $"oversized body {new string('x', 2_000)}";
        await using var server = new LoopbackHttpServer(_ => new ServedResponse(200, body, Mode: ServeMode.ChunkedThenStall), clock: clock);
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        using var fetcher = Fetcher(resolver, new RecordingConnector(), clock, limits: new SourceFetchLimits(TimeSpan.FromSeconds(2), 5, 1_024));

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(
            () => fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/big"), CancellationToken.None).WaitAsync(WaitLimit));

        Assert.Equal(Reasons.ResponseTooLarge, failure.Reason);
        Assert.Null(failure.Status);
        AssertContentFree(failure, FeedHost, "/big", "oversized body", UserAgent);
    }

    [Fact]
    public async Task AContentLengthAboveTheCapFailsWithResponseTooLargeRightAfterTheHeaders()
    {
        var clock = new FakeTimeProvider();
        await using var server = new LoopbackHttpServer(_ => new ServedResponse(200, "announced body", Mode: ServeMode.AnnounceLargeThenStall), clock: clock);
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        using var fetcher = Fetcher(resolver, new RecordingConnector(), clock, limits: new SourceFetchLimits(TimeSpan.FromSeconds(2), 5, 1_024));

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(
            () => fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/announced"), CancellationToken.None).WaitAsync(WaitLimit));

        Assert.Equal(Reasons.ResponseTooLarge, failure.Reason);
        Assert.Null(failure.Status);
        AssertContentFree(failure, FeedHost, "/announced", "announced body", UserAgent);
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(1_024)]
    public async Task ABodyUnderOrExactlyAtTheCapIsReturnedUnchanged(int size)
    {
        var body = "zażółć " + new string('b', size - 11);
        Assert.Equal(size, System.Text.Encoding.UTF8.GetByteCount(body));
        await using var server = new LoopbackHttpServer(_ => ServedResponse.Ok(body));
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        using var fetcher = Fetcher(resolver, new RecordingConnector(), TimeProvider.System, limits: new SourceFetchLimits(TimeSpan.FromSeconds(30), 5, 1_024));

        var fetched = await fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/feed"), CancellationToken.None);

        Assert.Equal(body, fetched);
    }

    [Fact]
    public async Task AnUnsupportedResponseCharsetFailsWithTransportWithoutExposingTheHeaderOrBody()
    {
        var charset = $"unknown-encoding-{Guid.NewGuid():N}";
        const string body = "synthetic undecodable feed body";
        await using var server = new LoopbackHttpServer(_ => new ServedResponse(200, body, Charset: charset));
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        using var fetcher = Fetcher(resolver, new RecordingConnector(), TimeProvider.System);

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(
            () => fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/encoding"), CancellationToken.None));

        Assert.Equal(Reasons.Transport, failure.Reason);
        AssertContentFree(failure, FeedHost, charset, body);
    }

    [Fact]
    public async Task AnEndlessRedirectChainFailsWithRedirectLimitAfterTheInjectedCap()
    {
        await using var server = new LoopbackHttpServer(r => ServedResponse.Redirect($"{r.Path}x"));
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        using var fetcher = Fetcher(resolver, new RecordingConnector(), TimeProvider.System, limits: new SourceFetchLimits(TimeSpan.FromSeconds(30), 2));

        // A distinctive path: a short one like "/r" also matches the checkout path in the failure's stack trace.
        var start = $"/hop{Guid.NewGuid():N}";

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(
            () => fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}{start}"), CancellationToken.None));

        Assert.Equal(Reasons.RedirectLimit, failure.Reason);
        Assert.Equal([start, $"{start}x", $"{start}xx"], server.Requests.Select(r => r.Path));
        AssertContentFree(failure, FeedHost, start, UserAgent);
    }

    [Fact]
    public async Task ARedirectAtTheCapIsRefusedWithoutWaitingForItsStalledBody()
    {
        await using var server = new LoopbackHttpServer(_ => new ServedResponse(302, "partial redirect body", "/next", ServeMode.StallBody));
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        using var fetcher = Fetcher(resolver, new RecordingConnector(), TimeProvider.System,
            limits: new SourceFetchLimits(TimeSpan.FromSeconds(2), 0));

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(
            () => fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/feed"), CancellationToken.None));

        Assert.Equal(Reasons.RedirectLimit, failure.Reason);
        Assert.Single(server.Requests);
        AssertContentFree(failure, FeedHost, "partial redirect body");
    }

    [Fact]
    public async Task ARefusedConnectionFailsWithTransport()
    {
        // Reserve a port without listening, so another parallel process cannot start serving it.
        using var reserved = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var closedPort = Assert.IsType<IPEndPoint>(reserved.LocalEndPoint).Port;
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        using var fetcher = Fetcher(resolver, new RecordingConnector(), TimeProvider.System);

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(
            () => fetcher.FetchAsync(new Uri($"http://{FeedHost}:{closedPort}/feed"), CancellationToken.None));

        Assert.Equal(Reasons.Transport, failure.Reason);
        AssertContentFree(failure, FeedHost, "/feed", FeedAddress);
    }

    [Fact]
    public async Task AFailingLookupFailsWithTransportBeforeAnyConnection()
    {
        var connector = new RecordingConnector();
        using var fetcher = Fetcher(new StrictHostResolver(), connector, TimeProvider.System);

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(
            () => fetcher.FetchAsync(new Uri("http://unknown.jobs.test/feed"), CancellationToken.None));

        Assert.Equal(Reasons.Transport, failure.Reason);
        Assert.Empty(connector.Calls);
        AssertContentFree(failure, "unknown.jobs.test", "/feed");
    }

    [Theory]
    [InlineData(404)]
    [InlineData(503)]
    public async Task ANonSuccessStatusFailsWithHttpStatusAndItsNumberButNeverTheBody(int status)
    {
        var canary = TelemetryCanary.Create();
        await using var server = new LoopbackHttpServer(_ => new ServedResponse(status, $"error page {canary.Value}"));
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        using var fetcher = Fetcher(resolver, new RecordingConnector(), TimeProvider.System);

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(
            () => fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/feed"), CancellationToken.None));

        Assert.Equal(Reasons.HttpStatus, failure.Reason);
        Assert.Equal(status, failure.Status);
        AssertContentFree(failure, canary.Value, "error page", FeedHost, "/feed");
    }

    [Fact]
    public async Task CallerCancellationPropagatesUnchanged()
    {
        await using var server = new LoopbackHttpServer(_ => new ServedResponse(200, string.Empty, Mode: ServeMode.NeverAnswer));
        var resolver = new StrictHostResolver().Map(FeedHost, FeedAddress);
        using var fetcher = Fetcher(resolver, new RecordingConnector(), TimeProvider.System);
        using var cancel = new CancellationTokenSource();

        var fetch = fetcher.FetchAsync(new Uri($"http://{FeedHost}:{server.Port}/feed"), cancel.Token);
        await WaitForRequests(server, 1);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch.WaitAsync(WaitLimit));
    }

    private static OfferSourceSettings Settings(string name, int rateLimit) =>
        new(name, "Feed", UserAgent, rateLimit, TimeSpan.FromHours(24), null);

    private static PublicSourceFetcher Fetcher(
        StrictHostResolver resolver, RecordingConnector connector, TimeProvider time, int rateLimit = 60_000, SourceFetchLimits? limits = null) =>
        new(Settings("synthetic-source", rateLimit), resolver, time, connector: connector, limits: limits);

    /// <summary>The good feed host plus the hosts the refused-URL cases name.</summary>
    private static StrictHostResolver PolicyResolver() => new StrictHostResolver()
        .Map(FeedHost, FeedAddress)
        .Map("loopback.jobs.test", "127.0.0.1")
        .Map("private.jobs.test", "192.168.10.10")
        .Map("mixed.jobs.test", OtherAddress, "10.0.0.1");

    /// <summary>
    /// Lets a paced fetch of <paramref name="requests"/> hops proceed: after each hop reaches the server, proves the
    /// next does not start before the clock moves, then advances it by <paramref name="spacing"/>.
    /// </summary>
    private static async Task<string> Paced(Task<string> fetch, LoopbackHttpServer server, FakeTimeProvider clock, TimeSpan spacing, int requests)
    {
        for (var seen = 1; seen < requests; seen++)
        {
            await WaitForRequests(server, seen);
            await AssertStaysAt(server, seen, fetch);
            clock.Advance(spacing);
        }

        return await fetch.WaitAsync(WaitLimit);
    }

    private static async Task AssertStaysAt(LoopbackHttpServer server, int count, Task pending)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(150));
        Assert.Equal(count, server.Requests.Count);
        Assert.False(pending.IsCompleted, "the fetch finished before the clock moved");
    }

    private static async Task WaitForRequests(LoopbackHttpServer server, int count)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (server.Requests.Count < count)
        {
            Assert.True(DateTime.UtcNow < deadline, $"the server never got request {count}");
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    private static void AssertContentFree(SourceFetchFailedException failure, params string[] content)
    {
        Assert.Null(failure.InnerException);
        Assert.Empty(failure.Data);
        foreach (var text in content)
        {
            Assert.DoesNotContain(text, failure.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(text, failure.ToString(), StringComparison.Ordinal);
        }
    }
}
