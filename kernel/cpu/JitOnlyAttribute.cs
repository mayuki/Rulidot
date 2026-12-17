// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
namespace Rulidot;

/// <summary>
/// A method that is compiled by the runtime's JIT when it is first asked for, and never ahead of time: with
/// <see cref="System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization"/>, which a precompiled
/// kernel keeps on it.
/// </summary>
/// <remarks>
/// <para>
/// A kernel precompiled to native code (KernelPrecompiler, --precompile) is made of the saved assembly with the
/// flag taken off its methods, so that crossgen2 compiles those too: the kernel's split functions and the engine's
/// loops gain by it. Not so the interpreter's forms as methods (CpuEngine.Interpreter.Threaded.cs). In an image
/// their code reads the engine's static fields through a helper of the runtime's, which is a call in every form
/// before its jump, with the registers it saves around it (on an M4 a loop of the shell's took 8.2 s where it
/// took 4.6 without the image); and the image's code stays, since the forms jump to one another's code itself and
/// so never pass where the runtime counts the calls of a method to compile it again. The JIT has those fields'
/// values as constants.
/// </para>
/// <para>
/// The precompiler knows the attribute by its name alone, as the host knows the kernel's part: no type of the
/// engine's is in the host.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
internal sealed class JitOnlyAttribute : Attribute;
