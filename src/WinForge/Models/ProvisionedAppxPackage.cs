namespace WinForge.Models;

public sealed class ProvisionedAppxPackage
{
    public string PackageName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Version { get; set; } = "";
    public string Architecture { get; set; } = "";
    public string ResourceId { get; set; } = "";
    public bool IsSelected { get; set; }

    public string FriendlyName => string.IsNullOrWhiteSpace(DisplayName)
        ? PackageName
        : DisplayName;
}
