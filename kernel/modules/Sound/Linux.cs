// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Sound;

// These delegates always refer to the current CPU's instance of Linux.
internal sealed class Linux(LinuxExports exports)
{
    internal readonly Func<int, int> Card = exports.Get<Func<int, int>>("card");
    internal readonly Func<int, int> Pcm = exports.Get<Func<int, int>>("pcm");
    internal readonly Func<int> RegisterCard = exports.Get<Func<int>>("register_card");
    internal readonly Action FreeCard = exports.Get<Action>("free_card");
    internal readonly Func<long, int, int, int> Limit = exports.Get<Func<long, int, int, int>>("limit");
    internal readonly Action<long> Arm = exports.Get<Action<long>>("arm");
    internal readonly Action<long> Disarm = exports.Get<Action<long>>("disarm");
    internal readonly Func<long, int> Armed = exports.Get<Func<long, int>>("armed");
    internal readonly Action<long> Defer = exports.Get<Action<long>>("defer");
    internal readonly Action<long> Elapsed = exports.Get<Action<long>>("elapsed");
    internal readonly Action<long, int> Delay = exports.Get<Action<long, int>>("delay");
    internal readonly Action<long, int, int> Silence = exports.Get<Action<long, int, int>>("silence");
}
