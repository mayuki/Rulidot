// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Usb;

// The machine's USB controller, on CPU 0 only. No call blocks. The host reads a transfer
// and its OUT data during Submit, and writes IN data into the URB's buffers during Reap.
internal sealed class UsbHostServices(Func<string, Delegate> resolve)
{
    /// <summary>The number of ports offered, or zero or less for no controller.</summary>
    internal readonly Func<int> Init = Get<Func<int>>(resolve, nameof(Init));
    /// <summary>Bits of the ports whose status has events. The read clears them.</summary>
    internal readonly Func<int> Changed = Get<Func<int>>(resolve, nameof(Changed));
    /// <summary>A port's status word. The read clears its events.</summary>
    internal readonly Func<int, int> Port = Get<Func<int, int>>(resolve, nameof(Port));
    /// <summary>Acts on a port's device: 1 when done, 0 when an event follows, negative with no device.</summary>
    internal readonly Func<int, int, int> PortOp = Get<Func<int, int, int>>(resolve, nameof(PortOp));
    /// <summary>Takes the transfer at this address: 0 or a negative errno.</summary>
    internal readonly Func<long, int> Submit = Get<Func<long, int>>(resolve, nameof(Submit));
    /// <summary>Forgets a transfer. The host writes nothing for it afterwards.</summary>
    internal readonly Action<int> Cancel = Get<Action<int>>(resolve, nameof(Cancel));
    /// <summary>Writes up to the given number of completions at the address and returns their count.</summary>
    internal readonly Func<long, int, int> Reap = Get<Func<long, int, int>>(resolve, nameof(Reap));

    private static T Get<T>(Func<string, Delegate> resolve, string name) where T : Delegate =>
        resolve(name) as T ?? throw new InvalidOperationException($"Expected {UsbProvider.ImportModule}.{name} to be {typeof(T)}");
}
