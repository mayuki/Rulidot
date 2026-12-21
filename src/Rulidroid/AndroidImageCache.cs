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

internal sealed class AndroidImageCache(HttpClient http, Action<string> log)
{
    public async Task PrepareAsync(AndroidImage[] images, bool checkOnly,
        Func<AndroidImageSource[], bool> confirm, CancellationToken token)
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

        var downloads = missing.Where(image => image.LocalZip == null).Select(image => image.Source).ToArray();
        if (downloads.Length != 0 && !confirm(downloads))
            throw new IOException("Download declined. See src/Rulidroid/README.md for manual setup.");

        foreach (var image in missing)
            await InstallAsync(image, token);
    }

    private static async Task<bool> ValidAsync(AndroidImage image, CancellationToken token)
    {
        if (!File.Exists(image.FilePath)) return false;
        await using var file = File.OpenRead(image.FilePath);
        return file.Length == image.Source.Size &&
            Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token)) == image.Source.Hash;
    }

    private async Task InstallAsync(AndroidImage image, CancellationToken token)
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
                using var response = await http.GetAsync(source.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long length && length != source.ArchiveSize)
                    throw new InvalidDataException($"Unexpected download size {length} for {source.ArchiveName}.");
                await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
                await CopyVerifiedAsync(body, archive, "Downloading " + source.ArchiveName,
                    source.ArchiveSize, source.ArchiveHash, timeout.Token);
            }
            await using var file = File.OpenRead(image.LocalZip ?? archive);
            if (image.LocalZip != null)
            {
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
                await CopyVerifiedAsync(contents, extracted, "Extracting " + source.Name, source.Size, source.Hash, token);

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

    private async Task CopyVerifiedAsync(Stream input, string path, string label, long size, string hash, CancellationToken token)
    {
        log($"{label} ({size / 1048576.0:F1} MiB)");
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        var buffer = new byte[128 * 1024];
        long total = 0, next = 10;
        int read;
        while ((read = await input.ReadAsync(buffer, token)) != 0)
        {
            total += read;
            if (total > size) throw new InvalidDataException($"{label} exceeded the expected size of {size} bytes.");
            digest.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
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
