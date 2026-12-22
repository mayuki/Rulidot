using System.IO.Compression;
using System.Runtime.InteropServices;
using Rulidot.Host;

namespace Rulidot.Devices;

public sealed partial class VirtioGpu
{
    // Only an index into the state needed to continue drawing. Until a whole
    // checkpoint succeeds the ordinary journal remains sufficient on its own.
    // All access, including private transfers, is on the renderer thread.
    private sealed class VirglCheckpoint
    {
        internal const int ImageRecord = -1;
        private readonly Dictionary<uint, Context> _contexts = [];
        private readonly Dictionary<uint, Image> _images = [];
        private const int RetiredLimit = 16 << 20;
        private int _retiredBytes;

        private sealed class Image(byte[] create)
        {
            public readonly byte[] Create = create;
            public byte[]? Attach;
            public byte[]? Retired;
            public uint Id => U32(Create, Header);

            // The transfer API uses the format of the resource. Restrict the
            // fast path to byte-exact buffers and single-level Android images.
            // A zero size means guest-only storage (staging buffers or YV12).
            public int Layout(out VirglRenderer.Box box)
            {
                var args = MemoryMarshal.Read<VirglRenderer.ResourceCreateArgs>(Create.AsSpan(Header));
                box = new() { Width = args.Width, Height = args.Height, Depth = 1 };
                if (args is not { Depth: 1, ArraySize: 1, LastLevel: 0, Samples: 0, Flags: 0, Width: > 0, Height: > 0 })
                    return -1;
                int bytes = (args.Target, args.Format, args.Bind) switch
                {
                    (0, _, 1 << 19) or (2, Yv12, CpuSharedLinear) => 0,
                    (0, 64, 16 or 32 or 64) when args.Height == 1 => 1, // vertex, index, constant buffer
                    (2, 64, _) => 1, // R8
                    (2, 16, _) => 2, // Z16
                    (2, 1 or 20 or 67 or 134, _) => 4, // BGRA8, S8_Z24, RGBA8, RGBX8
                    _ => -1
                };
                long pixels = (long)args.Width * args.Height;
                return bytes < 0 || pixels > GpuSnapshot.MaxBytes / Math.Max(1, bytes) ? -1 : (int)pixels * bytes;
            }

            public bool Capture(VirglRenderer renderer, Span<byte> pixels, VirglRenderer.Box box, Stream destination)
            {
                if (Retired != null)
                {
                    destination.Write(Retired);
                    return true;
                }
                if (!renderer.TransferCheckpoint(Id, box, pixels, upload: false)) return false;
                using var stream = new BrotliStream(destination, CompressionLevel.Fastest, leaveOpen: true);
                stream.Write(pixels);
                return true;
            }
        }

        private sealed class Context(byte[] create)
        {
            public readonly byte[] Create = create;
            public readonly HashSet<uint> Attached = [];
            public readonly Dictionary<uint, SubContext> Subs = new() { [0] = new() };
            public uint Current;
            public byte? Unsupported;
            public IEnumerable<Image> References => Subs.Values.SelectMany(s => s.References);

            public void Submit(ReadOnlySpan<byte> commands, Dictionary<uint, Image> images)
            {
                while (!commands.IsEmpty && Unsupported == null)
                {
                    int length = (int)(U32(commands, 0) >> 16) * 4 + 4;
                    var cmd = commands[..length];
                    commands = commands[length..];
                    switch (cmd[0])
                    {
                        case 28: // SET_SUB_CTX
                            Current = U32(cmd, 4);
                            if (!Subs.ContainsKey(Current)) Unsupported = cmd[0];
                            break;
                        case 29: // CREATE_SUB_CTX also selects the new subcontext
                            Current = U32(cmd, 4);
                            if (!Subs.TryAdd(Current, new())) Unsupported = cmd[0];
                            break;
                        case 30:
                            uint id = U32(cmd, 4);
                            if (id != 0) Subs.Remove(id);
                            if (id == Current) Current = 0;
                            break;
                        default:
                            if (!Subs[Current].Update(cmd, images)) Unsupported = cmd[0];
                            break;
                    }
                }
            }
        }

