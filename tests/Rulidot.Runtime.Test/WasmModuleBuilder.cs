using System.Buffers.Binary;
using System.Text;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Runtime.Test;

/// <summary>Builds descriptions of modules (<see cref="WasmModule"/>) as Rilica writes them: WebAssembly's binary format without a code section.</summary>
internal sealed class WasmModuleBuilder
{
    private readonly List<FuncType> _types = [];
    private readonly List<byte[]> _imports = [];
    private readonly List<int> _functions = [];
    private readonly List<byte[]> _tables = [];
    private readonly List<byte[]> _memories = [];
    private readonly List<byte[]> _globals = [];
    private readonly List<byte[]> _exports = [];
    private readonly List<byte[]> _elements = [];
    private readonly List<byte[]> _data = [];
    private readonly List<byte[]> _customs = [];
    private int _importedFunctions;
    private int? _start;

    /// <summary>A type of its own, also where the module has the same one already.</summary>
    public int Type(ValType[] parameters, ValType[] results)
    {
        _types.Add(new FuncType(parameters, results));
        return _types.Count - 1;
    }

    private int TypeOf(ValType[] parameters, ValType[] results)
        => _types.IndexOf(new FuncType(parameters, results)) is var type and >= 0 ? type : Type(parameters, results);

    public int ImportFunction(string module, string name, ValType[] parameters, ValType[] results)
    {
        if (_functions.Count > 0) throw new InvalidOperationException("imports must be added before functions");
        _imports.Add(new Bytes().Name(module).Name(name).Byte(0x00).U32((uint)TypeOf(parameters, results)).ToArray());
        return _importedFunctions++;
    }

    public WasmModuleBuilder ImportMemory(string module, string name, Limits limits)
    {
        _imports.Add(new Bytes().Name(module).Name(name).Byte(0x02).Limits(limits).ToArray());
        return this;
    }

    public WasmModuleBuilder Memory(Limits limits)
    {
        _memories.Add(new Bytes().Limits(limits).ToArray());
        return this;
    }

    public WasmModuleBuilder Table(Limits limits)
    {
        _tables.Add(new Bytes().Byte((byte)ValType.FuncRef).Limits(limits).ToArray());
        return this;
    }

    public int Global(ValType type, bool mutable, byte[] init)
    {
        _globals.Add(new Bytes().Byte((byte)type).Byte(mutable ? (byte)1 : (byte)0).Raw(init).ToArray());
        return _globals.Count - 1;
    }

    public int Function(ValType[] parameters, ValType[] results) => Function(TypeOf(parameters, results));

    public int Function(int type)
    {
        _functions.Add(type);
        return _importedFunctions + _functions.Count - 1;
    }

    public WasmModuleBuilder Export(string name, ExternalKind kind, int index)
    {
        _exports.Add(new Bytes().Name(name).Byte((byte)kind).U32((uint)index).ToArray());
        return this;
    }

    /// <summary>An active element segment, placing functions in the table from an offset that is a constant expression (<see cref="Const"/>).</summary>
    public WasmModuleBuilder Elements(byte[] offset, params int[] functions)
    {
        var e = new Bytes().U32(0).Raw(offset).U32((uint)functions.Length);
        foreach (int f in functions) e.U32((uint)f);
        _elements.Add(e.ToArray());
        return this;
    }

    public WasmModuleBuilder ActiveData(byte[] offset, byte[] bytes)
    {
        _data.Add(new Bytes().U32(0).Raw(offset).U32((uint)bytes.Length).Raw(bytes).ToArray());
        return this;
    }

    public WasmModuleBuilder PassiveData(byte[] bytes)
    {
        _data.Add(new Bytes().U32(1).U32((uint)bytes.Length).Raw(bytes).ToArray());
        return this;
    }

    public WasmModuleBuilder Start(int function)
    {
        _start = function;
        return this;
    }

    public WasmModuleBuilder Custom(string name, byte[] data)
    {
        _customs.Add(new Bytes().Name(name).Raw(data).ToArray());
        return this;
    }

