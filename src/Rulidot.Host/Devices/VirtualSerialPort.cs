// Based on unkernel's kwserial host implementation in js/core/serial.ts (MIT, Copyright 2026 Pooya Parsa).
namespace Rulidot.Devices;

/// <summary>The parity of a serial line.</summary>
public enum SerialParity
{
    None,
    Odd,
    Even,
}

/// <summary>The line settings a guest program asked for with termios, e.g. <c>stty -F /dev/ttyACM0 115200 cs8</c>.</summary>
/// <param name="BaudRate">50 to 4,000,000.</param>
/// <param name="DataBits">5 to 8.</param>
/// <param name="StopBits">1 or 2.</param>
/// <param name="HardwareFlowControl">CRTSCTS. The host's end then decides when the guest may send.</param>
public readonly record struct SerialSettings(int BaudRate, int DataBits, int StopBits, SerialParity Parity, bool HardwareFlowControl);

/// <summary>Receive errors a line reports to the guest's tty (<see cref="VirtualSerialPort.ReportErrors"/>).</summary>
[Flags]
public enum SerialLineErrors
{
    None = 0,
    /// <summary>A break condition: SIGINT with BRKINT, or a NUL byte.</summary>
    Break = 1 << 0,
    /// <summary>A framing error. With INPCK the tty marks or drops a NUL in the bad character's place.</summary>
    Framing = 1 << 1,
    /// <summary>A parity error, which the tty treats as a framing error.</summary>
    Parity = 1 << 2,
    /// <summary>Lost input. The tty counts it, and one in raw mode reads a NUL, as after a UART's overrun.</summary>
    Overrun = 1 << 3,
}

/// <summary>
/// The host's end of one of the guest's serial ports (<c>/dev/ttyACM0</c> to <c>ttyACM3</c>,
/// <see cref="KernelOptions.SerialPorts"/>). <see cref="Stream"/> carries the bytes, the properties are the
/// modem signals and the guest's line settings. Calls are thread safe.
/// </summary>
/// <remarks>
/// The port is a line with a device at its end: bytes written while no guest program has the tty open are lost,
/// and bytes the guest wrote stay readable after it closed the tty. A snapshot keeps nothing of a port. A program
/// that had one open in the snapshot sees it hang up in the restored machine and opens it again.
/// </remarks>
public sealed class VirtualSerialPort
{
    // The status word that the rulidot-serial driver reads. The read clears the events.
    private const uint Cts = 1 << 0, Dsr = 1 << 1, Dcd = 1 << 2, Ri = 1 << 3, AttachedLevel = 1 << 4, TxEmpty = 1 << 5;
    private const uint EventRx = 1 << 8, EventTx = 1 << 9, EventSignals = 1 << 11, EventHangup = 1 << 12;
    private const uint EventBreak = 1 << 16, EventFrame = 1 << 17, EventParity = 1 << 18, EventOverrun = 1 << 19;
    private const uint SignalDtr = 1 << 0, SignalRts = 1 << 1, SignalBreak = 1 << 2;
    private const int ENODEV = 19;

    /// <summary>Bytes from the guest that wait for <see cref="Stream"/>'s reader, at most. The guest's writes then wait.</summary>
    public const int FromGuestCapacity = 64 * 1024;
    /// <summary>Bytes for the guest that its tty has not taken, at most. <see cref="Stream"/>'s writes then wait.</summary>
    public const int ToGuestCapacity = 64 * 1024;

    private readonly Lock _lock = new();
    private readonly Action _raise;
    private readonly PortStream _stream;
    // From the guest: a ring. The guest's write was cut short, so it waits for the room event
    private readonly byte[] _fromGuest = new byte[FromGuestCapacity];
    private int _fromHead, _fromCount;
    private bool _txShort;
    // To the guest: the chunks as they were written, the first of them taken up to an offset
    private readonly Queue<ReadOnlyMemory<byte>> _toGuest = new();
    private int _toOffset, _toCount;
    private TaskCompletionSource? _readable, _writable;
    private bool _attached = true, _open, _hung, _closed;
    private uint _levels, _events, _signals;
    private SerialSettings _settings = new(9600, 8, 1, SerialParity.None, false);
    private long _bytesFromGuest, _bytesToGuest;

