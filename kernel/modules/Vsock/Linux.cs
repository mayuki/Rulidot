// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Vsock;

// These delegates always refer to the current CPU's instance of Linux.
internal sealed class Linux(LinuxExports exports)
{
    internal readonly Func<int> Prepare = exports.Get<Func<int>>("prepare");
    internal readonly Action Release = exports.Get<Action>("release");
    internal readonly Func<int> Request = exports.Get<Func<int>>("request");
    internal readonly Action Unrequest = exports.Get<Action>("unrequest");
    internal readonly Func<int> Register = exports.Get<Func<int>>("register_transport");
    internal readonly Func<int> Queued = exports.Get<Func<int>>("queued");
    internal readonly Action<long, int> Enqueue = exports.Get<Action<long, int>>("enqueue");
    internal readonly Func<long> Dequeue = exports.Get<Func<long>>("dequeue");
    internal readonly Action QueueTx = exports.Get<Action>("queue_tx");
    internal readonly Action<int> QueueRx = exports.Get<Action<int>>("queue_rx");
    internal readonly Func<long, int> Length = exports.Get<Func<long, int>>("length");
    internal readonly Func<long, long> Header = exports.Get<Func<long, long>>("header");
    internal readonly Func<long, long> Payload = exports.Get<Func<long, long>>("payload");
    internal readonly Action<long> Consume = exports.Get<Action<long>>("consume");
    internal readonly Func<int, long> Alloc = exports.Get<Func<int, long>>("alloc");
    internal readonly Action<long> Drop = exports.Get<Action<long>>("drop");
    internal readonly Action<long, int> Deliver = exports.Get<Action<long, int>>("deliver");
}
