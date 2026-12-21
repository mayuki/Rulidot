using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Rulidroid;

namespace Rulidot.Desktop.Avalonia.Test;

public abstract class AndroidImageFixture : IDisposable
{
    private protected readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Rulidroid cache ");
    private protected static readonly byte[] Payload = "test image"u8.ToArray();
    private protected static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private protected static byte[] Archive(string entry = "arm64-v8a/system.img")
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntry("../../unexpected.txt");
            using var stream = zip.CreateEntry(entry).Open();
            stream.Write(Payload);
        }
        return buffer.ToArray();
    }

    private protected AndroidImage Select(byte[] zip, string? manual = null)
    {
        var source = new AndroidImageSource(new Uri("https://example.invalid/image.zip"),
            zip.Length, Hash(zip), "arm64-v8a/system.img", Payload.Length, Hash(Payload));
        return AndroidImage.Select(source, Path.Combine(_root.FullName, "cache"), manual,
            Path.Combine(_root.FullName, "local"), _root.FullName);
    }

    private protected sealed class Transport(byte[] bytes) : HttpMessageHandler
    {
        private int _requests;
        public int Requests => _requests;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new ByteArrayContent(bytes) });
        }
    }

    public void Dispose() => _root.Delete(true);
}

public sealed class AndroidImageCacheTests : AndroidImageFixture
{
    [Fact]
    public async Task OneDownloadVerifiesBothApksAndRepairsOnlyDamagedEntries()
    {
        var provider = Api37Images.WebView;
        var browser = Api37Images.Browser;
        Assert.Equal(provider.Url, browser.Url);
        Assert.Equal(provider.ArchiveHash, browser.ArchiveHash);
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var source in new[] { provider, browser })
            {
                using var entry = archive.CreateEntry(source.Entry).Open();
                entry.Write(System.Text.Encoding.UTF8.GetBytes(source.Name));
            }
        }
        var zip = buffer.ToArray();
        AndroidImage SelectApk(AndroidImageSource source)
        {
            var content = System.Text.Encoding.UTF8.GetBytes(source.Name);
            return AndroidImage.Select(source with
            {
                ArchiveHash = Hash(zip), ArchiveSize = zip.Length, Hash = Hash(content), Size = content.Length
            }, _root.FullName, null, _root.FullName, _root.FullName);
        }
        var web = SelectApk(provider);
        var chrome = SelectApk(browser);
        var requests = new Transport(zip);
        using var http = new HttpClient(requests);
        var cache = new AndroidImageCache(http, _ => { });
        var token = TestContext.Current.CancellationToken;
        await cache.PrepareAsync([web, chrome], false, downloads =>
        {
            Assert.Equal(web.Source, Assert.Single(downloads));
            return true;
        }, token);
        Assert.Equal(1, requests.Requests);
        Assert.Equal(provider.Name, File.ReadAllText(web.FilePath));
        Assert.Equal(browser.Name, File.ReadAllText(chrome.FilePath));
        File.WriteAllBytes(chrome.FilePath, new byte[chrome.Source.Size]);
        Assert.Equal(chrome, Assert.Single(await AndroidImageCache.FindMissingAsync([web, chrome], false, token)));
        await cache.PrepareAsync([web], true, _ => false, token);
        Assert.Equal(1, requests.Requests);
        await cache.PrepareAsync([web, chrome], false, files => files.SequenceEqual([chrome.Source]), token);
        Assert.Equal(2, requests.Requests);
        Assert.Equal(browser.Name, File.ReadAllText(chrome.FilePath));
        Assert.Empty(_root.GetFiles("*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public void ConsentRequiresAnExplicitAnswerAndIsScopedToSdkDownloads()
    {
        var setup = AndroidLauncher.Parse(["--setup"]);
        using var log = new StringWriter();
        Assert.Throws<IOException>(() => setup.ConfirmDownloads([Api37Images.System], null, log));
        Assert.False(setup.ConfirmDownloads([Api37Images.System], new StringReader(""), log));
        Assert.False(setup.ConfirmDownloads([Api37Images.System], new StringReader("no"), log));
        Assert.True(setup.ConfirmDownloads([Api37Images.System], new StringReader("yes"), log));
        Assert.Contains(Api37Images.System.SdkTerms!, log.ToString());
        Assert.True(setup.ConfirmDownloads([Api37Images.Vendor], null, log));
        Assert.True(AndroidLauncher.Parse(["--setup", "--accept-sdk-license"])
            .ConfirmDownloads([Api37Images.System, Api37Images.Vendor], null, log));
    }

    [Fact]
    public async Task ProgressReportsTransferAndExtractionBeforePublishing()
    {
        var zip = Archive();
        var image = Select(zip);
        var progress = new List<ImageProgress>();
        using var http = new HttpClient(new Transport(zip));
        var cache = new AndroidImageCache(http, _ => { }, progress.Add);
        await cache.PrepareAsync([image], false, _ => true, TestContext.Current.CancellationToken);

        Assert.Equal([ImageStep.Waiting, ImageStep.Downloading, ImageStep.Extracting, ImageStep.Ready],
            progress.Select(update => update.Step).Distinct());
        Assert.Contains(new ImageProgress(image.Source, ImageStep.Downloading, zip.Length, zip.Length), progress);
        Assert.Contains(new ImageProgress(image.Source, ImageStep.Extracting, Payload.Length, Payload.Length), progress);
        Assert.Equal(ImageStep.Ready, progress[^1].Step);
    }

    [Fact]
    public async Task CheckOrDeclineDoesNotWriteOrFetch()
    {
        var zip = Archive();
        var image = Select(zip);
        var handler = new Transport(zip);
        using var http = new HttpClient(handler);
        var cache = new AndroidImageCache(http, _ => { });
        await Assert.ThrowsAsync<IOException>(() => cache.PrepareAsync([image], true, _ => throw new InvalidOperationException(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<IOException>(() => cache.PrepareAsync([image], false, _ => false, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(image.Cache));
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task OnlyTheExpectedEntryIsPublishedAndOnlyCorruptCacheFilesAreReplaced()
    {
        var zip = Archive();
        var image = Select(zip);
        var handler = new Transport(zip);
        using var http = new HttpClient(handler);
        var cache = new AndroidImageCache(http, _ => { });
        await cache.PrepareAsync([image], false, _ => true, TestContext.Current.CancellationToken);
        Assert.Equal(Payload, File.ReadAllBytes(image.FilePath));
        Assert.Equal(image.FilePath, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(image.FilePath)!)));
        Assert.Empty(_root.GetFiles("unexpected.txt", SearchOption.AllDirectories));
        await cache.PrepareAsync([image], false, _ => throw new InvalidOperationException(), TestContext.Current.CancellationToken);
        await cache.PrepareAsync([image], true, _ => throw new InvalidOperationException(), TestContext.Current.CancellationToken);
        Assert.Equal(1, handler.Requests);

        File.WriteAllBytes(image.FilePath, new byte[Payload.Length]);
        await Assert.ThrowsAsync<IOException>(() => cache.PrepareAsync([image], true, _ => true, TestContext.Current.CancellationToken));
        handler.Status = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsAsync<IOException>(() => cache.PrepareAsync([image], false, _ => true, TestContext.Current.CancellationToken));
        Assert.Equal(new byte[Payload.Length], File.ReadAllBytes(image.FilePath));
        handler.Status = HttpStatusCode.OK;
        await cache.PrepareAsync([image], false, _ => true, TestContext.Current.CancellationToken);
        Assert.Equal(3, handler.Requests);
        Assert.Equal(Payload, File.ReadAllBytes(image.FilePath));
        Assert.Empty(_root.GetFiles("*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task OverridesAreNeverOverwrittenOrSilentlyIgnored()
    {
        var zip = Archive();
        var image = Select(zip, _root.FullName);
        using var http = new HttpClient(new Transport(zip));
        var cache = new AndroidImageCache(http, _ => { });
        Task Prepare() => cache.PrepareAsync([image], false, _ => throw new InvalidOperationException(), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<IOException>(Prepare);
        File.WriteAllText(image.FilePath, "other");
        await Assert.ThrowsAsync<IOException>(Prepare);
        Assert.Equal("other", File.ReadAllText(image.FilePath));
        File.WriteAllBytes(image.FilePath, Payload);
        await Prepare();
    }

    [Fact]
    public async Task AcceptsAnExistingPinnedZipWithoutAnyRequest()
    {
        var zip = Archive();
        string local = Path.Combine(_root.FullName, "image.zip");
        File.WriteAllBytes(local, zip);
        var image = Select(zip);
        var handler = new Transport(zip);
        using var http = new HttpClient(handler);
        var cache = new AndroidImageCache(http, _ => { });
        await cache.PrepareAsync([image], false, _ => throw new InvalidOperationException(), TestContext.Current.CancellationToken);
        Assert.Equal(0, handler.Requests);
        Assert.Equal(zip, File.ReadAllBytes(local));
        Assert.Equal(Payload, File.ReadAllBytes(image.FilePath));
    }

    [Theory]
    [InlineData("wrong-entry")]
    [InlineData("archive-size")]
    [InlineData("archive-hash")]
    [InlineData("image-size")]
    [InlineData("image-hash")]
    public async Task RejectsUnexpectedContentWithoutPublishing(string damage)
    {
        byte[] zip = damage == "wrong-entry" ? Archive("wrong/system.img") : Archive();
        var image = Select(zip);
        var source = image.Source;
        image = image with { Source = damage switch
        {
            "archive-size" => source with { ArchiveSize = zip.Length - 1 },
            "archive-hash" => source with { ArchiveHash = Hash([]) },
            "image-size" => source with { Size = Payload.Length + 1 },
            "image-hash" => source with { Hash = Hash([]) },
            _ => source
        } };
        using var http = new HttpClient(new Transport(zip));
        var cache = new AndroidImageCache(http, _ => { });
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.PrepareAsync([image], false, _ => true, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(image.FilePath));
        Assert.Empty(_root.GetFiles("*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task CancellationDuringExtractionLeavesNoPartialFiles()
    {
        var zip = Archive();
        var image = Select(zip);
        using var http = new HttpClient(new Transport(zip));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var cache = new AndroidImageCache(http, line =>
        {
            if (line.StartsWith("Extracting ", StringComparison.Ordinal)) stop.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.PrepareAsync([image], false, _ => true, stop.Token));
        Assert.False(File.Exists(image.FilePath));
        Assert.Empty(_root.GetFiles("*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ConcurrentLaunchesShareOneTransfer()
    {
        var zip = Archive();
        var image = Select(zip);
        var handler = new Transport(zip);
        using var http = new HttpClient(handler);
        var cache = new AndroidImageCache(http, _ => { });
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => cache.PrepareAsync([image], false, _ => true, TestContext.Current.CancellationToken)));
        Assert.Equal(1, handler.Requests);
        Assert.Equal(Payload, File.ReadAllBytes(image.FilePath));
    }
}
