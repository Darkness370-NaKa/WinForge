using WinForge.Models;
namespace WinForge.Services;
public static class WindowsServicedPackageParser
{
    public static IReadOnlyList<WindowsServicedPackage> Parse(string? output)
    {
        var packages = new List<WindowsServicedPackage>();
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Read(string key) => fields.TryGetValue(key, out var value) ? value : "";
        void Flush()
        {
            if (!fields.TryGetValue("Package Identity", out var identity) || string.IsNullOrWhiteSpace(identity))
            { fields.Clear(); return; }
            packages.Add(new WindowsServicedPackage
            {
                Identity = identity, State = Read("State"),
                ReleaseType = Read("Release Type"), InstallTime = Read("Install Time")
            });
            fields.Clear();
        }
        foreach (var raw in (output ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            var separator = line.IndexOf(':');
            if (separator <= 0) continue;
            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (key.Equals("Package Identity", StringComparison.OrdinalIgnoreCase) && fields.ContainsKey("Package Identity"))
                Flush();
            if (key.Equals("Package Identity", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("State", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Release Type", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Install Time", StringComparison.OrdinalIgnoreCase))
                fields[key] = value;
        }
        Flush();
        return packages.GroupBy(x => x.Identity, StringComparer.OrdinalIgnoreCase).Select(x => x.First()).ToList();
    }
}
