# Bluetooth

A Linux Bluetooth adapter (`hci0`) for the guest, backed by a controller that the application supplies.

```csharp
using Rulidot;
using Rulidot.Devices;

await using var machine = LinuxMachine.Create(new LinuxMachineOptions { EnableBluetooth = true });
machine.Bluetooth!.Attach(new MyController()); // the guest gets hci0
await machine.StartAsync();
```

The guest's kernel has a plain HCI transport, the C# driver `rulidot-bt`. What sits behind it is a
controller: something that takes HCI packets from the guest and gives HCI packets back. Linux's
Bluetooth core and unmodified BlueZ (`bluetoothd`, `bluetoothctl`, `btmgmt`, `btmon`) run on it as on
a USB dongle. Rulidot ships the transport and no controller. An application brings an emulated
controller or passes a real controller's HCI through.

Without `EnableBluetooth` the kernel logs `rulidot-bt: no host Bluetooth` and registers nothing.
`LinuxMachine.Bluetooth` is then null.

## Write a controller

Implement [IBluetoothController](../src/Rulidot.Host/Devices/BluetoothHost.cs). Every packet is H4:
the packet type byte (1 command, 2 ACL, 3 SCO, 4 event, 5 ISO), then the HCI packet.

```csharp
sealed class MyController : IBluetoothController
{
    private BluetoothSink? _sink;

    public void Attach(BluetoothSink sink) => _sink = sink;
    public void Detach() => _sink = null;

    public bool Send(ReadOnlySpan<byte> packet)
    {
        if (packet is [1, 0x03, 0x0c, 0]) // HCI_Reset
            _sink!.Packet([4, 0x0e, 4, 1, 0x03, 0x0c, 0]); // Command Complete, success
        return true;
    }
}
```

| Member | Called | Meaning |
|---|---|---|
| `Bus` | at attach | What the guest reports as the adapter's bus (`Virtual` by default, `Usb`, `Uart`, `Sdio`, `Virtio`) |
| `Attach(sink)` | by `BluetoothHost.Attach` | Start. The controller's packets for the guest go to the sink |
| `Open()`, `Close()` | on the guest's kernel thread | The kernel opened or closed the adapter (power on and off, or its own setup) |
| `Send(packet)` | on the guest's kernel thread | A packet from the guest, in order. The span is guest memory and valid only during the call |
| `Detach()` | by `Detach`, a replacing `Attach` or the machine's end | Stop. The controller calls its sink no more |

The host calls one member at a time. `Send`, `Open` and `Close` must not block. A controller that has
to wait copies the packet and answers when it can. Returning false from `Send` refuses the packet:
the guest keeps it, with everything behind it, until the controller calls `BluetoothSink.Ready()`.

[BluetoothSink](../src/Rulidot.Host/Devices/BluetoothHost.cs) is callable from any thread, also from
inside `Send`.

| Member | Meaning |
|---|---|
| `Packet(packet)` | An event, ACL, SCO or ISO packet for the guest. It is copied. False when the controller is no longer attached or 1024 packets already wait for the guest |
| `Ready()` | The controller has room again after `Send` returned false |
| `Lost(reason)` | The controller is gone. The guest's adapter goes at once and the host calls `Detach()` from the thread pool, or from the next `Attach` or `Detach` when that comes first |

## Attach and detach

`machine.Bluetooth.Attach(controller)` works before `StartAsync` and while the machine runs. The
guest's kernel registers `hci0` when it learns of the controller and sets it up at once (HCI Reset,
then reads of its features, version and address). With no user in the guest it powers the adapter off
again two seconds later.

One controller is attached at a time. Attaching another detaches the first, and `Detach()` removes it.
The guest sees `hci0` go and come back with its connections dropped, as when a dongle is unplugged.
Packets of the old controller never reach the new one: every attach has its own id, and the host
refuses the driver's calls for an id that is no longer attached.

`BluetoothHost.Controller`, `IsOpen`, `PacketsFromGuest` and `PacketsToGuest` report the current
state. The end of the machine detaches the controller.

## Snapshots

Nothing of a controller is in a snapshot. A restore needs `EnableBluetooth` as the snapshot had it.
The restored guest's adapter is replaced by what the new machine has attached: the kernel unregisters
the `hci0` of the snapshot and registers a new one, so connections from before fail. A restored
machine without a controller only loses the adapter.

## How it works

`rulidot-bt` replaces upstream unkernel's `kwbt.c` and keeps its protocol with the host.
[RulidotBtDriver](../kernel/modules/Bt/RulidotBtDriver.cs) is linked into the kernel's assembly. It
handles IRQ 14, follows attaches and detaches from a work item, orders what the guest sends and
checks what it receives. [Linux bindings](../kernel/patches/0025-kernel-managed-bt.patch) own the
`hci_dev`, the send queue, the work items and the driver's state, which a snapshot keeps.
[BluetoothHost](../src/Rulidot.Host/Devices/BluetoothHost.cs) registers eight typed services for
`rulidot_bt` on CPU 0. On SMP a send from another CPU queues the packet and raises the interrupt on
CPU 0, and the kernel's open and close calls run there. See
[Built-in C# kernel modules](kernel-modules.md#use-bluetooth).

Not here: an emulated controller such as upstream's `VirtualLeController` over Web Bluetooth, and a
pass-through of the host's own adapter.
