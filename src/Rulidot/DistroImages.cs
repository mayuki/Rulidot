using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rulidot.Host;

namespace Rulidot;

/// <summary>One image of a release's distros.json.</summary>
public sealed record DistroIndexEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("image")] string Image);

/// <summary>A release's distros.json: the distro images that go with a base bundle (unkernel.wasm).</summary>
public sealed record DistroIndex(
    [property: JsonPropertyName("abi")] int? Abi,
    [property: JsonPropertyName("base")] string? Base,
    [property: JsonPropertyName("distros")] IReadOnlyList<DistroIndexEntry> Distros);

/// <summary>distros.json read by generated code, not by reflection (an application that is trimmed or compiled ahead has none for it).</summary>

/// <summary>What <see cref="DistroImages.FetchAsync"/> is doing.</summary>
public sealed record DistroFetchProgress(string Stage, string Name, long Loaded = 0, long? Total = null);

public sealed record DistroFetchOptions
{
    /// <summary>
    /// The release directory holding distros.json and the images. Default: RULIDOT_RELEASE_URL, else the upstream
    /// GitHub release that matches the pinned kernel (<see cref="DistroImages.DefaultReleaseUrl"/>).
    /// </summary>
    public string? ReleaseUrl { get; init; }
    /// <summary>Where images are kept (a directory per release under it). Default: <see cref="DistroImages.DefaultCacheDirectory"/>.</summary>
    public string? CacheDirectory { get; init; }
    public Action<DistroFetchProgress>? Progress { get; init; }
    public HttpClient? HttpClient { get; init; }
    /// <summary>
    /// For how long <see cref="DistroImages.FetchAsync"/> takes an image that is in the cache, by the release's
    /// distros.json as it was last read, without asking the release again: a day by default. A run that starts a
    /// machine then waits for no answer from the network (a tenth of a second and more, for a file that a release
    /// does not change). <see cref="TimeSpan.Zero"/> asks every time, as <see cref="DistroImages.GetIndexAsync"/>
    /// always does. An image that is not in the cache yet is fetched by what the release says now.
    /// </summary>
    public TimeSpan IndexMaxAge { get; init; } = TimeSpan.FromDays(1);
}

/// <summary>
/// Distro images (upstream's alpine and debian): read-only erofs file systems labelled kwroot that the bundled base
/// initramfs mounts as the lower layer of an overlay root. They are published with each upstream release and are
/// downloaded once into a cache directory, checked against the release's distros.json (size and SHA-256).
/// </summary>
public static class DistroImages
{
    /// <summary>
    /// The upstream release pinned in upstream/manifest.json (release): the one whose base initramfs the repository's
    /// kernel carries, which is what the images go with.
    /// </summary>
    public const string DefaultReleaseUrl = "https://github.com/pithings/unkernel/releases/download/v0.3.0-261207-8a09fc1/";

    /// <summary>RULIDOT_CACHE_DIR, else the user's cache directory (XDG_CACHE_HOME or ~/.cache, %LOCALAPPDATA% on Windows).</summary>
    public static string DefaultCacheDirectory
    {
        get
        {
            if (Environment.GetEnvironmentVariable("RULIDOT_CACHE_DIR") is { Length: > 0 } dir) return Path.GetFullPath(dir);
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rulidot", "cache");
            string? xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            string root = xdg is { Length: > 0 } && Path.IsPathRooted(xdg)
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
            return Path.Combine(root, "rulidot");
        }
    }

    private static string ReleaseUrl(DistroFetchOptions? options)
    {
        string url = options?.ReleaseUrl ?? Environment.GetEnvironmentVariable("RULIDOT_RELEASE_URL") ?? DefaultReleaseUrl;
        return url.EndsWith('/') ? url : url + "/";
    }