    internal VirtualSerialPort(int index, Action raise)
    {
        Index = index;
        _raise = raise;
        _stream = new PortStream(this);
    }

    /// <summary>The port's number: the guest's <c>/dev/ttyACM&lt;Index&gt;</c>.</summary>
    public int Index { get; }

    /// <summary>The guest's device node.</summary>
    public string DevicePath => $"/dev/ttyACM{Index}";

    /// <summary>
    /// Reads what the guest wrote and writes what the guest reads. A read waits for bytes and returns 0 once the
    /// machine has stopped. A write waits while the guest has <see cref="ToGuestCapacity"/> bytes to take, and its
    /// bytes are lost when no guest program has the tty open.
    /// </summary>
    public Stream Stream => _stream;

    /// <summary>
    /// Whether a device is at the end of the line. Without one the guest's open fails with ENODEV. Detaching while
    /// a guest program has the tty open hangs it up (<see cref="HangUp"/>). True at first.
    /// </summary>
    public bool IsAttached
    {
        get { lock (_lock) return _attached; }
        set
        {
            lock (_lock)
            {
                if (_attached == value) return;
                _attached = value;
            }
            if (!value) HangUp();
            else Changed?.Invoke(this);
        }
    }

    /// <summary>Whether a guest program has the tty open and it has not hung up.</summary>
    public bool IsOpen { get { lock (_lock) return _open && !_hung; } }

    /// <summary>The line settings of the guest's tty, as of its last open or <c>tcsetattr</c>.</summary>
    public SerialSettings Settings { get { lock (_lock) return _settings; } }

    /// <summary>DTR, which the guest raises when it opens the tty and drops when it closes one with HUPCL.</summary>
    public bool DataTerminalReady => (Volatile.Read(ref _signals) & SignalDtr) != 0;
    /// <summary>RTS as the guest set it. With <see cref="SerialSettings.HardwareFlowControl"/> the host's end does the flow control.</summary>
    public bool RequestToSend => (Volatile.Read(ref _signals) & SignalRts) != 0;
    /// <summary>Whether the guest holds the line in a break condition (<c>TIOCSBRK</c>, <c>tcsendbreak</c>).</summary>
    public bool BreakAsserted => (Volatile.Read(ref _signals) & SignalBreak) != 0;

    /// <summary>CTS, as the guest reads it with <c>TIOCMGET</c>.</summary>
    public bool ClearToSend { get => Level(Cts); set => SetLevel(Cts, value); }
    /// <summary>DSR.</summary>
    public bool DataSetReady { get => Level(Dsr); set => SetLevel(Dsr, value); }
    /// <summary>DCD. Without CLOCAL the guest's open waits for it, and its loss hangs the tty up.</summary>
    public bool CarrierDetect { get => Level(Dcd); set => SetLevel(Dcd, value); }
    /// <summary>RI.</summary>
    public bool RingIndicator { get => Level(Ri); set => SetLevel(Ri, value); }

    /// <summary>Bytes the guest has written to the port.</summary>
    public long BytesFromGuest => Interlocked.Read(ref _bytesFromGuest);
    /// <summary>Bytes the guest's tty has taken.</summary>
    public long BytesToGuest => Interlocked.Read(ref _bytesToGuest);

    /// <summary>
    /// The guest opened or closed the tty, hung up, or changed its settings or output signals, or the port was
    /// attached or detached. Raised on the machine's kernel thread for what the guest does: return quickly and do
    /// not wait for the guest there.
    /// </summary>
    public event Action<VirtualSerialPort>? Changed;

    /// <summary>
    /// Hangs up the guest's tty, as an unplugged device does: readers get EOF, writers EIO, and the bytes on their
    /// way to the guest are dropped. The guest may open the port again while it <see cref="IsAttached"/>.
    /// </summary>
    public void HangUp()
    {
        lock (_lock)
        {
            if (!_open || _hung) return;
            _hung = true;
            _txShort = false;
            DropToGuest();
            _events |= EventHangup;
        }
        _raise();
        Changed?.Invoke(this);
    }