    /// <summary>A name section that names functions.</summary>
    public WasmModuleBuilder Names(params (int Function, string Name)[] names)
    {
        var map = new Bytes().U32((uint)names.Length);
        foreach (var (function, name) in names) map.U32((uint)function).Name(name);
        byte[] functions = map.ToArray();
        return Custom("name", new Bytes().Byte(1).U32((uint)functions.Length).Raw(functions).ToArray());
    }

    public byte[] Build()
    {
        var m = new Bytes().Raw([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);
        Section(1, [.. _types.Select(t =>
        {
            var b = new Bytes().Byte(0x60).U32((uint)t.Params.Length);
            foreach (var p in t.Params) b.Byte((byte)p);
            b.U32((uint)t.Results.Length);
            foreach (var r in t.Results) b.Byte((byte)r);
            return b.ToArray();
        })]);
        Section(2, _imports);
        Section(3, [.. _functions.Select(type => new Bytes().U32((uint)type).ToArray())]);
        Section(4, _tables);
        Section(5, _memories);
        Section(6, _globals);
        Section(7, _exports);
        if (_start is { } start) m.Section(8, new Bytes().U32((uint)start).ToArray());
        Section(9, _elements);
        if (_data.Count > 0) m.Section(12, new Bytes().U32((uint)_data.Count).ToArray());
        Section(11, _data);
        foreach (byte[] custom in _customs) m.Section(0, custom);
        return m.ToArray();

        void Section(byte id, List<byte[]> entries)
        {
            if (entries.Count == 0) return;
            var content = new Bytes().U32((uint)entries.Count);
            foreach (byte[] e in entries) content.Raw(e);
            m.Section(id, content.ToArray());
        }
    }
}

/// <summary>Constant expressions: the initial values of globals and the offsets of segments.</summary>
internal static class Const
{
    public static byte[] I32(int v) => new Bytes().Byte(0x41).S64(v).Byte(0x0B).ToArray();
    public static byte[] I64(long v) => new Bytes().Byte(0x42).S64(v).Byte(0x0B).ToArray();
    public static byte[] F32(float v) { byte[] b = new byte[4]; BinaryPrimitives.WriteSingleLittleEndian(b, v); return [0x43, .. b, 0x0B]; }
    public static byte[] F64(double v) { byte[] b = new byte[8]; BinaryPrimitives.WriteDoubleLittleEndian(b, v); return [0x44, .. b, 0x0B]; }
    public static byte[] GlobalGet(int global) => new Bytes().Byte(0x23).U32((uint)global).Byte(0x0B).ToArray();
}

/// <summary>Encoders for LEB128 and friends.</summary>
internal sealed class Bytes
{
    private readonly List<byte> _bytes = [];

    public Bytes Byte(byte b)
    {
        _bytes.Add(b);
        return this;
    }

    public Bytes Raw(ReadOnlySpan<byte> bytes)
    {
        _bytes.AddRange(bytes);
        return this;
    }

    public Bytes U32(uint v) => U64(v);

    public Bytes U64(ulong v)
    {
        do
        {
            byte b = (byte)(v & 0x7F);
            v >>= 7;
            _bytes.Add(v != 0 ? (byte)(b | 0x80) : b);
        } while (v != 0);
        return this;
    }

    public Bytes S64(long v)
    {
        while (true)
        {
            byte b = (byte)(v & 0x7F);
            v >>= 7;
            bool done = (v == 0 && (b & 0x40) == 0) || (v == -1 && (b & 0x40) != 0);
            _bytes.Add(done ? b : (byte)(b | 0x80));
            if (done) return this;
        }
    }

    public Bytes Name(string s)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(s);
        return U32((uint)utf8.Length).Raw(utf8);
    }

    public Bytes Limits(Limits limits)
    {
        Byte((byte)((limits.Max is null ? 0 : 1) | (limits.Shared ? 2 : 0) | (limits.Is64 ? 4 : 0))).U64(limits.Min);
        return limits.Max is { } max ? U64(max) : this;
    }

    public Bytes Section(byte id, byte[] content) => Byte(id).U32((uint)content.Length).Raw(content);

    public byte[] ToArray() => [.. _bytes];
}
