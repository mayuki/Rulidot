using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Rulidot.Host;

namespace Rulidot.Devices;

public sealed partial class VirtioGpu
{
    // virglrenderer has no context serializer. Replay the input to its public API, never
    // native pointers or GL object names. This is opt-in and owned by the renderer thread.
    private readonly byte[]? _rendererIdentity;
    private VirglJournal? _journal;
    private bool _replaying;
    internal bool RecordsVirgl => _journal != null;

    private sealed class VirglJournal
    {
        public const int HeaderBytes = 28 + 4 + 32 + 32;
        public readonly MemoryStream Data = new();
        public readonly BinaryWriter Writer;
        public long Attached;
        public string? Failure;
        public VirglCheckpoint? Live = new();
        public bool HasImages;
        public const long Interval = 96L << 20;
        public long CompactAt = Interval;
        public long LastAttempt;

        public VirglJournal() => Writer = new BinaryWriter(Data);

        public void Invalidate(string reason)
        {
            Failure ??= "VirGL recording stopped: " + reason;
            Live = null;
            Data.SetLength(0);
            Data.Capacity = 0;
        }

        public bool Fits(long length)
        {
            if (Failure != null) return false;
            if (Data.Length + length <= GpuSnapshot.MaxBytes - HeaderBytes) return true;
            Invalidate("command history exceeds 512 MiB");
            return false;
        }
    }