    /// <summary>Sends a break condition to the guest: SIGINT to the tty's foreground programs with BRKINT, or a NUL byte.</summary>
    public void SendBreak() => ReportErrors(SerialLineErrors.Break);

    /// <summary>
    /// Reports receive errors to the guest's tty. They arrive ahead of bytes not yet taken, and count in
    /// <c>/proc/tty/driver/rulidot-serial</c>. Nothing is reported while no guest program has the tty open.
    /// </summary>
    public void ReportErrors(SerialLineErrors errors)
    {
        uint events = ((errors & SerialLineErrors.Break) != 0 ? EventBreak : 0) | ((errors & SerialLineErrors.Framing) != 0 ? EventFrame : 0)
            | ((errors & SerialLineErrors.Parity) != 0 ? EventParity : 0) | ((errors & SerialLineErrors.Overrun) != 0 ? EventOverrun : 0);
        if (events != 0) Raise(events);
    }

    private bool Level(uint bit) => (Volatile.Read(ref _levels) & bit) != 0;

    private void SetLevel(uint bit, bool on)
    {
        lock (_lock)
        {
            uint levels = on ? _levels | bit : _levels & ~bit;
            if (levels == _levels) return;
            _levels = levels;
        }
        Raise(EventSignals);
    }

    // Sets event bits for the driver while its port is open, and interrupts it for the new ones: it clears them
    // when it reads the status, so a bit that is still set has its interrupt on the way.
    private void Raise(uint events)
    {
        lock (_lock)
        {
            if (!_open || _hung || (_events | events) == _events) return;
            _events |= events;
        }
        _raise();
    }

    // (under the lock) What the guest has not taken goes with its session, and the writers that wait for room go on.
    private void DropToGuest()
    {
        _toGuest.Clear();
        (_toOffset, _toCount) = (0, 0);
        Interlocked.Exchange(ref _writable, null)?.TrySetResult();
    }

    // ---- The rulidot-serial driver's calls, on the kernel's thread (SerialDevice) ----

    internal int GuestOpen()
    {
        lock (_lock)
        {
            if (!_attached || _closed) return -ENODEV;
            _open = true;
            _hung = false;
            _txShort = false;
            _events = 0;
            DropToGuest();
        }
        Changed?.Invoke(this);
        return 0;
    }

    internal void GuestClose()
    {
        lock (_lock)
        {
            if (!_open) return;
            _open = false;
            _hung = false;
            _txShort = false;
            _events = 0;
            DropToGuest();
        }
        Changed?.Invoke(this);
    }

    // (line: data bits in the low four bits, 0x10 two stop bits, 0x20 odd and 0x40 even parity, 0x80 CRTSCTS)
    internal void GuestConfigure(int baud, int line)
    {
        lock (_lock)
        {
            int bits = line & 0xf;
            // (B0 keeps the rate: it only drops DTR)
            var settings = new SerialSettings(baud > 0 ? baud : _settings.BaudRate, bits is >= 5 and <= 8 ? bits : 8, (line & 0x10) != 0 ? 2 : 1,
                (line & 0x20) != 0 ? SerialParity.Odd : (line & 0x40) != 0 ? SerialParity.Even : SerialParity.None, (line & 0x80) != 0);
            if (settings == _settings) return;
            _settings = settings;
        }
        Changed?.Invoke(this);
    }

    internal void GuestSetSignals(int signals)
    {
        if (Interlocked.Exchange(ref _signals, (uint)signals & (SignalDtr | SignalRts | SignalBreak)) == ((uint)signals & (SignalDtr | SignalRts | SignalBreak))) return;
        Changed?.Invoke(this);
    }

    internal int GuestStatus()
    {
        lock (_lock)
        {
            // (what the guest wrote is on the line once it is taken here: nothing of it is still to be sent)
            uint status = _levels | (_attached ? AttachedLevel : 0) | TxEmpty | _events;
            _events = 0;
            return (int)status;
        }
    }

