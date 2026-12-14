using System.Text.Json.Nodes;

namespace Rulidot.Containers.DockerCli;

/// <summary>A command: its path (<c>container ls</c>), its usage line and what it does.</summary>
internal sealed record CommandInfo(string Path, string Usage, string Description, Func<Cli, IReadOnlyList<string>, Task<int>> Run);

/// <summary>What a command works with: the daemon, and the end of the process.</summary>
internal sealed class Cli(EngineClient engine, CancellationToken cancellation)
{
    public EngineClient Engine { get; } = engine;

    public CancellationToken Cancellation { get; } = cancellation;

    public Task<JsonNode?> GetAsync(string path) => Engine.JsonAsync(HttpMethod.Get, path, cancellationToken: Cancellation);

    public Task<JsonNode?> PostAsync(string path, JsonNode? body = null) => Engine.JsonAsync(HttpMethod.Post, path, body, Cancellation);

    public Task SendAsync(HttpMethod method, string path, JsonNode? body = null) => Engine.SendAndCheckAsync(method, path, body, Cancellation);

    /// <summary>Runs <paramref name="action"/> for each item; the errors, in order (the Docker CLI goes on after one).</summary>
    public static async Task<List<Exception>> EachAsync(IEnumerable<string> items, Func<string, Task> action)
    {
        var errors = new List<Exception>();
        foreach (string item in items)
        {
            try
            {
                await action(item);
            }
            catch (Exception e) when (e is EngineApiException or CliException)
            {
                errors.Add(e);
            }
        }
        return errors;
    }

    /// <summary>An error as the Docker CLI prints it.</summary>
    public static string Describe(Exception e) => e switch
    {
        EngineApiException => $"Error response from daemon: {e.Message}",
        _ => e.Message,
    };

    /// <summary>Throws the errors as one, one line each, as Go's <c>errors.Join</c> prints them.</summary>
    public static void ThrowIfAny(List<Exception> errors)
    {
        if (errors.Count > 0) throw new CliException(string.Join('\n', errors.Select(Describe)));
    }
}

/// <summary>
/// <c>docker</c> for Rulidot: the Docker CLI's commands, flags, output and exit codes, as tools that run the CLI rely on
/// them (.NET Aspire's DCP above all), made of calls to a Docker Engine API daemon such as <c>rulic daemon</c>.
/// </summary>
internal static class Program
{
    /// <summary>The version this CLI reports: the Docker version Rulidot's daemon reports (DockerApiServer.DefaultVersion).</summary>
    public const string Version = "28.0.4-rulidot";

    private static readonly Dictionary<string, CommandInfo> s_commands = Commands.All().ToDictionary(c => c.Path, StringComparer.Ordinal);

    private static readonly string[] s_managementCommands = ["container", "image", "network", "volume", "system", "builder"];

    /// <summary>The command running, for the usage of its errors.</summary>
    private static CommandInfo? s_current;

    public static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        return await RunAsync(args, cancellation.Token);
    }

    /// <summary>Runs a command line and returns its exit code, its errors written to stderr.</summary>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default, string? dockerHost = null)
    {
        s_current = null;
        try
        {
            return await DispatchAsync(args, dockerHost ?? Environment.GetEnvironmentVariable("DOCKER_HOST"), cancellationToken);
        }
        catch (CliException e) when (e.Message == "help" && e.ExitCode == 0)
        {
            Std.WriteLine(s_current is { } command ? $"Usage:  docker {command.Path} {command.Usage}\n\n{command.Description}" : TopUsage());
            return 0;
        }
        catch (UsageException e)
        {
            string usage = s_current is { } command
                ? $"\n\nUsage:  docker {command.Path} {command.Usage}\n\nRun 'docker {command.Path} --help' for more information"
                : "\n\nRun 'docker --help' for more information";
            Std.Error((e.ExitCode == 125 ? e.Message : $"docker: {e.Message}") + usage);
            return e.ExitCode;
        }
        catch (EngineApiException e)
        {
            Std.Error(Cli.Describe(e));
            return 1;
        }
        catch (EngineConnectException e)
        {
            Std.Error(OperatingSystem.IsWindows() ? $"error during connect: {e.Message}" : e.Message);
            return 1;
        }
        catch (CliException e)
        {
            if (e.Message.Length > 0) Std.Error(e.Message);
            return e.ExitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Std.Error(e.Message);
            return 1;
        }
    }

    private static async Task<int> DispatchAsync(IReadOnlyList<string> args, string? dockerHost, CancellationToken cancellationToken)
    {
        // Global options, before the command
        int i = 0;
        for (; i < args.Count && args[i].StartsWith('-'); i++)
        {
            string arg = args[i];
            int eq = arg.IndexOf('=');
            string name = eq < 0 ? arg : arg[..eq];
            string Value() => eq >= 0 ? arg[(eq + 1)..] : ++i < args.Count ? args[i] : throw new UsageException($"flag needs an argument: {name}");
            switch (name)
            {
                case "-v" or "--version":
                    Std.WriteLine($"Docker version {Version}, build rulidot");
                    return 0;
                case "-h" or "--help":
                    Std.WriteLine(TopUsage());
                    return 0;
                case "-H" or "--host":
                    dockerHost = Value();
                    break;
                case "-c" or "--context":
                    if (Value() is not ("default" or "")) throw new CliException("this CLI only has the default context (set DOCKER_HOST or -H to choose the daemon)");
                    break;
                case "--config" or "-l" or "--log-level" or "--tlscacert" or "--tlscert" or "--tlskey":
                    Value();
                    break;
                case "-D" or "--debug" or "--tls" or "--tlsverify":
                    break;
                default:
                    throw new UsageException($"unknown flag: {name}");
            }
        }
        if (i >= args.Count)
        {
            Std.WriteLine(TopUsage());
            return 0;
        }

        string path = args[i++];
        if (s_managementCommands.Contains(path))
        {
            if (i >= args.Count || args[i] is "--help" or "-h")
            {
                Std.WriteLine(string.Join('\n', s_commands.Values.Where(c => c.Path.StartsWith(path + " ", StringComparison.Ordinal)).Select(c => $"  {c.Path[(path.Length + 1)..],-12}{c.Description}")));
                return 0;
            }
            path += " " + args[i++];
        }
        if (!s_commands.TryGetValue(path, out var command))
        {
            if (path.Contains(' ')) s_current = new(path[..path.IndexOf(' ')], "COMMAND", "", (_, _) => Task.FromResult(0));
            throw new UsageException($"unknown command: docker {path}", 1);
        }
        s_current = command;
        var cli = new Cli(new EngineClient(DockerHost.Parse(dockerHost)), cancellationToken);
        return await command.Run(cli, args.Skip(i).ToList());
    }

    private static string TopUsage()
        => "Usage:  docker [OPTIONS] COMMAND [ARG...]\n\n"
         + "A Docker-compatible CLI for Rulidot (a client of a Docker Engine API daemon such as `rulic daemon`)\n\n"
         + "Commands:\n"
         + string.Join('\n', s_commands.Values.Where(c => !c.Path.Contains(' ')).Select(c => $"  {c.Path,-12}{c.Description}"))
         + "\n\nManagement Commands:\n  container   Manage containers\n  image       Manage images\n  network     Manage networks\n  volume      Manage volumes\n  system      Manage Docker\n\n"
         + "Global Options:\n  -H, --host string   Daemon socket to connect to (default: DOCKER_HOST, or "
         + DockerHost.Default + ")\n  -v, --version       Print version information and quit";
}
