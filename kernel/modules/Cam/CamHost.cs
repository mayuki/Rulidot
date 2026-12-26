// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Cam;

// The machine's camera on CPU 0. The spans borrow kernel memory for one synchronous call.
internal sealed class CamHost(Func<string, Delegate> resolve)
{
    /// <summary>A negative errno without a camera, else the compressed formats it encodes (bit 0: H.264).</summary>
    internal readonly Func<int> Init = Get<Func<int>>(resolve, nameof(Init));
    /// <summary>Start with a format, size, frame interval, bitrate and GOP size, or stop with a zero format.</summary>
    internal readonly Action<int, int, int, int, int, int, int> Stream =
        Get<Action<int, int, int, int, int, int, int>>(resolve, nameof(Stream));
    /// <summary>Write the current frame and its 16-byte id. Returns the frame's size, or zero without one.</summary>
    internal readonly Func<Span<byte>, Span<byte>, int> Frame = Get<Func<Span<byte>, Span<byte>, int>>(resolve, nameof(Frame));
    /// <summary>
    /// Write the next chunk of a compressed stream. The record carries the bitrate, GOP size and
    /// requests in, the chunk's flags and age out. Returns the chunk's size, or zero when none waits.
    /// </summary>
    internal readonly Func<Span<byte>, Span<int>, int> Chunk = Get<Func<Span<byte>, Span<int>, int>>(resolve, nameof(Chunk));

    private static T Get<T>(Func<string, Delegate> resolve, string name) where T : Delegate =>
        resolve(name) as T ?? throw new InvalidOperationException($"Expected {CamProvider.ImportModule}.{name} to be {typeof(T)}");
}
