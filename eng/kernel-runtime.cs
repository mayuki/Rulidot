#:property PublishAot=false
#:property RollForward=Major
// Whether the kernel's saved assemblies are for the .NET of the projects' TargetFramework (eng/update-kernel runs
// it before it saves them and once they are saved, before they are put into kernel/):
//
//   dotnet run --file eng/kernel-runtime.cs [-- ASSEMBLY...]
//
// A saved assembly references the System.Private.CoreLib of the runtime that saved it, and is to be saved on the
// oldest runtime the projects support. Nothing else tells: one saved on .NET 11 loads on .NET 10 and the kernel
// boots from it (System.Private.CoreLib is bound by its name alone), and what of its newer CoreLib it uses would
// fail only when that code is first compiled. So this looks at the reference itself.
//
// This file is an application of the projects' TargetFramework (Directory.Build.props), started as the CLI that
// saves the kernel is (dotnet run, DOTNET_ROLL_FORWARD=Major as eng/update-kernel has it, and Major here for a run
// by hand): it runs on that .NET where the CLI would, and on a newer one where the CLI would too. So first it
// says whether it runs on its own TargetFramework's .NET, which is whether the CLI will; then, of each ASSEMBLY,
// whether its System.Private.CoreLib is of that version. Exit 0 where all are, else 1.
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Versioning;

var target = new FrameworkName(AppContext.TargetFrameworkName ?? throw new InvalidOperationException("no TargetFrameworkName")).Version;
var runtime = Environment.Version;
if (runtime.Major != target.Major)
{
    Console.Error.WriteLine($"kernel-runtime: this runs on .NET {runtime}, not on .NET {target.Major}, the projects' TargetFramework (net{target}):");
    Console.Error.WriteLine($"  dotnet run finds no .NET {target.Major} runtime (Microsoft.NETCore.App {target.Major}.x) where it starts applications, the SDK's");
    Console.Error.WriteLine($"  own dotnet root, and the CLI that saves the kernel's assemblies would run on .NET {runtime.Major} too, and save them for");
    Console.Error.WriteLine($"  that one. Install the .NET {target.Major} runtime beside the SDK");
    return 1;
}
Console.WriteLine($"kernel-runtime: .NET {runtime}, the projects' TargetFramework's (net{target})");

int wrong = 0;
foreach (string path in args)
{
    Version? coreLib = null;
    using (var pe = new PEReader(File.OpenRead(path)))
    {
        var md = pe.GetMetadataReader();
        foreach (var handle in md.AssemblyReferences)
        {
            var reference = md.GetAssemblyReference(handle);
            if (md.StringComparer.Equals(reference.Name, "System.Private.CoreLib")) coreLib = reference.Version;
        }
    }
    if (coreLib is null)
    {
        Console.Error.WriteLine($"kernel-runtime: {path} references no System.Private.CoreLib: not an assembly saved by a runtime");
        wrong++;
    }
    else if (coreLib.Major != target.Major)
    {
        Console.Error.WriteLine($"kernel-runtime: {path} references System.Private.CoreLib {coreLib}: saved on .NET {coreLib.Major}, not on .NET {target.Major}");
        wrong++;
    }
    else Console.WriteLine($"kernel-runtime: {path} references System.Private.CoreLib {coreLib}");
}
return wrong == 0 ? 0 : 1;
