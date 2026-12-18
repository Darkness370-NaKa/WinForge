namespace WinForge.Models;

public sealed record HyperVTestPlan(
    string VmName,
    string IsoPath,
    string VmDirectory,
    string VhdxPath,
    int Generation,
    long MemoryStartupBytes,
    int ProcessorCount,
    long VirtualDiskSizeBytes,
    bool SecureBootEnabled,
    bool ConnectNetwork);
