using System.IO;
using System.Text.Json.Serialization;

namespace WinForge.Models;

public sealed class InstallerPackage
{
    public string FilePath { get; set; } = "";
    public string Arguments { get; set; } = "";
    public bool IsEnabled { get; set; } = true;

    [JsonIgnore]
    public string FileName => Path.GetFileName(FilePath);

    [JsonIgnore]
    public string Type => Path.GetExtension(FilePath).Equals(".msi", StringComparison.OrdinalIgnoreCase)
        ? "MSI"
        : "EXE";
}
