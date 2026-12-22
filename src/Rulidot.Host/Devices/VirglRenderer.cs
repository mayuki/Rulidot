using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Rulidot.Devices;

/// <summary>
/// virglrenderer on the host's OpenGL: what turns the virgl command streams of a guest's Mesa (its virtio_gpu
/// driver) into GL calls, for <see cref="VirtioGpu"/>'s 3D. A native library (libvirglrenderer, which needs libepoxy),
/// loaded when it is found (<see cref="FindLibrary"/>) and driven from one thread, which owns the GL contexts and
/// makes every call into it.
/// </summary>
/// <remarks>
/// virglrenderer keeps one state a process, and a guest's resource and context ids are its own, so a process has one
/// renderer and one device holds it at a time (<see cref="TryAcquire"/>; <see cref="Release"/> resets it for the
/// next). Its thread and its GL contexts live as long as the process.
/// <para>
/// On macOS CGL supplies offscreen core contexts. On Windows WGL creates core contexts of the version
/// virglrenderer asks for, on a hidden window, all in one share group. libepoxy is not told about them
/// (epoxy_handle_external_wglMakeCurrent): it would resolve every GL function again after each switch, and all the
/// contexts are of one pixel format, so of one driver, whose functions the first resolution found.
/// </para>
/// <para>
/// Fences are polled (virgl_renderer_poll), as QEMU does, since virglrenderer's own thread for them needs what
/// Windows has not: after a batch of work, and while one is pending the thread waits on a GL sync object of its own
/// for at most a millisecond at a time, so the GPU finishing wakes it.
/// </para>
/// </remarks>
internal sealed unsafe class VirglRenderer
{
    /// <summary>struct iovec as virglrenderer has it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Iovec
    {
        public void* Base;
        public nuint Length;
    }

    /// <summary>struct virgl_renderer_resource_create_args.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ResourceCreateArgs
    {
        public uint Handle, Target, Format, Bind, Width, Height, Depth, ArraySize, LastLevel, Samples, Flags;
    }

    /// <summary>struct virgl_box (and virtio_gpu_box).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Box
    {
        public uint X, Y, Z, Width, Height, Depth;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GlContextParameters
    {
        public int Version;
        public byte Shared;
        public int Major, Minor, Compatibility;
    }

    // struct virgl_renderer_callbacks, version 4
    [StructLayout(LayoutKind.Sequential)]
    private struct Callbacks
    {
        public int Version;
        public delegate* unmanaged[Cdecl]<void*, uint, void> WriteFence;
        public delegate* unmanaged[Cdecl]<void*, int, GlContextParameters*, void*> CreateGlContext;
        public delegate* unmanaged[Cdecl]<void*, void*, void> DestroyGlContext;
        public delegate* unmanaged[Cdecl]<void*, int, void*, int> MakeCurrent;
        public void* GetDrmFd, WriteContextFence, GetServerFd, GetEglDisplay;
    }

    /// <summary>A capset the renderer has: its id (1 VIRGL, 2 VIRGL2), its newest version and its size in bytes.</summary>
    public readonly record struct Capset(uint Id, uint MaxVersion, uint MaxSize);

    private const uint GlRenderer = 0x1F01, GlVersion = 0x1F02;
    private const uint GlSyncGpuCommandsComplete = 0x9117, GlSyncFlushCommandsBit = 1;
    private const int MaxLogLines = 200;
    // How long work may run before fences that are pending are looked at again
    private static readonly long s_pollInterval = Stopwatch.Frequency / 2000;

    private static readonly Lock s_lock = new();
    private static VirglRenderer? s_instance;
    // Why the renderer could not start; it is not tried again
    private static string? s_failure;

    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly ManualResetEventSlim _started = new();
    private readonly string _path;
    private int _threadId;
    private string? _startFailure;
    private bool _leased;
    private Action<string> _log = _ => { };
    private Action<uint>? _fenceRetired;
    private int _logged;
    private long _lastPoll;

    // On the renderer's thread only
    private IGlContexts? _contexts;
    private nint _current;
    private Callbacks* _callbacks;
    private delegate* unmanaged<uint, uint, nint> _glFenceSync;
    private delegate* unmanaged<nint, uint, ulong, uint> _glClientWaitSync;
    private delegate* unmanaged<nint, void> _glDeleteSync;

    private delegate* unmanaged[Cdecl]<void*, int, Callbacks*, int> _init;
    private delegate* unmanaged[Cdecl]<void> _poll;
    private delegate* unmanaged[Cdecl]<void> _reset;
    private delegate* unmanaged[Cdecl]<uint, uint*, uint*, void> _getCapSet;
    private delegate* unmanaged[Cdecl]<uint, uint, void*, void> _fillCaps;
    private delegate* unmanaged[Cdecl]<uint, uint, byte*, int> _contextCreate;
    private delegate* unmanaged[Cdecl]<uint, void> _contextDestroy;
    private delegate* unmanaged[Cdecl]<int, int, void> _ctxAttachResource, _ctxDetachResource;
    private delegate* unmanaged[Cdecl]<ResourceCreateArgs*, Iovec*, uint, int> _resourceCreate;
    private delegate* unmanaged[Cdecl]<uint, void> _resourceUnref;
    private delegate* unmanaged[Cdecl]<int, Iovec*, int, int> _resourceAttachIov;
    private delegate* unmanaged[Cdecl]<int, Iovec**, int*, void> _resourceDetachIov;
    private delegate* unmanaged[Cdecl]<void*, int, int, int> _submitCmd;
    private delegate* unmanaged[Cdecl]<uint, uint, uint, uint, uint, Box*, ulong, Iovec*, int, int> _transferReadIov;
    private delegate* unmanaged[Cdecl]<uint, uint, int, uint, uint, Box*, ulong, Iovec*, uint, int> _transferWriteIov;
    private delegate* unmanaged[Cdecl]<int, uint, int> _createFence;
    private delegate* unmanaged[Cdecl]<int, Iovec*, uint, uint, int, int, int, int, void> _getRect;
    private delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, byte*, void*, void>, void*, void*, void> _setLogCallback;

    private VirglRenderer(string path) => _path = path;

    /// <summary>Prefer the versioned library produced by the setup scripts.</summary>
    private static readonly string[] s_names = OperatingSystem.IsMacOS()
        ? ["libvirglrenderer.1.dylib", "libvirglrenderer.dylib"]
        : ["libvirglrenderer-1.dll", "virglrenderer-1.dll", "virglrenderer.dll"];

    /// <summary>The runtime identifier whose build of the library this process loads, or null where 3D is not supported.</summary>
    public static string? RuntimeIdentifier => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 when OperatingSystem.IsMacOS() => "osx-arm64",
        Architecture.X64 when OperatingSystem.IsWindows() => "win-x64",
        Architecture.Arm64 when OperatingSystem.IsWindows() => "win-arm64",
        _ => null,
    };

