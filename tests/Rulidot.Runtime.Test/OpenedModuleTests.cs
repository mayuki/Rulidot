using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;
using static Rulidot.Runtime.Test.TestModule;

namespace Rulidot.Runtime.Test;

/// <summary>
/// Modules that are opened (<see cref="WasmModule.Open(ReadOnlyMemory{byte})"/>,
/// <see cref="WasmModule.Open(int, WasmPartReader)"/>, <see cref="WasmModule.OpenFile(string)"/>): their code and
/// names parsed, and their bytes read, when somebody asks; and what identifies a module without its bytes
/// (<see cref="WasmCompiler.Recall"/>).
/// </summary>
public class OpenedModuleTests
{
    private const int Big = 300 * 1024;

    /// <summary>A custom section at the end of a module.</summary>
    private static byte[] WithCustom(byte[] module, string name, byte[] data)
    {
        byte[] contents = new Bytes().Name(name).Raw(data).ToArray();
        return [.. module, .. new Bytes().Byte(0).U32((uint)contents.Length).Raw(contents).ToArray()];
    }

    /// <summary>A name section that names functions.</summary>
    private static byte[] WithNames(byte[] module, params (int Function, string Name)[] names)
    {
        var map = new Bytes().U32((uint)names.Length);
        foreach (var (function, name) in names) map.U32((uint)function).Name(name);
        byte[] functions = map.ToArray();
        return WithCustom(module, "name", new Bytes().Byte(1).U32((uint)functions.Length).Raw(functions).ToArray());
    }

    /// <summary>
    /// A module with something of everything, whose code and whose custom section "big" are several blocks of a
    /// module that is read as it is asked for: f(x) = host(x) + mem[16], and a function that does nothing at length.
    /// </summary>
    private static byte[] Module(out int longFunction)
    {
        var b = new WasmModuleBuilder().Memory(1).Table(2);
        int host = b.ImportFunction("host", "scale", I32, I32);
        int f = b.Function(I32, I32, c => c.Get(0).Call(host).I32(16).Load(Op.I32Load).Op(Op.I32Add));
        // (i32.const 0; drop, a hundred thousand times: 300 KiB of code)
        int nothing = b.Function(None, None, c =>
        {
            for (int i = 0; i < Big / 3; i++) c.I32(0).Drop();
        }, ValType.I64, ValType.I64, ValType.F32);
        longFunction = nothing;
        b.Elements(0, f, nothing);
        b.ActiveData(16, [7, 0, 0, 0]);
        b.Export("f", f);
        byte[] big = new byte[Big];
        for (int i = 0; i < big.Length; i++) big[i] = (byte)(i * 31 + 5);
        byte[] module = WithNames(b.Build(), (host, "scale"), (f, "f"), (nothing, "nothing"));
        return WithCustom(WithCustom(module, "big", big), "small", [1, 2, 3]);
    }

    /// <summary>What was read of a module that reads its bytes as they are asked for.</summary>
    private sealed class Reads(byte[] module)
    {
        public readonly List<(int Start, int End)> Ranges = [];
        public int Fail;

        public void Read(int offset, Span<byte> into)
        {
            if (Fail > 0 && Fail-- > 0) throw new IOException("the read failed");
            lock (Ranges) Ranges.Add((offset, offset + into.Length));
            module.AsSpan(offset, into.Length).CopyTo(into);
        }

        public bool Touched(int at) => Ranges.Any(r => r.Start <= at && at < r.End);
        public long Bytes => Ranges.Sum(r => (long)(r.End - r.Start));
    }

