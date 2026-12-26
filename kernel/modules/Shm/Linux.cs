// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Shm;

// These delegates always refer to the current CPU's instance of Linux. A file, a record and a
// table are addresses in kernel memory. A file that could not be had is a negative errno.
internal sealed class Linux(LinuxExports exports)
{
    internal readonly Func<long> State = exports.Get<Func<long>>("state");
    internal readonly Func<long> RamPages = exports.Get<Func<long>>("ram_pages");
    internal readonly Func<int> Request = exports.Get<Func<int>>("request");
    internal readonly Action Unrequest = exports.Get<Action>("unrequest");
    internal readonly Func<int> Register = exports.Get<Func<int>>("register_device");
    internal readonly Action Queue = exports.Get<Action>("queue");
    internal readonly Action Lock = exports.Get<Action>("lock");
    internal readonly Action Unlock = exports.Get<Action>("unlock");
    internal readonly Func<int, long> Alloc = exports.Get<Func<int, long>>("alloc");
    internal readonly Action<long> Free = exports.Get<Action<long>>("free");
    internal readonly Func<long, long> Table = exports.Get<Func<long, long>>("table");
    internal readonly Action<long> TableFree = exports.Get<Action<long>>("table_free");
    internal readonly Func<long, int> IdAlloc = exports.Get<Func<long, int>>("id_alloc");
    internal readonly Func<int, long> IdFind = exports.Get<Func<int, long>>("id_find");
    internal readonly Action<int> IdRemove = exports.Get<Action<int>>("id_remove");
    internal readonly Func<int, int> IdNext = exports.Get<Func<int, int>>("id_next");
    internal readonly Func<long, int, int, long, long> Open = exports.Get<Func<long, int, int, long, long>>("open");
    internal readonly Func<int, long> File = exports.Get<Func<int, long>>("file");
    internal readonly Action<long> Put = exports.Get<Action<long>>("put");
    internal readonly Func<long, long> Size = exports.Get<Func<long, long>>("size");
    internal readonly Func<long, int> Mode = exports.Get<Func<long, int>>("mode");
    internal readonly Func<long, long, long, long, int> Pin = exports.Get<Func<long, long, long, long, int>>("pin");
    internal readonly Action<long, int> Unpin = exports.Get<Action<long, int>>("unpin");
    internal readonly Func<long, long, long, int> Moved = exports.Get<Func<long, long, long, int>>("moved");
    internal readonly Func<long, long, long, long> Pages = exports.Get<Func<long, long, long, long>>("pages");
}
