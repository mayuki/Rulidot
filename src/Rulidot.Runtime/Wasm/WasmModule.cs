using System.Text;

namespace Rulidot.Runtime.Wasm;

/// <summary>
/// The description of a compiled module: WebAssembly's binary format with every section but the code, which is the CIL of
/// the assembly that holds it (<see cref="Execution.SavedAssembly"/>).
/// </summary>
/// <remarks>
/// What an instance takes of it (the types, imports, functions' types, tables, memories, globals, exports, elements and
/// data) is parsed when it is opened; the functions' names, of which a process that runs a kernel asks for none, when
/// they are asked for.
/// </remarks>
public sealed class WasmModule
{
    private readonly ReadOnlyMemory<byte> _bytes;
    private readonly Lock _parsing = new();
    private Dictionary<int, string>? _functionNames;

    private WasmModule(ReadOnlyMemory<byte> bytes) => _bytes = bytes;

    public List<FuncType> Types { get; } = [];
    public List<Import> Imports { get; } = [];
    /// <summary>Type indices of the functions defined in the module.</summary>
    public List<int> FunctionTypeIndices { get; } = [];
    public List<TableType> Tables { get; } = [];
    public List<MemoryType> Memories { get; } = [];
    public List<GlobalDef> Globals { get; } = [];
    public List<Export> Exports { get; } = [];
    public int? StartFunction { get; set; }
    public List<ElementSegment> Elements { get; } = [];
    public List<DataSegment> Data { get; } = [];

    public List<CustomSection> CustomSections { get; } = [];

    /// <summary>Function names from the name section (in the function index space, including imports).</summary>
    public IReadOnlyDictionary<int, string> FunctionNames
    {
        get
        {
            if (Volatile.Read(ref _functionNames) is { } parsed) return parsed;
            lock (_parsing)
            {
                if (_functionNames is null) Volatile.Write(ref _functionNames, ParseFunctionNames());
                return _functionNames!;
            }
        }
    }

    public int ImportedFunctionCount { get; private set; }
    public int ImportedGlobalCount { get; private set; }

    public int TotalFunctionCount => ImportedFunctionCount + FunctionTypeIndices.Count;
    public int TotalGlobalCount => ImportedGlobalCount + Globals.Count;

    public IEnumerable<Import> FunctionImports => Imports.Where(i => i.Kind == ExternalKind.Function);

    /// <summary>The limits of the module's memory, imported or its own; null: it has none.</summary>
    public Limits? MemoryLimits => Imports.FirstOrDefault(i => i.Memory is not null)?.Memory!.Limits ?? (Memories.Count > 0 ? Memories[0].Limits : null);

    /// <summary>
    /// Whether the module's memory is a 64-bit one (memory64): its addresses, the operands of memory.size, memory.grow
    /// and the bulk memory instructions and its data segments' offsets are i64.
    /// </summary>
    public bool IsMemory64 => MemoryLimits?.Is64 == true;

    /// <summary>The limits of the module's table, imported or its own; null: it has none.</summary>
    public Limits? TableLimits => Imports.FirstOrDefault(i => i.Table is not null)?.Table!.Limits ?? (Tables.Count > 0 ? Tables[0].Limits : null);

    /// <summary>Whether the module's table is a 64-bit one (table64): call_indirect's index and its element segments' offsets are i64.</summary>
    public bool IsTable64 => TableLimits?.Is64 == true;

    private int[]? _funcTypeIndices;

    /// <summary>Gets the type index of a function in the function index space (including imports).</summary>
    public int GetFunctionTypeIndex(int funcIndex)
    {
        _funcTypeIndices ??= [.. FunctionImports.Select(i => i.TypeIndex), .. FunctionTypeIndices];
        return _funcTypeIndices[funcIndex];
    }

    /// <summary>Gets the function type of a function in the function index space.</summary>
    public FuncType GetFunctionType(int funcIndex) => Types[GetFunctionTypeIndex(funcIndex)];

    /// <summary>A custom section by its name; null: the module has none of that name.</summary>
    public CustomSection? GetCustomSection(string name) => CustomSections.Find(c => c.Name == name);

    /// <summary>Opens the description of a module.</summary>
    /// <exception cref="WasmFormatException">It is not well formed, or it has a code section: WebAssembly code is not run.</exception>
    public static WasmModule Open(ReadOnlyMemory<byte> bytes)
    {
        var module = new WasmModule(bytes);
        module.ParseSections();
        return module;
    }

