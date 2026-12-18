using System.Security.Cryptography;
using System.Text;
using Rulidot.Containers.Sandboxes;

namespace Rulidot.Containers.Test;

/// <summary>
/// The agent's program of the guest's (rulidoc), which the repository carries built (eng/build-rulidoc.sh): what
/// Rulidot.Containers has of it is built from the source beside it.
/// </summary>
public class RulidocTests
{
    [Fact]
    public void TheRepositorysRulidocIsBuiltFromItsSource()
    {
        string? source = null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null && source is null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "src", "Rulidot.Containers", "Sandboxes", "Agent", "rulidoc.c");
            if (File.Exists(candidate)) source = candidate;
        }
        Assert.SkipWhen(source is null, "the repository's rulidoc.c was not found");
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(source!).Replace("\r", ""))));

        using var stream = typeof(Sandbox).Assembly.GetManifestResourceStream("agent/rulidoc");
        Assert.NotNull(stream);
        var binary = new byte[stream.Length];
        stream.ReadExactly(binary);
        // A static AArch64 program (ELF, e_machine 183), built from this source
        Assert.Equal("\u007fELF"u8.ToArray(), binary[..4]);
        Assert.Equal(183, BitConverter.ToUInt16(binary, 18));
        Assert.True(binary.AsSpan().IndexOf(Encoding.ASCII.GetBytes("rulidoc-source " + hash)) >= 0,
            "src/Rulidot.Containers/Sandboxes/Agent/rulidoc is not built from rulidoc.c as it is: run eng/build-rulidoc.sh");
    }
}
