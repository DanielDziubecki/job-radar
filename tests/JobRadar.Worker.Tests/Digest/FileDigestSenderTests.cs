using JobRadar.Core.Digest;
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
        Assert.Equal("<html><body>digest forty-two</body></html>", await File.ReadAllTextAsync(expected));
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

    private static FileDigestSender Sender(string? directory) =>
        new(Options.Create(new DigestDeliveryOptions { Directory = directory }));

    private static ComposedDigest Digest(long id, string html) =>
        new(id, DateTimeOffset.UnixEpoch, new string('a', 64), [], html, "text body");
}