    private static void AssertSame(WasmModule expected, WasmModule actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        Assert.Equal(expected.Types.Count, actual.Types.Count);
        Assert.Equal(expected.Imports.Select(i => (i.Module, i.Name, i.Kind)), actual.Imports.Select(i => (i.Module, i.Name, i.Kind)));
        Assert.Equal(expected.FunctionTypeIndices, actual.FunctionTypeIndices);
        Assert.Equal(expected.Exports, actual.Exports);
        Assert.Equal(expected.Elements.Select(e => e.Items.Length), actual.Elements.Select(e => e.Items.Length));
        Assert.Equal(expected.Data.Select(d => Convert.ToHexString(d.Data.Span)), actual.Data.Select(d => Convert.ToHexString(d.Data.Span)));
        Assert.Equal(expected.Bodies.Count, actual.Bodies.Count);
        for (int i = 0; i < expected.Bodies.Count; i++)
        {
            Assert.Equal(expected.Bodies[i].Locals, actual.Bodies[i].Locals);
            Assert.Equal(expected.Bodies[i].CodeOffset, actual.Bodies[i].CodeOffset);
            Assert.True(expected.Bodies[i].Code.Span.SequenceEqual(actual.Bodies[i].Code.Span));
        }
        Assert.Equal(expected.FunctionNames, actual.FunctionNames);
        Assert.Equal(expected.CustomSections.Select(c => c.Name), actual.CustomSections.Select(c => c.Name));
        foreach (var section in expected.CustomSections)
            Assert.True(section.Data.Span.SequenceEqual(actual.GetCustomSection(section.Name)!.Data.Span));
        Assert.True(expected.Bytes.Span.SequenceEqual(actual.Bytes.Span));
    }

    [Fact]
    public void AModuleThatIsOpenedIsTheModuleThatIsParsed()
    {
        byte[] bytes = Module(out int nothing);
        var parsed = WasmModule.Parse(bytes);
        Assert.Equal("nothing", parsed.GetFunctionName(nothing));
        AssertSame(parsed, WasmModule.Open(bytes));
        AssertSame(parsed, WasmModule.Open(bytes.Length, new Reads(bytes).Read));
        // (and asked in another order: the bytes first, the names last)
        var other = WasmModule.Open(bytes.Length, new Reads(bytes).Read);
        Assert.True(other.Bytes.Span.SequenceEqual(bytes));
        Assert.Equal(3, other.GetCustomSection("small")!.Data.Length);
        Assert.Equal("f", other.GetFunctionName(nothing - 1));
        Assert.Null(other.GetCustomSection("none"));
        AssertSame(parsed, other);
    }

    [Fact]
    public void AModuleThatIsOpenedIsCompiledAndRuns()
    {
        byte[] bytes = Module(out _);
        var module = WasmModule.Open(bytes.Length, new Reads(bytes).Read);
        var compiled = WasmCompiler.Compile(module, new WasmCompilerOptions { AssemblyName = "Rulidot.Test.Opened", Collectible = true });
        var instance = WasmInstance.Instantiate(compiled, new WasmImports().AddFunction("host", "scale", (Func<int, int>)(x => x * 10)));
        Assert.Equal(57, instance.GetFunction<Func<int, int>>("f")(5));
        // (a saved assembly is bound to a module whose code nobody asked for, and its functions are found by their names)
        var reads = new Reads(bytes);
        var again = WasmModule.Open(bytes.Length, reads.Read);
        Assert.True(WasmCompiler.Recall(again, WasmCompiler.GetIdentity(module)));
        using var saved = new MemoryStream();
        WasmCompiler.Save(module, saved, new WasmCompilerOptions { AssemblyName = "Rulidot.Test.OpenedSaved" });
        var context = new System.Runtime.Loader.AssemblyLoadContext("Rulidot.Test.OpenedSaved", isCollectible: true);
        saved.Position = 0;
        var loaded = WasmCompiler.Load(again, context.LoadFromStream(saved));
        var running = WasmInstance.Instantiate(loaded, new WasmImports().AddFunction("host", "scale", (Func<int, int>)(x => x * 100)));
        Assert.Equal(507, running.GetFunction<Func<int, int>>("f")(5));
        Assert.False(reads.Touched(WasmModule.Parse(bytes).Bodies[1].CodeOffset + Big / 2));
        context.Unload();
    }

