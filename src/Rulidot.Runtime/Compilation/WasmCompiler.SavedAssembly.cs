using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Rulidot.Runtime.Compilation;

/// <summary>What <see cref="WasmCompiler.Save"/> stored in an assembly (<see cref="WasmCompiler.ReadSavedAssemblyInfo"/>).</summary>
/// <param name="CompilationId">The <see cref="WasmCompiler.GetCompilationId"/> of the module and compiler it was saved from.</param>
/// <param name="GuardedMemory">Compiled for a guarded memory (<see cref="WasmCompilerOptions.GuardedMemory"/>).</param>
/// <param name="SplitFunctions">Functions of the module are compiled in several methods (<see cref="WasmCompilerOptions.SplitFunctions"/>).</param>
public sealed record SavedAssemblyInfo(string CompilationId, bool GuardedMemory, bool SplitFunctions = false);

/// <summary>
/// What identifies a module's bytes, and what the compiler makes of them (<see cref="WasmCompiler.GetIdentity"/>):
/// for somebody who knows a module's bytes by something else (a note of the file they are of, by its path, length
/// and time) to keep, and to give back for the same bytes another time (<see cref="WasmCompiler.Recall"/>).
/// </summary>
/// <param name="PieceDigests">The SHA-256 of each mebibyte of the module, one after another, in hexadecimal.</param>
/// <param name="CompilerSourceHash">The <see cref="WasmCompiler.CompilerSourceHash"/> of the compiler that <paramref name="CompilationId"/> is of.</param>
/// <param name="CompilationId">The <see cref="WasmCompiler.GetCompilationId"/> of the module and that compiler.</param>
public sealed record ModuleIdentity(string PieceDigests, string CompilerSourceHash, string CompilationId);

public static partial class WasmCompiler
{
    /// <summary>
    /// Reads what <see cref="WasmCompiler.Save"/> stored in an assembly file without loading it: its compilation ID
    /// (<see cref="WasmCompiler.GetCompilationId"/>), whether it is compiled for a guarded memory and whether
    /// functions are split in it.
    /// </summary>
    /// <returns>Null when the file is not an assembly saved by <see cref="WasmCompiler.Save"/>.</returns>
    public static SavedAssemblyInfo? ReadSavedAssemblyInfo(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            using var pe = new PEReader(file);
            if (!pe.HasMetadata) return null;
            var md = pe.GetMetadataReader();
            int dot = StateTypeName.LastIndexOf('.');
            string ns = StateTypeName[..dot], name = StateTypeName[(dot + 1)..];
            foreach (var handle in md.TypeDefinitions)
            {
                var type = md.GetTypeDefinition(handle);
                if (!md.StringComparer.Equals(type.Name, name) || !md.StringComparer.Equals(type.Namespace, ns)) continue;
                string? id = null;
                bool? guarded = null;
                bool split = false;
                foreach (var fieldHandle in type.GetFields())
                {
                    var field = md.GetFieldDefinition(fieldHandle);
                    if (field.GetDefaultValue() is { IsNil: false } constantHandle)
                    {
                        var constant = md.GetConstant(constantHandle);
                        var blob = md.GetBlobReader(constant.Value);
                        if (md.StringComparer.Equals(field.Name, CompilationIdFieldName) && constant.TypeCode == ConstantTypeCode.String)
                            id = blob.ReadUTF16(blob.Length);
                        else if (md.StringComparer.Equals(field.Name, GuardedMemoryFieldName) && constant.TypeCode == ConstantTypeCode.Boolean)
                            guarded = blob.ReadBoolean();
                        else if (md.StringComparer.Equals(field.Name, SplitFunctionsFieldName) && constant.TypeCode == ConstantTypeCode.Boolean)
                            split = blob.ReadBoolean();
                    }
                }
                return id is null ? null : new SavedAssemblyInfo(id, guarded ?? false, split);
            }
            return null;
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }
}