    private void ParseSections()
    {
        var span = _bytes.Span;
        var r = new WasmReader(span);
        if (r.ReadFixedU32() != 0x6D736100) throw new WasmFormatException("not a wasm module (bad magic)", 0);
        uint version = r.ReadFixedU32();
        if (version != 1) throw new WasmFormatException($"unsupported wasm version {version}", 4);

        while (!r.EndOfData)
        {
            byte id = r.ReadByte();
            int size = checked((int)r.ReadU32());
            int start = r.Position;
            int end = start + size;
            var sr = new WasmReader(span[..end], start);
            switch (id)
            {
                case 0: ParseCustom(ref sr, end); break;
                case 1: ParseTypes(ref sr); break;
                case 2: ParseImports(ref sr); break;
                case 3: ParseFunctions(ref sr); break;
                case 4: ParseTables(ref sr); break;
                case 5: ParseMemories(ref sr); break;
                case 6: ParseGlobals(ref sr); break;
                case 7: ParseExports(ref sr); break;
                case 8: StartFunction = checked((int)sr.ReadU32()); break;
                case 9: ParseElements(ref sr); break;
                case 10: throw new WasmFormatException("the module has a code section: WebAssembly code is not run, only what Rilica compiled", start);
                case 11: ParseData(ref sr); break;
                case 12: break; // the number of data segments, which is for code to be checked by
                case 13: throw new WasmFormatException("tag section (exception handling) is not supported", start);
                default: throw new WasmFormatException($"unknown section id {id}", start);
            }
            r.Position = end;
        }
    }

    private void ParseCustom(ref WasmReader r, int end)
    {
        string name = r.ReadName();
        CustomSections.Add(new CustomSection(name, _bytes[r.Position..end]));
    }

    private Dictionary<int, string> ParseFunctionNames()
    {
        var names = new Dictionary<int, string>();
        foreach (var section in CustomSections.Where(c => c.Name == "name"))
        {
            try
            {
                var r = new WasmReader(section.Data.Span);
                while (!r.EndOfData)
                {
                    byte sub = r.ReadByte();
                    int size = checked((int)r.ReadU32());
                    int end = r.Position + size;
                    if (sub == 1)
                    {
                        uint count = r.ReadU32();
                        for (uint i = 0; i < count; i++)
                        {
                            int index = checked((int)r.ReadU32());
                            names[index] = r.ReadName();
                        }
                    }
                    r.Position = end;
                }
            }
            catch (WasmFormatException) { /* the name section is only for diagnostics, so ignore a malformed one */ }
        }
        return names;
    }

