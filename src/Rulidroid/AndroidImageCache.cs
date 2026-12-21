using System.IO.Compression;
using System.Security.Cryptography;

namespace Rulidroid;

internal sealed record AndroidImageSource(Uri Url, long ArchiveSize, string ArchiveHash,
    string Entry, long Size, string Hash, string? SdkTerms = null)
{
    public string ArchiveName => Url.Segments[^1];
    public string Name => Path.GetFileName(Entry);
}

// An explicit override or an existing user image is always read-only. Only a
// cache-owned destination can be populated or repaired.
internal sealed record AndroidImage(AndroidImageSource Source, string FilePath, string? Cache, string? LocalZip)
{
    public static AndroidImage Select(AndroidImageSource source, string cache, string? userDirectory,
        string localDirectory, string archiveDirectory, string? sdkDirectory = null)
    {
        string FileIn(string directory) => Path.GetFullPath(Path.Combine(directory, source.Name));
        if (!string.IsNullOrEmpty(userDirectory)) return new(source, FileIn(userDirectory), null, null);
        foreach (var directory in new[] { localDirectory, sdkDirectory })
            if (directory != null && File.Exists(FileIn(directory))) return new(source, FileIn(directory), null, null);

        // Only the directory containing vendor.img is mounted in the VM.
        // Keep the archive, partial files and lock outside that directory.
        var zip = Path.Combine(archiveDirectory, source.ArchiveName);
        return new(source, Path.Combine(cache, source.Hash, source.Name), cache, File.Exists(zip) ? zip : null);
    }
}

internal enum ImageStep { Waiting, Downloading, Verifying, Extracting, Ready }

internal readonly record struct ImageProgress(AndroidImageSource Source, ImageStep Step, long Bytes = 0, long Total = 0);

