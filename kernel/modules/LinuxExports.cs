// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules;

internal readonly struct LinuxExports(string module, Func<string, Delegate>? resolve, Action<string, Type>? check)
{
    public T Get<T>(string name) where T : Delegate
    {
        string symbol = module + "_" + name;
        if (resolve is not null) return (T)resolve(symbol);
        check!(symbol, typeof(T));
        return null!; // link-time signature check only
    }
}