        private sealed class SubContext
        {
            // Handles are local to a subcontext. Keep object definitions and the
            // last setter for each complete binding, never past draws or copies.
            public readonly Dictionary<uint, (byte[] Command, Image? Image)> Objects = [];
            private readonly Dictionary<(byte Op, uint A, uint B), Binding> _state = [];
            public IEnumerable<Image> References => Objects.Values.Select(o => o.Image).OfType<Image>()
                .Concat(_state.Values.SelectMany(b => b.Buffers));

            private sealed class Binding
            {
                public byte[] Command = [];
                public readonly List<Image> Buffers = [];
                public bool Stale;

                public ReadOnlySpan<uint> Handles => Command[0] switch
                {
                    2 or 31 => MemoryMarshal.Cast<byte, uint>(Command.AsSpan(4, 4)),
                    5 => MemoryMarshal.Cast<byte, uint>(Command.AsSpan(8)),
                    10 or 18 => MemoryMarshal.Cast<byte, uint>(Command.AsSpan(12)),
                    _ => []
                };
            }

            public bool Update(ReadOnlySpan<byte> cmd, Dictionary<uint, Image> images)
            {
                byte op = cmd[0], type = cmd[1];
                uint a = 0, b = 0;
                // virgl_protocol.h, enum virgl_context_cmd. Unknown operations,
                // partial slot updates, queries and stream output need replay.
                switch (op)
                {
                    case 1: // CREATE_OBJECT
                        if (type is < 1 or > 8 || (type == 4 && (U32(cmd, 12) & 0x80000000) != 0)) return false;
                        Image? image = null;
                        if (type is 6 or 8 && !images.TryGetValue(U32(cmd, 8), out image)) return false;
                        return Objects.TryAdd(U32(cmd, 4), (cmd.ToArray(), image));
                    case 3: // DESTROY_OBJECT
                        uint handle = U32(cmd, 4);
                        Objects.Remove(handle);
                        // Names can be recycled while the old object remains
                        // bound. Wait for a fresh setter before compacting.
                        foreach (var value in _state.Values)
                            if (value.Handles.Contains(handle)) value.Stale = true;
                        return true;
                    case 0 or 7 or 8 or 9 or 16 or 17 or 36 or 39 or 43 or 44 or 45 or 47 or 51 or 52:
                        // NOP, clear/draw, writes, blits, barriers, transfers,
                        // markers and shader pre-link. Results reside in images.
                        return true;
                    case 2: a = type; break; // BIND_OBJECT
                    case 4 or 15: // viewport / scissor
                        if (U32(cmd, 4) != 0 || cmd.Length != (op == 4 ? 32 : 16)) return false;
                        break;
                    case 5 or 6 or 11 or 13 or 14 or 22 or 24 or 32 or 33 or 38: break;
                    case 25: return cmd.Length == 8 && U32(cmd, 4) == 0; // no stream output
                    case 10 or 18: // sampler views and sampler states, from slot zero
                        if (U32(cmd, 8) != 0) return false;
                        a = U32(cmd, 4);
                        break;
                    case 12 or 27:
                        a = U32(cmd, 4);
                        // vrend_decode_set_constant_buffer ignores the slot,
                        // including Mesa's empty resets for nonzero slots.
                        // Uniform buffers use both shader and slot.
                        if (op == 27) b = U32(cmd, 8);
                        break;
                    case 31: a = U32(cmd, 8); break; // shader stage
                    case 46: a = U32(cmd, 4); break; // tweak
                    default: return false;
                }
                var key = (op, a, b);
                if (!_state.TryGetValue(key, out var binding)) _state.Add(key, binding = new());
                if (op == 18 && cmd.Length < binding.Command.Length)
                {
                    // BIND_SAMPLER_STATES preserves later slots, unlike SET_SAMPLER_VIEWS.
                    cmd[12..].CopyTo(binding.Command.AsSpan(12));
                    return true;
                }
                if (binding.Command.Length != cmd.Length) binding.Command = new byte[cmd.Length];
                cmd.CopyTo(binding.Command);
                binding.Stale = false;
                if (op is 6 or 11 or 27)
                {
                    // Vertex, index and uniform bindings hold resource references
                    // even after CTX_DETACH_RESOURCE and RESOURCE_UNREF.
                    binding.Buffers.Clear();
                    int start = op == 6 ? 12 : op == 11 ? 4 : 20;
                    for (int offset = start; offset < cmd.Length; offset += 12)
                    {
                        uint id = U32(cmd, offset);
                        if (id == 0) continue;
                        if (!images.TryGetValue(id, out var buffer)) return false;
                        binding.Buffers.Add(buffer);
                    }
                }
                return true;
            }

