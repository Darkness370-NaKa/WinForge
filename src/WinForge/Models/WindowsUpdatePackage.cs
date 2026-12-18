using System.IO;
using System.Text.Json.Serialization;
namespace WinForge.Models;
public sealed class WindowsUpdatePackage
{
    public string FilePath { get; set; } = "";
    public bool IsEnabled { get; set; } = true;
    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(FilePath)) return "(не задано)";
            var normalized = FilePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Directory.Exists(FilePath) ? Path.GetFileName(normalized) : Path.GetFileName(FilePath);
        }
    }
    [JsonIgnore]
    public string PackageType => Directory.Exists(FilePath) ? "Набор" :
        Path.GetExtension(FilePath).ToLowerInvariant() switch { ".msu" => "MSU", ".cab" => "CAB", _ => "Неизвестен" };
}
