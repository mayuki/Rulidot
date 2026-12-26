// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Virtio;

// These delegates always refer to the current CPU's instance of Linux.
internal sealed class Linux(LinuxExports exports)
{
    internal readonly Func<int, int, long> Platform = exports.Get<Func<int, int, long>>("platform");
    internal readonly Action<long> Unplatform = exports.Get<Action<long>>("unplatform");
    internal readonly Func<long, int, int, long> Create = exports.Get<Func<long, int, int, long>>("create");
    internal readonly Func<long, int> Register = exports.Get<Func<long, int>>("register_device");
    internal readonly Action<long> Put = exports.Get<Action<long>>("put");
    internal readonly Action<int, int, int> Report = exports.Get<Action<int, int, int>>("report");
    internal readonly Func<long, int> Request = exports.Get<Func<long, int>>("request");
    internal readonly Action<long> Unrequest = exports.Get<Action<long>>("unrequest");
    internal readonly Func<long, int, int> QueueNamed = exports.Get<Func<long, int, int>>("queue_named");
    internal readonly Action<long, int> QueueNone = exports.Get<Action<long, int>>("queue_none");
    internal readonly Func<long, long, long, int, int, int, long> QueueCreate =
        exports.Get<Func<long, long, long, int, int, int, long>>("queue_create");
    internal readonly Func<long, int> QueueSize = exports.Get<Func<long, int>>("queue_size");
    internal readonly Func<long, long> QueueDesc = exports.Get<Func<long, long>>("queue_desc");
    internal readonly Func<long, long> QueueAvail = exports.Get<Func<long, long>>("queue_avail");
    internal readonly Func<long, long> QueueUsed = exports.Get<Func<long, long>>("queue_used");
    internal readonly Func<long, long> QueueFirst = exports.Get<Func<long, long>>("queue_first");
    internal readonly Func<long, int> QueueIndex = exports.Get<Func<long, int>>("queue_index");
    internal readonly Action<long> QueueDelete = exports.Get<Action<long>>("queue_delete");
    internal readonly Func<long, int, int> Defer = exports.Get<Func<long, int, int>>("defer");
    internal readonly Action<long> ConfigChanged = exports.Get<Action<long>>("config_changed");
    internal readonly Func<long, int, int> Rings = exports.Get<Func<long, int, int>>("rings");
}