    /// <summary>
    /// A module without its code is the module in everything but the code: what running compiled code of it
    /// takes is there, the custom sections that were asked for too, and the code is said to be elsewhere.
    /// </summary>
    [Fact]
    public void AModuleWithoutItsCodeIsEverythingButTheCode()
    {
        byte[] bytes = Module(out _);
        var parsed = WasmModule.Parse(bytes);
        byte[] without = parsed.WithoutCode(name => name != "big");
        Assert.True(without.Length < bytes.Length - 2 * Big + 4096, $"{without.Length} bytes of {bytes.Length}");
        var module = WasmModule.OpenWithoutCode(without);
        Assert.False(module.HasCode);
        Assert.True(parsed.HasCode);
        Assert.Equal(parsed.Types.Count, module.Types.Count);
        Assert.Equal(parsed.Imports.Select(i => (i.Module, i.Name, i.Kind)), module.Imports.Select(i => (i.Module, i.Name, i.Kind)));
        Assert.Equal(parsed.FunctionTypeIndices, module.FunctionTypeIndices);
        Assert.Equal(parsed.Exports, module.Exports);
        Assert.Equal(parsed.Elements.Select(e => e.Items.Length), module.Elements.Select(e => e.Items.Length));
        Assert.Equal(parsed.Data.Select(d => Convert.ToHexString(d.Data.Span)), module.Data.Select(d => Convert.ToHexString(d.Data.Span)));
        Assert.Equal(parsed.FunctionNames, module.FunctionNames);
        Assert.Equal(["name", "small"], module.CustomSections.Select(c => c.Name));
        Assert.Equal([1, 2, 3], module.GetCustomSection("small")!.Data.ToArray());
        Assert.Throws<InvalidOperationException>(() => module.Bodies);
        // (all the custom sections, where nobody says which)
        Assert.Equal(["name", "big", "small"], WasmModule.OpenWithoutCode(parsed.WithoutCode()).CustomSections.Select(c => c.Name));
    }

    /// <summary>
    /// A saved assembly that keeps its module is all that running the module takes: the kept module is known for
    /// the module it was saved from (the same compilation ID, with nothing hashed), the assembly is bound to it
    /// and runs, with the module's data. An assembly that was saved without it keeps none.
    /// </summary>
    [Fact]
    public void ASavedAssemblyThatKeepsItsModuleRunsWithoutTheModulesBytes()
    {
        byte[] bytes = Module(out _);
        var module = WasmModule.Parse(bytes);
        using var saved = new MemoryStream();
        WasmCompiler.Save(module, saved, new WasmCompilerOptions { AssemblyName = "Rulidot.Test.Kept", KeepModule = true, KeepCustomSection = name => name != "big" });
        string file = Path.Combine(Path.GetTempPath(), $"rulidot-kept-{Guid.NewGuid():N}.dll");
        File.WriteAllBytes(file, saved.ToArray());
        var context = new System.Runtime.Loader.AssemblyLoadContext("Rulidot.Test.Kept", isCollectible: true);
        try
        {
            // (from a file, as a kernel's is: the module is then where the assembly's file is mapped, and from a stream a copy)
            foreach (var assembly in new[] { context.LoadFromAssemblyPath(file), new System.Runtime.Loader.AssemblyLoadContext("Rulidot.Test.Kept2", isCollectible: true).LoadFromStream(new MemoryStream(saved.ToArray())) })
            {
                var kept = WasmCompiler.OpenKeptModule(assembly, out int savedFrom);
                Assert.NotNull(kept);
                Assert.Equal(bytes.Length, savedFrom);
                Assert.False(kept.HasCode);
                Assert.Equal(WasmCompiler.GetIdentity(module), WasmCompiler.GetIdentity(kept));
                Assert.Null(kept.GetCustomSection("big"));
                Assert.Equal([1, 2, 3], kept.GetCustomSection("small")!.Data.ToArray());
                var loaded = WasmCompiler.Load(kept, assembly);
                var running = WasmInstance.Instantiate(loaded, new WasmImports().AddFunction("host", "scale", (Func<int, int>)(x => x * 100)));
                Assert.Equal(507, running.GetFunction<Func<int, int>>("f")(5));
            }
        }
        finally
        {
            context.Unload();
        }

        using var plain = new MemoryStream();
        WasmCompiler.Save(module, plain, new WasmCompilerOptions { AssemblyName = "Rulidot.Test.NotKept" });
        plain.Position = 0;
        var other = new System.Runtime.Loader.AssemblyLoadContext("Rulidot.Test.NotKept", isCollectible: true);
        Assert.Null(WasmCompiler.OpenKeptModule(other.LoadFromStream(plain)));
        other.Unload();
    }

