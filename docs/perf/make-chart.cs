// Draws the README's performance chart from benchmark.json, as two SVG files beside it:
// benchmark-light.svg and benchmark-dark.svg (README.md picks one by the reader's theme).
//
//   dotnet run docs/perf/make-chart.cs
//
// Each chart of benchmark.json's "charts" is one panel, its bars sorted best first, colored by implementation.
// The SVG is written as text, so nothing renders it here: no browser, no fonts, no packages.

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

// The data beside this script (a file-based app knows its own directory), or the file named on the command line.
var scriptDir = AppContext.GetData("EntryPointFileDirectoryPath") as string ?? Path.GetFullPath(Path.Combine("docs", "perf"));
var jsonPath = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine(scriptDir, "benchmark.json"));
var dir = Path.GetDirectoryName(jsonPath)!;
var doc = JsonNode.Parse(File.ReadAllText(jsonPath)) ?? throw new InvalidDataException($"{jsonPath} is empty");

Config[] configs = [.. doc["configs"]!.AsArray().Select(c => new Config(
    Id: (string)c!["id"]!, Label: (string)c["label"]!, Implementation: (string)c["implementation"]!))];
string[] implementations = [.. configs.Select(c => c.Implementation).Distinct()];

Panel[] panels = [.. doc["charts"]!.AsArray().Select(chart =>
{
    var dataset = (string)chart!["dataset"]!;
    var itemId = (string)chart["item"]!;
    var item = doc["datasets"]![dataset]!["items"]!.AsArray().First(i => (string)i!["id"]! == itemId)!;
    var higherIsBetter = (string)item["better"]! == "higher";
    var scale = (double)chart["scale"]!;
    Bar[] bars = [.. configs
        .Select(c => (Config: c, Value: (double?)item["values"]![c.Id]))
        .Where(b => b.Value is not null)
        .Select(b => new Bar(b.Config, b.Value!.Value * scale))];
    bars = higherIsBetter ? [.. bars.OrderByDescending(b => b.Value)] : [.. bars.OrderBy(b => b.Value)];
    return new Panel((string)chart["title"]!, (string)chart["subtitle"]!, bars,
        Decimals: (int)chart["decimals"]!, Suffix: (string)chart["suffix"]!);
})];

var meta = doc["meta"]!;
var versions = meta["versions"]!.AsObject().Select(v => $"{v.Key} {(string)v.Value!}");
var footer = $"Measured {(string)meta["measured"]!} on {(string)meta["host"]!}. {string.Join(", ", versions)}. " +
    $"{(string)meta["method"]!} Data and script: docs/perf.";

foreach (var theme in Theme.All)
{
    var path = Path.Combine(dir, $"benchmark-{theme.Name}.svg");
    File.WriteAllText(path, Svg.Draw(panels, implementations, footer, theme));
    Console.WriteLine($"wrote {path}");
}

record Config(string Id, string Label, string Implementation);
record Bar(Config Config, double Value);
record Panel(string Title, string Subtitle, Bar[] Bars, int Decimals, string Suffix);

// The first three categorical slots of the palette, each stepped for its surface (checked for contrast and
// color-vision deficiency on #ffffff and on GitHub's dark #0d1117); every bar also carries its name and value.
record Theme(string Name, string Surface, string Text, string Muted, string[] Series)
{
    public static readonly Theme[] All =
    [
        new("light", "#ffffff", "#191919", "#5c5c5c", ["#257de0", "#f47230", "#00b894"]),
        new("dark", "#0d1117", "#e6edf3", "#9da7b3", ["#338ced", "#e76624", "#00a888"]),
    ];
}

static class Svg
{
    const double Width = 1280, Pad = 32, Gap = 28, RowHeight = 26, NameWidth = 150, ValueWidth = 70;
    const string Font = "-apple-system, BlinkMacSystemFont, 'Segoe UI', 'Noto Sans', Helvetica, Arial, sans-serif";