    /// <summary>The release's distros.json (read from the cache when the network fails).</summary>
    public static async Task<DistroIndex> GetIndexAsync(DistroFetchOptions? options = null, CancellationToken cancellationToken = default)
    {
        string release = ReleaseUrl(options);
        string cache = ReleaseCache(release, options);
        string cached = Path.Combine(cache, "distros.json");
        var http = options?.HttpClient ?? SharedHttp.Value;
        try
        {
            byte[] json = await http.GetByteArrayAsync(release + "distros.json", cancellationToken).ConfigureAwait(false);
            var index = Parse(json);
            Directory.CreateDirectory(cache);
            await WriteAtomicallyAsync(cached, json, cancellationToken).ConfigureAwait(false);
            return index;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            if (await ReadAsync(cached, cancellationToken).ConfigureAwait(false) is { } copy) return Parse(copy);
            throw new IOException($"cannot read {release}distros.json and there is no cached copy: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The local path of the distro image <paramref name="name"/> (alpine, debian, ...), downloading and verifying it
    /// on first use.
    /// </summary>
    public static async Task<string> FetchAsync(string name, DistroFetchOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (await FindCachedAsync(name, options, cancellationToken).ConfigureAwait(false) is { } known) return known;
        options?.Progress?.Invoke(new DistroFetchProgress("index", name));
        var index = await GetIndexAsync(options, cancellationToken).ConfigureAwait(false);
        var entry = index.Distros.FirstOrDefault(d => d.Name == name)
            ?? throw new ArgumentException($"no distro image \"{name}\" (known: {string.Join(", ", index.Distros.Select(d => d.Name))})", nameof(name));
        if (entry.File.Contains('/') || entry.File.Contains('\\') || entry.File.StartsWith('.'))
            throw new InvalidDataException($"distros.json: bad file name {entry.File}");

        string release = ReleaseUrl(options);
        string cache = ReleaseCache(release, options);
        Directory.CreateDirectory(cache);
        string path = Path.Combine(cache, entry.File);
        string Done()
        {
            options?.Progress?.Invoke(new DistroFetchProgress("done", name, entry.Size, entry.Size));
            return path;
        }
        if (File.Exists(path) && await IsVerifiedAsync(path, entry, cancellationToken).ConfigureAwait(false)) return Done();

        string temp = $"{path}.{Guid.NewGuid():N}.part";
        try
        {
            var http = options?.HttpClient ?? SharedHttp.Value;
            using var response = await http.GetAsync(release + entry.File, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long loaded = 0;
            await using (var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var buffer = new byte[1 << 16];
                int n;
                while ((n = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    sha.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                    loaded += n;
                    options?.Progress?.Invoke(new DistroFetchProgress("download", name, loaded, entry.Size));
                }
            }
            string hash = Convert.ToHexStringLower(sha.GetHashAndReset());
            if (loaded != entry.Size || hash != entry.Sha256)
                throw new InvalidDataException($"{entry.File}: got {loaded} bytes with SHA-256 {hash}, expected {entry.Size} bytes with {entry.Sha256}");
            // (the file keeps its time of change when it gets its name)
            byte[] stamp;
            await using (var file = File.OpenRead(temp)) stamp = Stamp(file, entry);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: attempt > 0);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < Attempts)
                {
                    // Another fetch may have published the image and a machine may already have it open.
                    // Only replace a stale or corrupt copy.
                    if (await IsVerifiedAsync(path, entry, cancellationToken).ConfigureAwait(false)) return Done();
                    // (which Windows refuses while another fetch looks at that copy too, or replaces it)
                    if (attempt > 0) await Task.Delay(AttemptDelay, cancellationToken).ConfigureAwait(false);
                }
            }
            await WriteAtomicallyAsync(path + ".verified", stamp, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(temp);
        }
        return Done();
    }

    // A cached image is hashed in full once; the sidecar records the size, mtime and hash it was checked with
    /// <summary>
    /// The image in the cache, when the release's distros.json was read less than
    /// <see cref="DistroFetchOptions.IndexMaxAge"/> ago and the image it names is there, verified; else null (the
    /// release is asked). Nothing of this touches the network.
    /// </summary>
    private static async Task<string?> FindCachedAsync(string name, DistroFetchOptions? options, CancellationToken cancellationToken)
    {
        var maxAge = options?.IndexMaxAge ?? new DistroFetchOptions().IndexMaxAge;
        if (maxAge <= TimeSpan.Zero) return null;
        string cache = ReleaseCache(ReleaseUrl(options), options);
        string cached = Path.Combine(cache, "distros.json");
        try
        {
            var read = File.GetLastWriteTimeUtc(cached);
            var age = DateTime.UtcNow - read;
            // (a file that is not there has a time long past; one from the future is not trusted either)
            if (age < TimeSpan.Zero || age >= maxAge) return null;
            if (await ReadAsync(cached, cancellationToken).ConfigureAwait(false) is not { } json) return null;
            if (Parse(json).Distros.FirstOrDefault(d => d.Name == name) is not { } entry) return null;
            if (entry.File.Contains('/') || entry.File.Contains('\\') || entry.File.StartsWith('.')) return null;
            string path = Path.Combine(cache, entry.File);
            if (!File.Exists(path) || !await IsVerifiedAsync(path, entry, cancellationToken).ConfigureAwait(false)) return null;
            options?.Progress?.Invoke(new DistroFetchProgress("done", name, entry.Size, entry.Size));
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static async Task<bool> IsVerifiedAsync(string path, DistroIndexEntry entry, CancellationToken cancellationToken)
    {
        // (the stamp is of the file that is hashed, whatever comes to have its name meanwhile)
        await using var file = await OpenAsync(path, cancellationToken).ConfigureAwait(false);
        if (file is null || file.Length != entry.Size) return false;
        string sidecar = path + ".verified";
        byte[] stamp = Stamp(file, entry);
        if (await ReadAsync(sidecar, cancellationToken).ConfigureAwait(false) is { } known && known.AsSpan().SequenceEqual(stamp)) return true;
        string hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
        if (hash != entry.Sha256) return false;
        await WriteAtomicallyAsync(sidecar, stamp, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static byte[] Stamp(FileStream file, DistroIndexEntry entry)
        => Encoding.UTF8.GetBytes($"size={file.Length} mtime={File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks} sha256={entry.Sha256}\n");

    private static string ReleaseCache(string release, DistroFetchOptions? options)
    {
        string root = options?.CacheDirectory ?? DefaultCacheDirectory;
        string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(release)))[..16];
        return Path.Combine(root, "distros", id);
    }

    private static DistroIndex Parse(byte[] json)
        => Utf8Json.Parse(json, static (ref Utf8JsonReader reader) => reader.TokenType == JsonTokenType.Null ? null : ReadIndex(ref reader))
            ?? throw new InvalidDataException("distros.json is empty");

    // distros.json, with Utf8JsonReader (Utf8Json): the names its records' attributes give, what is not known skipped
    private static DistroIndex ReadIndex(ref Utf8JsonReader reader)
    {
        int? abi = null;
        string? @base = null;
        IReadOnlyList<DistroIndexEntry> distros = [];
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("abi"u8)) abi = reader.ReadInt32OrNull();
            else if (reader.ValueTextEquals("base"u8)) @base = reader.ReadString();
            else if (reader.ValueTextEquals("distros"u8)) distros = reader.ReadList(ReadEntry) ?? [];
            else reader.SkipValue();
        }
        return new DistroIndex(abi, @base, distros);
    }

    private static DistroIndexEntry ReadEntry(ref Utf8JsonReader reader)
    {
        string name = "", file = "", sha256 = "", image = "";
        long size = 0;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("name"u8)) name = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("file"u8)) file = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("size"u8)) size = reader.ReadInt64();
            else if (reader.ValueTextEquals("sha256"u8)) sha256 = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("image"u8)) image = reader.ReadString() ?? "";
            else reader.SkipValue();
        }
        return new DistroIndexEntry(name, file, size, sha256, image);
    }

    // Fetches of this process and of others share the cache. On Windows a file is not replaced while another fetch
    // replaces it or reads it, and while it is replaced it can be neither opened nor, for a moment, found: whoever
    // meets that waits a little and looks again.
    private const int Attempts = 20;
    private static readonly TimeSpan AttemptDelay = TimeSpan.FromMilliseconds(25);

    /// <summary>
    /// Publishes a small file whole: whoever reads it finds the one before or this one. Where Windows does not replace
    /// the file that is there, that file stays: what is written so only spares a later fetch some work (the index for
    /// when the network fails, the stamp of an image that has been hashed), and a fetch that finds it out of date
    /// writes it again.
    /// </summary>
    private static async Task WriteAtomicallyAsync(string path, byte[] data, CancellationToken cancellationToken)
    {
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, data, cancellationToken).ConfigureAwait(false);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && OperatingSystem.IsWindows() && attempt < Attempts)
                {
                    if (File.Exists(path)) return;
                    await Task.Delay(AttemptDelay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Opens a file of the cache, which other fetches may replace meanwhile; null: there is none.</summary>
    private static async Task<FileStream?> OpenAsync(string path, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException && (!OperatingSystem.IsWindows() || attempt > 0))
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && OperatingSystem.IsWindows() && attempt < Attempts)
            {
                await Task.Delay(AttemptDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = await OpenAsync(path, cancellationToken).ConfigureAwait(false);
        if (file is null) return null;
        byte[] data = new byte[file.Length];
        await file.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
        return data;
    }

    private static readonly Lazy<HttpClient> SharedHttp = new(() => new HttpClient { Timeout = TimeSpan.FromMinutes(30) });
}
