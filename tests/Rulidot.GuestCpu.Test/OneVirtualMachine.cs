namespace Rulidot.GuestCpu.Test;

/// <summary>
/// The tests that run the guest's code in a virtual machine, one at a time: Windows gives a process's memory to one virtual
/// machine at a time, and the next one waits for the last to be gone.
/// </summary>
[CollectionDefinition(nameof(OneVirtualMachine))]
public class OneVirtualMachine
{
}
