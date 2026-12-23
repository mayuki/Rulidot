using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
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
        public const int MaxData = GpuSnapshot.MaxBytes - HeaderBytes;
        public const int PackedRecord = -2, MaxBlock = 128 << 20;
        public const long MaxReplay = 4L << 30;
        public readonly MemoryStream Data = new();
        public readonly BinaryWriter Writer;
        public long Attached;
        public string? Failure;
        public VirglCheckpoint? Live = new();
        public bool HasImages;
        public const long Interval = 96L << 20;
        public long CompactAt = Interval;
        public long LastAttempt;
        public long PackedThrough, SavedBytes;
        public long ReplayBytes => Data.Length + SavedBytes;
        public string? MissingHistory;
        public string? LastBlocker;

        public VirglJournal() => Writer = new BinaryWriter(Data);

        public void Invalidate(string reason)
        {
            Failure ??= "VirGL recording stopped: " + reason;
            Live = null;
            MissingHistory = null;
            Data.SetLength(0);
            Data.Capacity = 0;
        }

        public bool Fits(long length)
        {
            if (Failure != null || MissingHistory != null) return false;
            if (Data.Length + length <= MaxData && ReplayBytes + length <= MaxReplay) return true;
            // A transient unsupported binding or pending fence can disappear
            // before shutdown. Keep tracking live state, never replay a tail
            // without its prefix or save an incomplete upload.
            MissingHistory = Data.Length + length > MaxData ? "command history exceeds 512 MiB" : "replay exceeds 4 GiB";
            Data.SetLength(0);
            Data.Capacity = 0;
            SavedBytes = PackedThrough = 0;
            return false;
        }

        // Called only between complete requests. Blocks do not nest. Both
        // bounds apply independently of the compression ratio.
        public void Pack()
        {
            int length = (int)(Data.Length - PackedThrough);
            long start = PackedThrough;
            PackedThrough = Data.Length;
            if (length is < 65536 or > MaxBlock) return;
            var bytes = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                var input = Data.GetBuffer().AsSpan((int)start, length);
                if (!BrotliEncoder.TryCompress(input, bytes.AsSpan(0, length - 12), out int written,
                        quality: 1, window: 22) || written + 12 >= length) return;
                Data.Position = start;
                Writer.Write(PackedRecord);
                Writer.Write(length);
                Writer.Write(written);
                Writer.Write(bytes, 0, written);
                SavedBytes += Data.Length - Data.Position;
                Data.SetLength(Data.Position);
                PackedThrough = Data.Length;
            }
            finally { ArrayPool<byte>.Shared.Return(bytes); }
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
        bool rebuild = journal.MissingHistory != null;
        long before = journal.ReplayBytes;
        if (!rebuild && (before < 65536 || journal.LastAttempt == before)) return;
        journal.LastAttempt = before;
        journal.CompactAt = before + (32L << 20);
        long start = Stopwatch.GetTimestamp();
        var compact = new VirglJournal { Live = journal.Live, Attached = journal.Attached, HasImages = true };
        // A scanout can hold a copy older than the corresponding GL texture.
        long limit = rebuild ? VirglJournal.MaxData + 1L : Math.Min(before, VirglJournal.MaxData + 1L);
        string? reason = journal.Live == null ? "full history required" :
            _scanout != null ? "active scanout" : journal.Live.TryWrite(_renderer!, compact.Writer, limit);
        if (reason != null)
        {
            journal.LastBlocker = reason;
            if (rebuild) return;
            if (before >= VirglJournal.Interval) journal.Pack();
            _log($"[host] VirGL kept {before / 1024} KiB history in {journal.Data.Length / 1024} KiB: {reason}");
            return;
        }
        // Publish only after every image and every binding was captured.
        // Subsequent deltas must start from the same zero baseline on replay.
        _journal = compact;
        compact.LastAttempt = compact.Data.Length;
        compact.CompactAt = compact.Data.Length + VirglJournal.Interval;
        foreach (var resource in _resources.Values) resource.LastUpload = null;
        string source = rebuild ? "live state" : $"{before / 1024} KiB";
        _log($"[host] VirGL checkpoint: {source} -> {compact.Data.Length / 1024} KiB in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms");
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
        if (_journal!.ReplayBytes >= _journal.CompactAt)
        {
            if (_held.Count == 0) CompactReplay();
            else if (_journal.Data.Length - _journal.PackedThrough >= VirglJournal.Interval) _journal.Pack();
        }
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
        if (journal.MissingHistory != null) return;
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
        if (!journal.Fits(4L + request.Length))
        {
            // This command or one of its uploads exhausted the budget. A
            // later checkpoint reads GPU contents and needs no delta cache.
            if (journal.MissingHistory is { } reason)
            {
                foreach (var resource in _resources.Values) resource.LastUpload = null;
                _log($"[host] VirGL: {reason}. Will try a live checkpoint on save.");
            }
            return;
        }
        journal.Writer.Write(request.Length);
        journal.Writer.Write(request);
    }

    // A zero command length prefixes a patch (resource, byte offset, length, data).
    // End each upload with a zero-length patch, even if a readback was the only change.
    private void RecordUpload(uint id)
    {
        var journal = _journal!;
        if (journal.Failure != null || journal.MissingHistory != null ||
            !_resources.TryGetValue(id, out var r) || !r.Virgl || r.Backing is not { } backing) return;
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
                var (first, length) = ChangedRange(page, saved);
                if (length != 0)
                {
                    if (!journal.Fits(16 + length)) return;
                    var delta = saved.Slice(first, length);
                    page.Slice(first, length).CopyTo(delta);
                    Patch(offset + first, delta);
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

    // Mesa reuses staging pages for small vertex and texture uploads. Keep
    // one patch per dirty page, trimming unchanged bytes at both ends. The
    // reader accepts byte offsets, including across non-contiguous backings.
    internal static (int Start, int Length) ChangedRange(ReadOnlySpan<byte> page, ReadOnlySpan<byte> saved)
    {
        if (page.SequenceEqual(saved)) return default;
        int first = page.CommonPrefixLength(saved);
        int end = page.Length;
        while (end - first >= 64 && page.Slice(end - 64, 64).SequenceEqual(saved.Slice(end - 64, 64)))
            end -= 64;
        while (end > first && page[end - 1] == saved[end - 1]) end--;
        return (first, end - first);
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
        bool packed = state.AsSpan().StartsWith("VGL3"u8);
        bool hasImages = packed || state.AsSpan().StartsWith("VGL2"u8);
        renderer.Invoke(() =>
        {
            if (_contexts.Count != 0 || _resources.Count != 0 || _held.Count != 0)
                throw new SnapshotException("snapshot: VirGL device is in use");
            _replaying = true;
            try
            {
                long imageBudget = GpuSnapshot.MaxBytes;
                int stored = state.Length - VirglJournal.HeaderBytes;
                long replayBudget = VirglJournal.MaxReplay - stored;
                bool uploadsPending = false;
                void ReadRecords(BinaryReader source, byte[] data, bool allowPacked)
                {
                    var stream = source.BaseStream;
                    while (stream.Position < stream.Length)
                    {
                        int size = source.ReadInt32();
                        if (allowPacked && size == VirglJournal.PackedRecord)
                        {
                            int raw = source.ReadInt32(), length = source.ReadInt32();
                            if (raw is <= 0 or > VirglJournal.MaxBlock || length <= 0 || length + 12L >= raw ||
                                length > stream.Length - stream.Position ||
                                (replayBudget -= raw - length - 12) < 0)
                                throw new SnapshotException("snapshot: invalid VirGL block length");
                            var block = ArrayPool<byte>.Shared.Rent(raw);
                            try
                            {
                                using var decoder = new BrotliDecoder();
                                if (decoder.Decompress(data.AsSpan((int)stream.Position, length), block.AsSpan(0, raw),
                                        out int used, out int written) != OperationStatus.Done || used != length || written != raw)
                                    throw new SnapshotException("snapshot: damaged VirGL block");
                                stream.Position += length;
                                using var inner = new BinaryReader(new MemoryStream(block, 0, raw, writable: false));
                                ReadRecords(inner, block, allowPacked: false);
                            }
                            finally { ArrayPool<byte>.Shared.Return(block); }
                            continue;
                        }
                        if (hasImages && size == VirglCheckpoint.ImageRecord)
                        {
                            if (_journal!.Live == null) throw new SnapshotException("snapshot: invalid VirGL checkpoint");
                            _journal.Live.RestoreImage(source, data, renderer, ref imageBudget);
                            uploadsPending = true;
                            continue;
                        }
                        if (size == 0)
                        {
                            var r = Find(source.ReadUInt32());
                            int start = source.ReadInt32(), length = source.ReadInt32();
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
                        var request = source.ReadBytes(size);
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
                }
                ReadRecords(reader, state, packed);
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
                if (packed)
                {
                    _journal.PackedThrough = stored;
                    _journal.SavedBytes = VirglJournal.MaxReplay - replayBudget - stored;
                }
                if (hasImages) _journal.CompactAt = _journal.ReplayBytes +
                    Math.Min(VirglJournal.Interval, Math.Max(0, VirglJournal.MaxData - stored - (32L << 20)));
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