    private void ParseTypes(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            byte form = r.ReadByte();
            if (form != 0x60) throw new WasmFormatException($"unsupported type form 0x{form:x2}", r.Position - 1);
            var ps = new ValType[r.ReadU32()];
            for (int j = 0; j < ps.Length; j++) ps[j] = r.ReadValType();
            var rs = new ValType[r.ReadU32()];
            for (int j = 0; j < rs.Length; j++) rs[j] = r.ReadValType();
            Types.Add(new FuncType(ps, rs));
        }
    }

    private static Limits ReadLimits(ref WasmReader r)
    {
        byte flags = r.ReadByte();
        bool hasMax = (flags & 1) != 0;
        bool shared = (flags & 2) != 0;
        bool is64 = (flags & 4) != 0;
        ulong min = is64 ? r.ReadU64() : r.ReadU32();
        ulong? max = hasMax ? (is64 ? r.ReadU64() : r.ReadU32()) : null;
        return new Limits(min, max, shared, is64);
    }

    private static TableType ReadTableType(ref WasmReader r)
    {
        var et = r.ReadValType();
        return new TableType(et, ReadLimits(ref r));
    }

    private void ParseImports(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            string mod = r.ReadName();
            string name = r.ReadName();
            var kind = (ExternalKind)r.ReadByte();
            switch (kind)
            {
                case ExternalKind.Function:
                    Imports.Add(new Import(mod, name, kind) { TypeIndex = checked((int)r.ReadU32()) });
                    ImportedFunctionCount++;
                    break;
                case ExternalKind.Table:
                    Imports.Add(new Import(mod, name, kind) { Table = ReadTableType(ref r) });
                    break;
                case ExternalKind.Memory:
                    Imports.Add(new Import(mod, name, kind) { Memory = new MemoryType(ReadLimits(ref r)) });
                    break;
                case ExternalKind.Global:
                    {
                        var t = r.ReadValType();
                        bool mut = r.ReadByte() != 0;
                        Imports.Add(new Import(mod, name, kind) { Global = new GlobalType(t, mut) });
                        ImportedGlobalCount++;
                        break;
                    }
                default:
                    throw new WasmFormatException($"unknown import kind {(byte)kind}", r.Position - 1);
            }
        }
    }

    private void ParseFunctions(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++) FunctionTypeIndices.Add(checked((int)r.ReadU32()));
    }

    private void ParseTables(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++) Tables.Add(ReadTableType(ref r));
    }

    private void ParseMemories(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++) Memories.Add(new MemoryType(ReadLimits(ref r)));
    }

    private void ParseGlobals(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            var t = r.ReadValType();
            bool mut = r.ReadByte() != 0;
            var init = ReadConstExpr(ref r);
            Globals.Add(new GlobalDef(new GlobalType(t, mut), init));
        }
    }

    private void ParseExports(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            string name = r.ReadName();
            var kind = (ExternalKind)r.ReadByte();
            int index = checked((int)r.ReadU32());
            Exports.Add(new Export(name, kind, index));
        }
    }

    private static ConstExpr ReadConstExpr(ref WasmReader r)
    {
        int start = r.Position;
        byte op = r.ReadByte();
        ConstExpr result = op switch
        {
            0x41 => new ConstExpr(ConstExprKind.I32Const, r.ReadS32(), -1),
            0x42 => new ConstExpr(ConstExprKind.I64Const, r.ReadS64(), -1),
            0x43 => new ConstExpr(ConstExprKind.F32Const, r.ReadFixedU32(), -1),
            0x44 => new ConstExpr(ConstExprKind.F64Const, (long)r.ReadFixedU64(), -1),
            0x23 => new ConstExpr(ConstExprKind.GlobalGet, 0, checked((int)r.ReadU32())),
            0xD0 => new ConstExpr(ConstExprKind.RefNull, r.ReadByte(), -1),
            0xD2 => new ConstExpr(ConstExprKind.RefFunc, 0, checked((int)r.ReadU32())),
            _ => throw new WasmFormatException($"unsupported constant expression opcode 0x{op:x2}", start),
        };
        byte end = r.ReadByte();
        if (end != 0x0B) throw new WasmFormatException("extended constant expressions are not supported", r.Position - 1);
        return result;
    }

    private void ParseElements(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            uint flags = r.ReadU32();
            var mode = (flags & 1) == 0 ? SegmentMode.Active : (flags & 2) == 0 ? SegmentMode.Passive : SegmentMode.Declarative;
            int table = 0;
            ConstExpr offset = default;
            bool explicitTable = (flags & 2) != 0 && mode == SegmentMode.Active;
            if (explicitTable) table = checked((int)r.ReadU32());
            if (mode == SegmentMode.Active) offset = ReadConstExpr(ref r);
            bool usesExprs = (flags & 4) != 0;
            ValType elemType = ValType.FuncRef;
            if (mode != SegmentMode.Active || explicitTable)
            {
                if (usesExprs) elemType = r.ReadValType();
                else
                {
                    byte kind = r.ReadByte();
                    if (kind != 0) throw new WasmFormatException($"unsupported element kind {kind}", r.Position - 1);
                }
            }
            var items = new ConstExpr[r.ReadU32()];
            for (int j = 0; j < items.Length; j++)
                items[j] = usesExprs ? ReadConstExpr(ref r) : new ConstExpr(ConstExprKind.RefFunc, 0, checked((int)r.ReadU32()));
            Elements.Add(new ElementSegment(mode, table, offset, elemType, items));
        }
    }

    private void ParseData(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            uint flags = r.ReadU32();
            int mem = 0;
            ConstExpr offset = default;
            SegmentMode mode;
            switch (flags)
            {
                case 0: mode = SegmentMode.Active; offset = ReadConstExpr(ref r); break;
                case 1: mode = SegmentMode.Passive; break;
                case 2: mode = SegmentMode.Active; mem = checked((int)r.ReadU32()); offset = ReadConstExpr(ref r); break;
                default: throw new WasmFormatException($"unknown data segment flags {flags}", r.Position);
            }
            int len = checked((int)r.ReadU32());
            int start = r.Position;
            r.Skip(len);
            Data.Add(new DataSegment(mode, mem, offset, _bytes.Slice(start, len)));
        }
    }

    public string? GetCustomSectionString(string name)
    {
        var sec = GetCustomSection(name);
        return sec is null ? null : Encoding.UTF8.GetString(sec.Data.Span);
    }
}
