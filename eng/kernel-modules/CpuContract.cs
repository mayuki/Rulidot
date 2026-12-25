// SPDX-License-Identifier: GPL-2.0-only
using System.Text;
using System.Text.RegularExpressions;
using Rulidot.GuestCpu;
using Seat = Rulidot.GuestCpu.KernelCpu.Seat;

/// <summary>
/// Generate the archive required by Linux's link: the CPU's functions from the patched header, whose
/// prototypes Clang checks, and the control exports of every module. Rilica checks the imports'
/// types against the modules, and <see cref="KernelModule.Validate"/> the exports'.
/// </summary>
internal static class CpuContract
{
    private static readonly Dictionary<string, string> Operations = new()
    {
        ["kw_cpu_init"] = nameof(Seat.CpuInit),
        ["kw_run"] = nameof(Seat.Run),
        ["kw_set_pgd"] = nameof(Seat.SetPgd),
        ["kw_flush_tlb_all"] = nameof(Seat.FlushAll),
        ["kw_flush_tlb_range"] = nameof(Seat.FlushRange),
        ["kw_flush_icache"] = nameof(Seat.FlushIcache),
        ["kw_clear_reservation"] = nameof(Seat.ClearReservation),
        ["kw_isa_supported"] = nameof(Seat.IsaSupported),
        ["kw_set_isa"] = nameof(Seat.SetIsa),
        ["kw_host_reset"] = nameof(Seat.Reset),
        ["kw_counter_is_clock"] = nameof(Seat.CounterIsClock),
        ["kw_crc32c"] = nameof(Seat.Crc32c),
    };

    public static void Generate(string header, string output)
    {
        string text = File.ReadAllText(header);
        var module = KernelCpu.ImportModule;
        var code = new StringBuilder($$"""
            /* SPDX-License-Identifier: GPL-2.0-or-later */
            /* Generated from the Linux CPU contract by eng/kernel-modules. */
            #include "kw_emu.h"
            _Static_assert(KW_ABI_VERSION == {{KernelCpu.AbiVersion}}, "CPU ABI mismatch");
            _Static_assert(KW_RULIDOT_ABI_VERSION == {{KernelCpu.RulidotAbiVersion}}, "CPU ABI mismatch in what Rulidot's CPU adds");
            uint32_t kw_abi_version(void) { return KW_ABI_VERSION; }
            uint32_t kw_debug_last_stop(struct kw_cpu *cpu, uint64_t *block) { *block = 0; return 0; }

            static char words[4096];
            __attribute__((export_name("{{module}}_words"), used))
            char *{{module}}_words(void) { return words; }

            """);
        foreach (var (symbol, method) in Operations)
        {
            var match = Regex.Match(text, $@"(?m)^(void|uint32_t|uint64_t) {symbol}\(([^()]*)\);");
            if (!match.Success) throw new InvalidDataException($"Missing prototype for {symbol} in {header}");
            string result = match.Groups[1].Value, parameters = match.Groups[2].Value;
            string arguments = parameters == "void" ? "" : string.Join(", ",
                parameters.Split(',').Select(p => Regex.Match(p, @"\w+$").Value));
            bool init = method == nameof(Seat.CpuInit);
            string import = $"{module}_{method}";
            code.AppendLine($"__attribute__((import_module(\"{module}\"), import_name(\"{method}\")))");
            code.AppendLine($"{result} {import}({parameters}{(init ? ", uint32_t abi, uint32_t rulidot_abi" : "")});");
            code.AppendLine($"{result} {symbol}({parameters}) {{");
            code.AppendLine($"    {(result == "void" ? "" : "return ")}{import}({arguments}{(init ? ", KW_ABI_VERSION, KW_RULIDOT_ABI_VERSION" : "")});");
            code.AppendLine("}");
        }
        foreach (var builtin in KernelModule.Builtins) Control(code, builtin.Name, words: module);
        File.WriteAllText(output, code.ToString().ReplaceLineEndings("\n"));
    }

    // How the host speaks with a module (KernelPart): through a page of the kernel's memory, which the modules share
    private static void Control(StringBuilder code, string module, string words)
    {
        if (module != words) code.AppendLine($$"""
            __attribute__((export_name("{{module}}_words"), used))
            char *{{module}}_words(void) { return words; }
            """);
        code.AppendLine($$"""
            __attribute__((import_module("{{module}}"), import_name("Option")))
            int32_t {{module}}_Option(uint64_t words, uint64_t size);
            __attribute__((export_name("{{module}}_option"), used))
            int32_t {{module}}_option(void) { return {{module}}_Option((uint64_t)words, sizeof(words)); }
            __attribute__((import_module("{{module}}"), import_name("Text")))
            int32_t {{module}}_Text(int32_t kind, int32_t index, uint64_t words, uint64_t size);
            __attribute__((export_name("{{module}}_text"), used))
            int32_t {{module}}_text(int32_t kind, int32_t index) { return {{module}}_Text(kind, index, (uint64_t)words, sizeof(words)); }
            __attribute__((import_module("{{module}}"), import_name("Close")))
            void {{module}}_Close(void);
            __attribute__((export_name("{{module}}_close"), used))
            void {{module}}_close(void) { {{module}}_Close(); }
            """);
    }
}
