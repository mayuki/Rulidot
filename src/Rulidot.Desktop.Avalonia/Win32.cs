using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Rulidot.Desktop.Avalonia;

/// <summary>
/// The few Win32 calls the windows make on Windows beyond what Avalonia offers: the keyboard layout, the lock keys,
/// the system menu, and the messages of Windows' move and size loop.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class Win32
{
    public const uint WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232, WM_SYSCOMMAND = 0x0112;
    private const int VK_CAPITAL = 0x14, VK_NUMLOCK = 0x90;
    private const uint TPM_RETURNCMD = 0x0100;

    [LibraryImport("user32.dll")]
    private static partial nint GetKeyboardLayout(uint thread);

    [LibraryImport("user32.dll")]
    private static partial short GetKeyState(int vk);

    [LibraryImport("user32.dll")]
    private static partial nint GetSystemMenu(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool revert);

    [LibraryImport("user32.dll")]
    private static partial int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint tpm);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint hwnd, uint msg, nint wParam, nint lParam);

    /// <summary>The language of the current keyboard layout (0x0411: Japanese).</summary>
    public static int KeyboardLanguage() => (int)(GetKeyboardLayout(0) & 0xFFFF);

    /// <summary>Whether Caps Lock and Num Lock are on.</summary>
    public static (bool CapsLock, bool NumLock) Locks() => ((GetKeyState(VK_CAPITAL) & 1) != 0, (GetKeyState(VK_NUMLOCK) & 1) != 0);

    /// <summary>Shows the window's system menu at a point of the screen (device pixels) and runs what is picked.</summary>
    public static void ShowSystemMenu(nint hwnd, int x, int y)
    {
        int cmd = TrackPopupMenuEx(GetSystemMenu(hwnd, false), TPM_RETURNCMD, x, y, hwnd, 0);
        if (cmd != 0) PostMessage(hwnd, WM_SYSCOMMAND, cmd, 0);
    }
}
