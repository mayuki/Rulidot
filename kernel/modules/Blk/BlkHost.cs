// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Blk;

// Resolve and type-check the three CPU 0 operations once, including on restore.
// Only BCL delegates cross the saved kernel's assembly load context.
internal sealed class BlkHost(Func<string, Delegate> resolve)
{
    /// <summary>A disk's size in bytes, flags and block size, 16 bytes little-endian. Negative past the last disk.</summary>
    internal readonly Func<int, Span<byte>, int> Info = Get<Func<int, Span<byte>, int>>(resolve, nameof(Info));
    /// <summary>The request at this address: 0 or a negative errno when it is done, 1 when it completes later.</summary>
    internal readonly Func<long, int> Submit = Get<Func<long, int>>(resolve, nameof(Submit));
    /// <summary>The next request that completed later, with its status. A zero address when there is none.</summary>
    internal readonly Func<(long Request, int Status)> Reap = Get<Func<(long, int)>>(resolve, nameof(Reap));

    private static T Get<T>(Func<string, Delegate> resolve, string name) where T : Delegate =>
        resolve(name) as T ?? throw new InvalidOperationException($"Expected {BlkProvider.ImportModule}.{name} to be {typeof(T)}");
}
