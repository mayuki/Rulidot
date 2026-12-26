// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Serial;

// The machine's serial ports, on CPU 0 alone. No call blocks. The spans borrow kernel memory
// only for the duration of one synchronous call.
internal sealed class SerialHostServices(Func<string, Delegate> resolve)
{
    /// <summary>The number of ports offered. Zero or less means no device.</summary>
    internal readonly Func<int> Init = Get<Func<int>>(resolve, nameof(Init));
    /// <summary>The first open of a port: zero, or a negative errno when nothing is attached.</summary>
    internal readonly Func<int, int> Open = Get<Func<int, int>>(resolve, nameof(Open));
    /// <summary>The last close. The host drops what the guest has not read.</summary>
    internal readonly Action<int> Close = Get<Action<int>>(resolve, nameof(Close));
    /// <summary>The baud rate and the line settings (<see cref="SerialMode"/>'s low byte).</summary>
    internal readonly Action<int, int, int> Configure = Get<Action<int, int, int>>(resolve, nameof(Configure));
    /// <summary>Returns how many bytes the host took. After a short count it raises <see cref="SerialStatus.EventTx"/>.</summary>
    internal readonly Func<int, ReadOnlySpan<byte>, int> Write = Get<Func<int, ReadOnlySpan<byte>, int>>(resolve, nameof(Write));
    /// <summary>Copies received bytes and returns their count, zero if none.</summary>
    internal readonly Func<int, Span<byte>, int> Read = Get<Func<int, Span<byte>, int>>(resolve, nameof(Read));
    /// <summary>The whole output state every time (<see cref="SerialSignals"/>).</summary>
    internal readonly Action<int, int> SetSignals = Get<Action<int, int>>(resolve, nameof(SetSignals));
    /// <summary>The status word (<see cref="SerialStatus"/>). Reading it clears the event bits.</summary>
    internal readonly Func<int, int> Status = Get<Func<int, int>>(resolve, nameof(Status));

    private static T Get<T>(Func<string, Delegate> resolve, string name) where T : Delegate =>
        resolve(name) as T ?? throw new InvalidOperationException($"Expected {SerialProvider.ImportModule}.{name} to be {typeof(T)}");
}

/// <summary>The status word of a port. The host raises IRQ 12 whenever it sets an event bit.</summary>
internal static class SerialStatus
{
    // Levels. The input signals use the same bits in Linux's modem_changed.
    internal const uint Cts = 1 << 0, Dsr = 1 << 1, Dcd = 1 << 2, Ri = 1 << 3;
    internal const uint Attached = 1 << 4, TxEmpty = 1 << 5;
    internal const uint Inputs = Cts | Dsr | Dcd | Ri, Levels = Inputs | Attached | TxEmpty;
    // Events, cleared by the read.
    internal const uint EventRx = 1 << 8, EventTx = 1 << 9, EventSignals = 1 << 11, EventHangup = 1 << 12;
    internal const uint EventBreak = 1 << 16, EventFrame = 1 << 17, EventParity = 1 << 18, EventOverrun = 1 << 19;
    internal const uint EventErrors = EventBreak | EventFrame | EventParity | EventOverrun;
}

/// <summary>The output signals, as Linux passes DTR and RTS and as the host takes all three.</summary>
internal static class SerialSignals
{
    internal const uint Dtr = 1 << 0, Rts = 1 << 1, Break = 1 << 2;
}

/// <summary>Linux's termios as one word: the host's line settings, then what the tty wants of receive events.</summary>
internal static class SerialMode
{
    internal const uint DataBits = 0xf, Stop2 = 1 << 4, ParityOdd = 1 << 5, ParityEven = 1 << 6, Crtscts = 1 << 7;
    internal const uint Line = 0xff;
    internal const uint Inpck = 1 << 8, Ignbrk = 1 << 9, Brkint = 1 << 10, Parmrk = 1 << 11, Ignpar = 1 << 12, Cread = 1 << 13;
}
