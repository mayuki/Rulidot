// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Shm;

// The machine's device, bound on every CPU: a guest program exports and releases on the CPU
// it runs on. The spans borrow kernel memory only for the duration of one synchronous call.
internal sealed class ShmHostServices(Func<string, Delegate> resolve)
{
    internal readonly Func<int, int> Init = Get<Func<int, int>>(resolve, nameof(Init));
    internal readonly Func<Span<byte>, int> Request = Get<Func<Span<byte>, int>>(resolve, nameof(Request));
    internal readonly Action<int, int, int, long, ReadOnlySpan<ulong>> Attach =
        Get<Action<int, int, int, long, ReadOnlySpan<ulong>>>(resolve, nameof(Attach));
    internal readonly Action<int> Detach = Get<Action<int>>(resolve, nameof(Detach));
    internal readonly Action<int, int> Reply = Get<Action<int, int>>(resolve, nameof(Reply));

    private static T Get<T>(Func<string, Delegate> resolve, string name) where T : Delegate =>
        resolve(name) as T ?? throw new InvalidOperationException($"Expected {ShmProvider.ImportModule}.{name} to be {typeof(T)}");
}
