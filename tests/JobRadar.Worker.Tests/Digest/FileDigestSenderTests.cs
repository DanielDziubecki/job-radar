using System.Text;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Digest;
using JobRadar.Core.PrivateData;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Tests.Digest;

/// <summary>The file sink: writes digest-&lt;DigestId&gt;.html into the configured directory, never over an existing file.</summary>
public sealed class FileDigestSenderTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("jobradar-delivery-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task SendWritesTheHtmlBodyToDigestIdHtmlInTheConfiguredDirectoryAndReturnsItsPath()
    {
        var sender = Sender(_directory);
        var digest = Digest(42, "<html><body>digest forty-two</body></html>");

        var path = await sender.SendAsync(digest, CancellationToken.None);

        var expected = Path.Combine(_directory, "digest-42.html");
        Assert.Equal(expected, path);
        Assert.Equal(new UTF8Encoding(false).GetBytes("<html><body>digest forty-two</body></html>"), await File.ReadAllBytesAsync(expected));
        Assert.Equal([expected], Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task SendThrowsAndLeavesAnExistingDigestFileUnchangedWithNoTemporaryFileLeft()
    {
        var existing = Path.Combine(_directory, "digest-7.html");
        await File.WriteAllTextAsync(existing, "the first delivery");
        var sender = Sender(_directory);

        await Assert.ThrowsAnyAsync<IOException>(() => sender.SendAsync(Digest(7, "a second delivery"), CancellationToken.None));

        Assert.Equal("the first delivery", await File.ReadAllTextAsync(existing));
        Assert.Equal([existing], Directory.GetFiles(_directory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task OnUnixTheDeliveredDigestFileIsReadableAndWritableByItsOwnerOnly()
    {
        var sender = Sender(_directory);

        var path = await sender.SendAsync(Digest(9, "<html>private</html>"), CancellationToken.None);

        // The worker and CI run on Linux; Windows has no Unix file modes to check.
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    [Fact]
    public async Task SendDeliversIntoAConfiguredDirectoryWhosePathHasADotDotSegmentAfterANonexistentComponent()
    {
        var pickup = Directory.CreateDirectory(Path.Combine(_directory, "pickup")).FullName;
        var configured = Path.Combine(_directory, "missing", "..", "pickup");
        var sender = Sender(configured);

        var path = await sender.SendAsync(Digest(11, "<html>eleven</html>"), CancellationToken.None);

        Assert.Equal(Path.Combine(configured, "digest-11.html"), path);
        var delivered = Path.Combine(pickup, "digest-11.html");
        Assert.Equal(new UTF8Encoding(false).GetBytes("<html>eleven</html>"), await File.ReadAllBytesAsync(delivered));
        Assert.Equal([delivered], Directory.GetFiles(_directory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ConcurrentSendsOfOneDigestIdDeliverExactlyOnceWithTheWinnersBytesAndNoTemporaryFiles()
    {
        // The worker and CI run on Linux; the atomic no-replace publish is a Unix guarantee.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const int senders = 8;
        const int iterations = 100;
        for (var iteration = 0; iteration < iterations; iteration++)
        {
            var directory = Directory.CreateDirectory(Path.Combine(_directory, $"race-{iteration}")).FullName;
            using var barrier = new Barrier(senders);
            var bodies = Enumerable.Range(0, senders).Select(i => $"<html>sender {i} of iteration {iteration}</html>").ToArray();
            var sends = bodies.Select(body => Task.Factory.StartNew(
                () => SenderAlignedOn(barrier, directory).SendAsync(Digest(77, body), CancellationToken.None).GetAwaiter().GetResult(),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default)).ToArray();

            await Task.WhenAny(Task.WhenAll(sends), Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.All(sends, t => Assert.True(t.IsCompleted, "a sender did not finish in time"));

            var target = Path.Combine(directory, "digest-77.html");
            var winners = sends.Where(t => t.IsCompletedSuccessfully).ToList();
            var winner = Assert.Single(winners);
            Assert.Equal(target, await winner);
            Assert.All(sends.Where(t => t != winner), t => Assert.IsAssignableFrom<IOException>(t.Exception?.InnerException));
            var winnerBody = bodies[Array.IndexOf(sends, winner)];
            Assert.Equal(new UTF8Encoding(false).GetBytes(winnerBody), await File.ReadAllBytesAsync(target));
            Assert.Equal([target], Directory.GetFiles(directory, "*", SearchOption.AllDirectories));
        }
    }

    [Fact]
    public async Task APublishFailureAfterTheTemporaryFileIsWrittenPropagatesAndLeavesNoFileBehind()
    {
        var failure = new IOException("synthetic publish failure");
        byte[]? seenAtPublish = null;
        var sender = new FileDigestSender(
            Options.Create(new DigestDeliveryOptions { Directory = _directory }),
            Guard(open: true),
            (temporary, _) =>
            {
                // An exclusive open succeeds only once the writer has closed the file.
                using (var closed = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.None))
                using (var copy = new MemoryStream())
                {
                    closed.CopyTo(copy);
                    seenAtPublish = copy.ToArray();
                }

                throw failure;
            });

        var error = await Assert.ThrowsAsync<IOException>(() => sender.SendAsync(Digest(5, "<html>five</html>"), CancellationToken.None));

        Assert.Same(failure, error);
        Assert.Equal(new UTF8Encoding(false).GetBytes("<html>five</html>"), seenAtPublish);
        Assert.False(File.Exists(Path.Combine(_directory, "digest-5.html")));
        Assert.Empty(Directory.GetFiles(_directory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task OnUnixPublishThrowsAndLeavesTheTargetUnchangedWhenTheTargetExists()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var source = Path.Combine(_directory, "source.tmp");
        var target = Path.Combine(_directory, "digest-3.html");
        await File.WriteAllTextAsync(source, "the newcomer");
        await File.WriteAllTextAsync(target, "the original");
        var original = await File.ReadAllBytesAsync(target);

        Assert.ThrowsAny<IOException>(() => FileDigestSender.Publish(source, target));

        Assert.Equal(original, await File.ReadAllBytesAsync(target));
    }

    [Fact]
    public void OnUnixPublishThrowsAndCreatesNoTargetWhenTheSourceIsMissing()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var source = Path.Combine(_directory, "missing.tmp");
        var target = Path.Combine(_directory, "digest-4.html");

        Assert.ThrowsAny<IOException>(() => FileDigestSender.Publish(source, target));

        Assert.False(File.Exists(target));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SendThrowsNamingTheSettingWhenTheDirectoryIsBlank(string? directory)
    {
        var sender = Sender(directory);

        var error = await Assert.ThrowsAsync<DigestNotConfiguredException>(() => sender.SendAsync(Digest(1, "body"), CancellationToken.None));

        Assert.Equal("Digest:Delivery:Directory", error.Setting);
        Assert.Contains("Digest:Delivery:Directory", error.Message, StringComparison.Ordinal);
    }

    // ---- #63 AC5: a closed private-data guard writes no file ------------------------------------------------

    [Fact]
    public async Task WithTheGuardClosedSendThrowsTheLockWithItsReasonAndWritesNoFile()
    {
        var published = false;
        var sender = new FileDigestSender(
            Options.Create(new DigestDeliveryOptions { Directory = _directory }),
            Guard(open: false),
            (_, _) => published = true);

        var error = await Assert.ThrowsAsync<PrivateDataLockedException>(() => sender.SendAsync(Digest(12, "<html>twelve</html>"), CancellationToken.None));

        Assert.Equal(PrivateDataLockReason.Production, error.Reason);
        Assert.False(published);
        Assert.Empty(Directory.GetFiles(_directory, "*", SearchOption.AllDirectories));
    }

    /// <summary>A guard over substituted markers: staging with the flag (open) or production (closed).</summary>
    private static PrivateDataGuard Guard(bool open) => new(
        open ? FixedEnvironmentVariables.Staging() : FixedEnvironmentVariables.Production(),
        new ConfigurationBuilder().AddInMemoryCollection(PrivateDataTestSettings.Open()).Build(),
        new NamedHostEnvironment(Environments.Production));

    private static FileDigestSender Sender(string? directory) =>
        new(Options.Create(new DigestDeliveryOptions { Directory = directory }), Guard(open: true));

    /// <summary>
    /// A sender whose publish waits until every sender on <paramref name="barrier"/> has written its temporary file,
    /// then calls the real <see cref="FileDigestSender.Publish"/>. A sender that never arrives fails the test instead
    /// of hanging it.
    /// </summary>
    private static FileDigestSender SenderAlignedOn(Barrier barrier, string directory) =>
        new(Options.Create(new DigestDeliveryOptions { Directory = directory }), Guard(open: true), (temporary, target) =>
        {
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("not every sender reached publish");
            }

            FileDigestSender.Publish(temporary, target);
        });

    private static ComposedDigest Digest(long id, string html) =>
        new(id, DateTimeOffset.UnixEpoch, new string('a', 64), [], html, "text body");
}
