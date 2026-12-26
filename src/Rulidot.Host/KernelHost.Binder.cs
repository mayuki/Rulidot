using Rulidot.Devices;
using Rulidot.Runtime.Execution;

namespace Rulidot.Host;

public sealed partial class KernelHost
{
    private bool UsesLegacyDrivers => _module.FunctionImports.Any(f =>
        f.Module == "unkernel" && f.Name == "wasm_driver_block_info");

    // The Android Linux 7.3 kernel imports these calls directly. Adapt its linear-memory
    // arguments to the same device services used by the 7.4 kernel's C# drivers.
    private void RegisterBinderImports(WasmImports imports)
    {
        const string M = "unkernel";
        Span<byte> Bytes(long address, int length) => Memory.GetSpan((ulong)address, length);

        imports.AddFunction(M, "wasm_driver_block_info", new Func<int, long, int>(
            (disk, address) => _block.Info(disk, Bytes(address, 16))));
        imports.AddFunction(M, "wasm_driver_block_submit", new Func<long, int>(_block.Submit));
        imports.AddFunction(M, "wasm_driver_block_reap", new Func<long>(() =>
        {
            var (request, status) = _block.Reap();
            // kwblk reads the result just before its first segment.
            if (request != 0) Memory.WriteU32((ulong)request + 28, (uint)status);
            return request;
        }));

        imports.AddFunction(M, "wasm_driver_vsock_init", new Func<int, int, int>(_vsockDevice.Init));
        imports.AddFunction(M, "wasm_driver_vsock_send", new Func<long, long, int, int>((header, data, length) =>
            _vsockDevice.Send(Bytes(header, VsockHeader.Size), length == 0 ? [] : Bytes(data, length))));
        imports.AddFunction(M, "wasm_driver_vsock_rx_len", new Func<int>(_vsockDevice.RxLength));
        imports.AddFunction(M, "wasm_driver_vsock_recv", new Func<long, int, int>((buffer, max) =>
            _vsockDevice.Receive(buffer == 0 ? [] : Bytes(buffer, max))));
        imports.AddFunction(M, "wasm_driver_vsock_keep", new Func<int, int, int>(_vsockDevice.Keep));

        // Older local Binder builds predate the linked rulidot_net driver.
        if (_module.FunctionImports.Any(f => f.Module == M && f.Name == "wasm_driver_net_init"))
        {
            imports.AddFunction(M, "wasm_driver_net_init", new Func<long, long>(_net.Init));
            imports.AddFunction(M, "wasm_driver_net_send", new Func<long, long, long>(_net.Send));
            imports.AddFunction(M, "wasm_driver_net_rx_len", new Func<long>(_net.RxLength));
            imports.AddFunction(M, "wasm_driver_net_recv", new Func<long, long, long>(_net.Receive));
        }

        imports.AddFunction(M, "wasm_driver_shm_init", new Func<int, int>(_shm.Init));
        imports.AddFunction(M, "wasm_driver_shm_request", new Func<long, int, int>(
            (buffer, max) => _shm.Request(Bytes(buffer, max))));
        imports.AddFunction(M, "wasm_driver_shm_attach", new Action<int, int, int, long, long, int>(
            (id, flags, generation, size, pages, count) =>
            {
                // kwshm used 32-bit page addresses even with a memory64 kernel.
                var addresses = new ulong[count];
                for (int i = 0; i < count; i++) addresses[i] = Memory.ReadU32((ulong)pages + 4UL * (uint)i);
                _shm.Attach(id, flags, generation, size, addresses);
            }));
        imports.AddFunction(M, "wasm_driver_shm_detach", new Action<int>(_shm.Detach));
        imports.AddFunction(M, "wasm_driver_shm_reply", new Action<int, int>(_shm.Reply));

        if (_sound is { } sound)
        {
            imports.AddFunction(M, "wasm_driver_sound_init", new Func<long>(sound.Init));
            imports.AddFunction(M, "wasm_driver_sound_event", new Action<int, int, int, int>(
                (ev, rate, channels, format) => sound.Event(0, ev, rate, channels, format)));
            imports.AddFunction(M, "wasm_driver_sound_capture_event", new Action<int, int, int, int>(
                (ev, rate, channels, format) => sound.Event(1, ev, rate, channels, format)));
            imports.AddFunction(M, "wasm_driver_sound_write", new Func<long, long, long>(
                (buffer, size) => sound.Write(Bytes(buffer, checked((int)size)))));
            imports.AddFunction(M, "wasm_driver_sound_read", new Func<long, long, long>(
                (buffer, size) => sound.Read(Bytes(buffer, checked((int)size)))));
        }

        imports.AddFunction(M, "wasm_driver_virtio_init", new Func<int, int>(_virtio.Init));
        imports.AddFunction(M, "wasm_driver_virtio_features", new Func<int, long>(_virtio.Features));
        imports.AddFunction(M, "wasm_driver_virtio_set_features", new Func<int, long, int>(_virtio.SetFeatures));
        imports.AddFunction(M, "wasm_driver_virtio_config", new Action<int, int, long, int, int>((dev, offset, buffer, length, write) =>
        {
            if (offset < 0 || length <= 0) return;
            if (write != 0) _virtio.WriteConfig(dev, offset, Bytes(buffer, length));
            else _virtio.ReadConfig(dev, offset, Bytes(buffer, length));
        }));
        imports.AddFunction(M, "wasm_driver_virtio_status", new Action<int, int>(_virtio.Status));
        imports.AddFunction(M, "wasm_driver_virtio_queue_max", new Func<int, int, int>(_virtio.QueueMax));
        imports.AddFunction(M, "wasm_driver_virtio_queue_set", new Func<int, int, int, long, long, long, int>(_virtio.QueueSet));
        imports.AddFunction(M, "wasm_driver_virtio_notify", new Action<int, int>(_virtio.Notify));
        imports.AddFunction(M, "wasm_driver_virtio_interrupt", new Func<int, int>(_virtio.Interrupt));
    }
}
