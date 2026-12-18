namespace WinForge.Models;

public sealed class HyperVTestSession
{
    public string VmName { get; set; } = "";
    public string IsoPath { get; set; } = "";
    public string TestDirectory { get; set; } = "";
    public string VhdxPath { get; set; } = "";
    public int Generation { get; set; } = 2;
    public long MemoryStartupBytes { get; set; }
    public int ProcessorCount { get; set; } = 2;
    public long VirtualDiskSizeBytes { get; set; }
    public bool SecureBootEnabled { get; set; } = true;
    public bool NetworkConnected { get; set; }
    public string VmState { get; set; } = "Off";
    public string UserVerdict { get; set; } = "Не проверено";
    public string Notes { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
