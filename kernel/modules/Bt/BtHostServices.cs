// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Bt;

// The host's end on CPU 0. Every call but Init and Status names the controller's id, and the
// host refuses an id that is no longer attached. The spans borrow kernel memory only for the
// duration of one synchronous call.
internal sealed class BtHostServices(Func<string, Delegate> resolve)
{
    /// <summary>Above zero when the host has the device.</summary>
    internal readonly Func<int> Init = Get<Func<int>>(resolve, nameof(Init));
    /// <summary>The attached controller's id in bits 16-31 and event bits, which the read clears.</summary>
    internal readonly Func<int> Status = Get<Func<int>>(resolve, nameof(Status));
    /// <summary>The controller's bus, or -ENODEV.</summary>
    internal readonly Func<int, int> Info = Get<Func<int, int>>(resolve, nameof(Info));
    internal readonly Func<int, int> Open = Get<Func<int, int>>(resolve, nameof(Open));
    internal readonly Action<int> Close = Get<Action<int>>(resolve, nameof(Close));
    /// <summary>Zero, -EAGAIN while the host has no room (the room event follows) or -ENODEV.</summary>
    internal readonly Func<int, ReadOnlySpan<byte>, int> Send = Get<Func<int, ReadOnlySpan<byte>, int>>(resolve, nameof(Send));
    /// <summary>The length of the next received packet with its type byte, or zero.</summary>
    internal readonly Func<int, int> RxLength = Get<Func<int, int>>(resolve, nameof(RxLength));
    /// <summary>Copies the next packet and drops it. An empty destination only drops it.</summary>
    internal readonly Func<int, Span<byte>, int> Receive = Get<Func<int, Span<byte>, int>>(resolve, nameof(Receive));

    private static T Get<T>(Func<string, Delegate> resolve, string name) where T : Delegate =>
        resolve(name) as T ?? throw new InvalidOperationException($"Expected {BtProvider.ImportModule}.{name} to be {typeof(T)}");
}
