using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Rulidot.Host;

namespace Rulidot.Containers.Registry;

/// <summary>Credentials for a registry: a user name and password, or a token.</summary>
public sealed record RegistryCredential
{
    public string? Username { get; init; }
    public string? Password { get; init; }

    /// <summary>A refresh token for the registry's token endpoint (what <c>docker login</c> keeps for some registries).</summary>
    public string? IdentityToken { get; init; }

    /// <summary>A bearer token sent to the registry as it is.</summary>
    public string? RegistryToken { get; init; }
}

/// <summary>Finds the credentials for a registry.</summary>
public interface IRegistryCredentialProvider
{
    /// <param name="registry">The registry as references name it: <c>docker.io</c>, <c>ghcr.io</c>, <c>localhost:5000</c>.</param>
    /// <returns>The credentials, or null to pull anonymously.</returns>
    ValueTask<RegistryCredential?> GetCredentialAsync(string registry, CancellationToken cancellationToken);
}

/// <summary>
/// The credentials <c>docker login</c> keeps: <c>config.json</c> in <c>DOCKER_CONFIG</c> or <c>~/.docker</c>, with its
/// <c>credHelpers</c> (a helper per registry), <c>credsStore</c> (a helper for all of them) and <c>auths</c>
/// (base64 <c>user:password</c> or tokens in the file). A helper is the program <c>docker-credential-NAME</c>, run with
/// <c>get</c> and the server's address on its input.
/// </summary>
public sealed class DockerConfigCredentials : IRegistryCredentialProvider
{
    private const string DockerHubServer = "https://index.docker.io/v1/";
    private readonly string _configPath;

    /// <param name="configPath">The <c>config.json</c> to read; default: the one the docker CLI reads.</param>
    public DockerConfigCredentials(string? configPath = null)
    {
        _configPath = configPath ?? Path.Combine(
            Environment.GetEnvironmentVariable("DOCKER_CONFIG") is { Length: > 0 } dir
                ? dir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker"),
            "config.json");
    }

    public async ValueTask<RegistryCredential?> GetCredentialAsync(string registry, CancellationToken cancellationToken)
    {
        if (!File.Exists(_configPath)) return null;
        DockerConfigFile? config;
        try
        {
            config = CredentialsJson.Parse(await File.ReadAllBytesAsync(_configPath, cancellationToken), CredentialsJson.ReadDockerConfig);
        }
        catch (JsonException)
        {
            return null;
        }
        if (config is null) return null;

        string? helper = config.CredHelpers?.FirstOrDefault(h => SameRegistry(h.Key, registry)).Value ?? config.CredsStore;
        if (helper is { Length: > 0 })
        {
            var fromHelper = await RunHelperAsync(helper, ServerAddress(registry, config), cancellationToken);
            if (fromHelper is not null) return fromHelper;
        }

        foreach (var (key, entry) in config.Auths ?? [])
        {
            if (!SameRegistry(key, registry)) continue;
            if (entry.Auth is { Length: > 0 } auth)
            {
                string decoded;
                try { decoded = Encoding.UTF8.GetString(Convert.FromBase64String(auth)); }
                catch (FormatException) { continue; }
                int colon = decoded.IndexOf(':');
                if (colon > 0)
                    return new RegistryCredential { Username = decoded[..colon], Password = decoded[(colon + 1)..], IdentityToken = Empty(entry.IdentityToken) };
            }
            if (entry.Username is { Length: > 0 } || entry.IdentityToken is { Length: > 0 } || entry.RegistryToken is { Length: > 0 })
                return new RegistryCredential
                {
                    Username = Empty(entry.Username), Password = Empty(entry.Password),
                    IdentityToken = Empty(entry.IdentityToken), RegistryToken = Empty(entry.RegistryToken),
                };
        }
        return null;
    }

    private static string? Empty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>Whether a key of <c>auths</c> or <c>credHelpers</c> (a host or a URL) names the registry.</summary>
    internal static bool SameRegistry(string key, string registry)
    {
        string host = key;
        int scheme = host.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) host = host[(scheme + 3)..];
        int slash = host.IndexOf('/');
        if (slash >= 0) host = host[..slash];
        return Normalize(host) == Normalize(registry);

        static string Normalize(string name) => name.ToLowerInvariant() switch
        {
            "index.docker.io" or "registry-1.docker.io" or "registry.hub.docker.com" => ImageReference.DockerHub,
            var other => other,
        };
    }

    /// <summary>The address a helper knows the registry by: Docker Hub's v1 URL, else the key it was stored under.</summary>
    private static string ServerAddress(string registry, DockerConfigFile config)
    {
        if (registry == ImageReference.DockerHub) return DockerHubServer;
        return config.Auths?.Keys.FirstOrDefault(k => SameRegistry(k, registry)) ?? registry;
    }

    private static async Task<RegistryCredential?> RunHelperAsync(string helper, string server, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("docker-credential-" + helper, "get")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;    // no such helper: the file's own entries, if any
        }
        using (process)
        {
            try
            {
                await process.StandardInput.WriteAsync(server);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // It exited without reading: its exit code says why
            }
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode != 0) return null;    // "credentials not found in native keychain"
            HelperCredential? found;
            try { found = CredentialsJson.Parse(Encoding.UTF8.GetBytes(await output), CredentialsJson.ReadHelperCredential); }
            catch (JsonException) { return null; }
            _ = await error;
            if (found is null || string.IsNullOrEmpty(found.Secret)) return null;
            return found.Username == "<token>"
                ? new RegistryCredential { IdentityToken = found.Secret }
                : new RegistryCredential { Username = found.Username, Password = found.Secret };
        }
    }
}

