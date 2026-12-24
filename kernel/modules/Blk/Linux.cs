// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Blk;

// Cached delegates to this CPU's Linux exports. Linux keeps the disks, the requests and the
// list of requests that wait for CPU 0.
internal sealed class Linux(LinuxExports exports)
{
    internal readonly Func<int> RegisterMajor = exports.Get<Func<int>>("register_major");
    internal readonly Action<int> UnregisterMajor = exports.Get<Action<int>>("unregister_major");
    internal readonly Func<int> Request = exports.Get<Func<int>>("request");
    internal readonly Action Unrequest = exports.Get<Action>("unrequest");
    internal readonly Func<int, int, long> Alloc = exports.Get<Func<int, int, long>>("alloc");
    internal readonly Action<long> Release = exports.Get<Action<long>>("release");
    internal readonly Func<long, int> AllocTags = exports.Get<Func<long, int>>("alloc_tags");
    internal readonly Action<long> FreeTags = exports.Get<Action<long>>("free_tags");
    internal readonly Func<long, int, int, int> AllocDisk = exports.Get<Func<long, int, int, int>>("alloc_disk");
    internal readonly Action<long> PutDisk = exports.Get<Action<long>>("put_disk");
    internal readonly Func<long, int, long, int, int> AddDisk = exports.Get<Func<long, int, long, int, int>>("add_disk");
    internal readonly Action<long, int> End = exports.Get<Action<long, int>>("end");
    internal readonly Action<long> Enqueue = exports.Get<Action<long>>("enqueue");
    internal readonly Func<long> Dequeue = exports.Get<Func<long>>("dequeue");
    internal readonly Func<int> Waiting = exports.Get<Func<int>>("waiting");
    internal readonly Action Kick = exports.Get<Action>("kick");
    internal readonly Func<long> IrqSave = exports.Get<Func<long>>("irq_save");
    internal readonly Action<long> IrqRestore = exports.Get<Action<long>>("irq_restore");
}
