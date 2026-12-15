namespace Rulidot.Containers.DockerCli;

/// <summary>
/// A mistake in the command line. Flag errors exit with 125 and are written as they are; argument errors (the wrong
/// number of them, an unknown command) exit with 1 and are written after <c>docker: </c>, as Docker 29 writes them.
/// </summary>
internal sealed class UsageException(string message, int exitCode = 125) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
}

/// <summary>An error of the command that is not the daemon's: written as <c>Error: ...</c> unless <see cref="Raw"/>.</summary>
internal sealed class CliException(string message, int exitCode = 1, bool raw = false) : Exception(message)
{
    public int ExitCode { get; } = exitCode;

    public bool Raw { get; } = raw;
}

internal enum FlagKind
{
    /// <summary><c>--flag</c>, <c>--flag=false</c>, <c>-f</c>, <c>-abc</c>.</summary>
    Bool,

    /// <summary><c>--flag value</c>, <c>--flag=value</c>, <c>-f value</c>, <c>-fvalue</c>; the last one counts.</summary>
    Value,

    /// <summary>A value flag that can be repeated, all values kept.</summary>
    List,
}

/// <summary>The flags of one command, parsed as the Docker CLI's (pflag) parses them.</summary>
internal sealed class FlagSet
{
    private readonly Dictionary<string, (string Name, FlagKind Kind)> _long = new(StringComparer.Ordinal);
    private readonly Dictionary<char, (string Name, FlagKind Kind)> _short = [];

    public FlagSet Add(string name, FlagKind kind = FlagKind.Bool, char shorthand = default, params string[] aliases)
    {
        _long[name] = (name, kind);
        foreach (string alias in aliases) _long[alias] = (name, kind);
        if (shorthand != default) _short[shorthand] = (name, kind);
        return this;
    }

    /// <summary>
    /// Parses <paramref name="args"/>. With <paramref name="interspersed"/> false, flags end at the first positional
    /// argument (<c>run IMAGE CMD -x</c>: <c>-x</c> is the container's).
    /// </summary>
    public ParsedArgs Parse(IReadOnlyList<string> args, bool interspersed = true)
    {
        var result = new ParsedArgs();
        bool flagsDone = false;
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (flagsDone || arg == "-" || !arg.StartsWith('-'))
            {
                result.Positionals.Add(arg);
                if (!interspersed) flagsDone = true;
                continue;
            }
            if (arg == "--")
            {
                flagsDone = true;
                continue;
            }
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                string body = arg[2..];
                int eq = body.IndexOf('=');
                string name = eq < 0 ? body : body[..eq];
                if (name is "help") throw new CliException("help", 0);
                if (!_long.TryGetValue(name, out var flag)) throw new UsageException($"unknown flag: --{name}");
                if (flag.Kind == FlagKind.Bool)
                    result.SetBool(flag.Name, eq < 0 ? "true" : body[(eq + 1)..]);
                else if (eq >= 0)
                    result.AddValue(flag.Name, body[(eq + 1)..], flag.Kind);
                else if (i + 1 < args.Count)
                    result.AddValue(flag.Name, args[++i], flag.Kind);
                else
                    throw new UsageException($"flag needs an argument: --{name}");
                continue;
            }
            // Shorthands: -it, -a=false, -e VALUE, -eVALUE
            for (int j = 1; j < arg.Length; j++)
            {
                char c = arg[j];
                if (!_short.TryGetValue(c, out var flag)) throw new UsageException($"unknown shorthand flag: '{c}' in {arg}");
                if (flag.Kind == FlagKind.Bool)
                {
                    if (j + 1 < arg.Length && arg[j + 1] == '=')
                    {
                        result.SetBool(flag.Name, arg[(j + 2)..]);
                        break;
                    }
                    result.SetBool(flag.Name, "true");
                    continue;
                }
                string rest = arg[(j + 1)..];
                if (rest.StartsWith('=')) rest = rest[1..];
                if (rest.Length > 0) result.AddValue(flag.Name, rest, flag.Kind);
                else if (i + 1 < args.Count) result.AddValue(flag.Name, args[++i], flag.Kind);
                else throw new UsageException($"flag needs an argument: '{c}' in -{c}");
                break;
            }
        }
        return result;
    }
}

/// <summary>The flags and positional arguments of a command line.</summary>
internal sealed class ParsedArgs
{
    private readonly Dictionary<string, bool> _bools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);

    public List<string> Positionals { get; } = [];

    public void SetBool(string name, string value) => _bools[name] = value switch
    {
        "true" or "1" or "t" or "T" or "TRUE" or "True" => true,
        "false" or "0" or "f" or "F" or "FALSE" or "False" => false,
        _ => throw new UsageException($"invalid argument \"{value}\" for \"--{name}\" flag: strconv.ParseBool: parsing \"{value}\": invalid syntax"),
    };

    public void AddValue(string name, string value, FlagKind kind)
    {
        if (!_values.TryGetValue(name, out var list)) _values[name] = list = [];
        if (kind == FlagKind.Value) list.Clear();
        list.Add(value);
    }

    public bool Bool(string name, bool fallback = false) => _bools.TryGetValue(name, out bool value) ? value : fallback;

    public bool Has(string name) => _bools.ContainsKey(name) || _values.ContainsKey(name);

    public string? Value(string name) => _values.TryGetValue(name, out var list) && list.Count > 0 ? list[^1] : null;

    public IReadOnlyList<string> Values(string name) => _values.TryGetValue(name, out var list) ? list : [];

    public void RequirePositionals(string command, int min, int max = int.MaxValue)
    {
        if (Positionals.Count >= min && Positionals.Count <= max) return;
        string expected = (min, max) switch
        {
            (0, 0) => "accepts no arguments",
            _ when min == max => $"requires {Arguments(min)}",
            (_, int.MaxValue) => $"requires at least {Arguments(min)}",
            (0, _) => $"requires at most {Arguments(max)}",
            _ => $"requires at least {min} and at most {Arguments(max)}",
        };
        throw new UsageException($"'docker {command}' {expected}", 1);

        static string Arguments(int n) => n == 1 ? "1 argument" : $"{n} arguments";
    }
}
