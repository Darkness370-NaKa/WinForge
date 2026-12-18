using System.IO;
namespace WinForge.Models;

public sealed class ImageWorkspace
{
    public string RootPath { get; init; } = "";
    public string IsoRootPath => Path.Combine(RootPath, "ISO");
    public string MountPath => Path.Combine(RootPath, "Mount");
    public string InstallWimPath => Path.Combine(IsoRootPath, "sources", "install.wim");
    public string SourceIsoPath { get; init; } = "";
    public string SelectedImageName { get; init; } = "";
    public int MountIndex { get; init; } = 1;
    public bool IsMounted { get; set; }
}
