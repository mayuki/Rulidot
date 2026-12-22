// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Vsock;

// The spans borrow kernel memory only for the duration of one synchronous call.
internal sealed class VsockHostServices(Func<string, Delegate> resolve)
{
    internal readonly Func<int, int, int> Init = Get<Func<int, int, int>>(resolve, nameof(Init));
    internal readonly Func<ReadOnlySpan<byte>, ReadOnlySpan<byte>, int> Send =
        Get<Func<ReadOnlySpan<byte>, ReadOnlySpan<byte>, int>>(resolve, nameof(Send));
    internal readonly Func<int> RxLength = Get<Func<int>>(resolve, nameof(RxLength));
    internal readonly Func<Span<byte>, int> Receive = Get<Func<Span<byte>, int>>(resolve, nameof(Receive));
    internal readonly Func<int, int, int> Keep = Get<Func<int, int, int>>(resolve, nameof(Keep));

    private static T Get<T>(Func<string, Delegate> resolve, string name) where T : Delegate =>
        resolve(name) as T ?? throw new InvalidOperationException($"Expected {VsockProvider.ImportModule}.{name} to be {typeof(T)}");
}