    public static string Draw(Panel[] panels, string[] implementations, string footer, Theme theme)
    {
        var rows = panels.Max(p => p.Bars.Length);
        var footerLines = Wrap(footer, 195);
        var top = 150.0;
        var footerTop = top + 46 + rows * RowHeight + 22;
        var height = footerTop + footerLines.Count * 17 + Pad - 8;

        var svg = new StringBuilder();
        svg.AppendLine(Inv($"""<svg xmlns="http://www.w3.org/2000/svg" width="{Width}" height="{height}" viewBox="0 0 {Width} {height}" font-family="{Font}">"""));
        svg.AppendLine($"""  <title>Rulidot vs go-linux vs cs-linux: {Escape(string.Join("; ", panels.Select(p => p.Title)))}</title>""");
        svg.AppendLine(Inv($"""  <rect width="{Width}" height="{height}" fill="{theme.Surface}"/>"""));
        svg.AppendLine(Text(Pad, 54, "Rulidot vs go-linux vs cs-linux", 22, theme.Text, bold: true));
        svg.AppendLine(Text(Pad, 80, "Same x64 host, same linux/arm64 images. Each chart is sorted best first.", 13, theme.Muted));

        var x = Pad;
        for (var i = 0; i < implementations.Length; i++)
        {
            svg.AppendLine(Inv($"""  <rect x="{x}" y="96" width="12" height="12" rx="3" fill="{theme.Series[i]}"/>"""));
            svg.AppendLine(Text(x + 18, 107, implementations[i], 13, theme.Muted));
            x += 18 + implementations[i].Length * 7.5 + 22;
        }

        var panelWidth = (Width - 2 * Pad - (panels.Length - 1) * Gap) / panels.Length;
        for (var p = 0; p < panels.Length; p++)
        {
            var panel = panels[p];
            var left = Pad + p * (panelWidth + Gap);
            svg.AppendLine(Text(left, top, panel.Title, 15, theme.Text, bold: true));
            svg.AppendLine(Text(left, top + 19, panel.Subtitle, 12, theme.Muted));

            var trackLeft = left + NameWidth;
            var trackWidth = panelWidth - NameWidth - ValueWidth - 8;
            var max = panel.Bars.Max(b => b.Value);
            for (var r = 0; r < panel.Bars.Length; r++)
            {
                var bar = panel.Bars[r];
                var y = top + 46 + r * RowHeight;
                var color = theme.Series[Array.IndexOf(implementations, bar.Config.Implementation)];
                var value = bar.Value.ToString($"F{panel.Decimals}", CultureInfo.InvariantCulture) + panel.Suffix;
                svg.AppendLine(Text(left, y + 4, bar.Config.Label, 12.5, theme.Text));
                svg.AppendLine(Inv($"""  <rect x="{trackLeft}" y="{y - 7}" width="{Math.Max(2, bar.Value / max * trackWidth):0.##}" height="14" rx="3" fill="{color}"/>"""));
                svg.AppendLine(Text(left + panelWidth, y + 4, value, 12.5, theme.Text, bold: r == 0, anchor: "end"));
            }
        }

        for (var l = 0; l < footerLines.Count; l++)
            svg.AppendLine(Text(Pad, footerTop + l * 17, footerLines[l], 11.5, theme.Muted));
        svg.AppendLine("</svg>");
        return svg.ToString();
    }

    static string Text(double x, double y, string text, double size, string fill, bool bold = false, string anchor = "start") =>
        Inv($"""  <text x="{x:0.##}" y="{y:0.##}" font-size="{size}" fill="{fill}"{(bold ? " font-weight=\"700\"" : "")}{(anchor == "start" ? "" : $" text-anchor=\"{anchor}\"")}>{Escape(text)}</text>""");

    static List<string> Wrap(string text, int width)
    {
        List<string> lines = [];
        var line = new StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width)
            {
                lines.Add(line.ToString());
                line.Clear();
            }
            line.Append(line.Length > 0 ? " " : "").Append(word);
        }
        if (line.Length > 0) lines.Add(line.ToString());
        return lines;
    }

    static string Escape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