    /// <summary>
    /// Finds the native library: in <paramref name="directory"/> when one is given, else in the directory the
    /// RULIDOT_VIRGLRENDERER environment variable names, in runtimes/RID/native of the application directory, in
    /// the application directory, or in artifacts/virglrenderer/RID of the current or the application directory or
    /// any of their parents. Null when it is not there.
    /// </summary>
    public static string? FindLibrary(string? directory = null)
    {
        if (RuntimeIdentifier is not { } rid) return null;
        if (directory is not null) return In(directory);
        if (Environment.GetEnvironmentVariable("RULIDOT_VIRGLRENDERER") is { Length: > 0 } env && In(env) is { } named) return named;
        if (In(Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native")) is { } packaged) return packaged;
        if (In(AppContext.BaseDirectory) is { } local) return local;
        foreach (var baseDir in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
            {
                if (In(Path.Combine(dir.FullName, "artifacts", "virglrenderer", rid)) is { } fetched) return fetched;
            }
        }
        return null;

        static string? In(string folder)
        {
            foreach (string name in s_names)
            {
                string candidate = Path.Combine(folder, name);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            return null;
        }
    }

    /// <summary>
    /// The process's renderer for one device, started when this is the first call: null, with the reason, when the
    /// library is not found, the host has no OpenGL it can use, or another device holds the renderer.
    /// </summary>
    /// <param name="directory">Where the native library is; null: <see cref="FindLibrary"/>'s places.</param>
    /// <param name="log">Takes the renderer's messages while the device holds it.</param>
    /// <param name="fenceRetired">
    /// Called on the renderer's thread when the GPU is done with everything before a fence
    /// (<see cref="CreateFence"/>), with that fence's id; a later fence's id may come without the earlier ones'.
    /// </param>
    public static VirglRenderer? TryAcquire(string? directory, Action<string> log, Action<uint> fenceRetired, out string reason)
    {
        lock (s_lock)
        {
            reason = "";
            if (s_instance is null)
            {
                if (s_failure is not null)
                {
                    reason = s_failure;
                    return null;
                }
                if (RuntimeIdentifier is null)
                {
                    reason = "3D requires Windows (x64 or arm64) or Apple silicon";
                    return null;
                }
                if (FindLibrary(directory) is not { } path)
                {
                    // Not remembered: another device may name a directory that has it
                    string setup = OperatingSystem.IsMacOS() ? "eng/build-virglrenderer-macos.sh" : "eng/fetch-virglrenderer";
                    reason = directory is null
                        ? $"virglrenderer was not found (run {setup} for artifacts/virglrenderer/{RuntimeIdentifier})"
                        : $"virglrenderer was not found in {directory}";
                    return null;
                }
                var renderer = new VirglRenderer(path) { _log = log };
                var thread = new Thread(renderer.Run) { IsBackground = true, Name = "virgl renderer" };
                thread.Start();
                renderer._started.Wait();
                if (renderer._startFailure is { } failure)
                {
                    reason = s_failure = failure;
                    return null;
                }
                s_instance = renderer;
            }
            if (s_instance._leased)
            {
                reason = "another machine of this process has the renderer";
                return null;
            }
            s_instance._leased = true;
            s_instance._log = log;
            s_instance._logged = 0;
            s_instance._fenceRetired = fenceRetired;
            return s_instance;
        }
    }

    /// <summary>
    /// The device is done: after the work it posted, every context and resource it made is destroyed, and another
    /// device may take the renderer. Not on the renderer's thread.
    /// </summary>
    public void Release()
    {
        Invoke(() =>
        {
            _reset();
            FencesPending = 0;
            _fenceRetired = null;
        });
        lock (s_lock)
        {
            _log = _ => { };
            _leased = false;
        }
    }

    /// <summary>The library that was loaded.</summary>
    public string LibraryPath => _path;

    /// <summary>The host's GL: its renderer and version strings.</summary>
    public string Description { get; private set; } = "";

    /// <summary>The capsets a guest is offered, VIRGL first.</summary>
    public IReadOnlyList<Capset> Capsets { get; private set; } = [];

    public bool IsRendererThread => Environment.CurrentManagedThreadId == _threadId;

    /// <summary>
    /// Fences made (<see cref="CreateFence"/>) and not retired yet, which the device counts: while there are any the
    /// thread keeps polling. On the renderer's thread only.
    /// </summary>
    public int FencesPending;

    /// <summary>Runs <paramref name="work"/> on the renderer's thread, after what was posted before. From any thread.</summary>
    public void Post(Action work)
    {
        _queue.Enqueue(work);
        _wake.Set();
    }

    /// <summary>Runs <paramref name="work"/> on the renderer's thread after what was posted before, and waits for it.</summary>
    public void Invoke(Action work)
    {
        if (IsRendererThread)
        {
            work();
            return;
        }
        using var done = new ManualResetEventSlim();
        Exception? failure = null;
        Post(() =>
        {
            try
            {
                work();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        });
        done.Wait();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    // ---- virglrenderer's calls: on the renderer's thread only ----

    public void FillCaps(uint id, uint version, Span<byte> destination)
    {
        fixed (byte* p = destination) _fillCaps(id, version, p);
    }

    public int ContextCreate(uint context, ReadOnlySpan<byte> name)
    {
        fixed (byte* p = name) return _contextCreate(context, (uint)name.Length, p);
    }

    /// <summary>virgl_renderer_reset: every context and resource is destroyed.</summary>
    public void Reset() => _reset();

    public void ContextDestroy(uint context) => _contextDestroy(context);
    public void ContextAttachResource(uint context, uint resource) => _ctxAttachResource((int)context, (int)resource);
    public void ContextDetachResource(uint context, uint resource) => _ctxDetachResource((int)context, (int)resource);
    public int ResourceCreate(ResourceCreateArgs args) => _resourceCreate(&args, null, 0);
    public void ResourceUnref(uint resource) => _resourceUnref(resource);

    /// <summary>The resource's bytes are these, which must stay where they are until <see cref="ResourceDetachBacking"/>.</summary>
    public int ResourceAttachBacking(uint resource, Iovec* iov, int count) => _resourceAttachIov((int)resource, iov, count);

    public void ResourceDetachBacking(uint resource)
    {
        Iovec* iov;
        int count;
        _resourceDetachIov((int)resource, &iov, &count);
    }

    /// <summary>A context's commands: whole 32-bit words, at an address that is a multiple of 8.</summary>
    public int Submit(uint context, ReadOnlySpan<byte> commands)
    {
        fixed (byte* p = commands) return _submitCmd(p, (int)context, commands.Length / 4);
    }

    /// <summary>TRANSFER_TO_HOST_3D: the box of the resource's backing into the host's resource.</summary>
    public int TransferWrite(uint resource, uint context, uint level, uint stride, uint layerStride, Box box, ulong offset)
        => _transferWriteIov(resource, context, (int)level, stride, layerStride, &box, offset, null, 0);

    /// <summary>TRANSFER_FROM_HOST_3D: the box of the host's resource into its backing.</summary>
    public int TransferRead(uint resource, uint context, uint level, uint stride, uint layerStride, Box box, ulong offset)
        => _transferReadIov(resource, context, level, stride, layerStride, &box, offset, null, 0);

    // ctx0 avoids changing a guest context's bindings. Always pass a separate
    // iovec: the guest may have newer, unsubmitted writes in its own pages.
    internal bool TransferCheckpoint(uint resource, Box box, Span<byte> bytes, bool upload)
    {
        fixed (byte* p = bytes)
        {
            var destination = new Iovec { Base = p, Length = (nuint)bytes.Length };
            return (upload
                ? _transferWriteIov(resource, 0, 0, 0, 0, &box, 0, &destination, 1)
                : _transferReadIov(resource, 0, 0, 0, 0, &box, 0, &destination, 1)) == 0;
        }
    }

    /// <summary>
    /// A fence after everything submitted so far: <c>fenceRetired</c> gets <paramref name="id"/>, or a later fence's,
    /// when the GPU is done with it. The caller counts it in <see cref="FencesPending"/>.
    /// </summary>
    public int CreateFence(uint id, uint context) => _createFence((int)id, context);

    /// <summary>
    /// Reads a whole 2D resource of 4 bytes a pixel: <paramref name="height"/> rows of <paramref name="width"/> * 4
    /// bytes, the row the guest has first first, a pixel's bytes as the resource's format has them.
    /// </summary>
    public void ReadPixels(uint resource, int width, int height, Span<byte> destination)
    {
        fixed (byte* p = destination)
        {
            var iov = new Iovec { Base = p, Length = (nuint)(width * height * 4) };
            _getRect((int)resource, &iov, 1, 0, 0, 0, width, height);
        }
    }

    // Replay runs inside Invoke before the guest resumes. Drain this batch here,
    // without posting any completions to the restored virtqueues.
    internal void CompleteReplayBatch()
    {
        bool done = false;
        var callback = _fenceRetired;
        _fenceRetired = _ => done = true;
        try
        {
            if (CreateFence(1, 0) != 0) throw new InvalidOperationException("Cannot fence VirGL replay");
            long start = Stopwatch.GetTimestamp();
            while (true)
            {
                Poll();
                if (done) return;
                if (Stopwatch.GetElapsedTime(start).TotalSeconds > 5) throw new TimeoutException("VirGL replay fence");
                WaitForGpu();
            }
        }
        finally { _fenceRetired = callback; }
    }

    // ---- The thread ----

    private void Run()
    {
        _threadId = Environment.CurrentManagedThreadId;
        try
        {
            Start();
        }
        catch (Exception ex)
        {
            _startFailure = ex.Message;
            _started.Set();
            return;
        }
        _started.Set();
        while (true)
        {
            while (_queue.TryDequeue(out var work))
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    Log($"[host] virgl: {ex.GetType().Name}: {ex.Message}");
                }
                if (FencesPending > 0 && Stopwatch.GetTimestamp() - _lastPoll > s_pollInterval) Poll();
            }
            if (FencesPending == 0)
            {
                _wake.WaitOne();
                continue;
            }
            Poll();
            if (FencesPending == 0 || !_queue.IsEmpty) continue;
            // Polling virgl switches to context 0. A new sync there may flush an
            // unrelated context. Give the already flushed guest fence a short
            // chance to complete first and accept new work throughout.
            long until = _lastPoll + Stopwatch.Frequency / 20000;
            do
            {
                Thread.Yield();
                Poll();
            } while (FencesPending > 0 && _queue.IsEmpty && _lastPoll < until);
            if (FencesPending > 0 && _queue.IsEmpty) WaitForGpu();
        }
    }

    private void Poll()
    {
        _poll();
        _lastPoll = Stopwatch.GetTimestamp();
    }

    /// <summary>Waits until the GPU is done with everything submitted, a millisecond at most: new work is then looked for again.</summary>
    private void WaitForGpu()
    {
        if (_current != 0 && _glFenceSync != null)
        {
            nint sync = _glFenceSync(GlSyncGpuCommandsComplete, 0);
            if (sync != 0)
            {
                _glClientWaitSync(sync, GlSyncFlushCommandsBit, 1_000_000);
                _glDeleteSync(sync);
                return;
            }
        }
        _wake.WaitOne(1);
    }

    private void Log(string message)
    {
        int n = ++_logged;
        if (n > MaxLogLines) return;
        _log(n == MaxLogLines ? "[host] virgl: more messages are not shown" : message);
    }

    private void Start()
    {
        // Windows dependencies are beside the DLL. CGL builds link libepoxy statically.
        nint library = NativeLibrary.Load(_path);
        _init = (delegate* unmanaged[Cdecl]<void*, int, Callbacks*, int>)NativeLibrary.GetExport(library, "virgl_renderer_init");
        _poll = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(library, "virgl_renderer_poll");
        _reset = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(library, "virgl_renderer_reset");
        _getCapSet = (delegate* unmanaged[Cdecl]<uint, uint*, uint*, void>)NativeLibrary.GetExport(library, "virgl_renderer_get_cap_set");
        _fillCaps = (delegate* unmanaged[Cdecl]<uint, uint, void*, void>)NativeLibrary.GetExport(library, "virgl_renderer_fill_caps");
        _contextCreate = (delegate* unmanaged[Cdecl]<uint, uint, byte*, int>)NativeLibrary.GetExport(library, "virgl_renderer_context_create");
        _contextDestroy = (delegate* unmanaged[Cdecl]<uint, void>)NativeLibrary.GetExport(library, "virgl_renderer_context_destroy");
        _ctxAttachResource = (delegate* unmanaged[Cdecl]<int, int, void>)NativeLibrary.GetExport(library, "virgl_renderer_ctx_attach_resource");
        _ctxDetachResource = (delegate* unmanaged[Cdecl]<int, int, void>)NativeLibrary.GetExport(library, "virgl_renderer_ctx_detach_resource");
        _resourceCreate = (delegate* unmanaged[Cdecl]<ResourceCreateArgs*, Iovec*, uint, int>)NativeLibrary.GetExport(library, "virgl_renderer_resource_create");
        _resourceUnref = (delegate* unmanaged[Cdecl]<uint, void>)NativeLibrary.GetExport(library, "virgl_renderer_resource_unref");
        _resourceAttachIov = (delegate* unmanaged[Cdecl]<int, Iovec*, int, int>)NativeLibrary.GetExport(library, "virgl_renderer_resource_attach_iov");
        _resourceDetachIov = (delegate* unmanaged[Cdecl]<int, Iovec**, int*, void>)NativeLibrary.GetExport(library, "virgl_renderer_resource_detach_iov");
        _submitCmd = (delegate* unmanaged[Cdecl]<void*, int, int, int>)NativeLibrary.GetExport(library, "virgl_renderer_submit_cmd");
        _transferReadIov = (delegate* unmanaged[Cdecl]<uint, uint, uint, uint, uint, Box*, ulong, Iovec*, int, int>)NativeLibrary.GetExport(library, "virgl_renderer_transfer_read_iov");
        _transferWriteIov = (delegate* unmanaged[Cdecl]<uint, uint, int, uint, uint, Box*, ulong, Iovec*, uint, int>)NativeLibrary.GetExport(library, "virgl_renderer_transfer_write_iov");
        _createFence = (delegate* unmanaged[Cdecl]<int, uint, int>)NativeLibrary.GetExport(library, "virgl_renderer_create_fence");
        _getRect = (delegate* unmanaged[Cdecl]<int, Iovec*, uint, uint, int, int, int, int, void>)NativeLibrary.GetExport(library, "virgl_renderer_get_rect");
        if (NativeLibrary.TryGetExport(library, "virgl_set_log_callback", out nint setLog))
            _setLogCallback = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, byte*, void*, void>, void*, void*, void>)setLog;

        _contexts = OperatingSystem.IsWindows() ? WglContexts.Create()
            : OperatingSystem.IsMacOS() ? new CglContexts()
            : throw new PlatformNotSupportedException();
        s_renderer = this;
        if (_setLogCallback != null) _setLogCallback(&OnLog, null, null);
        // virglrenderer keeps the pointer
        _callbacks = (Callbacks*)NativeMemory.AllocZeroed((nuint)sizeof(Callbacks));
        _callbacks->Version = 4;
        _callbacks->WriteFence = &OnWriteFence;
        _callbacks->CreateGlContext = &OnCreateGlContext;
        _callbacks->DestroyGlContext = &OnDestroyGlContext;
        _callbacks->MakeCurrent = &OnMakeCurrent;
        // The cookie, which the callbacks get back, must not be null: they do not use it
        int result = _init(_callbacks, 0, _callbacks);
        if (result != 0) throw new InvalidOperationException($"virgl_renderer_init failed ({result}) on {_contexts.Describe()}");
        if (_current == 0) throw new InvalidOperationException("virglrenderer made no GL context");

        Description = _contexts.Describe();
        var capsets = new List<Capset>();
        foreach (uint id in (ReadOnlySpan<uint>)[1, 2])
        {
            uint version = 0, size = 0;
            _getCapSet(id, &version, &size);
            // QEMU's rule: VIRGL always, VIRGL2 when the renderer has a version of it
            if (size != 0 && (id == 1 || version != 0)) capsets.Add(new Capset(id, version, size));
        }
        if (capsets.Count == 0) throw new InvalidOperationException("virglrenderer has no capset");
        Capsets = capsets;
        _glFenceSync = (delegate* unmanaged<uint, uint, nint>)_contexts.GetProcedure("glFenceSync");
        _glClientWaitSync = (delegate* unmanaged<nint, uint, ulong, uint>)_contexts.GetProcedure("glClientWaitSync");
        _glDeleteSync = (delegate* unmanaged<nint, void>)_contexts.GetProcedure("glDeleteSync");
        if (_glClientWaitSync == null || _glDeleteSync == null) _glFenceSync = null;
    }

    // The callbacks have no instance: the process has one renderer, this one from its start on
    private static VirglRenderer? s_renderer;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnLog(int level, byte* message, void* userData)
    {
        // Debug (0) and info (1) are the renderer's own narration
        if (level < 2 || s_renderer is not { } renderer) return;
        string text = Marshal.PtrToStringUTF8((nint)message)?.TrimEnd() ?? "";
        if (text.Length > 0) renderer.Log($"[host] virgl: {text}");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWriteFence(void* cookie, uint fence)
    {
        try
        {
            s_renderer?._fenceRetired?.Invoke(fence);
        }
        catch (Exception ex)
        {
            s_renderer?.Log($"[host] virgl: fence {fence}: {ex.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* OnCreateGlContext(void* cookie, int scanout, GlContextParameters* parameters)
    {
        if (s_renderer?._contexts is not { } contexts) return null;
        return (void*)contexts.CreateContext(parameters->Major, parameters->Minor, parameters->Compatibility != 0);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDestroyGlContext(void* cookie, void* context)
    {
        if (s_renderer is not { _contexts: { } contexts } renderer) return;
        if (renderer._current == (nint)context) renderer._current = 0;
        contexts.DestroyContext((nint)context);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnMakeCurrent(void* cookie, int scanout, void* context)
    {
        if (s_renderer is not { _contexts: { } contexts } renderer) return -1;
        if (!contexts.MakeCurrent((nint)context)) return -1;
        renderer._current = (nint)context;
        return 0;
    }

    private interface IGlContexts
    {
        nint CreateContext(int major, int minor, bool compatibility);
        void DestroyContext(nint context);
        bool MakeCurrent(nint context);
        string Describe();
        nint GetProcedure(string name);
    }

    // No drawable is needed. virglrenderer binds its own framebuffer objects.
    [SupportedOSPlatform("macos")]
    private sealed class CglContexts : IGlContexts
    {
        private const string OpenGl = "/System/Library/Frameworks/OpenGL.framework/OpenGL";
        private readonly nint _library = NativeLibrary.Load(OpenGl);
        private readonly nint _format;
        private readonly List<nint> _contexts = [];

        public CglContexts()
        {
            // kCGLPFAAccelerated, kCGLPFAOpenGLProfile, kCGLOGLPVersion_GL4_Core
            int* attributes = stackalloc int[] { 73, 99, 0x4100, 0 };
            int error = CGLChoosePixelFormat(attributes, out _format, out int count);
            if (error != 0 || count == 0 || _format == 0)
                throw new InvalidOperationException($"CGL: no accelerated OpenGL 4.1 pixel format ({error})");
        }

        public nint CreateContext(int major, int minor, bool compatibility)
        {
            if (compatibility || major > 4 || (major == 4 && minor > 1)) return 0;
            if (CGLCreateContext(_format, _contexts.Count == 0 ? 0 : _contexts[0], out nint context) != 0) return 0;
            _contexts.Add(context);
            return context;
        }

        public void DestroyContext(nint context)
        {
            if (context == 0 || !_contexts.Remove(context)) return;
            if (CGLGetCurrentContext() == context) MakeCurrent(0);
            CGLReleaseContext(context);
        }

        public bool MakeCurrent(nint context)
        {
            // CGL does not implicitly submit a context's pending changes to
            // shared textures when virgl switches to the readback context.
            nint previous = CGLGetCurrentContext();
            if (previous == context) return true;
            if (previous != 0) glFlush();
            return CGLSetCurrentContext(context) == 0;
        }

        public string Describe() => CGLGetCurrentContext() == 0 ? "no GL context"
            : $"{Marshal.PtrToStringUTF8(glGetString(GlRenderer))} (OpenGL {Marshal.PtrToStringUTF8(glGetString(GlVersion))})";
        public nint GetProcedure(string name) => NativeLibrary.TryGetExport(_library, name, out nint p) ? p : 0;

        [DllImport(OpenGl)] private static extern int CGLChoosePixelFormat(int* attributes, out nint format, out int count);
        [DllImport(OpenGl)] private static extern int CGLCreateContext(nint format, nint share, out nint context);
        [DllImport(OpenGl)] private static extern nint CGLGetCurrentContext();
        [DllImport(OpenGl)] private static extern int CGLSetCurrentContext(nint context);
        [DllImport(OpenGl)] private static extern void CGLReleaseContext(nint context);
        [DllImport(OpenGl)] private static extern void glFlush();
        [DllImport(OpenGl)] private static extern nint glGetString(uint name);
    }

    /// <summary>
    /// WGL contexts on a window that is never shown (a message-only one, which gets no broadcasts, so the thread needs
    /// no message loop), all in the share group of the first.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private sealed class WglContexts : IGlContexts
    {
        private const int ContextMajorVersion = 0x2091, ContextMinorVersion = 0x2092, ContextProfileMask = 0x9126;
        private const int CoreProfile = 1, CompatibilityProfile = 2;

        private readonly nint _dc;
        private readonly delegate* unmanaged<nint, nint, int*, nint> _createContextAttribs;
        private readonly List<nint> _contexts = [];
        private nint _current;

        private WglContexts(nint dc, delegate* unmanaged<nint, nint, int*, nint> createContextAttribs)
        {
            _dc = dc;
            _createContextAttribs = createContextAttribs;
        }

        public static WglContexts Create()
        {
            nint instance = GetModuleHandleW(null);
            fixed (char* name = "RulidotVirgl")
            {
                var windowClass = new WNDCLASSW
                {
                    style = 0x20, // CS_OWNDC
                    lpfnWndProc = NativeLibrary.GetExport(NativeLibrary.Load("user32"), "DefWindowProcW"),
                    hInstance = instance,
                    lpszClassName = name,
                };
                if (RegisterClassW(&windowClass) == 0) throw new InvalidOperationException($"OpenGL: RegisterClass failed ({Marshal.GetLastPInvokeError()})");
                nint window = CreateWindowExW(0, name, name, 0, 0, 0, 16, 16, -3 /* HWND_MESSAGE */, 0, instance, 0);
                if (window == 0) throw new InvalidOperationException($"OpenGL: CreateWindow failed ({Marshal.GetLastPInvokeError()})");
                nint dc = GetDC(window);
                // opengl32 has to be in the process before gdi32 is asked for a pixel format: with OpenGL on D3D12
                // (the only OpenGL of a Windows on Arm machine), a SetPixelFormat that itself brings opengl32 in
                // answers success and leaves the DC without a format, for good.
                wglGetCurrentContext();
                // Nothing is drawn to the window: every target is a framebuffer object
                var format = new PIXELFORMATDESCRIPTOR
                {
                    nSize = (ushort)sizeof(PIXELFORMATDESCRIPTOR),
                    nVersion = 1,
                    dwFlags = 0x4 | 0x20 | 0x1, // DRAW_TO_WINDOW, SUPPORT_OPENGL, DOUBLEBUFFER
                    cColorBits = 32,
                    cDepthBits = 24,
                    cStencilBits = 8,
                };
                int index = ChoosePixelFormat(dc, &format);
                if (index == 0 || SetPixelFormat(dc, index, &format) == 0) throw new InvalidOperationException($"OpenGL: no pixel format ({Marshal.GetLastPInvokeError()})");
                // wglCreateContextAttribsARB is asked of a context
                nint first = wglCreateContext(dc);
                if (first == 0 || wglMakeCurrent(dc, first) == 0) throw new InvalidOperationException($"OpenGL: wglCreateContext failed ({Marshal.GetLastPInvokeError()})");
                string description = DescribeCurrent();
                nint create = Procedure("wglCreateContextAttribsARB");
                wglMakeCurrent(0, 0);
                wglDeleteContext(first);
                if (create == 0) throw new InvalidOperationException($"OpenGL: {description} has no WGL_ARB_create_context");
                return new WglContexts(dc, (delegate* unmanaged<nint, nint, int*, nint>)create);
            }
        }

        private static string DescribeCurrent()
            => $"{Marshal.PtrToStringUTF8((nint)glGetString(GlRenderer))} (OpenGL {Marshal.PtrToStringUTF8((nint)glGetString(GlVersion))})";

        /// <summary>The current context's renderer and version.</summary>
        public string Describe() => _current == 0 ? "no GL context" : DescribeCurrent();

        private static nint Procedure(string name)
        {
            nint p;
            fixed (byte* utf8 = System.Text.Encoding.ASCII.GetBytes(name + "\0")) p = wglGetProcAddress(utf8);
            // Some drivers answer small numbers for what they have not
            return p is 0 or 1 or 2 or 3 or -1 ? 0 : p;
        }

        /// <summary>An extension function of the current context (0 when there is none).</summary>
        public nint GetProcedure(string name) => _current == 0 ? 0 : Procedure(name);

        public nint CreateContext(int major, int minor, bool compatibility)
        {
            int* attributes = stackalloc int[] { ContextMajorVersion, major, ContextMinorVersion, minor, ContextProfileMask, compatibility ? CompatibilityProfile : CoreProfile, 0 };
            nint context = _createContextAttribs(_dc, _contexts.Count > 0 ? _contexts[0] : 0, attributes);
            if (context != 0) _contexts.Add(context);
            return context;
        }

        public void DestroyContext(nint context)
        {
            if (context == 0 || !_contexts.Remove(context)) return;
            if (_current == context) MakeCurrent(0);
            wglDeleteContext(context);
        }

        public bool MakeCurrent(nint context)
        {
            if (wglMakeCurrent(context == 0 ? 0 : _dc, context) == 0) return false;
            _current = context;
            return true;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WNDCLASSW
        {
            public uint style;
            public nint lpfnWndProc;
            public int cbClsExtra, cbWndExtra;
            public nint hInstance, hIcon, hCursor, hbrBackground;
            public char* lpszMenuName, lpszClassName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PIXELFORMATDESCRIPTOR
        {
            public ushort nSize, nVersion;
            public uint dwFlags;
            public byte iPixelType, cColorBits, cRedBits, cRedShift, cGreenBits, cGreenShift, cBlueBits, cBlueShift, cAlphaBits, cAlphaShift,
                cAccumBits, cAccumRedBits, cAccumGreenBits, cAccumBlueBits, cAccumAlphaBits, cDepthBits, cStencilBits, cAuxBuffers, iLayerType, bReserved;
            public uint dwLayerMask, dwVisibleMask, dwDamageMask;
        }

        [DllImport("kernel32")] private static extern nint GetModuleHandleW(char* name);
        [DllImport("user32", SetLastError = true)] private static extern ushort RegisterClassW(WNDCLASSW* windowClass);
        [DllImport("user32", SetLastError = true)] private static extern nint CreateWindowExW(uint exStyle, char* className, char* windowName, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
        [DllImport("user32")] private static extern nint GetDC(nint window);
        [DllImport("opengl32")] private static extern nint wglGetCurrentContext();
        [DllImport("gdi32", SetLastError = true)] private static extern int ChoosePixelFormat(nint dc, PIXELFORMATDESCRIPTOR* format);
        [DllImport("gdi32", SetLastError = true)] private static extern int SetPixelFormat(nint dc, int index, PIXELFORMATDESCRIPTOR* format);
        [DllImport("opengl32", SetLastError = true)] private static extern nint wglCreateContext(nint dc);
        [DllImport("opengl32", SetLastError = true)] private static extern int wglMakeCurrent(nint dc, nint context);
        [DllImport("opengl32")] private static extern int wglDeleteContext(nint context);
        [DllImport("opengl32")] private static extern nint wglGetProcAddress(byte* name);
        [DllImport("opengl32")] private static extern byte* glGetString(uint name);
    }
}