internal sealed class AndroidImageCache(HttpClient http, Action<string> log, Action<ImageProgress>? report = null)
{
    public static HttpClient CreateClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Rulidroid/1.0");
        return client;
    }

    public static async Task<AndroidImage[]> FindMissingAsync(AndroidImage[] images, bool checkOnly, CancellationToken token)
    {
        var missing = new List<AndroidImage>();
        foreach (var image in images)
        {
            token.ThrowIfCancellationRequested();
            if (await ValidAsync(image, token)) continue;
            if (image.Cache == null || checkOnly)
            {
                var hint = image.Cache == null ? "Check the configured directory or image version." :
                    "Run with --setup to populate or repair the cache.";
                var problem = File.Exists(image.FilePath) ? "Unexpected size or SHA-256" : "Missing image";
                throw new IOException($"{problem} at {image.FilePath}. {hint}");
            }
            missing.Add(image);
        }

        return missing.ToArray();
    }

    public static AndroidImageSource[] Downloads(AndroidImage[] pending) =>
        pending.Where(image => image.LocalZip == null).Select(image => image.Source).ToArray();

    public static string? SdkTerms(AndroidImageSource[] downloads) =>
        downloads.Select(source => source.SdkTerms).FirstOrDefault(url => url != null);

    public async Task PrepareAsync(AndroidImage[] images, bool checkOnly,
        Func<AndroidImageSource[], bool> confirm, CancellationToken token)
    {
        var missing = await FindMissingAsync(images, checkOnly, token);
        var downloads = Downloads(missing);
        if (downloads.Length != 0 && !confirm(downloads))
            throw new IOException("Download declined. See src/Rulidroid/README.md for manual setup.");

        await InstallAsync(missing, token);
    }

    // The caller approves this exact set before installation. A retry must
    // resolve the files again since a download may now be a local image.
    public async Task InstallAsync(AndroidImage[] missing, CancellationToken token)
    {
        foreach (var image in missing)
        {
            token.ThrowIfCancellationRequested();
            if (image.Cache == null) throw new InvalidOperationException("Cannot replace a user image.");
            report?.Invoke(new(image.Source, ImageStep.Waiting));
            await InstallOneAsync(image, token);
            report?.Invoke(new(image.Source, ImageStep.Ready));
        }
    }

    private static async Task<bool> ValidAsync(AndroidImage image, CancellationToken token)
    {
        if (!File.Exists(image.FilePath)) return false;
        await using var file = File.OpenRead(image.FilePath);
        return file.Length == image.Source.Size &&
            Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token)) == image.Source.Hash;
    }

    private async Task InstallOneAsync(AndroidImage image, CancellationToken token)
    {
        var source = image.Source;
        Directory.CreateDirectory(image.Cache!);
        var prefix = Path.Combine(image.Cache!, source.Hash);
        await using var lease = await LockAsync(prefix + ".lock", token);
        // Another process may have finished while we waited for consent or the lock.
        if (await ValidAsync(image, token)) return;
        var archive = prefix + ".zip.part";
        var extracted = prefix + ".img.part";
        try
        {
            // Recover interrupted writes under the per-image lock.
            File.Delete(archive);
            File.Delete(extracted);
            if (image.LocalZip == null)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromMinutes(30));
                report?.Invoke(new(source, ImageStep.Downloading, 0, source.ArchiveSize));
                using var response = await http.GetAsync(source.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long length && length != source.ArchiveSize)
                    throw new InvalidDataException($"Unexpected download size {length} for {source.ArchiveName}.");
                await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
                await CopyVerifiedAsync(body, archive, source, ImageStep.Downloading, timeout.Token);
            }
            await using var file = File.OpenRead(image.LocalZip ?? archive);
            if (image.LocalZip != null)
            {
                report?.Invoke(new(source, ImageStep.Verifying));
                log($"Using local archive {image.LocalZip}");
                if (file.Length != source.ArchiveSize || Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token)) != source.ArchiveHash)
                    throw new InvalidDataException($"Unexpected size or SHA-256 for {image.LocalZip}.");
                file.Position = 0;
            }

            using var zip = new ZipArchive(file, ZipArchiveMode.Read);
            var entry = zip.GetEntry(source.Entry);
            if (entry == null || entry.Length != source.Size)
                throw new InvalidDataException($"Missing or invalid {source.Entry} in {source.ArchiveName}.");
            await using (var contents = entry.Open())
                await CopyVerifiedAsync(contents, extracted, source, ImageStep.Extracting, token);

            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(image.FilePath)!);
            File.Move(extracted, image.FilePath, overwrite: true);
            log($"Verified {image.FilePath}");
        }
        catch (HttpRequestException ex)
        {
            throw new IOException($"Cannot download {source.Url}. {ex.Message} See src/Rulidroid/README.md for manual setup.", ex);
        }
        finally
        {
            File.Delete(extracted);
            File.Delete(archive);
        }
    }

    private static async Task<FileStream> LockAsync(string path, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(35));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (File.Exists(path)) { await Task.Delay(500, timeout.Token); }
        }
    }

    private async Task CopyVerifiedAsync(Stream input, string path, AndroidImageSource source, ImageStep step, CancellationToken token)
    {
        var (label, size, hash) = step == ImageStep.Downloading
            ? ("Downloading " + source.ArchiveName, source.ArchiveSize, source.ArchiveHash)
            : ("Extracting " + source.Name, source.Size, source.Hash);
        if (step == ImageStep.Extracting) report?.Invoke(new(source, step, 0, size));
        log($"{label} ({size / 1048576.0:F1} MiB)");
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        var buffer = new byte[128 * 1024];
        long total = 0, next = 10, lastReport = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token)) != 0)
        {
            total += read;
            if (total > size) throw new InvalidDataException($"{label} exceeded the expected size of {size} bytes.");
            digest.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
            // Throttle UI notifications independently of the console log.
            if (report != null && (total == size || Environment.TickCount64 - lastReport >= 80))
            {
                report(new(source, step, total, size));
                lastReport = Environment.TickCount64;
            }
            if (total * 100 / size >= next)
            {
                log($"{label} {total * 100 / size}%");
                next = (total * 10 / size + 1) * 10;
            }
        }
        if (total != size || Convert.ToHexStringLower(digest.GetHashAndReset()) != hash)
            throw new InvalidDataException($"{label} failed size or SHA-256 verification.");
    }
}
