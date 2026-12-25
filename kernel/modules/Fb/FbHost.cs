// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Fb;

// The machine's display on CPU 0. A size is width << 16 | height. Only BCL delegates
// cross the saved kernel's assembly load context.
internal sealed class FbHost(Func<string, Delegate> resolve)
{
    /// <summary>Negative when the machine has no display.</summary>
    internal readonly Func<int> Init = Get<Func<int>>(resolve, nameof(Init));
    /// <summary>The size in pixels the host wants at the first open, or zero for the default.</summary>
    internal readonly Func<int> Mode = Get<Func<int>>(resolve, nameof(Mode));
    /// <summary>
    /// The pixels are at this address now (zero: gone), as rows of a stride in bytes and a DRM format.
    /// The answer is the size in millimetres at which the host shows the picture, or zero.
    /// </summary>
    internal readonly Func<long, int, int, int, int, int> Attach = Get<Func<long, int, int, int, int, int>>(resolve, nameof(Attach));

    private static T Get<T>(Func<string, Delegate> resolve, string name) where T : Delegate =>
        resolve(name) as T ?? throw new InvalidOperationException($"Expected {FbProvider.ImportModule}.{name} to be {typeof(T)}");
}
