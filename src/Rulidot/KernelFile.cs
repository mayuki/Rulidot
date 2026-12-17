using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Wasm;

namespace Rulidot;

/// <summary>
/// What a process keeps of a kernel file for the next process: a note of what identifies the kernel's bytes and
/// what the compiler makes of them (<see cref="WasmCompiler.GetIdentity"/>), by the file as it is (its path, length
/// and time). Every start asks whether the compiled kernel it has is of the kernel file it was given, which is a
/// question about all of the file's bytes: 12 MB read and hashed, 8 ms of a start, for an answer that was the
/// same the last time. With the note the file is read as far as the start takes it
/// (<see cref="WasmModule.OpenFile(string, long, DateTime)"/>) and hashed by the process that finds no note of it.
/// </summary>
/// <remarks>
/// The note is trusted as a process's own memory of the file is: by the file's path, length and time. A kernel
/// file that is changed and given the length and the time it had is taken for the file it was, and runs with the
/// code that was compiled of that one: nothing else says what the bytes are once they are not read.
/// </remarks>
internal static class KernelFile
{
    private const string NoteVersion = "rulidot kernel file 1";

    /// <summary>
    /// Gives <paramref name="module"/> the identity that a note in <paramref name="directory"/> has for
    /// <paramref name="key"/> (the file it is of, as it is, and which kernel of it), or hashes the module's bytes
    /// and leaves the note for the next process. A note by another build of the compiler holds for the bytes: the
    /// ID is made of it anew, and the note is written again.
    /// </summary>
    internal static void Identify(WasmModule module, string key, string directory)
    {
        string note = Path.Combine(directory, $"file-{NameOf(key):x16}.txt");
        try
        {
            // The key in full, then the digests of the bytes, the compiler's source and the ID
            if (File.Exists(note) && File.ReadAllLines(note) is [NoteVersion, var noted, var digests, var compiler, var id] && noted == key
                && WasmCompiler.Recall(module, new ModuleIdentity(digests, compiler, id)) && compiler == WasmCompiler.CompilerSourceHash)
                return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        var identity = WasmCompiler.GetIdentity(module);
        try
        {
            Directory.CreateDirectory(directory);
            string temp = $"{note}.{Environment.ProcessId}.tmp";
            File.WriteAllLines(temp, [NoteVersion, key, identity.PieceDigests, identity.CompilerSourceHash, identity.CompilationId]);
            File.Move(temp, note, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// What a note in <paramref name="directory"/> has for <paramref name="key"/>: the digests of the kernel's
    /// bytes (<see cref="ModuleIdentity.PieceDigests"/>), whichever build of the compiler left the note, and the
    /// compilation ID where this build did (else null). Null without a note.
    /// </summary>
    internal static (string Digests, string? CompilationId)? Noted(string key, string directory)
    {
        try
        {
            string note = Path.Combine(directory, $"file-{NameOf(key):x16}.txt");
            return File.Exists(note) && File.ReadAllLines(note) is [NoteVersion, var noted, var digests, var compiler, var id] && noted == key
                ? (digests, compiler == WasmCompiler.CompilerSourceHash ? id : null) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // (FNV-1a: a name for the note's file, which holds the key in full)
    private static ulong NameOf(string key)
    {
        ulong hash = 14695981039346656037;
        foreach (char c in key)
        {
            hash ^= c;
            hash *= 1099511628211;
        }
        return hash;
    }
}
