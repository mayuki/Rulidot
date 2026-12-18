using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Rulidot.Devices;

/// <summary>Sinks for the guest's playback that need no audio device (Rulidot.Audio has the host's speakers).</summary>
public static class SoundSinks
{
    /// <summary>A sink that drops the guest's playback (the card is still there, and its streams run).</summary>
    public static ISoundSink Null { get; } = new CallbackSoundSink(null, null, 0);

    /// <summary>A sink that writes the guest's playback to a WAV file (<see cref="WavSoundSink"/>).</summary>
    public static WavSoundSink Wav(string path) => new(path);

    /// <summary>
    /// A sink of callbacks, called on the kernel's thread as <see cref="ISoundSink"/>'s members are: copy, enqueue,
    /// return. <paramref name="write"/> returns the frames still queued after the chunk, or 0.
    /// </summary>
    public static ISoundSink Create(Func<ReadOnlySpan<byte>, SoundFormat, int>? write, Action<SoundState, SoundEvent>? onStateChanged = null, int preferredRate = 0)
        => new CallbackSoundSink(write, onStateChanged, preferredRate);

    private sealed class CallbackSoundSink(Func<ReadOnlySpan<byte>, SoundFormat, int>? write, Action<SoundState, SoundEvent>? onStateChanged, int preferredRate) : ISoundSink
    {
        public int PreferredRate => preferredRate;
        public void OnStateChanged(SoundState state, SoundEvent change) => onStateChanged?.Invoke(state, change);
        public int Write(ReadOnlySpan<byte> pcm, SoundFormat format) => write?.Invoke(pcm, format) ?? 0;
    }
}

/// <summary>
/// Writes the guest's playback to a WAV file, in the format of the first stream (later streams are converted to it;
/// the gaps between streams are not recorded), as upstream's CLI's <c>--sound-wav</c>. The file is written by a
/// thread of the sink's own, never on the kernel's; its header is brought up to date at every stop and at
/// <see cref="Dispose"/>, so a file being written is a valid WAV of what was played up to the last stop.
/// </summary>
public sealed class WavSoundSink : ISoundSink, IDisposable
{
    private readonly FileStream _file;
    private readonly Channel<(byte[]? Data, int Length, SoundFormat Format)> _queue =
        Channel.CreateUnbounded<(byte[]?, int, SoundFormat)>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Task _writer;
    // The file's format: the writer's own, and as published to other threads
    private SoundFormat? _format;
    private volatile StrongBox<SoundFormat>? _published;
    private long _bytes;
    private int _disposed;

    /// <summary>Creates (or replaces) the file.</summary>
    public WavSoundSink(string path)
    {
        Path = path;
        _file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        _writer = Task.Run(WriteAllAsync);
    }

    /// <summary>The file's path.</summary>
    public string Path { get; }

    /// <summary>The file's format: the first stream's, null until something was played.</summary>
    public SoundFormat? Format => _published?.Value;

    /// <summary>The bytes of PCM written so far.</summary>
    public long DataBytes => Volatile.Read(ref _bytes);

    /// <summary>How long what was written so far plays.</summary>
    public TimeSpan Duration => Format is { } f ? TimeSpan.FromSeconds((double)DataBytes / f.FrameBytes / f.Rate) : TimeSpan.Zero;

    public void OnStateChanged(SoundState state, SoundEvent change)
    {
        // (null data: bring the header up to date)
        if (change is SoundEvent.Stop or SoundEvent.Drain or SoundEvent.Close) _queue.Writer.TryWrite((null, 0, default));
    }

    public int Write(ReadOnlySpan<byte> pcm, SoundFormat format)
    {
        if (pcm.IsEmpty) return 0;
        var copy = ArrayPool<byte>.Shared.Rent(pcm.Length);
        pcm.CopyTo(copy);
        if (!_queue.Writer.TryWrite((copy, pcm.Length, format))) ArrayPool<byte>.Shared.Return(copy);
        return 0;
    }

    private async Task WriteAllAsync()
    {
        await foreach (var (data, length, format) in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (data is null)
            {
                WriteHeader();
                continue;
            }
            try
            {
                if (_format is not { } f)
                {
                    _format = f = format;
                    _published = new StrongBox<SoundFormat>(f);
                    _file.Write(Pcm.WavHeader(f, 0));
                }
                ReadOnlySpan<byte> pcm = data.AsSpan(0, length);
                byte[]? converted = format == f ? null : Pcm.Convert(pcm, format, f);
                _file.Write(converted ?? pcm);
                Volatile.Write(ref _bytes, _bytes + (converted?.Length ?? length));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(data);
            }
        }
    }

    private void WriteHeader()
    {
        if (_format is not { } f) return;
        long end = _file.Position;
        _file.Position = 0;
        _file.Write(Pcm.WavHeader(f, _bytes));
        _file.Position = end;
        _file.Flush();
    }

    /// <summary>Writes what is queued, brings the header up to date and closes the file.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _queue.Writer.TryComplete();
        try
        {
            _writer.GetAwaiter().GetResult();
            WriteHeader();
        }
        finally
        {
            _file.Dispose();
        }
    }
}
