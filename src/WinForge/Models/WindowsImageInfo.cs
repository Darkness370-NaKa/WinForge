namespace WinForge.Models;

public sealed class WindowsImageInfo
{
    public int Index { get; init; }
    public string Name { get; init; } = "Unknown Windows edition";
    public string Description { get; init; } = "";
    public long? SizeBytes { get; init; }
    public string SourceFormat { get; init; } = "WIM";

    public string DisplayName => $"Индекс {Index} — {Name}";

    public override string ToString() => DisplayName;
}
