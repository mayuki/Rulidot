// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Serial;

// Cached delegates to this CPU's Linux exports. serial_core, the tty and the port lock stay in Linux.
internal sealed class Linux(LinuxExports exports)
{
    internal readonly Func<int, int> Prepare = exports.Get<Func<int, int>>("prepare");
    internal readonly Action Release = exports.Get<Action>("release");
    internal readonly Func<int> RegisterDriver = exports.Get<Func<int>>("register_driver");
    internal readonly Action UnregisterDriver = exports.Get<Action>("unregister_driver");
    internal readonly Func<int> Request = exports.Get<Func<int>>("request");
    internal readonly Action Unrequest = exports.Get<Action>("unrequest");
    internal readonly Func<int, int> Add = exports.Get<Func<int, int>>("add");
    internal readonly Action Notify = exports.Get<Action>("notify");
    internal readonly Func<int> Count = exports.Get<Func<int>>("count");
    internal readonly Func<int, long> State = exports.Get<Func<int, long>>("state");
    internal readonly Func<int, long> Lock = exports.Get<Func<int, long>>("lock");
    internal readonly Action<int, long> Unlock = exports.Get<Action<int, long>>("unlock");
    internal readonly Action Kick = exports.Get<Action>("kick");
    internal readonly Action<int> Retry = exports.Get<Action<int>>("retry");
    internal readonly Action<int> Hangup = exports.Get<Action<int>>("hangup");
    internal readonly Action<int, int, int> ModemChanged = exports.Get<Action<int, int, int>>("modem_changed");
    internal readonly Func<int, int, int, int> RxEvent = exports.Get<Func<int, int, int, int>>("rx_event");
    internal readonly Func<int, int> RxRoom = exports.Get<Func<int, int>>("rx_room");
    internal readonly Action<int, int, int> RxPush = exports.Get<Action<int, int, int>>("rx_push");
    internal readonly Action<int> RxFlip = exports.Get<Action<int>>("rx_flip");
    internal readonly Func<int, long> XChar = exports.Get<Func<int, long>>("x_char");
    internal readonly Action<int> XCharSent = exports.Get<Action<int>>("x_char_sent");
    internal readonly Func<int, int> TxPending = exports.Get<Func<int, int>>("tx_pending");
    internal readonly Action<int, int> TxAdvance = exports.Get<Action<int, int>>("tx_advance");
    internal readonly Action<int> TxWakeup = exports.Get<Action<int>>("tx_wakeup");
    internal readonly Func<int, int> TxIdle = exports.Get<Func<int, int>>("tx_idle");
}
