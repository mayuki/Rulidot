using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Rulidot.Audio.Backends;

/// <summary>
/// Core Audio's AudioQueue (macOS): float32 stereo frames at 48 kHz in three buffers of a period, which the queue
/// converts to its device's format; its own thread calls back for each buffer to fill (output) or that it filled
/// (input), at the device's pace.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed unsafe class AudioQueueBackend : IAudioBackend
{
    private const string Library = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    private const uint FormatLinearPcm = 0x6C70636D; // 'lpcm'
    private const uint FlagsFloatPacked = 1 | 8;    // kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked
    private const int Rate = 48000, Channels = 2, Buffers = 3;

    private static readonly nint s_lib = NativeLibrary.Load(Library);
    private static readonly delegate* unmanaged<StreamDescription*, delegate* unmanaged<nint, nint, nint, void>, nint, nint, nint, uint, nint*, int> s_newOutput =
        (delegate* unmanaged<StreamDescription*, delegate* unmanaged<nint, nint, nint, void>, nint, nint, nint, uint, nint*, int>)NativeLibrary.GetExport(s_lib, "AudioQueueNewOutput");
    private static readonly delegate* unmanaged<StreamDescription*, delegate* unmanaged<nint, nint, nint, nint, uint, nint, void>, nint, nint, nint, uint, nint*, int> s_newInput =
        (delegate* unmanaged<StreamDescription*, delegate* unmanaged<nint, nint, nint, nint, uint, nint, void>, nint, nint, nint, uint, nint*, int>)NativeLibrary.GetExport(s_lib, "AudioQueueNewInput");
    private static readonly delegate* unmanaged<nint, uint, nint*, int> s_allocateBuffer = (delegate* unmanaged<nint, uint, nint*, int>)NativeLibrary.GetExport(s_lib, "AudioQueueAllocateBuffer");
    private static readonly delegate* unmanaged<nint, nint, uint, nint, int> s_enqueue = (delegate* unmanaged<nint, nint, uint, nint, int>)NativeLibrary.GetExport(s_lib, "AudioQueueEnqueueBuffer");
    private static readonly delegate* unmanaged<nint, nint, int> s_start = (delegate* unmanaged<nint, nint, int>)NativeLibrary.GetExport(s_lib, "AudioQueueStart");
    private static readonly delegate* unmanaged<nint, byte, int> s_stop = (delegate* unmanaged<nint, byte, int>)NativeLibrary.GetExport(s_lib, "AudioQueueStop");
    private static readonly delegate* unmanaged<nint, byte, int> s_dispose = (delegate* unmanaged<nint, byte, int>)NativeLibrary.GetExport(s_lib, "AudioQueueDispose");

    // Pin just this output queue when the user supplies a Core Audio device
    // UID. Leave the system default, other applications and capture alone.
    private static class OutputDevice
    {
        private static readonly nint s_cf = NativeLibrary.Load("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation");
        private static readonly delegate* unmanaged<nint, char*, nint, nint> s_create =
            (delegate* unmanaged<nint, char*, nint, nint>)NativeLibrary.GetExport(s_cf, "CFStringCreateWithCharacters");
        private static readonly delegate* unmanaged<nint, void> s_release =
            (delegate* unmanaged<nint, void>)NativeLibrary.GetExport(s_cf, "CFRelease");
        private static readonly delegate* unmanaged<nint, uint, nint*, uint, int> s_set =
            (delegate* unmanaged<nint, uint, nint*, uint, int>)NativeLibrary.GetExport(s_lib, "AudioQueueSetProperty");

        public static void Select(nint queue, string uid)
        {
            const uint CurrentDevice = 0x61716364; // kAudioQueueProperty_CurrentDevice ('aqcd')
            nint device;
            fixed (char* text = uid) device = s_create(0, text, uid.Length);
            if (device == 0) throw new AudioException("Could not create the Core Audio device UID.");
            try
            {
                int status = s_set(queue, CurrentDevice, &device, (uint)sizeof(nint));
                if (status != 0) throw new AudioException($"Cannot select RULIDOT_AUDIO_OUTPUT_UID (OSStatus {status}).");
            }
            finally { s_release(device); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamDescription
    {
        public double SampleRate;
        public uint FormatId, FormatFlags, BytesPerPacket, FramesPerPacket, BytesPerFrame, ChannelsPerFrame, BitsPerChannel, Reserved;
    }

    // AudioQueueBuffer's fields (64-bit)
    private const int BufferCapacity = 0, BufferData = 8, BufferByteSize = 16;

    public string Name => "audioqueue";

    public int PreferredRate => Rate;

    public IAudioStream OpenOutput(TimeSpan period, Action<Exception> onError) => new QueueStream(output: true, period, onError);

    public IAudioStream OpenInput(TimeSpan period, Action<Exception> onError) => new QueueStream(output: false, period, onError);

    private sealed class QueueStream : IAudioStream
    {
        private readonly bool _output;
        private readonly int _frames;
        private readonly Action<Exception> _onError;
        private readonly nint[] _buffers = new nint[Buffers];
        private GCHandle _self;
        private nint _queue;
        private Delegate? _handler;
        private volatile bool _stopping;

        public QueueStream(bool output, TimeSpan period, Action<Exception> onError)
        {
            _output = output;
            _onError = onError;
            _frames = Math.Max(64, (int)(period.TotalSeconds * Rate));
            _self = GCHandle.Alloc(this);
            var format = new StreamDescription
            {
                SampleRate = Rate,
                FormatId = FormatLinearPcm,
                FormatFlags = FlagsFloatPacked,
                BytesPerPacket = Channels * 4,
                FramesPerPacket = 1,
                BytesPerFrame = Channels * 4,
                ChannelsPerFrame = Channels,
                BitsPerChannel = 32,
            };
            nint queue;
            // (no run loop: the queue calls back on a thread of its own)
            int status = output
                ? s_newOutput(&format, &OutputCallback, GCHandle.ToIntPtr(_self), 0, 0, 0, &queue)
                : s_newInput(&format, &InputCallback, GCHandle.ToIntPtr(_self), 0, 0, 0, &queue);
            if (status != 0)
            {
                _self.Free();
                throw new AudioException($"AudioQueueNew{(output ? "Output" : "Input")}: OSStatus {status}");
            }
            _queue = queue;
            try
            {
                if (output && Environment.GetEnvironmentVariable("RULIDOT_AUDIO_OUTPUT_UID") is { Length: > 0 } uid)
                    OutputDevice.Select(queue, uid);
                for (int i = 0; i < Buffers; i++)
                {
                    nint buffer;
                    status = s_allocateBuffer(_queue, (uint)(_frames * Channels * 4), &buffer);
                    if (status != 0) throw new AudioException($"AudioQueueAllocateBuffer: OSStatus {status}");
                    _buffers[i] = buffer;
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public AudioDeviceFormat Format => new(Rate, Channels);

        public TimeSpan Latency => TimeSpan.FromSeconds((double)Buffers * _frames / Rate);

        public void Start(Delegate handler)
        {
            _handler = handler;
            foreach (nint buffer in _buffers)
            {
                if (_output) Fill(buffer);
                else s_enqueue(_queue, buffer, 0, 0);
            }
            int status = s_start(_queue, 0);
            if (status != 0) throw new AudioException($"AudioQueueStart: OSStatus {status}");
        }

        private void Fill(nint buffer)
        {
            byte* b = (byte*)buffer;
            var data = new Span<float>(*(void**)(b + BufferData), _frames * Channels);
            ((RenderHandler)_handler!)(data);
            *(uint*)(b + BufferByteSize) = (uint)(_frames * Channels * 4);
            s_enqueue(_queue, buffer, 0, 0);
        }

        private void Captured(nint buffer)
        {
            byte* b = (byte*)buffer;
            int frames = (int)(*(uint*)(b + BufferByteSize) / (Channels * 4));
            ((CaptureHandler)_handler!)(new ReadOnlySpan<float>(*(void**)(b + BufferData), frames * Channels));
            s_enqueue(_queue, buffer, 0, 0);
        }

        [UnmanagedCallersOnly]
        private static void OutputCallback(nint self, nint queue, nint buffer) => Callback(self, buffer, output: true);

        [UnmanagedCallersOnly]
        private static void InputCallback(nint self, nint queue, nint buffer, nint startTime, uint packets, nint descriptions) => Callback(self, buffer, output: false);

        private static void Callback(nint self, nint buffer, bool output)
        {
            if (GCHandle.FromIntPtr(self).Target is not QueueStream stream || stream._stopping || stream._handler is null) return;
            try
            {
                if (output) stream.Fill(buffer);
                else stream.Captured(buffer);
            }
            catch (Exception ex)
            {
                stream._stopping = true;
                stream._onError(ex);
            }
        }

        public void Dispose()
        {
            _stopping = true;
            if (_queue != 0)
            {
                s_stop(_queue, 1);
                s_dispose(_queue, 1); // (frees the buffers too)
                _queue = 0;
            }
            if (_self.IsAllocated) _self.Free();
        }
    }
}
