// SPDX-License-Identifier: GPL-2.0-only
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text;

/// <summary>
/// The repository's linked kernel, kernel/unkernel.link: what eng/build-kernel.sh leaves for eng/update-kernel, which
/// needs neither clang nor Linux's sources. It is a tar archive compressed with Brotli, of the files that both kernels
/// carry for the host ("initrd", "cmdline" and "datadisk") and the links that Rilica makes of the kernels ("unkernel"
/// and "unkernel.smp"). A link is an ar archive of LLVM bitcode, and is here in pieces, one for each of its members
/// ("unkernel/00012"): an object of one kernel is beside the same source's of the other, which it is much like, and
/// both are compressed to four fifths of what they take apart.
/// </summary>
internal static class KernelLink
{
    public static readonly string[] Kernels = ["unkernel", "unkernel.smp"];
    public static readonly string[] Sections = ["initrd", "cmdline", "datadisk"];

    /// <summary>Writes the files of <paramref name="directory"/>. The same files give the same archive.</summary>
    public static void Pack(string directory, string output)
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Ustar, leaveOpen: true))
        {
            foreach (string name in Sections) Write(name, File.ReadAllBytes(Path.Combine(directory, name)));
            var pieces = Kernels.SelectMany(kernel => Split(File.ReadAllBytes(Path.Combine(directory, kernel)))
                .Select((piece, i) => (piece.Source, Name: string.Create(CultureInfo.InvariantCulture, $"{kernel}/{i:D5}"), piece.Bytes)));
            foreach (var (_, name, bytes) in pieces.OrderBy(p => p.Source, StringComparer.Ordinal).ThenBy(p => p.Name, StringComparer.Ordinal))
                Write(name, bytes);

            void Write(string name, ReadOnlyMemory<byte> bytes) => writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = new MemoryStream(bytes.ToArray()),
                ModificationTime = DateTimeOffset.UnixEpoch,
            });
        }
        var source = tar.GetBuffer().AsSpan(0, checked((int)tar.Length));
        byte[] compressed = new byte[BrotliEncoder.GetMaxCompressedLength(source.Length)];
        if (!BrotliEncoder.TryCompress(source, compressed, out int length, quality: 11, window: 24))
            throw new InvalidOperationException("The kernel's links could not be compressed");
        File.WriteAllBytes(output, compressed.AsSpan(0, length));
    }

    /// <summary>
    /// The members of an ar archive, headers included: put together again they are the archive. A link's first member
    /// lists the others with the paths they were linked from ("member 12.o vmlinux.a(kernel/fork.o)").
    /// </summary>
    internal static List<(string Source, ReadOnlyMemory<byte> Bytes)> Split(ReadOnlyMemory<byte> archive)
    {
        const int magic = 8, header = 60;
        if (!archive.Span.StartsWith("!<arch>\n"u8)) throw new InvalidDataException("Not a kernel linked by Rilica");
        var pieces = new List<(string, ReadOnlyMemory<byte>)>();
        var sources = new Dictionary<string, string>();
        for (int start = 0, at = magic; at < archive.Length; start = at)
        {
            var fields = archive.Span.Slice(at, header);
            string name = Encoding.ASCII.GetString(fields[..16]).TrimEnd(' ', '/');
            int size = int.Parse(fields.Slice(48, 10), NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture);
            if (pieces.Count == 0)
            {
                foreach (string line in Encoding.UTF8.GetString(archive.Span.Slice(at + header, size)).Split('\n'))
                    if (line.Split(' ', 3) is ["member", var member, var source]) sources[member] = source;
            }
            at += header + size + (size & 1);
            pieces.Add((sources.GetValueOrDefault(name, ""), archive[start..at]));
        }
        return pieces;
    }

    public static void Unpack(string link, string directory)
    {
        var kernels = Kernels.ToDictionary(name => name, _ => new SortedDictionary<string, byte[]>(StringComparer.Ordinal));
        var missing = new HashSet<string>(Sections);
        using var file = File.OpenRead(link);
        using var brotli = new BrotliStream(file, CompressionMode.Decompress);
        using var reader = new TarReader(brotli);
        while (reader.GetNextEntry() is { } entry)
        {
            using var data = new MemoryStream();
            entry.DataStream?.CopyTo(data);
            if (entry.Name.Split('/') is [var kernel, var piece] && kernels.TryGetValue(kernel, out var pieces)) pieces.Add(piece, data.ToArray());
            else if (missing.Remove(entry.Name)) File.WriteAllBytes(Path.Combine(directory, entry.Name), data.ToArray());
            else throw new InvalidDataException($"{link}: unexpected entry {entry.Name}");
        }
        foreach (var (name, pieces) in kernels)
        {
            if (pieces.Count == 0) missing.Add(name);
            using var kernel = File.Create(Path.Combine(directory, name));
            foreach (byte[] piece in pieces.Values) kernel.Write(piece);
        }
        if (missing.Count != 0) throw new InvalidDataException($"{link} has no {string.Join(", ", missing)}");
    }
}
