// SPDX-License-Identifier: GPL-2.0-only
using Rulidot.Kernel.Modules;
using Rulidot.Runtime.Wasm;
using static Rulidot.Runtime.Wasm.ValType;

/// <summary>
/// Link the procfs glue into the lowered kernel, before WasmCompiler.Save. Only the glue needs to
/// know the Linux ABI. In particular, no C# module needs the layout of a seq_file or a user pointer.
/// </summary>
internal static class ProcLinker
{
    public static void Link(KernelLinker link, WasmModule kernel)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Builtins.Files)
        {
            if (file.Name.Length is 0 or > 255 || file.Name is "." or ".." || file.Name.All(char.IsAsciiDigit)
                || file.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')) || !names.Add(file.Name))
                throw new InvalidDataException($"Invalid or duplicate procfs name: {file.Name}");
        }

        int name = link.Binding(KernelModule.Proc.Name, nameof(ProcImports.Name), new([I32, I64], []));
        int show = link.Binding(KernelModule.Proc.Name, nameof(ProcImports.Show), new([I32, I64, I64], [I32]));
        int init = link.Symbol("proc_version_init", new([], [I32]));
        int create = link.Symbol("proc_create_single_data", new([I64, I32, I64, I64, I64], [I64]));
        int write = link.Symbol("seq_write", new([I64, I64, I64], []));
        int clock = link.Symbol("ktime_get", new([], [I64]));
        int sp = kernel.GlobalNames.Single(p => p.Value == "__stack_pointer").Key;
        if (kernel.GetGlobalType(sp) != new GlobalType(I64, true))
            throw new InvalidDataException("Expected a mutable i64 kernel stack pointer");

        // Preserve the original initcall and its position in Linux's init sequence. procfs is ready
        // here. proc_create_single_data copies the name, so all files can reuse this stack frame.
        var register = link.Function("rulidot_proc_init", new([], [I32]), out int registerIndex);
        link.ReplaceTableEntry(init, registerIndex);
        register.Call(init);
        register.Op(0x04, 0x40); // if (error) return -EIO
        register.Const32(-5); register.Op(0x0f, 0x0b);
        Reserve(register);
        for (int i = 0; i < Builtins.Files.Length; i++)
        {
            var read = link.Function($"rulidot_proc_show_{i}", new([I64, I64], [I32]), out int callback);
            int slot = link.AppendTableEntry(callback);
            // show(struct seq_file *m, void *unused). Reuse the second argument as an i64 count.
            Reserve(read);
            read.Const32(i); read.Global(sp); read.Call(clock); read.Call(show);
            read.Op(0xac, 0x22, 1); // extend_i32_s, local.tee 1
            read.Const64(0); read.Op(0x55, 0x04, 0x7f); // if (count > 0), result i32
            read.Local(0); read.Global(sp); read.Local(1); read.Call(write);
            read.Const32(0);
            read.Op(0x05); // else return zero or the negative errno
            read.Local(1); read.Op(0xa7, 0x0b);
            Release(read);

            register.Const32(i); register.Global(sp); register.Call(name);
            register.Global(sp); register.Const32(0x124); // mode 0444
            register.Const64(0); register.Const64(slot); register.Const64(0);
            register.Call(create);
            register.Op(0x50, 0x04, 0x40); // if (!entry)
            Release(register);
            register.Const32(-12); register.Op(0x0f, 0x0b); // -ENOMEM
        }
        Release(register);
        register.Const32(0);

        void Reserve(WasmBytes code)
        {
            code.Global(sp); code.Const64(ProcImports.Capacity); code.Op(0x7d); code.SetGlobal(sp);
        }

        void Release(WasmBytes code)
        {
            code.Global(sp); code.Const64(ProcImports.Capacity); code.Op(0x7c); code.SetGlobal(sp);
        }
    }
}
