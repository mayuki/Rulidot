using System.Security.Cryptography;
using Rulidot.Devices;

namespace Rulidot.Test;

public class DistroImagesTests
{
    private sealed class Release : HttpMessageHandler
    {
        public readonly TaskCompletionSource DownloadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _downloads;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] image = new byte[1024];
            if (request.RequestUri!.AbsolutePath == "/distros.json")
            {
                string hash = Convert.ToHexStringLower(SHA256.HashData(image));
                return new HttpResponseMessage
                {
                    Content = new StringContent($$"""{"distros":[{"name":"test","file":"test.erofs","size":1024,"sha256":"{{hash}}","image":"test"}]}"""),
                };
            }
            Assert.Equal("/test.erofs", request.RequestUri.AbsolutePath);
            if (Interlocked.Increment(ref _downloads) == 1)
            {
                DownloadStarted.SetResult();
                await Resume.Task.WaitAsync(cancellationToken);
            }
            return new HttpResponseMessage { Content = new ByteArrayContent(image) };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateDownloadReusesAMountedImageButReplacesACorruptOne(bool corrupt)
    {
        var token = TestContext.Current.CancellationToken;
        var cache = Directory.CreateTempSubdirectory("rulidot-distros-");
        var release = new Release();
        using var client = new HttpClient(release);
        var options = new DistroFetchOptions { CacheDirectory = cache.FullName, HttpClient = client, ReleaseUrl = "https://example.invalid/" };
        var late = DistroImages.FetchAsync("test", options, token);
        try
        {
            await release.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            string path = await DistroImages.FetchAsync("test", options, token);
            if (corrupt) File.WriteAllBytes(path, new byte[512]);
            // A replacement on Unix would succeed even while mounted. Detect it by its timestamp.
            File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch);
            using var device = corrupt ? null : new FileBlockDevice(path, readOnly: true);
            release.Resume.SetResult();
            Assert.Equal(path, await late);
            Assert.Equal(new byte[1024], File.ReadAllBytes(path));
            if (!corrupt) Assert.Equal(DateTime.UnixEpoch, File.GetLastWriteTimeUtc(path));
            Assert.Empty(cache.GetFiles("*.part", SearchOption.AllDirectories));
        }
        finally
        {
            release.Resume.TrySetCanceled(token);
            cache.Delete(recursive: true);
        }
    }

    private sealed class Counting(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task AnImageInTheCacheIsFoundWithoutAskingTheRelease()
    {
        var token = TestContext.Current.CancellationToken;
        var cache = Directory.CreateTempSubdirectory("rulidot-distros-");
        var release = new Release();
        release.Resume.SetResult();
        var counting = new Counting(release);
        using var client = new HttpClient(counting);
        var options = new DistroFetchOptions { CacheDirectory = cache.FullName, HttpClient = client, ReleaseUrl = "https://example.invalid/" };
        try
        {
            string path = await DistroImages.FetchAsync("test", options, token);
            Assert.Equal(2, counting.Requests); // the index and the image
            // The next run of a machine: the index as it was read, the image as it was verified, and no request
            Assert.Equal(path, await DistroImages.FetchAsync("test", options, token));
            Assert.Equal(2, counting.Requests);
            // An image the cached index does not name, and an index that is old, are the release's to answer
            await Assert.ThrowsAsync<ArgumentException>(() => DistroImages.FetchAsync("other", options, token));
            Assert.Equal(3, counting.Requests);
            var index = cache.GetFiles("distros.json", SearchOption.AllDirectories).Single();
            index.LastWriteTimeUtc = DateTime.UtcNow - TimeSpan.FromDays(2);
            Assert.Equal(path, await DistroImages.FetchAsync("test", options, token));
            Assert.Equal(4, counting.Requests);
            Assert.Equal(path, await DistroImages.FetchAsync("test", options with { IndexMaxAge = TimeSpan.Zero }, token));
            Assert.Equal(5, counting.Requests);
            // A cached image that is not what the index says is fetched again
            File.WriteAllBytes(path, new byte[512]);
            Assert.Equal(path, await DistroImages.FetchAsync("test", options, token));
            Assert.Equal(7, counting.Requests);
            Assert.Equal(new byte[1024], File.ReadAllBytes(path));
        }
        finally
        {
            cache.Delete(recursive: true);
        }
    }

    // Windows does not let a file be replaced while another thread or process replaces or reads it: a fetch that
    // meets another one in the cache has to come out of it with what it was asked for.

    private static async Task AtOnceAsync(int fetches, Func<int, Task> fetch, CancellationToken cancellationToken)
    {
        using var start = new Barrier(fetches);
        await Task.WhenAll(Enumerable.Range(0, fetches).Select(i => Task.Factory.StartNew(async () =>
        {
            start.SignalAndWait(cancellationToken);
            await fetch(i);
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()));
    }

    [Fact]
    public async Task IndexesAreFetchedAndReadFromTheCacheAtOnce()
    {
        var token = TestContext.Current.CancellationToken;
        var cache = Directory.CreateTempSubdirectory("rulidot-distros-");
        using var client = new HttpClient(new Release());
        using var offline = new HttpClient(new Offline());
        var options = new DistroFetchOptions { CacheDirectory = cache.FullName, HttpClient = client, ReleaseUrl = "https://example.invalid/" };
        try
        {
            await DistroImages.GetIndexAsync(options, token);
            await AtOnceAsync(16, async i =>
            {
                // (every fourth has no network, and reads the copy that the others replace)
                var mine = i % 4 == 0 ? options with { HttpClient = offline } : options;
                for (int n = 0; n < 50; n++) Assert.Equal("test", Assert.Single((await DistroImages.GetIndexAsync(mine, token)).Distros).Name);
            }, token);
            Assert.Equal("distros.json", Assert.Single(cache.GetFiles("*", SearchOption.AllDirectories)).Name);
        }
        finally
        {
            cache.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnImageIsFetchedManyTimesAtOnce(bool corrupt)
    {
        var token = TestContext.Current.CancellationToken;
        var cache = Directory.CreateTempSubdirectory("rulidot-distros-");
        var release = new Release();
        release.Resume.SetResult();
        using var client = new HttpClient(release);
        var options = new DistroFetchOptions { CacheDirectory = cache.FullName, HttpClient = client, ReleaseUrl = "https://example.invalid/" };
        try
        {
            for (int n = 0; n < 20; n++)
            {
                if (n > 0)
                {
                    string image = cache.GetFiles("test.erofs", SearchOption.AllDirectories)[0].FullName;
                    if (corrupt) File.WriteAllBytes(image, new byte[512]);
                    else cache.GetDirectories()[0].Delete(recursive: true);
                }
                await AtOnceAsync(8, async _ =>
                {
                    string path = await DistroImages.FetchAsync("test", options, token);
                    // (nobody replaces an image that was good when its fetch ended; of several fetches that found a
                    // corrupt one, the last may come when the first has ended)
                    if (!corrupt) Assert.Equal(new byte[1024], await File.ReadAllBytesAsync(path, token));
                }, token);
                Assert.Equal(new byte[1024], File.ReadAllBytes(cache.GetFiles("test.erofs", SearchOption.AllDirectories)[0].FullName));
                Assert.Equal(["distros.json", "test.erofs", "test.erofs.verified"], cache.GetFiles("*", SearchOption.AllDirectories).Select(f => f.Name).Order());
            }
        }
        finally
        {
            cache.Delete(recursive: true);
        }
    }

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("no network");
    }
}
