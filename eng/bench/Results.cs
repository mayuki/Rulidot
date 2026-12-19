using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rulidot.Bench;

/// <summary>One value of one run (a line of runs.jsonl; docs/benchmarks.md, Results).</summary>
public sealed record Sample
{
    public required string Subject { get; init; }
    public required string Workload { get; init; }
    public int Revision { get; init; }
    public required string Step { get; init; }
    public int Round { get; init; }
    public int Repeat { get; init; }
    /// <summary>Null: the step failed, timed out or cannot run (Error says which).</summary>
    public double? Value { get; init; }
    public string Unit { get; init; } = "ms";
    public int? Rc { get; init; }
    public string? Digest { get; init; }
    public string? Error { get; init; }
    public DateTimeOffset When { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>A line the guest printed: "@@ NAME rc=R ms=T [DIGEST]" or "@@ NAME value=V unit=U [DIGEST]", with the
/// "## " lines after it (what a failed step printed last).</summary>
public sealed record GuestLine(string Name, int? Rc, double? Value, string Unit, string? Digest)
{
    public List<string> Detail { get; } = [];
}

public static partial class GuestOutput
{
    [GeneratedRegex(@"^@@ (\S+)((?: \S+)*)\s*$")]
    private static partial Regex Line();

    public static List<GuestLine> Parse(string text)
    {
        var lines = new List<GuestLine>();
        foreach (var raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("## ", StringComparison.Ordinal) && lines.Count > 0) { lines[^1].Detail.Add(line[3..]); continue; }
            var m = Line().Match(line);
            if (!m.Success) continue;
            int? rc = null; double? value = null; string unit = "ms"; string? digest = null;
            foreach (var token in m.Groups[2].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = token.IndexOf('=');
                if (eq < 0) { digest = token == "-" ? null : token; continue; }
                string key = token[..eq], v = token[(eq + 1)..];
                switch (key)
                {
                    case "rc": rc = int.TryParse(v, out int r) ? r : null; break;
                    case "ms": value = Number(v); unit = "ms"; break;
                    case "s": value = Number(v); unit = "s"; break;
                    case "value": value = Number(v); break;
                    case "unit": unit = v; break;
                }
            }
            lines.Add(new GuestLine(m.Groups[1].Value, rc, value, unit, digest));
        }
        return lines;
    }

    static double? Number(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : null;
}

/// <summary>The statistics of one value of one subject.</summary>
public sealed record Summary(string Subject, string Workload, string Step, string Unit, int N, int Failed, double? Median,
    double? Least, double? Most, double? Q1, double? Q3, IReadOnlyList<string> Digests, string? Error)
{
    /// <summary>(Q3 - Q1) / median.</summary>
    public double Spread => Median is > 0 && Q1 is { } a && Q3 is { } b ? (b - a) / Median.Value : 0;
}

public static class Stats
{
    public static double Quantile(IReadOnlyList<double> sorted, double q)
    {
        if (sorted.Count == 1) return sorted[0];
        double pos = (sorted.Count - 1) * q;
        int lo = (int)Math.Floor(pos), hi = (int)Math.Ceiling(pos);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }

    public static Summary Summarize(string subject, string workload, string step, IEnumerable<Sample> samples)
    {
        var all = samples.ToList();
        var values = all.Where(s => s.Value is not null).Select(s => s.Value!.Value).Order().ToList();
        var digests = all.Where(s => s.Digest is not null).Select(s => s.Digest!).Distinct().Order().ToList();
        string unit = all.FirstOrDefault()?.Unit ?? "ms";
        string? error = all.Where(s => s.Error is not null).Select(s => s.Error).FirstOrDefault();
        if (values.Count == 0) return new Summary(subject, workload, step, unit, 0, all.Count, null, null, null, null, null, digests, error);
        return new Summary(subject, workload, step, unit, values.Count, all.Count - values.Count, Quantile(values, 0.5), values[0], values[^1],
            Quantile(values, 0.25), Quantile(values, 0.75), digests, error);
    }

    /// <summary>lower or higher, from the metric's spec or its unit.</summary>
    public static string Better(string unit, MetricSpec? spec)
        => spec?.Better ?? (unit is "req/s" or "tps" or "score" or "MB/s" or "MiB/s" or "ops/s" or "runs/min" ? "higher" : "lower");
}

/// <summary>A run's results directory: runs.jsonl, meta.json, summary.json, report.md.</summary>
public sealed class ResultsWriter : IDisposable
{
    public string Directory { get; }
    readonly StreamWriter runs;
    readonly List<Sample> samples = [];

    public IReadOnlyList<Sample> Samples => samples;

    public ResultsWriter(string directory)
    {
        Directory = directory;
        System.IO.Directory.CreateDirectory(directory);
        runs = new StreamWriter(Path.Combine(directory, "runs.jsonl"), append: true, new UTF8Encoding(false)) { AutoFlush = true };
    }

    public void Add(Sample sample)
    {
        lock (samples)
        {
            samples.Add(sample);
            runs.WriteLine(JsonSerializer.Serialize(sample, Json.Line));
        }
    }

    public void WriteJson(string name, object value) => File.WriteAllText(Path.Combine(Directory, name), JsonSerializer.Serialize(value, Json.Options) + "\n");

    public void Dispose() => runs.Dispose();

    public static List<Sample> ReadRuns(string directory)
        => [.. File.ReadLines(Path.Combine(directory, "runs.jsonl")).Where(l => l.Length > 0).Select(l => JsonSerializer.Deserialize<Sample>(l, Json.Options)!)];
}

/// <summary>meta.json: the host, the subjects, the workloads and the inputs of a run.</summary>
public sealed record Meta
{
    public required string Command { get; init; }
    public required DateTimeOffset Started { get; init; }
    public DateTimeOffset? Finished { get; set; }
    public required HostInfo Host { get; init; }
    public required string Tier { get; init; }
    public required int Rounds { get; init; }
    public required List<MetaSubject> Subjects { get; init; }
    public required Dictionary<string, int> Workloads { get; init; }
    public Dictionary<string, string> Inputs { get; init; } = [];
    public List<string> Notes { get; init; } = [];
    public string? MemoryMeasure { get; set; }
}

public sealed record MetaSubject(string Id, string Label, string Implementation, string Engine, string Executable, string Version, string Build, Dictionary<string, string> Env, string? Mode);