    private void TrackState(ReadOnlySpan<byte> request)
    {
        var journal = _journal!;
        if (journal.Live == null) return;
        try { journal.Live.Track(request, _renderer!); }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or OverflowException)
        {
            // Keep validating requests in Execute. A failed optimization
            // must neither reject a guest command nor spoil full replay.
            journal.Live = null;
            _log($"[host] VirGL: using full history ({ex.Message})");
        }
    }

    private void CompactReplay()
    {
        var journal = _journal!;
        long before = journal.Data.Length;
        // A scanout can hold a copy older than the corresponding GL texture.
        if (before < 65536 || journal.LastAttempt == before) return;
        journal.LastAttempt = before;
        journal.CompactAt = before + (32L << 20);
        if (journal.Live == null || _scanout != null) return;
        long start = Stopwatch.GetTimestamp();
        var compact = new VirglJournal { Live = journal.Live, Attached = journal.Attached, HasImages = true };
        if (journal.Live.TryWrite(_renderer!, compact.Writer, before) is { } reason)
        {
            _log($"[host] VirGL kept {before / 1024} KiB history: {reason}");
            return;
        }
        // Publish only after every image and every binding was captured.
        // Subsequent deltas must start from the same zero baseline on replay.
        _journal = compact;
        compact.LastAttempt = compact.Data.Length;
        compact.CompactAt = compact.Data.Length + VirglJournal.Interval;
        foreach (var resource in _resources.Values) resource.LastUpload = null;
        _log($"[host] VirGL checkpoint: {before / 1024} -> {compact.Data.Length / 1024} KiB in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms");
    }

    private void TrackBacking(Resource resource, VirtqBuffer[] backing, long total)
    {
        if (_journal!.Attached + total > GpuSnapshot.MaxBytes)
        {
            if (_replaying) throw new SnapshotException("snapshot: excessive VirGL backing");
            _journal.Invalidate("active backing exceeds 512 MiB");
            return;
        }
        _journal.Attached += total;
        resource.Backing = backing;
        // Readbacks (including those inside SUBMIT_3D) must not overwrite guest RAM on restore.
        if (_replaying) resource.ReplayStorage = GC.AllocateArray<byte>((int)total, pinned: true);
    }

    private static bool RecordedCommand(uint type) => type is CmdResourceUnref or CmdResourceAttachBacking or
        CmdResourceDetachBacking or CmdSetScanout or CmdResourceFlush or CmdCtxCreate or CmdCtxDestroy or
        CmdCtxAttachResource or CmdCtxDetachResource or CmdResourceCreate3D or CmdTransferToHost3D or CmdSubmit3D;

    private void Record(ReadOnlySpan<byte> request)
    {
        if (request.Length < Header) return;
        if (_journal!.Data.Length >= _journal.CompactAt && _held.Count == 0) CompactReplay();
        var journal = _journal!;
        uint type = U32(request, 0);
        if (type == CmdResourceCreate2D)
        {
            journal.Invalidate("mixed 2D and 3D resources");
            return;
        }
        // Queries and explicit readbacks have no persistent renderer state.
        if (!RecordedCommand(type)) return;
        TrackState(request);
        if (type == CmdTransferToHost3D && request.Length >= Header + 48)
            RecordUpload(U32(request, Header + 32));
        if (type == CmdSubmit3D && request.Length >= Header + 8 && U32(request, Header) <= request.Length - Header - 8)
        {
            var commands = request.Slice(Header + 8, (int)U32(request, Header));
            // virgl_protocol.h: high 16 bits count payload dwords. Most Mesa uploads
            // are embedded transfers, sometimes out of a reused staging buffer.
            uint previous = 0;
            while (!commands.IsEmpty)
            {
                int size = commands.Length < 4 ? 0 : 4 + 4 * (int)(U32(commands, 0) >> 16);
                if (size == 0 || size > commands.Length)
                {
                    journal.Invalidate("invalid virgl command length");
                    return;
                }
                const byte transfer3D = 43, copyTransfer3D = 45;
                if ((commands[0] == transfer3D && size != 14 * 4) || (commands[0] == copyTransfer3D && size != 15 * 4))
                {
                    journal.Invalidate("unsupported virgl transfer");
                    return;
                }
                uint source = commands[0] switch
                {
                    transfer3D when U32(commands, 13 * 4) == 1 => U32(commands, 4),
                    copyTransfer3D when (U32(commands, 14 * 4) & 2) == 0 => U32(commands, 12 * 4),
                    _ => 0
                };
                if (source != 0 && source != previous)
                {
                    RecordUpload(source);
                    previous = source;
                }
                commands = commands[size..];
            }
        }
        if (!journal.Fits(4L + request.Length)) return;
        journal.Writer.Write(request.Length);
        journal.Writer.Write(request);
    }

    // A zero command length prefixes a patch (resource, byte offset, length, data).
    // End each upload with a zero-length patch, even if a readback was the only change.
    private void RecordUpload(uint id)
    {
        var journal = _journal!;
        if (journal.Failure != null || !_resources.TryGetValue(id, out var r) || !r.Virgl || r.Backing is not { } backing) return;
        var last = r.LastUpload ??= new byte[backing.Sum(b => (int)b.Length)];
        var memory = _memory();
        int offset = 0;
        foreach (var entry in backing)
        {
            ReadOnlySpan<byte> input = memory.GetSpan(entry.Address, (int)entry.Length);
            while (!input.IsEmpty)
            {
                var page = input[..Math.Min(4096, input.Length)];
                var saved = last.AsSpan(offset, page.Length);
                if (!page.SequenceEqual(saved))
                {
                    if (!journal.Fits(16 + page.Length)) return;
                    page.CopyTo(saved);
                    Patch(offset, saved);
                }
                offset += page.Length;
                input = input[page.Length..];
            }
        }
        if (journal.Fits(16)) Patch(0, []);

        void Patch(int start, ReadOnlySpan<byte> bytes)
        {
            var writer = journal.Writer;
            writer.Write(0);
            writer.Write(id);
            writer.Write(start);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
    }

    private static byte[] RendererIdentity(VirglRenderer renderer)
    {
        using var library = File.OpenRead(renderer.LibraryPath);
        string binary = Convert.ToHexString(SHA256.HashData(library));
        return SHA256.HashData(Encoding.UTF8.GetBytes(binary + renderer.Description + string.Join(",", renderer.Capsets)));
    }

    private void WriteReplay(BinaryWriter writer)
    {
        writer.Write(_rendererIdentity!);
        var data = _journal!.Data;
        writer.Write(SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length)));
        data.WriteTo(writer.BaseStream);
    }

    private void RestoreReplay(BinaryReader reader, byte[] state)
    {
        if (state.Length is < VirglJournal.HeaderBytes or > GpuSnapshot.MaxBytes ||
            !reader.ReadBytes(32).AsSpan().SequenceEqual(_rendererIdentity) ||
            !reader.ReadBytes(32).AsSpan().SequenceEqual(SHA256.HashData(state.AsSpan(VirglJournal.HeaderBytes))))
            throw new SnapshotException("snapshot: incompatible VirGL renderer or damaged recording");

        var renderer = _renderer!;
        long startTime = Stopwatch.GetTimestamp();
        bool hasImages = state.AsSpan().StartsWith("VGL2"u8);
        renderer.Invoke(() =>
        {
            if (_contexts.Count != 0 || _resources.Count != 0 || _held.Count != 0)
                throw new SnapshotException("snapshot: VirGL device is in use");
            _replaying = true;
            try
            {
                var stream = reader.BaseStream;
                long imageBudget = GpuSnapshot.MaxBytes;
                bool uploadsPending = false;
                while (stream.Position < stream.Length)
                {
                    int size = reader.ReadInt32();
                    if (hasImages && size == VirglCheckpoint.ImageRecord)
                    {
                        if (_journal!.Live == null) throw new SnapshotException("snapshot: invalid VirGL checkpoint");
                        _journal.Live.RestoreImage(reader, state, renderer, ref imageBudget);
                        uploadsPending = true;
                        continue;
                    }
                    if (size == 0)
                    {
                        var r = Find(reader.ReadUInt32());
                        int start = reader.ReadInt32(), length = reader.ReadInt32();
                        if (r.ReplayStorage is not { } storage || start < 0 || length < 0 || length > storage.Length - start)
                            throw new SnapshotException("snapshot: invalid VirGL upload");
                        var last = r.LastUpload ??= new byte[storage.Length];
                        if (length == 0) last.CopyTo(storage, 0);
                        else stream.ReadExactly(last.AsSpan(start, length));
                        continue;
                    }
                    if (size < Header || size > stream.Length - stream.Position)
                        throw new SnapshotException("snapshot: invalid VirGL request length");
                    // Use aligned arrays for native submit, bypass the guest queues and fence callbacks.
                    var request = reader.ReadBytes(size);
                    uint type = U32(request, 0);
                    if (!RecordedCommand(type)) throw new SnapshotException("snapshot: invalid VirGL command");
                    if (uploadsPending && type is not (CmdResourceCreate3D or CmdResourceAttachBacking))
                    {
                        renderer.CompleteReplayBatch();
                        uploadsPending = false;
                    }
                    TrackState(request);
                    Execute(request);
                    if ((U32(request, 4) & FlagFence) != 0) renderer.CompleteReplayBatch();
                }
                renderer.CompleteReplayBatch();
                foreach (var r in _resources.Values)
                {
                    if (r.ReplayStorage is not { } storage) continue;
                    // For host-system-memory buffers detach copies the iovec into the
                    // resource, attach copies it back. Seed it from saved RAM first.
                    int offset = 0;
                    var backing = r.Backing!;
                    foreach (var entry in backing)
                    {
                        _memory().Read(entry.Address, storage.AsSpan(offset, (int)entry.Length));
                        offset += (int)entry.Length;
                    }
                    renderer.ResourceDetachBacking(r.Id);
                    FreeIovec(r);
                    AttachIovec(renderer, r, backing);
                }
                _journal!.Data.Write(state.AsSpan(VirglJournal.HeaderBytes));
                _journal.HasImages = hasImages;
                if (hasImages) _journal.CompactAt = Math.Min(_journal.Data.Length + VirglJournal.Interval, GpuSnapshot.MaxBytes - (32L << 20));
            }
            catch (Exception ex)
            {
                Forget(renderer);
                throw new SnapshotException($"snapshot: VirGL replay failed: {ex.Message}", ex);
            }
            finally { _replaying = false; }
        });
        _log($"[host] VirGL restore: {state.Length / 1024} KiB in {Stopwatch.GetElapsedTime(startTime).TotalMilliseconds:F1} ms");
    }
}