internal sealed record DockerConfigFile
{
    public Dictionary<string, DockerAuthEntry>? Auths { get; init; }
    public Dictionary<string, string>? CredHelpers { get; init; }
    public string? CredsStore { get; init; }
}

internal sealed record DockerAuthEntry
{
    public string? Auth { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? IdentityToken { get; init; }
    public string? RegistryToken { get; init; }
}

internal sealed record HelperCredential
{
    public string? ServerURL { get; init; }
    public string? Username { get; init; }
    public string? Secret { get; init; }
}

internal sealed record TokenResponse
{
    public string? Token { get; init; }
    public string? AccessToken { get; init; }
}

internal sealed record RegistryErrors
{
    public IReadOnlyList<RegistryError>? Errors { get; init; }
}

internal sealed record RegistryError
{
    public string? Code { get; init; }
    public string? Message { get; init; }
}

/// <summary>
/// The JSON of credentials and of the registries' answers (the Docker CLI's config.json, a credential helper's answer,
/// a token, the errors of the registry API), read with <see cref="Utf8JsonReader"/>: the names of properties whatever
/// the case of their letters, comments and trailing commas passed over, what is not known skipped.
/// </summary>
internal static class CredentialsJson
{
    private static readonly JsonReaderOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The document's value; null when it is <c>null</c>.</summary>
    public static T? Parse<T>(ReadOnlySpan<byte> json, JsonValueReader<T> read) where T : class
        => Utf8Json.Parse(json, (ref Utf8JsonReader reader) => reader.TokenType == JsonTokenType.Null ? null : read(ref reader), Options);

    public static DockerConfigFile ReadDockerConfig(ref Utf8JsonReader reader)
    {
        Dictionary<string, DockerAuthEntry>? auths = null;
        Dictionary<string, string>? credHelpers = null;
        string? credsStore = null;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.NameIsIgnoringCase("auths")) auths = reader.ReadDictionary(ReadAuthEntry);
            else if (reader.NameIsIgnoringCase("credHelpers")) credHelpers = reader.ReadStringDictionary();
            else if (reader.NameIsIgnoringCase("credsStore")) credsStore = reader.ReadString();
            else reader.SkipValue();
        }
        return new DockerConfigFile { Auths = auths, CredHelpers = credHelpers, CredsStore = credsStore };
    }

    // (an entry that is null is one with nothing in it)
    private static DockerAuthEntry ReadAuthEntry(ref Utf8JsonReader reader)
    {
        string? auth = null, username = null, password = null, identityToken = null, registryToken = null;
        if (reader.TokenType == JsonTokenType.Null) return new DockerAuthEntry();
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.NameIsIgnoringCase("auth")) auth = reader.ReadString();
            else if (reader.NameIsIgnoringCase("username")) username = reader.ReadString();
            else if (reader.NameIsIgnoringCase("password")) password = reader.ReadString();
            else if (reader.NameIsIgnoringCase("identitytoken")) identityToken = reader.ReadString();
            else if (reader.NameIsIgnoringCase("registrytoken")) registryToken = reader.ReadString();
            else reader.SkipValue();
        }
        return new DockerAuthEntry { Auth = auth, Username = username, Password = password, IdentityToken = identityToken, RegistryToken = registryToken };
    }

    public static HelperCredential ReadHelperCredential(ref Utf8JsonReader reader)
    {
        string? serverUrl = null, username = null, secret = null;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.NameIsIgnoringCase("ServerURL")) serverUrl = reader.ReadString();
            else if (reader.NameIsIgnoringCase("Username")) username = reader.ReadString();
            else if (reader.NameIsIgnoringCase("Secret")) secret = reader.ReadString();
            else reader.SkipValue();
        }
        return new HelperCredential { ServerURL = serverUrl, Username = username, Secret = secret };
    }

    public static TokenResponse ReadTokenResponse(ref Utf8JsonReader reader)
    {
        string? token = null, accessToken = null;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.NameIsIgnoringCase("token")) token = reader.ReadString();
            else if (reader.NameIsIgnoringCase("access_token")) accessToken = reader.ReadString();
            else reader.SkipValue();
        }
        return new TokenResponse { Token = token, AccessToken = accessToken };
    }

    public static RegistryErrors ReadRegistryErrors(ref Utf8JsonReader reader)
    {
        IReadOnlyList<RegistryError>? errors = null;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.NameIsIgnoringCase("errors")) errors = reader.ReadList(ReadRegistryError);
            else reader.SkipValue();
        }
        return new RegistryErrors { Errors = errors };
    }

    private static RegistryError ReadRegistryError(ref Utf8JsonReader reader)
    {
        string? code = null, message = null;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.NameIsIgnoringCase("code")) code = reader.ReadString();
            else if (reader.NameIsIgnoringCase("message")) message = reader.ReadString();
            else reader.SkipValue();
        }
        return new RegistryError { Code = code, Message = message };
    }
}
