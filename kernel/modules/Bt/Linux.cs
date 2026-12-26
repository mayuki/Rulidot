// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Bt;

// These delegates always refer to the current CPU's instance of Linux.
internal sealed class Linux(LinuxExports exports)
{
    internal readonly Action Lock = exports.Get<Action>("lock");
    internal readonly Action Unlock = exports.Get<Action>("unlock");
    internal readonly Func<int> Prepare = exports.Get<Func<int>>("prepare");
    internal readonly Action Release = exports.Get<Action>("release");
    internal readonly Func<int> Request = exports.Get<Func<int>>("request");
    internal readonly Action QueueAttach = exports.Get<Action>("queue_attach");
    internal readonly Action<int> QueueRx = exports.Get<Action<int>>("queue_rx");
    internal readonly Action Kick = exports.Get<Action>("kick");
    internal readonly Func<int, int, long> Create = exports.Get<Func<int, int, long>>("create");
    internal readonly Func<long, int> Register = exports.Get<Func<long, int>>("register_dev");
    internal readonly Action<long> Unregister = exports.Get<Action<long>>("unregister_dev");
    internal readonly Action<long> Free = exports.Get<Action<long>>("free_dev");
    internal readonly Action<long> Enqueue = exports.Get<Action<long>>("enqueue");
    internal readonly Func<long> Peek = exports.Get<Func<long>>("peek");
    internal readonly Action<long, long, int> Sent = exports.Get<Action<long, long, int>>("sent");
    internal readonly Action Purge = exports.Get<Action>("purge");
    internal readonly Func<int, long> Alloc = exports.Get<Func<int, long>>("alloc");
    internal readonly Func<long, long> Data = exports.Get<Func<long, long>>("data");
    internal readonly Func<long, int> Length = exports.Get<Func<long, int>>("length");
    internal readonly Action<long> Drop = exports.Get<Action<long>>("drop");
    internal readonly Action<long, long> Deliver = exports.Get<Action<long, long>>("deliver");
    internal readonly Action<long> RxError = exports.Get<Action<long>>("rx_error");
}
