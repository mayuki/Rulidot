using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Rulidot.Kernel.Modules.Shm;

namespace Rulidot.Kernel.Modules.Test;

public class RulidotShmDriverTests
{
    private const int Readable = 1, Writable = 2, Sealed = 4;
    private const int OpOpen = 1, OpCreate = 2, OpRefresh = 3, OpCheck = 4, OpClose = 5;
    private const long Client = 0x7000, Other = 0x7100;

    private sealed class GuestFile(long handle, long size, int mode)
    {
        public readonly long Handle = handle;
        public long Size = size;
        public int Mode = mode;
        public int References;
        public bool Moved;
        public int PinError;
        // Where its first page lies. Past 4 GiB, as in a machine of more memory.
        public ulong Base = 0x1_2340_0000;
    }

    private sealed record Announced(int Flags, int Generation, long Size, ulong[] Pages);

    /// <summary>
    /// Linux as the driver sees it, over a block of memory that stands for the kernel's: every delegate is
    /// checked against the ABI the linker checks. The CPUs' drivers share it, as they share the kernel.
    /// </summary>
    private sealed unsafe class Kernel : IDisposable
    {
        private const int Size = 1 << 20, StateAddress = 64, ArgumentAddress = 256;
        private readonly byte* _memory = (byte*)NativeMemory.AllocZeroed(Size);
        private long _top = 4096, _nextFile = 0x9000, _nextPins = 1;
        private int _nextId = 1;
        public readonly HashSet<long> Allocated = [], Tables = [];
        public readonly SortedDictionary<int, long> Ids = [];
        public readonly Dictionary<long, GuestFile> Files = [];
        public readonly Dictionary<string, GuestFile> Names = [];
        public readonly Dictionary<int, GuestFile> Descriptors = [];
        public readonly Dictionary<long, (GuestFile File, long Start, long Pages)> Pinned = [];
        public readonly Queue<byte[]> Requests = new();
        public readonly List<(int Tag, int Result)> Replies = [];
        public readonly Dictionary<int, Announced> Exports = [];
        public readonly List<string> Log = [];
        public int Locked, Queued, HostInit, RequestError, RegisterError, OpenError;
        public bool NoIds, NoTable, NoMemory;
        public long Ram = 2000;

        public Span<byte> Memory => new(_memory, Size);
        public void Dispose() => NativeMemory.Free(_memory);

        public GuestFile File(string? name, long size, int mode = Readable | Writable, int fd = -1)
        {
            var file = new GuestFile(_nextFile += 0x100, size, mode);
            Files.Add(file.Handle, file);
            if (name is not null) Names.Add(name, file);
            if (fd >= 0) Descriptors.Add(fd, file);
            return file;
        }

        private long Allocate(long bytes, HashSet<long> kind)
        {
            if (NoMemory) return 0;
            long address = _top;
            _top += (bytes + 15) & ~15;
            Assert.True(_top <= Size);
            Memory.Slice((int)address, (int)bytes).Clear();
            kind.Add(address);
            return address;
        }

