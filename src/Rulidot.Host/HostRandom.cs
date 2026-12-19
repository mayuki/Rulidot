using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Rulidot.Host;

/// <summary>
/// Cryptographically secure random bytes from the operating system, without OpenSSL on Linux. There,
/// <see cref="RandomNumberGenerator"/> starts OpenSSL in the process the first time it is used (its libraries and
/// its configuration: some 2 to 3 ms), which a container's start would pay in both of its processes for a few bytes:
/// the command's new container ID, and the guest's entropy in the helper. The bytes are read from /dev/urandom, the
/// kernel's generator that OpenSSL seeds itself from, through the runtime's own file calls (a call of getrandom(2)
/// would first look for the C library by its names, which takes longer than the reading). Elsewhere, and where the
/// device cannot be read (a sandbox without /dev), they are <see cref="RandomNumberGenerator"/>'s.
/// </summary>
internal static class HostRandom
{
    private static volatile bool s_withoutDevice = !OperatingSystem.IsLinux();
    private static SafeFileHandle? s_device;

    /// <summary>Fills <paramref name="data"/> with random bytes.</summary>
    public static void Fill(Span<byte> data)
    {
        if (data.IsEmpty) return;
        if (!s_withoutDevice && TryReadDevice(data)) return;
        RandomNumberGenerator.Fill(data);
    }

    /// <summary><paramref name="count"/> random bytes.</summary>
    public static byte[] GetBytes(int count)
    {
        var bytes = new byte[count];
        Fill(bytes);
        return bytes;
    }

    private static bool TryReadDevice(Span<byte> data)
    {
        try
        {
            var device = s_device ?? Open();
            for (int done = 0; done < data.Length;)
            {
                int read = RandomAccess.Read(device, data[done..], 0);
                if (read <= 0) throw new IOException("/dev/urandom gave no bytes");
                done += read;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            s_withoutDevice = true;
            return false;
        }
    }

    // Opened once, for the process (a guest asks for its entropy again and again)
    private static SafeFileHandle Open()
    {
        var opened = File.OpenHandle("/dev/urandom", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var found = Interlocked.CompareExchange(ref s_device, opened, null);
        if (found is null) return opened;
        opened.Dispose();
        return found;
    }
}