    internal int GuestWrite(ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            // Nowhere to go (hung up, or a write outside a session): taken and dropped, so the tty drains
            if (!_open || _hung || _closed) return data.Length;
            int n = Math.Min(data.Length, FromGuestCapacity - _fromCount);
            if (n < data.Length) _txShort = true;
            if (n == 0) return 0;
            int tail = (_fromHead + _fromCount) % FromGuestCapacity;
            int first = Math.Min(n, FromGuestCapacity - tail);
            data[..first].CopyTo(_fromGuest.AsSpan(tail));
            data[first..n].CopyTo(_fromGuest);
            _fromCount += n;
            _bytesFromGuest += n;
            Interlocked.Exchange(ref _readable, null)?.TrySetResult();
            return n;
        }
    }

    internal int GuestRead(Span<byte> destination)
    {
        lock (_lock)
        {
            int n = 0;
            while (n < destination.Length && _toGuest.TryPeek(out var chunk))
            {
                int take = Math.Min(destination.Length - n, chunk.Length - _toOffset);
                chunk.Span.Slice(_toOffset, take).CopyTo(destination[n..]);
                n += take;
                _toOffset += take;
                if (_toOffset < chunk.Length) break;
                _toGuest.Dequeue();
                _toOffset = 0;
            }
            if (n == 0) return 0;
            _toCount -= n;
            _bytesToGuest += n;
            Interlocked.Exchange(ref _writable, null)?.TrySetResult();
            return n;
        }
    }

    /// <summary>The machine has stopped: readers get the end of the stream, writers go on with nothing to write to.</summary>
    internal void Close()
    {
        lock (_lock)
        {
            _closed = true;
            _open = false;
            DropToGuest();
            Interlocked.Exchange(ref _readable, null)?.TrySetResult();
        }
    }

    // ---- The stream's ends ----

    // Takes what the guest wrote, or the task to wait on. -1: wait; 0: the machine has stopped.
    private int Take(Span<byte> buffer, out Task wait)
    {
        wait = Task.CompletedTask;
        bool room = false;
        int n;
        lock (_lock)
        {
            if (_fromCount == 0)
            {
                if (_closed || buffer.IsEmpty) return 0;
                wait = (_readable ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                return -1;
            }
            n = Math.Min(buffer.Length, _fromCount);
            int first = Math.Min(n, FromGuestCapacity - _fromHead);
            _fromGuest.AsSpan(_fromHead, first).CopyTo(buffer);
            _fromGuest.AsSpan(0, n - first).CopyTo(buffer[first..]);
            _fromHead = (_fromHead + n) % FromGuestCapacity;
            _fromCount -= n;
            // The guest's write was cut short: it goes on once half of the room is free
            if (_txShort && _fromCount <= FromGuestCapacity / 2)
            {
                _txShort = false;
                if (_open && !_hung && (_events & EventTx) == 0)
                {
                    _events |= EventTx;
                    room = true;
                }
            }
        }
        if (room) _raise();
        return n;
    }

    // Gives the guest as much as it has room for, or the task to wait on. A line nobody listens on takes
    // everything and keeps nothing.
    private int Give(ReadOnlySpan<byte> data, out Task wait)
    {
        wait = Task.CompletedTask;
        bool raise;
        int n;
        lock (_lock)
        {
            if (!_open || _hung || _closed) return data.Length;
            n = Math.Min(data.Length, ToGuestCapacity - _toCount);
            if (n <= 0)
            {
                if (data.IsEmpty) return 0;
                wait = (_writable ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                return -1;
            }
            _toGuest.Enqueue(data[..n].ToArray());
            _toCount += n;
            raise = (_events & EventRx) == 0;
            _events |= EventRx;
        }
        if (raise) _raise();
        return n;
    }

    private sealed class PortStream(VirtualSerialPort port) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n;
            while ((n = port.Take(buffer, out Task wait)) < 0) wait.GetAwaiter().GetResult();
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n;
            while ((n = port.Take(buffer.Span, out Task wait)) < 0) await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (!buffer.IsEmpty)
            {
                int n = port.Give(buffer, out Task wait);
                if (n < 0) wait.GetAwaiter().GetResult();
                else buffer = buffer[n..];
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (!buffer.IsEmpty)
            {
                int n = port.Give(buffer.Span, out Task wait);
                if (n < 0) await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
                else buffer = buffer[n..];
            }
        }
    }
}