        public RulidotShmDriver Bind(bool host = true)
        {
            var driver = ShmProvider.Open();
            var exports = new Dictionary<string, Delegate>
            {
                ["state"] = new Func<long>(() => StateAddress),
                ["ram_pages"] = new Func<long>(() => Ram),
                ["request"] = new Func<int>(() => RequestError),
                ["unrequest"] = new Action(() => Log.Add("unrequest")),
                ["register_device"] = new Func<int>(() => RegisterError),
                ["queue"] = new Action(() => Queued++),
                ["lock"] = new Action(() => Assert.Equal(1, ++Locked)),
                ["unlock"] = new Action(() => Assert.Equal(0, --Locked)),
                ["alloc"] = new Func<int, long>(size => Allocate(size, Allocated)),
                ["free"] = new Action<long>(address => Assert.True(Allocated.Remove(address))),
                ["table"] = new Func<long, long>(pages => NoTable ? 0 : Allocate(pages * 8, Tables)),
                ["table_free"] = new Action<long>(address => Assert.True(Tables.Remove(address))),
                ["id_alloc"] = new Func<long, int>(record =>
                {
                    if (NoIds) return -12;
                    Ids.Add(_nextId, record);
                    return _nextId++;
                }),
                ["id_find"] = new Func<int, long>(id => Ids.GetValueOrDefault(id)),
                ["id_remove"] = new Action<int>(id => Assert.True(Ids.Remove(id))),
                ["id_next"] = new Func<int, int>(from => Ids.Keys.FirstOrDefault(id => id >= from)),
                ["open"] = new Func<long, int, int, long, long>((name, create, mode, size) =>
                {
                    var bytes = Memory[(int)name..];
                    string text = Encoding.UTF8.GetString(bytes[..bytes.IndexOf((byte)0)]);
                    Log.Add($"open {text} {create} {Convert.ToString(mode, 8)} {size}");
                    if (OpenError != 0) return OpenError;
                    if (create != 0) return Names.ContainsKey(text) ? -17 : Take(File(text, size));
                    return Names.TryGetValue(text, out var file) ? Take(file) : -2;
                }),
                ["file"] = new Func<int, long>(fd => Descriptors.TryGetValue(fd, out var file) ? file.Mode < 0 ? -22 : Take(file) : -9),
                ["put"] = new Action<long>(file => Assert.True(--Files[file].References >= 0)),
                ["size"] = new Func<long, long>(file => Files[file].Size),
                ["mode"] = new Func<long, int>(file => Files[file].Mode),
                ["pin"] = new Func<long, long, long, long, int>((file, start, size, pins) =>
                {
                    Assert.Equal(1, Locked);
                    var of = Files[file];
                    if (of.PinError != 0) return of.PinError;
                    long pages = (size + 4095) / 4096;
                    BinaryPrimitives.WriteInt64LittleEndian(Memory[(int)pins..], _nextPins);
                    BinaryPrimitives.WriteUInt64LittleEndian(Memory[((int)pins + 8)..], 0);
                    BinaryPrimitives.WriteUInt32LittleEndian(Memory[((int)pins + 16)..], (uint)pages);
                    Pinned.Add(_nextPins++, (of, start, pages));
                    Log.Add($"pin {start}+{size}");
                    return 0;
                }),
                ["unpin"] = new Action<long, int>((pins, dirty) =>
                {
                    Assert.True(Pinned.Remove(BinaryPrimitives.ReadInt64LittleEndian(Memory[(int)pins..]), out var held));
                    Log.Add($"unpin {held.Start}+{held.Pages} pages{(dirty != 0 ? " dirty" : "")}");
                }),
                ["moved"] = new Func<long, long, long, int>((pins, file, start) => Files[file].Moved ? 1 : 0),
                ["pages"] = new Func<long, long, long, long>((pins, table, count) =>
                {
                    var held = Pinned[BinaryPrimitives.ReadInt64LittleEndian(Memory[(int)pins..])];
                    for (long i = 0; i < count; i++)
                        BinaryPrimitives.WriteUInt64LittleEndian(Memory[(int)(table + i * 8)..], held.File.Base + (ulong)(held.Start + i * 4096));
                    return count;
                }),
            };
            Delegate Resolve(string name) => exports[name[(ShmProvider.ImportModule.Length + 1)..]];
            ShmProvider.CheckExports((name, type) => Assert.Equal(type, Resolve(name).GetType()));
            driver.Attach((nint)_memory, Size);
            driver.BindExports(Resolve);
            if (host) driver.BindHostServices(Host);
            return driver;

            long Take(GuestFile file)
            {
                file.References++;
                return file.Handle;
            }
        }

