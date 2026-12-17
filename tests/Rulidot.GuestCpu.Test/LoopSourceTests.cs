using System.Text;
using System.Text.RegularExpressions;

namespace Rulidot.GuestCpu.Test;

/// <summary>
/// The interpreter's loop of an engine that makes no blocks (kernel/cpu/CpuEngine.Interpreter.Alone.g.cs) is
/// written out from the loop itself (CpuEngine.Interpreter.cs, <c>Loop</c>): the same forms, of which those that
/// run most end each in their own jump by the next op's form, where the loop has one jump for all. A CPU that
/// predicts a jump by where it is from (one of many targets, badly) predicts each of those by what follows that
/// form. The file is made here, so that it cannot be another loop than the one it is made from: this test fails
/// when it is, and writes the file when RULIDOT_WRITE_LOOP is 1. The same loop as methods, one a form
/// (kernel/cpu/CpuEngine.Interpreter.Threaded.g.cs), is made here too, and held to it the same way.
/// </summary>
public class LoopSourceTests
{
    private const string Head = "        switch ((Kind)op->Kind)\n        {\n";
    private const string Rest = "            // (From its word: an instruction without a form here)\n            case Kind.Slow:";
    private const string Tail = "    next:\n        op++;\n        if (--left != 0) goto top;\n        // The last of the instructions asked for\n";
    private const string Most = "        // The forms that run most, each of which ends in its own jump among them\n";

    /// <summary>The loop as it is written (from its signature to the brace that ends it), and each form's code by the form.</summary>
    private static (string Loop, int HeadAt, int RestAt, int TailAt, List<(string Kind, string Code)> Cases) Forms(string source)
    {
        int start = source.IndexOf("    private static Why Loop(ulong* x, byte* state, Lap* lap)\n", StringComparison.Ordinal);
        int end = source.IndexOf("\n    }\n", start, StringComparison.Ordinal) + "\n    }\n".Length;
        string loop = source[start..end];
        int a = loop.IndexOf(Head, StringComparison.Ordinal), b = loop.IndexOf(Rest, StringComparison.Ordinal), c = loop.IndexOf(Tail, b, StringComparison.Ordinal);
        Assert.True(start >= 0 && a >= 0 && b > a && c > b, "the loop is not written as this test knows it");
        string[] parts = Regex.Split(loop[(a + Head.Length)..b], @"^            case Kind\.(\w+):", RegexOptions.Multiline);
        List<(string Kind, string Code)> cases = [];
        for (int i = 1; i < parts.Length; i += 2) cases.Add((parts[i], parts[i + 1]));
        return (loop, a, b, c, cases);
    }

