// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Virtio;

// Resolve and type-check the CPU 0 operations once, including on restore. The config
// spans borrow kernel memory only for the duration of one synchronous call.
internal sealed class VirtioHostServices(Func<string, Delegate> resolve)
{
    internal readonly Func<int, int> Init = Get<Func<int, int>>(resolve, nameof(Init));
    internal readonly Func<int, long> Features = Get<Func<int, long>>(resolve, nameof(Features));
    internal readonly Func<int, long, int> SetFeatures = Get<Func<int, long, int>>(resolve, nameof(SetFeatures));
    internal readonly Action<int, int, Span<byte>> ReadConfig = Get<Action<int, int, Span<byte>>>(resolve, nameof(ReadConfig));
    internal readonly Action<int, int, ReadOnlySpan<byte>> WriteConfig =
        Get<Action<int, int, ReadOnlySpan<byte>>>(resolve, nameof(WriteConfig));
    internal readonly Action<int, int> Status = Get<Action<int, int>>(resolve, nameof(Status));
    internal readonly Func<int, int, int> QueueMax = Get<Func<int, int, int>>(resolve, nameof(QueueMax));
    internal readonly Func<int, int, int, long, long, long, int> QueueSet =
        Get<Func<int, int, int, long, long, long, int>>(resolve, nameof(QueueSet));
    internal readonly Action<int, int> Notify = Get<Action<int, int>>(resolve, nameof(Notify));
    internal readonly Func<int, int> Interrupt = Get<Func<int, int>>(resolve, nameof(Interrupt));

    private static T Get<T>(Func<string, Delegate> resolve, string name) where T : Delegate =>
        resolve(name) as T ?? throw new InvalidOperationException($"Expected {VirtioProvider.ImportModule}.{name} to be {typeof(T)}");
}
