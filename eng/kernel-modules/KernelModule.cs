// SPDX-License-Identifier: GPL-2.0-only
using System.Reflection;
using Rulidot.GuestCpu;
using Rulidot.Kernel.Modules;
using Rulidot.Kernel.Modules.Blk;
using Rulidot.Kernel.Modules.Bt;
using Rulidot.Kernel.Modules.Cam;
using Rulidot.Kernel.Modules.Fb;
using Rulidot.Kernel.Modules.Input;
using Rulidot.Kernel.Modules.Net;
using Rulidot.Kernel.Modules.Serial;
using Rulidot.Kernel.Modules.Shm;
using Rulidot.Kernel.Modules.Sound;
using Rulidot.Kernel.Modules.Virtio;
using Rulidot.Kernel.Modules.Usb;
using Rulidot.Kernel.Modules.Vsock;
using Rulidot.Runtime.Wasm;

/// <summary>
/// Open() supplies the state of one CPU. Its public methods are called directly by the saved
/// assembly. The host binds memory and exports before Linux starts.
/// </summary>
internal sealed record KernelModule(string Name, Type Provider)
{
    public static readonly KernelModule Cpu = new(KernelCpu.ImportModule, typeof(KernelCpu));
    public static readonly KernelModule Input = new(InputProvider.ImportModule, typeof(InputProvider));
    public static readonly KernelModule Net = new(NetProvider.ImportModule, typeof(NetProvider));
    public static readonly KernelModule Vsock = new(VsockProvider.ImportModule, typeof(VsockProvider));
    public static readonly KernelModule Virtio = new(VirtioProvider.ImportModule, typeof(VirtioProvider));
    public static readonly KernelModule Sound = new(SoundProvider.ImportModule, typeof(SoundProvider));
    public static readonly KernelModule Shm = new(ShmProvider.ImportModule, typeof(ShmProvider));
    public static readonly KernelModule Fb = new(FbProvider.ImportModule, typeof(FbProvider));
    public static readonly KernelModule Usb = new(UsbProvider.ImportModule, typeof(UsbProvider));
    public static readonly KernelModule Bt = new(BtProvider.ImportModule, typeof(BtProvider));
    public static readonly KernelModule Cam = new(CamProvider.ImportModule, typeof(CamProvider));
    public static readonly KernelModule Blk = new(BlkProvider.ImportModule, typeof(BlkProvider));
    public static readonly KernelModule Serial = new(SerialProvider.ImportModule, typeof(SerialProvider));
    public static readonly KernelModule Modules = new(ModulesProvider.ImportModule, typeof(ModulesProvider));
    public static readonly KernelModule[] Builtins = [Cpu, Input, Net, Vsock, Virtio, Sound, Shm, Fb, Usb, Bt, Cam, Blk, Serial, Modules];

    public IReadOnlyDictionary<string, FuncType> Signatures { get; } =
        Provider.GetMethod("Open", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes)!.ReturnType
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && m.Name is not ("Attach" or "BindExports" or "BindHostServices")).ToDictionary(m => m.Name, Signature);

    private static FuncType Signature(MethodInfo method)
    {
        static ValType Value(Type type) => type == typeof(int) ? ValType.I32 : type == typeof(long) ? ValType.I64
            : throw new InvalidDataException($"Unsupported kernel ABI type {type}");
        return new([.. method.GetParameters().Select(p => Value(p.ParameterType))],
            method.ReturnType == typeof(void) ? [] : [Value(method.ReturnType)]);
    }

    public void Validate(WasmModule kernel)
    {
        var expected = new Dictionary<string, FuncType>(Signatures);
        foreach (var import in kernel.FunctionImports.Where(f => f.Module == Name))
            if (!expected.Remove(import.Name, out var signature) || kernel.Types[import.TypeIndex] != signature)
                throw new InvalidDataException($"Unexpected kernel import {Name}.{import.Name}");
        if (expected.Count != 0)
            throw new InvalidDataException($"Missing kernel imports for {Name}: {string.Join(", ", expected.Keys)}");

        if (Name == InputProvider.ImportModule)
        {
            // BindExports is lazy. Check these at link time even for hosts without input.
            const ValType i32 = ValType.I32, i64 = ValType.I64;
            Export("rulidot_input_create", new([i32, i32, i32], [i64]));
            Export("rulidot_input_capability", new([i32, i32, i32], []));
            Export("rulidot_input_absolute", new([i32, i32, i32, i32], []));
            Export("rulidot_input_register", new([i32], [i32]));
            Export("rulidot_input_drop", new([i32, i32], []));
            Export("rulidot_input_irq", new([i32], [i32]));
            Export("rulidot_input_read", new([], [i64]));
            Export("rulidot_input_report", new([i32, i32, i32, i32], []));
        }
        if (Name == NetProvider.ImportModule)
            NetProvider.CheckExports((name, type) => Export(name, Signature(type.GetMethod("Invoke")!)));
        if (Name == VsockProvider.ImportModule)
            VsockProvider.CheckExports((name, type) => Export(name, Signature(type.GetMethod("Invoke")!)));
        if (Name == VirtioProvider.ImportModule)
            VirtioProvider.CheckExports((name, type) => Export(name, Signature(type.GetMethod("Invoke")!)));
        if (Name == SoundProvider.ImportModule)
            SoundProvider.CheckExports((name, type) => Export(name, Signature(type.GetMethod("Invoke")!)));
        if (Name == ShmProvider.ImportModule)
            ShmProvider.CheckExports((name, type) => Export(name, Signature(type.GetMethod("Invoke")!)));
        if (Name == FbProvider.ImportModule)
            FbProvider.CheckExports((name, type) => Export(name, Signature(type.GetMethod("Invoke")!)));
        if (Name == UsbProvider.ImportModule)
            UsbProvider.CheckExports((name, type) => Export(name, Signature(type.GetMethod("Invoke")!)));
        if (Name == BtProvider.ImportModule)
            BtProvider.CheckExports((name, type) => Export(name, Signature(type.GetMethod("Invoke")!)));
        if (Name == CamProvider.ImportModule)
            CamProvider.CheckExports((name, type) => Export(name, Signature(type.GetMethod("Invoke")!)));
        if (Name == BlkProvider.ImportModule)
            BlkProvider.CheckExports((name, type) => Export(name, Signature(type.GetMethod("Invoke")!)));
        if (Name == SerialProvider.ImportModule)
            SerialProvider.CheckExports((name, type) => Export(name, Signature(type.GetMethod("Invoke")!)));
        Check("words", new([], [ValType.I64]));
        Check("option", new([], [ValType.I32]));
        Check("text", new([ValType.I32, ValType.I32], [ValType.I32]));
        Check("close", new([], []));

        void Check(string suffix, FuncType signature) => Export($"{Name}_{suffix}", signature);

        void Export(string symbol, FuncType signature)
        {
            var export = kernel.Exports.SingleOrDefault(e => e.Name == symbol);
            if (export?.Kind != ExternalKind.Function || kernel.GetFunctionType(export.Index) != signature)
                throw new InvalidDataException($"Expected kernel export {symbol} {signature}");
        }
    }
}