            public byte? InvalidBinding()
            {
                foreach (var binding in _state.Values)
                {
                    var cmd = binding.Command;
                    if (binding.Stale) return cmd[0];
                    byte kind = cmd[0] switch
                    {
                        5 => 8, 10 => 6, 18 => 7, 31 => 4, _ => cmd[1]
                    };
                    foreach (uint id in binding.Handles)
                        if (id != 0 && (!Objects.TryGetValue(id, out var obj) || obj.Command[1] != kind))
                            return cmd[0];
                }
                return null;
            }

            public IEnumerable<byte[]> Commands() => Objects.Values.Select(o => o.Command).Concat(_state.Values.Select(b => b.Command));
        }

        public void Track(ReadOnlySpan<byte> request, VirglRenderer renderer)
        {
            uint context = U32(request, 16);
            var body = request[Header..];
            switch (U32(request, 0))
            {
                case CmdCtxCreate: _contexts.Add(context, new(request.ToArray())); break;
                case CmdCtxDestroy: _contexts.Remove(context); break;
                case CmdCtxAttachResource: _contexts[context].Attached.Add(U32(body, 0)); break;
                case CmdCtxDetachResource: _contexts[context].Attached.Remove(U32(body, 0)); break;
                case CmdResourceCreate3D: _images.Add(U32(body, 0), new(request.ToArray())); break;
                case CmdResourceAttachBacking: _images[U32(body, 0)].Attach = request.ToArray(); break;
                case CmdResourceDetachBacking: _images[U32(body, 0)].Attach = null; break;
                case CmdSubmit3D: _contexts[context].Submit(body.Slice(8, (int)U32(body, 0)), _images); break;
                case CmdResourceUnref:
                    uint id = U32(body, 0);
                    if (!_images.Remove(id, out var image)) break;
                    foreach (var ctx in _contexts.Values) ctx.Attached.Remove(id);
                    Retire(renderer, image);
                    image.Attach = null;
                    break;
            }
        }

        // A view or a buffer binding can outlive the guest resource name.
        // Preserve read-only data while the last reference exists. Surfaces
        // can still modify their texture, so leave those to ordinary replay.
        private void Retire(VirglRenderer renderer, Image image)
        {
            if (_contexts.Values.Any(c => c.Unsupported != null) || !_contexts.Values.Any(c => c.References.Contains(image)) ||
                _contexts.Values.SelectMany(c => c.Subs.Values)
                    .Any(s => s.Objects.Values.Any(o => o.Image == image && o.Command[1] == 8))) return;
            int size = image.Layout(out var box);
            if (size is <= 0 or > RetiredLimit) return;
            if (_retiredBytes + size > RetiredLimit)
                _retiredBytes = _contexts.Values.SelectMany(c => c.References).Distinct().Sum(i => i.Retired?.Length ?? 0);
            if (_retiredBytes + size > RetiredLimit) return;
            using var data = new MemoryStream();
            if (!image.Capture(renderer, new byte[size], box, data) || _retiredBytes + data.Length > RetiredLimit) return;
            image.Retired = data.ToArray();
            _retiredBytes += image.Retired.Length;
        }

