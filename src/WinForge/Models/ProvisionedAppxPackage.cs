namespace WinForge.Models;

public sealed class ProvisionedAppxPackage
{
    public string PackageName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Version { get; set; } = "";
    public string Architecture { get; set; } = "";
    public string ResourceId { get; set; } = "";
    public string PackageKind { get; set; } = "Неизвестен";
    public string ManifestPath { get; set; } = "";
    public bool ManifestFound { get; set; }
    public bool IsSystemPackage { get; set; }
    public bool IsFramework { get; set; }
    public bool IsResourcePackage { get; set; }
    public bool IsSelected { get; set; }
    public List<string> Dependencies { get; set; } = [];
    public List<string> RequiredBy { get; set; } = [];

    public string FriendlyName => string.IsNullOrWhiteSpace(DisplayName)
        ? PackageName
        : DisplayName;

    public string DependencySummary =>
        Dependencies.Count == 0 ? "—" : string.Join(", ", Dependencies);

    public string RequiredBySummary =>
        RequiredBy.Count == 0 ? "—" : string.Join(", ", RequiredBy);

    public bool IsProtected => IsSystemPackage || IsFramework || IsResourcePackage;

    public bool CanRemoveProvisioning => !IsProtected && RequiredBy.Count == 0;

    public string RemovalAssessment
    {
        get
        {
            if (IsSystemPackage) return "Системный пакет — удаление заблокировано";
            if (IsFramework) return "Framework — удаление заблокировано";
            if (IsResourcePackage) return "Resource package — удаление заблокировано";
            if (RequiredBy.Count > 0) return $"Нужен другим пакетам: {RequiredBy.Count}";
            if (!ManifestFound) return "Manifest не найден — проверьте вручную";
            return "Зависимые пакеты не обнаружены";
        }
    }
}