    [Fact]
    public void AModuleReadsThePartsThatAreAskedFor()
    {
        byte[] bytes = Module(out _);
        var parsed = WasmModule.Parse(bytes);
        // (a place in the long function's code and one in the big section, each blocks away from what is parsed)
        int inCode = parsed.Bodies[1].CodeOffset + Big / 2;
        int inBig = bytes.Length - Big / 2;
        var reads = new Reads(bytes);
        var module = WasmModule.Open(bytes.Length, reads.Read);
        Assert.False(reads.Touched(inCode));
        Assert.False(reads.Touched(inBig));
        Assert.True(reads.Bytes < bytes.Length - Big);
        // What compiled code takes is there: the data, the exports, the imports
        Assert.Equal(7, module.Data[0].Data.Span[0]);
        Assert.Equal("f", module.Exports[0].Name);
        Assert.Equal(3, module.TotalFunctionCount);
        Assert.False(reads.Touched(inCode));

        // A custom section's contents when it is asked for, and no other's
        Assert.Equal([1, 2, 3], module.GetCustomSection("small")!.Data.ToArray());
        Assert.False(reads.Touched(inBig));
        Assert.True(module.GetCustomSection("big")!.Data.Span.SequenceEqual(parsed.GetCustomSection("big")!.Data.Span));
        Assert.True(reads.Touched(inBig));
        Assert.False(reads.Touched(inCode));

        // The names, then the code, then whatever is left; nothing is read twice
        Assert.Equal("nothing", module.GetFunctionName(2));
        Assert.False(reads.Touched(inCode));
        Assert.Equal(2, module.Bodies.Count);
        Assert.True(reads.Touched(inCode));
        Assert.True(module.Bytes.Span.SequenceEqual(bytes));
        Assert.Equal(bytes.Length, reads.Bytes);
        int count = reads.Ranges.Count;
        _ = module.Bytes;
        _ = module.CustomSections;
        Assert.Equal(count, reads.Ranges.Count);
    }

    [Fact]
    public void ARangeIsReadOnceByThreadsThatAskTogether()
    {
        byte[] bytes = Module(out _);
        var reads = new Reads(bytes);
        var module = WasmModule.Open(bytes.Length, reads.Read);
        Parallel.For(0, 16, i =>
        {
            if (i % 3 == 0) Assert.Equal(2, module.Bodies.Count);
            else if (i % 3 == 1) Assert.Equal("f", module.GetFunctionName(1));
            else Assert.Equal(Big, module.GetCustomSection("big")!.Data.Length);
        });
        Assert.True(module.Bytes.Span.SequenceEqual(bytes));
        Assert.Equal(bytes.Length, reads.Bytes);
    }

    [Fact]
    public void CodeThatIsNotWellFormedIsReportedWhenTheCodeIsAskedFor()
    {
        byte[] bytes = Module(out _);
        // The code section says three bodies where the module has two functions
        int at = 8;
        while (bytes[at] != 10)
        {
            var r = new WasmReader(bytes, at + 1);
            int size = (int)r.ReadU32();
            at = r.Position + size;
        }
        var code = new WasmReader(bytes, at + 1);
        code.ReadU32();
        Assert.Equal(2, bytes[code.Position]);
        byte[] broken = [.. bytes];
        broken[code.Position] = 3;
        Assert.ThrowsAny<Exception>(() => WasmModule.Parse(broken));
        var module = WasmModule.Open(broken);
        Assert.Equal("f", module.Exports[0].Name);
        Assert.ThrowsAny<Exception>(() => module.Bodies);
        Assert.ThrowsAny<Exception>(() => module.Bodies);
        // (the names are still its names)
        Assert.Equal("nothing", module.GetFunctionName(2));
    }