    /// <summary>The forms that run most: the enum's line under the words that say so.</summary>
    private static HashSet<string> Hot(string forms)
    {
        int most = forms.IndexOf(Most, StringComparison.Ordinal) + Most.Length;
        Assert.True(most >= Most.Length, "the forms that run most are not marked as this test knows it");
        return [.. forms[most..forms.IndexOf('\n', most)].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
    }

    private const string FormArgs = "(Op* op, byte* state, uint f, int left)";
    private const string FormPass = "(op, state, f, left)";

    /// <summary>
    /// The loop as methods, one a form, each of which ends in a call of the next op's form: a jump, where the
    /// runtime's JIT makes one of a call that a method ends in (kernel/cpu/CpuEngine.Interpreter.Threaded.cs, which
    /// has what the forms share). The forms' code is the loop's, with the loop's ways on and back as those calls.
    /// </summary>
    private static string MakeThreaded(string source, string forms)
    {
        var (_, _, _, _, cases) = Forms(source);
        HashSet<string> hot = Hot(forms);
        var made = new StringBuilder();
        foreach (var (kind, own) in cases)
        {
            // (a form without code of its own has the next one's: `case A: case B:`)
            string code = own;
            for (int i = cases.FindIndex(k => k.Kind == kind) + 1; code.Trim().Length == 0; i++) code = cases[i].Code;
            string text = Regex.Replace(code, @"why = Why\.(\w+);\s*goto back;", m => $"return Left{m.Groups[1].Value}{FormPass};");
            text = text.Replace("goto ended;", $"return PageEnded{FormPass};");
            // (a branch that the loop ends a stretch at: counted, and on where it leads, which GoOn takes in the op's place)
            text = text.Replace("goto taken;", "return Go((Op*)target, state, f, left - 1);");
            text = text.Replace("break;", "goto next;");
            text = Regex.Replace(Regex.Replace(text, @"\btoPc\b", "lap->ToPc"), @"\btoOp\b", "lap->ToOp");
            // (the lap is in the state: named by the state where it is used, so that no register holds where it is)
            text = Regex.Replace(text, @"\blap->", "LapOf(state)->");
            bool goesBy = text.Contains("by = (nint)op->Imm;");
            if (text.Contains("goto jump;")) text = text.Replace("by = (nint)op->Imm;", "");
            Assert.False(Regex.IsMatch(text, @"goto (back|top|other|on);|\bwhy\b"), $"the form {kind} leaves the loop in a way this test does not know");
            bool jumps = text.Contains("goto jump;"), goesOn = jumps || text.Contains("goto next;");
            made.Append($"    [JitOnly]\n    [MethodImpl(MethodImplOptions.AggressiveOptimization)]\n    private static Why Form_{kind}{FormArgs}\n    {{\n");
            // (the registers and the lap are found by the state, which is the argument: four arguments are all in registers everywhere)
            if (Regex.IsMatch(text, @"\bx\b")) made.Append("        ulong* x = *(ulong**)(state + SRegs);\n");
            if (jumps) made.Append("        nint isTaken;\n");
            if (Regex.IsMatch(text, @"\btarget\b")) made.Append("        ulong target;\n");
            made.Append($"        {{{text.TrimEnd()}\n        }}\n");
            if (jumps)
            {
                // The loop's `jump`: not taken, the next op; taken inside the page, the op it leads to (a page's
                // ops are 16 KiB at a multiple of 16 KiB); else where the loop's `taken` looks. (How far a branch
                // goes is read where it is taken, not before: a branch that is not taken has no use for it, and
                // the form's method would keep it in a register that it has to save.)
                Assert.True(goesBy, $"the branch {kind} does not go by its op's Imm, as this test has it");
                made.Append($$"""
                        jump:
                            if (isTaken == 0) goto next;
                            {
                                Op* to = (Op*)((byte*)op + ((nint)op->Imm << 2));
                                // (in another page: the pc is where the op would be, were the ops to go on so far)
                                if ((((nint)to ^ (nint)op) & ~(nint)0x3FFF) != 0)
                                    return Go((Op*)((nint)AtOf(to, LapOf(state)->ToOp) + LapOf(state)->ToPc), state, f, left - 1);
                                op = to;
                                LapOf(state)->More++;
                                if (--left == 0 || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) return LeftDone{{FormPass}};
                                return NextForm{{FormPass}};
                            }

                    """);
            }
            if (goesOn)
            {
                made.Append($$"""
                        next:
                            op++;
                            if (--left == 0) return LeftDone{{FormPass}};
                            return NextForm{{FormPass}};

                    """);
            }
            made.Append("    }\n\n");
        }
        // By Kind: the forms that run most first (the order they are compiled in, ahead of their first run)
        var order = cases.Select(k => k.Kind).OrderBy(k => hot.Contains(k) ? 0 : 1).ToList();
        string fill = string.Join("\n", order.Select(k => $"        forms[(int)Kind.{k}] = (nint)(delegate*<Op*, byte*, uint, int, Why>)&Form_{k};"));
        string all = string.Join("\n", order.Select(k => $"        (Kind.{k}, Form_{k}),"));
        return $$"""
            // SPDX-License-Identifier: GPL-2.0-or-later
            // Copyright (C) 2026 Mayuki Sawatari
            // <auto-generated>
            // Made from CpuEngine.Interpreter.cs (Loop) by tests/Rulidot.GuestCpu.Test/LoopSourceTests.cs, which writes it
            // when RULIDOT_WRITE_LOOP is 1 and fails when it is not what the loop makes. Not to be changed here.
            // </auto-generated>
            #nullable enable
            #pragma warning disable CS0162, CS0164, CS0168 // (what of the loop's a form has no use for)
            using System.Buffers.Binary;
            using System.Numerics;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;

            namespace Rulidot.GuestCpu;

            // The forms of the interpreter's loop, a method each (CpuEngine.Interpreter.Threaded.cs).
            public sealed unsafe partial class CpuEngine
            {
                /// <summary>Where each form's code is, by its <see cref="Kind"/>.</summary>
                private static void FillForms(nint* forms)
                {
            {{fill}}
                }

                /// <summary>The forms' methods by their <see cref="Kind"/>, the ones that run most first.</summary>
                private static (Kind Kind, FormCode Code)[] FormMethods() =>
                [
            {{all}}
                ];


            """ + made.ToString().TrimEnd() + "\n}\n";
    }

    private static string Cpu()
    {
        string? at = AppContext.BaseDirectory;
        while (at is not null && !File.Exists(Path.Combine(at, "kernel", "cpu", "CpuEngine.Interpreter.cs"))) at = Path.GetDirectoryName(at);
        Assert.SkipWhen(at is null, "the engine's sources are not beside the tests");
        return Path.Combine(at!, "kernel", "cpu");
    }

    /// <summary>The loop with its own jumps, as source, from the loop's and the forms that run most.</summary>
    private static string Make(string source, string forms)
    {
        var (loop, a, b, c, cases) = Forms(source);
        HashSet<string> hot = Hot(forms);

        string all = "switch ((Kind)op->Kind) { " + string.Join(" ", cases.Select(k => $"case Kind.{k.Kind}: goto {k.Kind}_;")) + " default: why = Why.Slow; goto back; }";
        string among = "switch ((Kind)op->Kind) { " + string.Join(" ", cases.Where(k => hot.Contains(k.Kind)).Select(k => $"case Kind.{k.Kind}: goto {k.Kind}_;")) + " default: goto top; }";
        var made = new StringBuilder();
        made.Append("        ").Append(all).Append('\n');
        foreach (var (kind, code) in cases)
        {
            bool own = hot.Contains(kind), goesOn = code.Contains("break;"), jumps = code.Contains("goto jump;");
            string text = code.Replace("break;", $"goto {kind}_n;");
            if (jumps && own) text = text.Replace("goto jump;", $"goto {kind}_j;");
            made.Append($"    {kind}_:\n        {{{text.TrimEnd()}\n        }}\n");
            if (jumps && own)
            {
                // The loop's `jump`, as two ways on, each with its own jump by the next op's form: not taken
                // (the form's way to the next instruction, below), and taken. The host predicts which, as it
                // does any branch, and then what follows a branch of this form that was taken, or one that was not.
                made.Append($$"""
                        {{kind}}_j:
                            if (isTaken == 0) goto {{kind}}_n;
                            {
                                Op* to = (Op*)((byte*)op + (by << 2));
                                if (!lap->Plain || (((nint)to ^ (nint)op) & ~(nint)0x3FFF) != 0)
                                {
                                    target = (ulong)((nint)AtOf(op, toOp) + toPc + by);
                                    goto taken;
                                }
                                op = to;
                                LapOf(state)->More++;
                                if (--left == 0 || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto done;
                                {{among}}
                            }

                    """);
                goesOn = true;
            }
            if (!goesOn) continue;
            if (own)
            {
                made.Append($$"""
                        {{kind}}_n:
                            op++;
                            if (--left == 0) goto done;
                            {{among}}

                    """);
            }
            else made.Append($"    {kind}_n:\n        goto next;\n");
        }
        string body = loop[..a] + made + "    next:\n        op++;\n        if (--left != 0) goto top;\n    done:\n        // The last of the instructions asked for\n" + loop[(c + Tail.Length)..];
        body = body.Replace("    private static Why Loop(ulong* x, byte* state, Lap* lap)\n", "    [MethodImpl(MethodImplOptions.AggressiveOptimization)]\n    private static Why LoopAlone(ulong* x, byte* state, Lap* lap)\n");
        return $$"""
            // SPDX-License-Identifier: GPL-2.0-or-later
            // Copyright (C) 2026 Mayuki Sawatari
            // <auto-generated>
            // Made from CpuEngine.Interpreter.cs (Loop) by tests/Rulidot.GuestCpu.Test/LoopSourceTests.cs, which writes it
            // when RULIDOT_WRITE_LOOP is 1 and fails when it is not what the loop makes. Not to be changed here.
            // </auto-generated>
            #nullable enable
            #pragma warning disable CS0162, CS0164 // (what of the loop only the loop's one jump reached)
            using System.Buffers.Binary;
            using System.Numerics;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;

            namespace Rulidot.GuestCpu;

            public sealed unsafe partial class CpuEngine
            {
                /// <summary>
                /// <see cref="Loop"/> for an engine that makes no blocks: each of the forms that run most ends in its own jump
                /// by the next op's form, among those forms. It is compiled once, with every optimization (its many ways back
                /// would have the tiers compile it many times).
                /// </summary>

            """ + body + "}\n";
    }

    [Fact]
    public void TheFormsAsMethodsAreMadeFromTheLoop()
    {
        string cpu = Cpu(), path = Path.Combine(cpu, "CpuEngine.Interpreter.Threaded.g.cs");
        string made = MakeThreaded(File.ReadAllText(Path.Combine(cpu, "CpuEngine.Interpreter.cs")).ReplaceLineEndings("\n"),
            File.ReadAllText(Path.Combine(cpu, "CpuEngine.Interpreter.Decode.cs")).ReplaceLineEndings("\n")).ReplaceLineEndings("\n");
        if (Environment.GetEnvironmentVariable("RULIDOT_WRITE_LOOP") == "1") File.WriteAllText(path, made);
        Assert.True(File.Exists(path) && File.ReadAllText(path).ReplaceLineEndings("\n") == made,
            "kernel/cpu/CpuEngine.Interpreter.Threaded.g.cs is not what CpuEngine.Interpreter.cs's loop makes: run this test with RULIDOT_WRITE_LOOP=1 and build again");
    }

    [Fact]
    public void TheLoopWithItsOwnJumpsIsMadeFromTheLoop()
    {
        string cpu = Cpu(), path = Path.Combine(cpu, "CpuEngine.Interpreter.Alone.g.cs");
        // The raw strings in Make also carry the line endings of this checkout.
        string made = Make(File.ReadAllText(Path.Combine(cpu, "CpuEngine.Interpreter.cs")).ReplaceLineEndings("\n"),
            File.ReadAllText(Path.Combine(cpu, "CpuEngine.Interpreter.Decode.cs")).ReplaceLineEndings("\n")).ReplaceLineEndings("\n");
        if (Environment.GetEnvironmentVariable("RULIDOT_WRITE_LOOP") == "1") File.WriteAllText(path, made);
        Assert.True(File.Exists(path) && File.ReadAllText(path).ReplaceLineEndings("\n") == made,
            "kernel/cpu/CpuEngine.Interpreter.Alone.g.cs is not what CpuEngine.Interpreter.cs's loop makes: run this test with RULIDOT_WRITE_LOOP=1 and build again");
    }
}
