namespace Rulidot.Audio.Backends;

/// <summary>A device's stream format: float32 samples, interleaved.</summary>
internal readonly record struct AudioDeviceFormat(int Rate, int Channels);

/// <summary>Fills a period of the device's output: interleaved float frames in [-1, 1].</summary>
internal delegate void RenderHandler(Span<float> interleaved);

/// <summary>Takes a period of the device's input: interleaved float frames.</summary>
internal delegate void CaptureHandler(ReadOnlySpan<float> interleaved);

/// <summary>
/// The host's audio system (WASAPI, AudioQueue, PulseAudio, ALSA): opens its default devices as streams of float
/// frames, each driven by a thread of the stream's own at the device's pace. Opening may take some milliseconds and
/// is never done on the kernel's thread.
/// </summary>
internal interface IAudioBackend
{
    /// <summary>Its name: "wasapi", "audioqueue", "pulse", "alsa" (or a test's).</summary>
    string Name { get; }

    /// <summary>The default output device's rate, if it can be known without opening a stream; else 48,000.</summary>
    int PreferredRate { get; }

    /// <summary>Opens the default output device; <see cref="IAudioStream.Start"/> starts it.</summary>
    /// <exception cref="AudioException">The device cannot be opened.</exception>
    IAudioStream OpenOutput(TimeSpan period, Action<Exception> onError);

    /// <summary>Opens the default input device; <see cref="IAudioStream.Start"/> starts it.</summary>
    /// <exception cref="AudioException">The device cannot be opened (none, or the user denied this process the microphone).</exception>
    IAudioStream OpenInput(TimeSpan period, Action<Exception> onError);
}

/// <summary>An open stream of a device. Disposing it stops its thread and closes the device.</summary>
internal interface IAudioStream : IDisposable
{
    AudioDeviceFormat Format { get; }

    /// <summary>What the device holds after what it was given (output) or before it is handed over (input).</summary>
    TimeSpan Latency { get; }

    /// <summary>Starts the stream's thread, which calls the handler with each period (an output's <see cref="RenderHandler"/>, an input's <see cref="CaptureHandler"/>).</summary>
    void Start(Delegate handler);
}

/// <summary>The host's audio system failed: a device that cannot be opened, or one that went away.</summary>
public sealed class AudioException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// A stream whose thread calls its handler in a loop (<see cref="RunPeriod"/>) until it is disposed: the backends
/// whose devices block a call until they took or gave a period (PulseAudio's simple API, ALSA, WASAPI's event).
/// </summary>
internal abstract class ThreadedAudioStream(string name, Action<Exception> onError) : IAudioStream
{
    private Thread? _thread;
    private volatile bool _stopping;

    public abstract AudioDeviceFormat Format { get; }
    public abstract TimeSpan Latency { get; }
    protected bool Stopping => _stopping;

    public void Start(Delegate handler)
    {
        _thread = new Thread(() => Run(handler)) { IsBackground = true, Name = name, Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private void Run(Delegate handler)
    {
        try
        {
            OnThreadStart();
            while (!_stopping) RunPeriod(handler);
        }
        catch (Exception ex) when (!_stopping)
        {
            onError(ex);
        }
        finally
        {
            OnThreadEnd();
        }
    }

    /// <summary>On the stream's thread, before the first period (COM, MMCSS).</summary>
    protected virtual void OnThreadStart() { }

    protected virtual void OnThreadEnd() { }

    /// <summary>One period: wait for the device, then hand it a period from the handler or the handler one from it.</summary>
    protected abstract void RunPeriod(Delegate handler);

    /// <summary>Wakes the thread if it waits for the device, so that it sees that it is to stop.</summary>
    protected virtual void Interrupt() { }

    /// <summary>Closes the device, once the thread has ended.</summary>
    protected abstract void Close();

    public void Dispose()
    {
        _stopping = true;
        Interrupt();
        if (_thread is { } t && t != Thread.CurrentThread) t.Join(TimeSpan.FromSeconds(2));
        Close();
    }
}
