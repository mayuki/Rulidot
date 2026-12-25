using System.Reflection;
using Rulidot.Runtime.Execution;

namespace Rulidot.Host;

/// <summary>
/// A part of a kernel that is not Linux and not the host's either: C# that the kernel's side brings, in the kernel's
/// own assembly (eng/update-kernel puts it there), and that answers one of the kernel's import modules.
/// The import module identifies the control exports and the optional host services available to the part.
/// The standard kernel has a CPU and drivers for input, Ethernet, vsock, virtio, sound, shared memory, framebuffer, USB, Bluetooth, the camera, block and serial.
/// </summary>
/// <remarks>
/// <para>
/// The assembly records the provider for each import module (<see cref="CompiledModule.StaticImports"/>), and its
/// compiled code calls the provider directly. An instance provider is an object per instance of the kernel
/// (<see cref="WasmInstance.GetStaticImports"/>), which <c>void Attach(nint memory, ulong size)</c> tells where the
/// instance's memory is. It can also have
/// <c>void BindExports(Func&lt;string, Delegate&gt; exports)</c> to call back into its Linux instance and
/// <c>void BindHostServices(Func&lt;string, Delegate&gt; resolve)</c> to bind the host operations
/// offered to this module on this CPU. Resolvers are scoped to a machine and never stored in a snapshot.
/// </para>
/// <para>
/// What the host must know of a part before the kernel is instantiated it asks the part's type, by name: the static
/// properties <c>bool IsSupported</c> and <c>string Unsupported</c>.
/// </para>
/// <para>
/// Everything else is said through the kernel, as text in a page of the kernel's memory, by the kernel's exports
/// named after the import module M (for the repository's kernel: eng/kernel-modules). <c>M_words</c> gives the
/// page's address. <c>M_option</c>: the page has "name=value", something the machine was asked for; 0, or -1
/// with why in the page. <c>M_text(kind, index)</c>: a line of a kind into the page, and its length, or -1 for no
/// such line; kinds 0, what the part is in a few words; 1, what the log should say when it starts; 2, what it
/// did; 3, what it counts, "name=number". <c>M_close</c>: the instance runs no more. The instances of an SMP
/// kernel have one memory and so one page: the host uses it for one of them at a time.
/// </para>
/// </remarks>
internal sealed class KernelPart
{
    private static T Static<T>(Type type, string property) => (T)type.GetProperty(property, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    /// <summary>Whether this process can have a part.</summary>
    public static bool IsSupported(Type provider) => Static<bool>(provider, "IsSupported");

    /// <summary>Why not, for the log.</summary>
    public static string Unsupported(Type provider) => Static<string>(provider, "Unsupported");

    private const int TextDescription = 0, TextNotes = 1, TextReport = 2, TextCounters = 3;

    private WasmInstance? _instance;
    private Func<int>? _option;
    private Func<int, int, int>? _text;
    private Action? _close;
    private ulong _words;

    /// <param name="module">The import module it answers.</param>
    public KernelPart(string module) => Module = module;

    /// <summary>The import module it answers.</summary>
    public string Module { get; }

    /// <summary>It in a few words, for the log, as the part says it once its instance of the kernel is there.</summary>
    public string? Description { get; private set; }

    /// <summary>What the log should say of it when it starts.</summary>
    public string[] Notes { get; private set; } = [];

    /// <summary>
    /// The instantiated kernel, before it runs: the part is told what the machine was asked for, through the
    /// kernel, and says what it is. It is first told where the kernel's memory is.
    /// </summary>
    /// <param name="options">What the machine was asked for, by names that a part knows or leaves alone.</param>
    /// <exception cref="ArgumentException">The part has no such value of an option; the message is the part's.</exception>
    public unsafe void Start(WasmInstance instance, IReadOnlyDictionary<string, string> options, Func<string, Delegate>? services)
    {
        // (a provider of static methods has no object to attach)
        object? told = instance.GetStaticImports(Module);
        told?.GetType().GetMethod("Attach")!.Invoke(told, [(nint)instance.Memory.Pointer, instance.Memory.Size]);
        // A driver can call typed Linux bindings in its own instance. A restored machine gets
        // fresh delegates here too, before resuming at kw_resume instead of its initcalls.
        if (told?.GetType().GetMethod("BindExports", [typeof(Func<string, Delegate>)]) is { } bind)
            bind.Invoke(told, [new Func<string, Delegate>(instance.GetFunction<Delegate>)]);
        if (services is not null && told?.GetType().GetMethod("BindHostServices", [typeof(Func<string, Delegate>)]) is { } connect)
            connect.Invoke(told, [services]);
        foreach (string export in (string[])["words", "option", "text", "close"])
        {
            if (!instance.HasExport($"{Module}_{export}"))
                throw new InvalidOperationException($"the kernel has no export {Module}_{export}: its host has no way to speak with the kernel's part for its imports of \"{Module}\" (a kernel built before that part spoke through the kernel)");
        }
        _words = (ulong)instance.GetFunction<Func<long>>($"{Module}_words")();
        _option = instance.GetFunction<Func<int>>($"{Module}_option");
        _text = instance.GetFunction<Func<int, int, int>>($"{Module}_text");
        _close = instance.GetFunction<Action>($"{Module}_close");
        lock (instance.Memory)
        {
            foreach (var (name, value) in options)
            {
                instance.Memory.Write(_words, [.. System.Text.Encoding.UTF8.GetBytes($"{name}={value}"), 0]);
                if (_option() != 0) throw new ArgumentException(instance.Memory.ReadCString(_words, PageSize), nameof(options));
            }
            // (from here on it is asked for its lines, which makes it what it was asked to be)
            _instance = instance;
        }
        if (Lines(TextDescription) is [string said, ..]) Description = said;
        Notes = Lines(TextNotes);
    }

    /// <summary>
    /// Something more that the part must know before the kernel runs, or the same again with another value: said
    /// as an option is (<see cref="Start"/>).
    /// </summary>
    /// <exception cref="ArgumentException">The part has no such value of the option; the message is the part's.</exception>
    public void Tell(string name, string value)
    {
        if (_instance is not { } instance) return;
        lock (instance.Memory)
        {
            instance.Memory.Write(_words, [.. System.Text.Encoding.UTF8.GetBytes($"{name}={value}"), 0]);
            if (_option!() != 0) throw new ArgumentException(instance.Memory.ReadCString(_words, PageSize), nameof(value));
        }
    }

    private const int PageSize = 4096;

    // (the lines of a kind: made by the part at the first, read out of the page one by one)
    private string[] Lines(int kind)
    {
        if (_instance is not { } instance) return [];
        List<string> lines = [];
        lock (instance.Memory)
        {
            for (int index = 0; _text!(kind, index) >= 0; index++) lines.Add(instance.Memory.ReadCString(_words, PageSize));
        }
        return [.. lines];
    }

    /// <summary>What it counts, by its own names.</summary>
    public IReadOnlyDictionary<string, long> Counters
    {
        get
        {
            var counters = new Dictionary<string, long>();
            foreach (string line in Lines(TextCounters))
            {
                int eq = line.LastIndexOf('=');
                if (eq > 0 && long.TryParse(line.AsSpan(eq + 1), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out long count))
                    counters[line[..eq]] = count;
            }
            return counters;
        }
    }

    /// <summary>What it did, as lines for the log.</summary>
    public string[] Report() => Lines(TextReport);

    /// <summary>The instance of the kernel runs no more: the part lets go of what it holds. Nothing is asked of it afterwards.</summary>
    public void Close()
    {
        if (_instance is not { } instance) return;
        _instance = null;
        lock (instance.Memory) _close!();
    }
}
