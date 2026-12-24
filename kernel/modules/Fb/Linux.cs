// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Fb;

// The typed exports of drivers/video/fbdev/rulidot_fb.c, bound to this CPU's instance of Linux.
internal sealed class Linux(LinuxExports exports)
{
    internal readonly Func<int> Create = exports.Get<Func<int>>("create");
    internal readonly Func<int> Register = exports.Get<Func<int>>("register_device");
    internal readonly Action Destroy = exports.Get<Action>("destroy");
    internal readonly Func<long> Var = exports.Get<Func<long>>("var");
    internal readonly Func<long, long> Alloc = exports.Get<Func<long, long>>("alloc");
    internal readonly Action<long, long> Free = exports.Get<Action<long, long>>("free");
    internal readonly Action<long, int, int> Install = exports.Get<Action<long, int, int>>("install");
    internal readonly Action<int> LockMm = exports.Get<Action<int>>("lock_mm");
    // Mappings of the pixels, or a read() or write() of them under way. Asked under the mapping lock.
    internal readonly Func<int> Busy = exports.Get<Func<int>>("busy");
    internal readonly Func<long, long, long, long, int> Remap = exports.Get<Func<long, long, long, long, int>>("remap");
    internal readonly Action<int, int, int, int> Shrunk = exports.Get<Action<int, int, int, int>>("shrunk");
}
