// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Sound;

// The spans borrow the stream's ring only for the duration of one synchronous call.
internal sealed class SoundHostServices(Func<string, Delegate> resolve)
{
    internal readonly Func<long> Init = Get<Func<long>>(resolve, nameof(Init));
    internal readonly Action<int, int, int, int, int> Event = Get<Action<int, int, int, int, int>>(resolve, nameof(Event));
    internal readonly Func<ReadOnlySpan<byte>, int> Write = Get<Func<ReadOnlySpan<byte>, int>>(resolve, nameof(Write));
    internal readonly Func<Span<byte>, int> Read = Get<Func<Span<byte>, int>>(resolve, nameof(Read));

    private static T Get<T>(Func<string, Delegate> resolve, string name) where T : Delegate =>
        resolve(name) as T ?? throw new InvalidOperationException($"Expected {SoundProvider.ImportModule}.{name} to be {typeof(T)}");
}