    [Fact]
    public void AReadThatFailsIsTheFailureOfWhatWasAskedFor()
    {
        byte[] bytes = Module(out _);
        var reads = new Reads(bytes);
        var module = WasmModule.Open(bytes.Length, reads.Read);
        reads.Fail = 1;
        Assert.Throws<IOException>(() => module.Bodies);
        Assert.Equal(2, module.Bodies.Count);
        reads.Fail = 1;
        Assert.Throws<IOException>(() => module.GetCustomSection("big"));
        Assert.Equal(Big, module.GetCustomSection("big")!.Data.Length);
        // (and a module that cannot be read at all is not opened)
        Assert.Throws<IOException>(() => WasmModule.Open(bytes.Length, (_, _) => throw new IOException("no")));
    }

    [Fact]
    public void AFileIsReadAsItsPartsAreAskedForWhileItIsTheFileItWas()
    {
        byte[] bytes = Module(out _);
        string path = Path.Combine(Path.GetTempPath(), $"rulidot-opened-{Guid.NewGuid():N}.wasm");
        try
        {
            File.WriteAllBytes(path, bytes);
            var module = WasmModule.OpenFile(path);
            Assert.Equal(bytes.Length, module.Length);
            Assert.Equal(2, module.Bodies.Count);
            Assert.True(module.Bytes.Span.SequenceEqual(bytes));

            // The file as somebody found it: one that has changed since is not read
            var found = new FileInfo(path);
            var kept = WasmModule.OpenFile(path, found.Length, found.LastWriteTimeUtc);
            Assert.Equal("f", kept.Exports[0].Name);
            File.SetLastWriteTimeUtc(path, found.LastWriteTimeUtc.AddSeconds(2));
            Assert.Throws<IOException>(() => kept.Bodies);
            Assert.Throws<IOException>(() => WasmModule.OpenFile(path, found.Length, found.LastWriteTimeUtc));
            File.SetLastWriteTimeUtc(path, found.LastWriteTimeUtc);
            Assert.Equal(2, kept.Bodies.Count);
            Assert.Throws<IOException>(() => WasmModule.OpenFile(path, found.Length + 1, found.LastWriteTimeUtc));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>The names the compiler gives a module's functions, by its rules, from the names as they are parsed.</summary>
    private static string[] TableOf(WasmModule module)
    {
        string[] names = new string[module.TotalFunctionCount];
        var used = new HashSet<string> { WasmCompiler.FillMethodName };
        for (int i = 0; i < names.Length; i++)
        {
            string name = module.FunctionNames.TryGetValue(i, out var n) && n.Length > 0 && !n.Contains('\0') ? n : $"func{i}";
            if (!used.Add(name)) used.Add(name = $"{name}#{i}");
            names[i] = name;
        }
        return names;
    }

    /// <summary>
    /// A function's name is the same whether it is one of the few that are found in the name section's bytes or
    /// one of the table that a compiler has made: for names that come twice, names with what the table's rules
    /// turn on, functions without a name, and name sections that are not as they should be.
    /// </summary>
    [Fact]
    public void AFunctionsNameIsTheTablesWhoeverAsks()
    {
        static byte[] Functions(int count)
        {
            var b = new WasmModuleBuilder();
            for (int i = 0; i < count; i++) b.Function(None, I32, c => c.I32(1));
            return b.Build();
        }
        static void Check(byte[] bytes, params string[] expected)
        {
            string[] table = TableOf(WasmModule.Parse(bytes));
            if (expected.Length > 0) Assert.Equal(expected, table);
            for (int i = 0; i < table.Length; i++)
            {
                // (asked first of all, of a module whose names nobody has parsed; and asked again)
                var names = new FunctionNames(WasmModule.Open(bytes));
                Assert.Equal(table[i], names[i]);
                Assert.Equal(table[i], names[i]);
            }
            // (and all of them, of one module: the first few found, the rest the table's)
            var all = new FunctionNames(WasmModule.Open(bytes));
            for (int i = table.Length - 1; i >= 0; i--) Assert.Equal(table[i], all[i]);
            Assert.Throws<IndexOutOfRangeException>(() => new FunctionNames(WasmModule.Open(bytes))[table.Length]);
        }

        Check(WithNames(Functions(6), (0, "a"), (1, "same"), (2, "b"), (3, "same"), (5, "same")),
            "a", "same", "b", "same#3", "func4", "same#5");
        // What the rules turn on: a name that is another's made name, the fill method's, "func" and an index, nothing, a NUL
        Check(WithNames(Functions(8), (0, "x"), (1, "x"), (2, "x#1"), (3, "__fill"), (4, "func6"), (5, ""), (7, "a\0b")),
            "x", "x#1", "x#1#2", "__fill#3", "func6", "func5", "func6#6", "func7");
        Check(WithNames(Functions(4), (0, "é"), (1, "é"), (2, "plain"), (3, "tab\there")), "é", "é#1", "plain", "tab\there");
        // No names, names for functions that are not there, a list that is not in order or names one twice
        Check(Functions(3), "func0", "func1", "func2");
        Check(WithNames(Functions(2), (0, "a"), (1, "b"), (9, "a")), "a", "b");
        Check(WithNames(Functions(3), (2, "c"), (0, "c"), (1, "c")), "c", "c#1", "c#2");
        Check(WithNames(Functions(3), (0, "first"), (0, "second"), (1, "first")), "second", "first", "func2");
        // Two name sections, and a list that ends before its last name does
        Check(WithNames(WithNames(Functions(3), (0, "a"), (1, "b")), (1, "a"), (2, "a")), "a", "a#1", "a#2");
        byte[] cut = WithNames(Functions(3), (0, "a"), (1, "b"), (2, "long-enough"));
        cut[^12] = 100;
        Check(cut, "a", "b", "func2");
    }

    [Fact]
    public void AnIdentityThatIsRecalledIsNotHashedAgain()
    {
        byte[] bytes = Module(out _);
        var parsed = WasmModule.Parse(bytes);
        int inCode = parsed.Bodies[1].CodeOffset + Big / 2;
        var identity = WasmCompiler.GetIdentity(parsed);
        Assert.Equal(WasmCompiler.GetCompilationId(parsed), identity.CompilationId);
        Assert.Equal(WasmCompiler.CompilerSourceHash, identity.CompilerSourceHash);
        Assert.Matches("^([0-9a-f]{64})+$", identity.PieceDigests);

        var reads = new Reads(bytes);
        var module = WasmModule.Open(bytes.Length, reads.Read);
        Assert.True(WasmCompiler.Recall(module, identity));
        Assert.Equal(identity.CompilationId, WasmCompiler.GetCompilationId(module));
        Assert.Equal(identity, WasmCompiler.GetIdentity(module));
        Assert.False(reads.Touched(inCode));
        // (a module has one identity: what it has is not replaced)
        Assert.False(WasmCompiler.Recall(module, identity with { CompilationId = new string('0', 64) }));
        Assert.Equal(identity.CompilationId, WasmCompiler.GetCompilationId(module));

        // Another build of the compiler's: the digests hold for the bytes, the ID is this compiler's
        reads = new Reads(bytes);
        module = WasmModule.Open(bytes.Length, reads.Read);
        Assert.True(WasmCompiler.Recall(module, new ModuleIdentity(identity.PieceDigests, "another compiler", new string('1', 64))));
        Assert.Equal(identity, WasmCompiler.GetIdentity(module));
        Assert.False(reads.Touched(inCode));

        // What is not an identity of a module of this length is not taken, and the bytes are hashed
        module = WasmModule.Open(bytes.Length, new Reads(bytes).Read);
        Assert.False(WasmCompiler.Recall(module, identity with { PieceDigests = identity.PieceDigests + new string('0', 64) }));
        Assert.False(WasmCompiler.Recall(module, new ModuleIdentity(new string('x', identity.PieceDigests.Length), "another compiler", "")));
        Assert.Equal(identity, WasmCompiler.GetIdentity(module));
    }
}
