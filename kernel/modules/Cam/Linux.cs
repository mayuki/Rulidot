// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Cam;

// Typed exports of drivers/media/platform/rulidot_cam.c, bound to the current CPU's Linux instance.
internal sealed class Linux(LinuxExports exports)
{
    // Registration. Allocate returns the identity block, Release takes the stages that completed.
    internal readonly Func<long> Allocate = exports.Get<Func<long>>("allocate");
    internal readonly Func<int, int> Setup = exports.Get<Func<int, int>>("setup");
    internal readonly Func<int, int, int, int, int, int> Controls = exports.Get<Func<int, int, int, int, int, int>>("controls");
    internal readonly Func<int> Publish = exports.Get<Func<int>>("publish");
    internal readonly Action<int> Release = exports.Get<Action<int>>("release");
    // The codec controls. Linux calls Control back when a value changes.
    internal readonly Action<int, int> SetControl = exports.Get<Action<int, int>>("set_control");
    internal readonly Action<int> Activate = exports.Get<Action<int>>("activate");
    // The stream's timer, pinned to the CPU that starts it.
    internal readonly Action<long> TimerStart = exports.Get<Action<long>>("timer_start");
    internal readonly Action TimerCancel = exports.Get<Action>("timer_cancel");
    internal readonly Func<long> Now = exports.Get<Func<long>>("now");
    // Queued buffers, oldest first.
    internal readonly Func<long> Take = exports.Get<Func<long>>("take");
    internal readonly Action<long> Requeue = exports.Get<Action<long>>("requeue");
    internal readonly Func<long, long> Data = exports.Get<Func<long, long>>("data");
    internal readonly Func<long, long> Id = exports.Get<Func<long, long>>("id");
    internal readonly Action<long, int, long, int, int> Done = exports.Get<Action<long, int, long, int, int>>("done");
}
