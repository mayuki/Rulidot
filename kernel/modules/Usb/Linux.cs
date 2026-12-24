// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Usb;

// These delegates always refer to the current CPU's instance of Linux. A URB is the address
// of its record, which Linux keeps with its place in the lists across a snapshot.
internal sealed class Linux(LinuxExports exports)
{
    internal readonly Func<int, int> Prepare = exports.Get<Func<int, int>>("prepare");
    internal readonly Action Release = exports.Get<Action>("release");
    internal readonly Func<int, int> Create = exports.Get<Func<int, int>>("create");
    internal readonly Func<int, int> Add = exports.Get<Func<int, int>>("add");
    internal readonly Action<int> Remove = exports.Get<Action<int>>("remove");
    internal readonly Action<int> Put = exports.Get<Action<int>>("put");
    internal readonly Func<int> Request = exports.Get<Func<int>>("request");
    internal readonly Action Unrequest = exports.Get<Action>("unrequest");
    internal readonly Action Watch = exports.Get<Action>("watch");
    internal readonly Action Resync = exports.Get<Action>("resync");
    internal readonly Action Kick = exports.Get<Action>("kick");
    internal readonly Func<long, int> Link = exports.Get<Func<long, int>>("link");
    internal readonly Action<long> Unlink = exports.Get<Action<long>>("unlink");
    internal readonly Action<long, int> Queue = exports.Get<Action<long, int>>("queue");
    internal readonly Func<int, long> First = exports.Get<Func<int, long>>("first");
    internal readonly Func<int, long> Find = exports.Get<Func<int, long>>("find");
    internal readonly Func<long, int> Where = exports.Get<Func<long, int>>("where");
    internal readonly Func<long, int> Id = exports.Get<Func<long, int>>("id");
    internal readonly Func<long, long> Transfer = exports.Get<Func<long, long>>("transfer");
    internal readonly Action<long, int, int> Complete = exports.Get<Action<long, int, int>>("complete");
    internal readonly Action<long, int, long> Finish = exports.Get<Action<long, int, long>>("finish");
    internal readonly Action<int> Unknown = exports.Get<Action<int>>("unknown");
}