        // The host is asked and answered outside the lock, and told of pages under it.
        public Delegate Host(string name) => name switch
        {
            "Init" => new Func<int, int>(size => size == 280 ? HostInit : -22),
            "Request" => new Func<Span<byte>, int>(buffer =>
            {
                Assert.Equal(0, Locked);
                Assert.Equal(280, buffer.Length);
                if (!Requests.TryDequeue(out var request)) return 0;
                request.CopyTo(buffer);
                return request.Length;
            }),
            "Attach" => new Action<int, int, int, long, ReadOnlySpan<ulong>>((id, flags, generation, size, pages) =>
            {
                Assert.Equal(1, Locked);
                Exports[id] = new Announced(flags, generation, size, pages.ToArray());
                Log.Add($"attach {id} gen {generation}");
            }),
            "Detach" => new Action<int>(id =>
            {
                Assert.Equal(1, Locked);
                Assert.True(Exports.Remove(id));
                Log.Add($"detach {id}");
            }),
            "Reply" => new Action<int, int>((tag, result) =>
            {
                Assert.Equal(0, Locked);
                Replies.Add((tag, result));
            }),
            _ => throw new MissingMethodException(name),
        };

        /// <summary>Queues a request as the host does and runs the work item. Returns the reply.</summary>
        public int Ask(RulidotShmDriver driver, int op, int id = 0, uint flags = 0, ulong size = 0, string name = "")
        {
            var request = new byte[280];
            int tag = Replies.Count + 100;
            BinaryPrimitives.WriteInt32LittleEndian(request, op);
            BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(4), tag);
            BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(8), id);
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(12), flags);
            BinaryPrimitives.WriteUInt64LittleEndian(request.AsSpan(16), size);
            Encoding.UTF8.GetBytes(name, request.AsSpan(24));
            Requests.Enqueue(request);
            driver.Work();
            Assert.Equal(tag, Replies[^1].Tag);
            return Replies[^1].Result;
        }

        /// <summary>KWSHM_IOC_EXPORT with the argument where Linux copied it. Returns the result and what the driver filled in.</summary>
        public (int Result, ulong Size, int Id, uint Pages) Export(RulidotShmDriver driver, long client, int fd, uint flags = 0, ulong offset = 0, ulong length = 0)
        {
            var a = Memory.Slice(ArgumentAddress, 40);
            a.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(a, fd);
            BinaryPrimitives.WriteUInt32LittleEndian(a[4..], flags);
            BinaryPrimitives.WriteUInt64LittleEndian(a[8..], offset);
            BinaryPrimitives.WriteUInt64LittleEndian(a[16..], length);
            int result = driver.Export(client, ArgumentAddress);
            return (result, BinaryPrimitives.ReadUInt64LittleEndian(a[24..]), BinaryPrimitives.ReadInt32LittleEndian(a[32..]), BinaryPrimitives.ReadUInt32LittleEndian(a[36..]));
        }

        public (ulong Pinned, ulong Limit, long Request, uint Exports) State => (BinaryPrimitives.ReadUInt64LittleEndian(Memory[StateAddress..]),
            BinaryPrimitives.ReadUInt64LittleEndian(Memory[(StateAddress + 8)..]), BinaryPrimitives.ReadInt64LittleEndian(Memory[(StateAddress + 16)..]),
            BinaryPrimitives.ReadUInt32LittleEndian(Memory[(StateAddress + 24)..]));

        /// <summary>Nothing of the driver's is left in the kernel but its request buffer.</summary>
        public void AssertNothingHeld()
        {
            Assert.Empty(Ids);
            Assert.Empty(Pinned);
            Assert.Empty(Exports);
            Assert.Empty(Tables);
            Assert.Equal([State.Request], Allocated);
            Assert.All(Files.Values, file => Assert.Equal(0, file.References));
            Assert.Equal((0UL, 0U), (State.Pinned, State.Exports));
        }
    }

    private static (Kernel Kernel, RulidotShmDriver Driver) Started()
    {
        var kernel = new Kernel();
        var driver = kernel.Bind();
        Assert.Equal(0, driver.Init(4096));
        return (kernel, driver);
    }

    [Theory]
    [InlineData(-16, 0, "")]
    [InlineData(0, -12, "unrequest")]
    [InlineData(0, 0, "")]
    public void InitUnwindsOnlyAcquiredResources(int request, int register, string released)
    {
        using var kernel = new Kernel { RequestError = request, RegisterError = register };
        int error = request != 0 ? request : register;
        Assert.Equal(error, kernel.Bind().Init(4096));
        Assert.Equal(released, string.Join(',', kernel.Log));
        if (error != 0)
        {
            Assert.Empty(kernel.Allocated);
            Assert.Equal((0UL, 0UL, 0L, 0U), kernel.State);
            Assert.Equal(0, kernel.Queued);
            return;
        }
        // Half of RAM may be held. The host may have queued requests before the handler existed.
        Assert.Equal(1000UL, kernel.State.Limit);
        Assert.Equal([kernel.State.Request], kernel.Allocated);
        Assert.Equal(1, kernel.Queued);
    }

    [Fact]
    public void ADisabledDeviceNeedsNoLinuxCalls()
    {
        using var kernel = new Kernel { HostInit = -19 };
        var driver = ShmProvider.Open();
        driver.BindHostServices(kernel.Host);
        Assert.Equal(-19, driver.Init(4096));
        driver.Close();
        Assert.Throws<InvalidOperationException>(() => driver.Init(4096));
        // Another page size than the driver's is refused before anything is allocated.
        kernel.HostInit = 0;
        Assert.Equal(-22, kernel.Bind().Init(16384));
        Assert.Empty(kernel.Allocated);
    }

    [Fact]
    public void TheHostOpensAndCreatesFilesByName()
    {
        var (kernel, driver) = Started();
        using var _ = kernel;
        kernel.File("big", 3 * 4096 + 1);
        kernel.File("readonly", 100, Readable);

        // The page list names 64-bit addresses whole.
        int big = kernel.Ask(driver, OpOpen, name: "big");
        Assert.Equal(1, big);
        var announced = kernel.Exports[big];
        Assert.Equal((1, 1, 3L * 4096 + 1), (announced.Flags, announced.Generation, announced.Size));
        Assert.Equal([0x1_2340_0000UL, 0x1_2340_1000, 0x1_2340_2000, 0x1_2340_3000], announced.Pages);
        Assert.Equal((4UL, 1U), (kernel.State.Pinned, kernel.State.Exports));
        Assert.Equal(0, kernel.Exports[kernel.Ask(driver, OpOpen, name: "readonly")].Flags);

        // The mode and the size of a file to create are Linux's to apply. An empty file has no pages.
        int made = kernel.Ask(driver, OpCreate, flags: 0x1A4, size: 0, name: "made");
        Assert.Contains("open made 1 644 0", kernel.Log);
        Assert.Equal(new Announced(1, 1, 0, []), kernel.Exports[made] with { Pages = [] });
        Assert.Empty(kernel.Exports[made].Pages);
        Assert.Equal(-17, kernel.Ask(driver, OpCreate, size: 10, name: "made"));
        Assert.Equal(-27, kernel.Ask(driver, OpCreate, size: 1UL << 63, name: "huge"));

        // Only one path component reaches Linux, and its errors reach the host.
        int opens = kernel.Log.Count(line => line.StartsWith("open "));
        foreach (string name in (string[])["", ".", "..", "a/b", "/big", "../x"])
            Assert.Equal(-22, kernel.Ask(driver, OpOpen, name: name));
        Assert.Equal(opens, kernel.Log.Count(line => line.StartsWith("open ")));
        Assert.Equal(-2, kernel.Ask(driver, OpOpen, name: "missing"));
        kernel.OpenError = -95;
        Assert.Equal(-95, kernel.Ask(driver, OpOpen, name: "big"));
        Assert.Equal(-22, kernel.Ask(driver, 77));

        foreach (int id in (int[])[big, 2, made]) Assert.Equal(0, kernel.Ask(driver, OpClose, id));
        Assert.Equal(-2, kernel.Ask(driver, OpClose, big));
        kernel.AssertNothingHeld();
    }

    [Fact]
    public void ARefreshAnnouncesTheNewPagesBeforeItLetsTheOldGo()
    {
        var (kernel, driver) = Started();
        using var _ = kernel;
        var file = kernel.File("f", 2 * 4096);
        int id = kernel.Ask(driver, OpOpen, name: "f");

        Assert.Equal(0, kernel.Ask(driver, OpCheck, id));
        Assert.Equal(0, kernel.Ask(driver, OpRefresh, id));
        Assert.Equal(1, kernel.Exports[id].Generation);

        // Another size makes it stale, and so does a folio that left the file.
        file.Size = 5 * 4096;
        Assert.Equal(1, kernel.Ask(driver, OpCheck, id));
        kernel.Log.Clear();
        Assert.Equal(1, kernel.Ask(driver, OpRefresh, id));
        Assert.Equal(["pin 0+20480", $"attach {id} gen 2", "unpin 0+2 pages dirty"], kernel.Log);
        Assert.Equal((2, 5L * 4096, 5), (kernel.Exports[id].Generation, kernel.Exports[id].Size, kernel.Exports[id].Pages.Length));
        Assert.Equal(5UL, kernel.State.Pinned);
        Assert.Equal(0, kernel.Ask(driver, OpCheck, id));
        file.Moved = true;
        Assert.Equal(1, kernel.Ask(driver, OpCheck, id));
        Assert.Equal(1, kernel.Ask(driver, OpRefresh, id));
        file.Moved = false;
        Assert.Equal(1, kernel.Ask(driver, OpRefresh, id, flags: 1));
        Assert.Equal(4, kernel.Exports[id].Generation);

        // A refresh that fails leaves the export as it was: the file shrank again under the pin, or no table.
        file.Size = 4096;
        file.PinError = -11;
        Assert.Equal(-11, kernel.Ask(driver, OpRefresh, id));
        file.PinError = 0;
        kernel.NoTable = true;
        kernel.Log.Clear();
        Assert.Equal(-12, kernel.Ask(driver, OpRefresh, id));
        Assert.Equal(["pin 0+4096", "unpin 0+1 pages"], kernel.Log);
        Assert.Equal((4, 5L * 4096), (kernel.Exports[id].Generation, kernel.Exports[id].Size));
        Assert.Equal(5UL, kernel.State.Pinned);
        kernel.NoTable = false;
        Assert.Equal(1, kernel.Ask(driver, OpRefresh, id));
        Assert.Equal((5, 4096L), (kernel.Exports[id].Generation, kernel.Exports[id].Size));

        // The host lets go before the pages do.
        kernel.Log.Clear();
        Assert.Equal(0, kernel.Ask(driver, OpClose, id));
        Assert.Equal([$"detach {id}", "unpin 0+1 pages dirty"], kernel.Log);
        Assert.Equal(-2, kernel.Ask(driver, OpRefresh, id));
        Assert.Equal(-2, kernel.Ask(driver, OpCheck, id));
        kernel.AssertNothingHeld();
    }

    [Fact]
    public void AGuestProgramExportsAndReleasesByDescriptor()
    {
        var (kernel, driver) = Started();
        using var _ = kernel;
        kernel.File(null, 10 * 4096, fd: 3);
        kernel.File(null, 4096, Readable, fd: 4);
        kernel.File(null, 4096, Readable | Writable | Sealed, fd: 5);
        kernel.File(null, 4096, Writable, fd: 6);
        kernel.File(null, 4096, -1, fd: 7); // not a regular shmem file

        // A range of a file. The driver fills in the bytes, the id and the pages.
        var range = kernel.Export(driver, Client, 3, offset: 2 * 4096, length: 4097);
        Assert.Equal((0, 4097UL, 1, 2U), range);
        Assert.Equal(new Announced(3, 1, 4097, []), kernel.Exports[1] with { Pages = [] });
        Assert.Equal([0x1_2340_2000UL, 0x1_2340_3000], kernel.Exports[1].Pages);
        // A length of zero follows the file's size from the offset.
        var rest = kernel.Export(driver, Client, 3, offset: 4096);
        Assert.Equal((0, 9UL * 4096, 2, 9U), rest);
        kernel.Files.Values.First().Size = 4 * 4096;
        Assert.Equal(1, kernel.Ask(driver, OpRefresh, 2));
        Assert.Equal(3L * 4096, kernel.Exports[2].Size);
        Assert.Equal(0, kernel.Ask(driver, OpCheck, 1));

        // The host may write unless the program says otherwise, the descriptor is read-only or the file is sealed.
        Assert.Equal(2, kernel.Exports[kernel.Export(driver, Client, 3, flags: 1).Id].Flags);
        Assert.Equal(2, kernel.Exports[kernel.Export(driver, Other, 4).Id].Flags);
        Assert.Equal(2, kernel.Exports[kernel.Export(driver, Other, 5).Id].Flags);

        // What is refused holds nothing.
        var held = (kernel.State, kernel.Files.Values.Sum(f => f.References));
        Assert.Equal(-22, kernel.Export(driver, Client, 3, flags: 2).Result);
        Assert.Equal(-22, kernel.Export(driver, Client, 3, offset: 1UL << 63).Result);
        Assert.Equal(-22, kernel.Export(driver, Client, 3, length: 1UL << 63).Result);
        Assert.Equal(-22, kernel.Export(driver, Client, 3, offset: 100).Result);
        Assert.Equal(-22, kernel.Export(driver, Client, 3, offset: 8 * 4096).Result);
        Assert.Equal(-22, kernel.Export(driver, Client, 3, offset: 4096, length: 3 * 4096 + 1).Result);
        Assert.Equal(-9, kernel.Export(driver, Client, 99).Result);
        Assert.Equal(-22, kernel.Export(driver, Client, 7).Result);
        Assert.Equal(-13, kernel.Export(driver, Client, 6).Result);
        Assert.Equal(held, (kernel.State, kernel.Files.Values.Sum(f => f.References)));
        Assert.Equal(5U, kernel.State.Exports);

        // An export is its maker's to release. The host can refresh it and cannot close it.
        Assert.Equal(-1, kernel.Ask(driver, OpClose, 1));
        Assert.Equal(-2, driver.Release(Other, 1));
        Assert.Equal(-2, driver.Release(Client, 0));
        Assert.Equal(-2, driver.Release(Client, 99));
        Assert.Equal(0, driver.Release(Client, 1));
        Assert.Equal(-2, driver.Release(Client, 1));
        Assert.False(kernel.Exports.ContainsKey(1));

        // A /dev/kwshm file takes its exports with it, and nobody else's.
        int host = kernel.Ask(driver, OpCreate, size: 4096, name: "hosts");
        driver.Closed(Client);
        Assert.Equal([4, 5, host], kernel.Exports.Keys.Order());
        driver.Closed(Other);
        Assert.Equal([host], kernel.Exports.Keys);
        Assert.Equal(0, kernel.Ask(driver, OpClose, host));
        kernel.AssertNothingHeld();
    }

    [Fact]
    public void AnExportThatCannotBeMadeHoldsNothing()
    {
        var (kernel, driver) = Started();
        using var _ = kernel;
        var file = kernel.File("f", 600 * 4096, fd: 3);

        // Half of the 2000 pages of RAM may be held, the pages of a refresh in progress with them.
        Assert.Equal(1, kernel.Ask(driver, OpOpen, name: "f"));
        Assert.Equal(-12, kernel.Ask(driver, OpOpen, name: "f"));
        Assert.Equal(-12, kernel.Export(driver, Client, 3).Result);
        Assert.Equal(-12, kernel.Ask(driver, OpRefresh, 1, flags: 1));
        Assert.Equal(2, kernel.Export(driver, Client, 3, length: 400 * 4096).Id);
        Assert.Equal((1000UL, 2U), (kernel.State.Pinned, kernel.State.Exports));
        Assert.Equal(0, kernel.Ask(driver, OpClose, 1));
        Assert.Equal(0, driver.Release(Client, 2));

        // Linux has no pages, no id, no memory for the list or for the record.
        file.Size = 4096;
        file.PinError = -12;
        Assert.Equal(-12, kernel.Ask(driver, OpOpen, name: "f"));
        file.PinError = 0;
        kernel.NoIds = true;
        kernel.Log.Clear();
        Assert.Equal(-12, kernel.Export(driver, Client, 3).Result);
        Assert.Equal(["pin 0+4096", "unpin 0+1 pages"], kernel.Log);
        kernel.NoIds = false;
        kernel.NoTable = true;
        Assert.Equal(-12, kernel.Ask(driver, OpOpen, name: "f"));
        kernel.NoTable = false;
        kernel.NoMemory = true;
        Assert.Equal(-12, kernel.Ask(driver, OpOpen, name: "f"));
        kernel.NoMemory = false;
        kernel.AssertNothingHeld();

        // No more than 4096 exports at a time. Those of an empty file hold no pages.
        file.Size = 0;
        for (int i = 0; i < 4096; i++) Assert.Equal(0, kernel.Export(driver, Client, 3).Result);
        Assert.Equal(-28, kernel.Export(driver, Client, 3).Result);
        Assert.Equal(-28, kernel.Ask(driver, OpOpen, name: "f"));
        driver.Closed(Client);
        kernel.AssertNothingHeld();
    }

    [Fact]
    public void TheWorkItemYieldsAfterABatchAndAnInterruptQueuesIt()
    {
        var (kernel, driver) = Started();
        using var _ = kernel;
        Assert.Equal(1, kernel.Queued);
        driver.Interrupt();
        Assert.Equal(2, kernel.Queued);
        driver.Work(); // Nothing is queued.
        Assert.Empty(kernel.Replies);
        Assert.Equal(2, kernel.Queued);

        for (int i = 0; i < 17; i++)
        {
            var request = new byte[280];
            BinaryPrimitives.WriteInt32LittleEndian(request, OpCheck);
            BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(4), i);
            Array.Fill(request, (byte)'x', 24, 256); // A name without its end is given one.
            kernel.Requests.Enqueue(request);
        }
        driver.Work();
        Assert.Equal(16, kernel.Replies.Count);
        Assert.Equal(3, kernel.Queued);
        driver.Work();
        Assert.Equal(3, kernel.Queued);
        Assert.Equal(Enumerable.Range(0, 17).Select(tag => (tag, -2)), kernel.Replies);
    }

    [Fact]
    public void ARestoredDriverAndAnotherCpuWorkOnTheKernelsState()
    {
        var (kernel, driver) = Started();
        using var _ = kernel;
        var file = kernel.File("f", 2 * 4096, fd: 3);
        int hosts = kernel.Ask(driver, OpOpen, name: "f");
        int guests = kernel.Export(driver, Client, 3).Id;
        var state = kernel.State;

        // Restore binds fresh drivers to the memory the snapshot kept, and runs no Init.
        driver.Close();
        var restored = kernel.Bind();
        var secondary = kernel.Bind();
        Assert.Equal(state, kernel.State);
        Assert.Equal(0, kernel.Ask(restored, OpCheck, hosts));
        file.Size = 4096;
        Assert.Equal(1, kernel.Ask(restored, OpRefresh, hosts));
        Assert.Equal(2, kernel.Exports[hosts].Generation);

        // A program exports and releases on the CPU it runs on, which tells the host itself.
        var other = kernel.Export(secondary, Other, 3);
        Assert.Equal((0, 4096UL, 1U), (other.Result, other.Size, other.Pages));
        Assert.Equal(new Announced(3, 1, 4096, []), kernel.Exports[other.Id] with { Pages = [] });
        Assert.Equal(0, secondary.Release(Client, guests));
        secondary.Closed(Other);
        Assert.Equal(0, kernel.Ask(restored, OpClose, hosts));
        kernel.AssertNothingHeld();

        // A CPU without the host's services cannot tell it, and says so.
        Assert.Throws<InvalidOperationException>(() => kernel.Export(kernel.Bind(host: false), Client, 3));
    }

    [Fact]
    public unsafe void AddressesOutsideTheKernelsMemoryAreRefused()
    {
        var (kernel, driver) = Started();
        using var _ = kernel;
        Assert.Throws<InvalidOperationException>(() => driver.Export(Client, 0));
        Assert.Throws<InvalidOperationException>(() => driver.Export(Client, (1L << 32) + 256));
        Assert.Throws<InvalidOperationException>(() => driver.Export(Client, (1 << 20) - 39));
        Assert.Throws<InvalidOperationException>(() => driver.Export(Client, -8));
    }
}