        public void RestoreImage(BinaryReader reader, ReadOnlySpan<byte> state, VirglRenderer renderer, ref long remaining)
        {
            uint id = reader.ReadUInt32();
            int size = reader.ReadInt32(), length = reader.ReadInt32();
            if (!_images.TryGetValue(id, out var image) || image.Layout(out var box) != size || size <= 0 ||
                (remaining -= size) < 0 || length <= 0 || length > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new SnapshotException("snapshot: invalid VirGL image");
            var compressed = state.Slice((int)reader.BaseStream.Position, length);
            reader.BaseStream.Position += length;
            var content = new byte[size];
            using var decoder = new BrotliDecoder();
            if (decoder.Decompress(compressed, content, out int used, out int written) !=
                System.Buffers.OperationStatus.Done || used != length || written != size ||
                !renderer.TransferCheckpoint(id, box, content, upload: true))
                throw new SnapshotException("snapshot: cannot restore VirGL image");
        }

        // Return the reason to retain the old journal, or null on success.
        public string? TryWrite(VirglRenderer renderer, BinaryWriter writer, long limit)
        {
            const string larger = "checkpoint would not reduce history";
            var all = new Dictionary<uint, Image>(_images);
            foreach (var (id, ctx) in _contexts)
            {
                if (ctx.Unsupported is byte op) return $"unsupported command {op} in context {id}";
                foreach (var sub in ctx.Subs.Values)
                {
                    if (sub.InvalidBinding() is byte stale) return $"stale binding {stale} in context {id}";
                    foreach (var image in sub.References)
                    {
                        if (all.TryGetValue(image.Id, out var other))
                        {
                            if (image != other) return $"resource {image.Id} reused while still bound";
                        }
                        else if (image.Retired != null) all.Add(image.Id, image);
                        else return $"released resource {image.Id} still in use";
                    }
                }
            }

            long total = 0;
            int largest = 0;
            foreach (var image in all.Values)
            {
                int size = image.Layout(out _);
                if (size < 0) return $"unsupported layout for resource {image.Id}";
                if ((total += size) > GpuSnapshot.MaxBytes) return "images exceed 512 MiB";
                largest = Math.Max(largest, size);
            }

            void WriteRequest(byte[] request)
            {
                // These definitions no longer have the guest's original
                // ordering dependencies. Fence the uploads together on load.
                writer.Write(request.Length);
                writer.Write(U32(request, 0));
                writer.Write(0);
                writer.Write(0L);
                writer.Write(request.AsSpan(16));
            }

            void ResourceCommand(uint type, uint context, uint id)
            {
                writer.Write(Header + 8);
                writer.Write(type);
                writer.Write(0);
                writer.Write(0L);
                writer.Write(context);
                writer.Write(0);
                writer.Write(id);
                writer.Write(0);
            }

            // One transfer scratch buffer for the whole capture. Compress
            // straight into the replacement journal and patch the block size.
            var scratch = new byte[largest];
            foreach (var ctx in _contexts.Values) WriteRequest(ctx.Create);
            foreach (var image in all.Values)
            {
                WriteRequest(image.Create);
                if (image.Attach != null) WriteRequest(image.Attach);
                int size = image.Layout(out var box);
                if (size == 0) continue;
                writer.Write(ImageRecord);
                writer.Write(image.Id);
                writer.Write(size);
                var stream = writer.BaseStream;
                long lengthOffset = stream.Position;
                writer.Write(0);
                if (!image.Capture(renderer, scratch.AsSpan(0, size), box, stream)) return $"readback failed for resource {image.Id}";
                if (stream.Length > limit) return larger;
                stream.Position = lengthOffset;
                writer.Write((int)(stream.Length - lengthOffset - sizeof(int)));
                stream.Position = stream.Length;
            }

            foreach (var (id, ctx) in _contexts)
            {
                // Re-attach temporarily where a surface or view still owns
                // the resource but the context no longer has its name.
                var extra = ctx.References.Select(image => image.Id).Except(ctx.Attached).ToArray();
                foreach (uint r in ctx.Attached.Concat(extra)) ResourceCommand(CmdCtxAttachResource, id, r);
                using var submit = new MemoryStream();
                using var batch = new BinaryWriter(submit);
                void Flush()
                {
                    if (submit.Length == 0) return;
                    writer.Write(Header + 8 + (int)submit.Length);
                    writer.Write(CmdSubmit3D);
                    writer.Write(0);
                    writer.Write(0L);
                    writer.Write(id);
                    writer.Write(0);
                    writer.Write((int)submit.Length);
                    writer.Write(0);
                    submit.WriteTo(writer.BaseStream);
                    submit.SetLength(0);
                }
                foreach (var (index, sub) in ctx.Subs)
                {
                    if (index != 0) { batch.Write(29 | (1 << 16)); batch.Write(index); }
                    foreach (var cmd in sub.Commands())
                    {
                        if (submit.Length + cmd.Length > 64 * 1024) Flush();
                        batch.Write(cmd);
                    }
                }
                batch.Write(28 | (1 << 16));
                batch.Write(ctx.Current);
                Flush();
                foreach (uint r in extra) ResourceCommand(CmdCtxDetachResource, id, r);
                if (writer.BaseStream.Length > limit) return larger;
            }
            foreach (uint r in all.Keys.Except(_images.Keys)) ResourceCommand(CmdResourceUnref, 0, r);
            return writer.BaseStream.Length < limit ? null : larger;
        }
    }
}
