// SPDX-License-Identifier: GPL-2.0-only
// Device definitions and host protocol from unkernel's kwinput.c (Copyright 2026 Pooya Parsa).
namespace Rulidot.Kernel.Modules;

/// <summary>The standard keyboard, relative mouse and absolute pointer for Linux evdev.</summary>
internal sealed class KwInput : IInputDriver
{
    private const ushort Vendor = 0x6b77;
    private const int BtnLeft = 0x110, BtnRight = 0x111, BtnMiddle = 0x112;
    private const int RelWheel = 8;

    public void Configure(InputSetup devices)
    {
        var keyboard = devices.Create(0, "kwinput keyboard", "kwinput/input0", Vendor, 1);
        for (int key = 1; key < 0x100; key++) keyboard.Key(key); // KEY_ESC .. BTN_MISC - 1

        var mouse = devices.Create(1, "kwinput mouse", "kwinput/input1", Vendor, 2);
        mouse.Relative(0);
        mouse.Relative(1);
        Buttons(mouse);

        // No BTN_TOUCH or INPUT_PROP_DIRECT. libinput sees an absolute pointer.
        var tablet = devices.Create(2, "kwinput tablet", "kwinput/input2", Vendor, 3);
        tablet.Absolute(0, 0, 32767);
        tablet.Absolute(1, 0, 32767);
        Buttons(tablet);
    }

    private static void Buttons(InputDevice device)
    {
        device.Relative(RelWheel);
        device.Key(BtnLeft);
        device.Key(BtnRight);
        device.Key(BtnMiddle);
    }

    public int Change(int mask, int slot, bool open) => open ? mask | (1 << slot) : mask & ~(1 << slot);

    public void Interrupt(InputEvents events)
    {
        while (true)
        {
            var batch = events.Read();
            foreach (ref readonly var e in batch) events.Report(e);
            if (batch.Length < InputEvents.BatchSize) return;
        }
    }
}
