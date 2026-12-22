using Rulidot.Host;

namespace Rulidot.Devices;

public sealed partial class VirtioGpu
{
    // Called with all guest tasks parked. 2D commands complete synchronously.
    // Backing pixels are already in guest memory. The scanout caches may differ
    // from those pixels until the driver asks for another transfer.
    private long StateBytes => 52L + _resources.Values.Sum(r =>
        24L + 12L * (r.Backing?.Length ?? 0) + (r.Host?.Length ?? 0));

    internal void CheckSnapshotMode(GpuSnapshot snapshot)
    {
        // The tag cannot collide with a valid 2D display width. The transport
        // can still have no features when saved before driver negotiation.
        bool recorded = snapshot.State.AsSpan().StartsWith("VGL1"u8) || snapshot.State.AsSpan().StartsWith("VGL2"u8)
            || snapshot.State.AsSpan().StartsWith("VGL3"u8);
        if (Is3D != recorded || (recorded && !RecordsVirgl) ||
            (snapshot.Transport.Features != 0 && Is3D != ((snapshot.Transport.Features & FeatureVirgl) != 0)))
            throw new SnapshotException("snapshot: use the same graphics mode and VirGL recording settings");
    }

    internal string? SnapshotBlocker() => SnapshotBlocker(out _);

    internal string? SnapshotBlocker(out bool recordingLost)
    {
        recordingLost = false;
        if (_renderer is not { } renderer)
            return StateBytes > GpuSnapshot.MaxBytes ? "2D graphics state exceeds 512 MiB" : null;
        if (_journal == null) return "virgl contexts";
        string? reason = null;
        bool lost = false;
        renderer.Invoke(() =>
        {
            if (_journal.Failure == null && _held.Count != 0)
            {
                reason = "VirGL fences in flight";
                return;
            }
            if (_journal.MissingHistory != null) CompactReplay();
            reason = _journal.Failure;
            if (_journal.MissingHistory is { } missing)
                reason = $"VirGL recording stopped: {missing} ({_journal.LastBlocker})";
            lost = reason != null;
        });
        recordingLost = lost;
        return reason;
    }

    internal GpuSnapshot SaveState(VirtioDeviceSnapshot transport)
    {
        if (SnapshotBlocker() is { } why) throw new SnapshotException($"snapshot: {why}");
        if (_journal != null) _renderer!.Invoke(CompactReplay);
        var data = new byte[_journal is null ? StateBytes : VirglJournal.HeaderBytes + _journal.Data.Length];
        using var stream = new MemoryStream(data);
        using var writer = new BinaryWriter(stream);
        void Mode((int Width, int Height, int Dpi) mode)
        {
            writer.Write(mode.Width);
            writer.Write(mode.Height);
            writer.Write(mode.Dpi);
        }

        if (_journal != null)
            writer.Write(_journal.SavedBytes > 0 ? "VGL3"u8 : _journal.HasImages ? "VGL2"u8 : "VGL1"u8);
        lock (_displayLock)
        {
            Mode(_display);
            Mode(_told ?? default);
            writer.Write(_eventsRead);
        }
        if (_journal != null)
        {
            WriteReplay(writer);
            return new GpuSnapshot(transport, data);
        }
        var scanout = _scanout;
        var rect = scanout?.Rectangle ?? default;
        writer.Write(scanout?.Resource.Id ?? 0);
        writer.Write(rect.X);
        writer.Write(rect.Y);
        writer.Write(rect.Width);
        writer.Write(rect.Height);
        writer.Write(_resources.Count);
        foreach (var r in _resources.Values)
        {
            writer.Write(r.Id);
            writer.Write(r.Format);
            writer.Write(r.Width);
            writer.Write(r.Height);
            writer.Write(r.Backing?.Length ?? -1);
            if (r.Backing is { } buffers)
                foreach (var entry in buffers)
                {
                    writer.Write(entry.Address);
                    writer.Write(entry.Length);
                }
            writer.Write(r.Host?.Length ?? 0);
            if (r.Host is { } pixels) writer.Write(pixels);
        }
        return new GpuSnapshot(transport, data);
    }

    internal void RestoreState(GpuSnapshot snapshot)
    {
        using var stream = new MemoryStream(snapshot.State, writable: false);
        using var reader = new BinaryReader(stream);
        static void Require(bool valid)
        {
            if (!valid) throw new SnapshotException("snapshot: invalid graphics state");
        }
        (int, int, int) Mode() => (reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
        CheckSnapshotMode(snapshot);
        Require(stream.Length >= (Is3D ? VirglJournal.HeaderBytes : 52));
        if (Is3D) stream.Position += 4;
        var display = Mode();
        var told = Mode();
        uint events = reader.ReadUInt32();
        Require(FitSize(display.Item1, display.Item2, display.Item3) == display &&
            (told == default || FitSize(told.Item1, told.Item2, told.Item3) == told) && (events & ~EventDisplay) == 0);
        if (Is3D)
        {
            RestoreReplay(reader, snapshot.State);
            lock (_displayLock)
            {
                _display = display;
                _told = told == default ? null : told;
                _eventsRead = events;
            }
            return;
        }
        uint id = reader.ReadUInt32();
        var rect = new GpuRectangle(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
        int count = reader.ReadInt32();
        Require(count >= 0 && count <= (stream.Length - stream.Position) / 24);
        ulong size = _memory().Size;
        for (int i = 0; i < count; i++)
        {
            var r = new Resource(reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadInt32(), reader.ReadInt32());
            Require(r.Id != 0 && ChannelOrder(r.Format) != null && r.Width is > 0 and <= MaxSide &&
                r.Height is > 0 and <= MaxSide && !_resources.ContainsKey(r.Id));
            int entries = reader.ReadInt32();
            Require(entries >= -1 && entries <= (stream.Length - stream.Position) / 12);
            if (entries >= 0)
            {
                r.Backing = new VirtqBuffer[entries];
                r.Starts = new long[entries];
                long offset = 0;
                for (int j = 0; j < entries; j++)
                {
                    ulong address = reader.ReadUInt64();
                    uint length = reader.ReadUInt32();
                    Require(address <= size && length <= size - address);
                    r.Backing[j] = new VirtqBuffer(address, length);
                    r.Starts[j] = offset;
                    offset += length;
                }
            }
            int bytes = reader.ReadInt32();
            if (bytes != 0)
            {
                Require(bytes == r.Width * r.Height * 4 && bytes <= stream.Length - stream.Position);
                r.Host = reader.ReadBytes(bytes);
            }
            _resources.Add(r.Id, r);
        }
        Require(stream.Position == stream.Length);
        lock (_displayLock)
        {
            _display = display;
            _told = told == default ? null : told;
            _eventsRead = events;
        }
        if (id != 0)
        {
            Require(_resources.TryGetValue(id, out var r) && r.Host != null && rect.X >= 0 && rect.Y >= 0 &&
                rect.Width > 0 && rect.Width <= r.Width - rect.X && rect.Height > 0 && rect.Height <= r.Height - rect.Y);
            SetScanout(new ScanoutState(r!, rect));
        }
    }
}
