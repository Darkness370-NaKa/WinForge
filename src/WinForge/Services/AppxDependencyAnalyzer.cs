using System.IO;
using System.Security;
using System.Xml;
using System.Xml.Linq;
using WinForge.Models;

namespace WinForge.Services;

public sealed class AppxDependencyAnalyzer
{
    private static readonly string[] CriticalSystemPackageNames =
    [
        "Microsoft.Windows.StartMenuExperienceHost",
        "Microsoft.Windows.ShellExperienceHost",
        "Microsoft.Windows.CloudExperienceHost",
        "Microsoft.Windows.Search",
        "Microsoft.AAD.BrokerPlugin",
        "Microsoft.AccountsControl",
        "Microsoft.LockApp",
        "Microsoft.Windows.SecHealthUI",
        "MicrosoftWindows.Client.CBS",
        "Microsoft.Windows.OOBENetworkCaptivePortal",
        "Microsoft.Windows.OOBENetworkConnectionFlow"
    ];

    public IReadOnlyList<ProvisionedAppxPackage> Analyze(
        string mountDirectory,
        IEnumerable<ProvisionedAppxPackage> provisionedPackages,
        Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mountDirectory);

        var packages = provisionedPackages.ToList();
        foreach (var package in packages)
        {
            package.ManifestFound = false;
            package.ManifestPath = "";
            package.PackageKind = "Неизвестен";
            package.IsSystemPackage = false;
            package.IsFramework = false;
            package.IsResourcePackage = false;
            package.Dependencies.Clear();
            package.RequiredBy.Clear();
        }

        var manifests = ReadManifests(mountDirectory, log);
        var byIdentity = manifests
            .GroupBy(x => x.IdentityName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var package in packages)
        {
            var identityName = GetIdentityName(package.PackageName);
            if (byIdentity.TryGetValue(identityName, out var candidates))
            {
                // Never attach metadata from a different installed version of the same identity.
                var manifest = candidates.FirstOrDefault(x => MatchesVersion(package.Version, x.Version));
                if (manifest is null && candidates.Count == 1 && string.IsNullOrWhiteSpace(package.Version))
                    manifest = candidates[0];

                if (manifest is not null)
                {
                    package.ManifestFound = true;
                    package.ManifestPath = manifest.ManifestPath;
                    package.IsSystemPackage = manifest.IsSystemPackage;
                    package.IsFramework = manifest.IsFramework;
                    package.IsResourcePackage |= manifest.IsResourcePackage;
                    foreach (var dependency in manifest.Dependencies)
                        AddUnique(package.Dependencies, dependency);
                }
                else
                {
                    log?.Invoke($"Для {package.PackageName} не найден manifest с совпадающей версией. Зависимости не будут угаданы.");
                }
            }

            if (CriticalSystemPackageNames.Any(name =>
                    identityName.Equals(name, StringComparison.OrdinalIgnoreCase)))
                package.IsSystemPackage = true;

            if (!string.IsNullOrWhiteSpace(package.ResourceId) &&
                !package.ResourceId.Equals("~", StringComparison.OrdinalIgnoreCase))
                package.IsResourcePackage = true;

            package.PackageKind = package.IsSystemPackage ? "Системный"
                : package.IsFramework ? "Framework"
                : package.IsResourcePackage ? "Resource"
                : package.ManifestFound ? "Приложение"
                : "Неизвестен";
        }

        var byName = packages
            .GroupBy(x => GetIdentityName(x.PackageName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var source in packages)
        {
            foreach (var dependencyName in source.Dependencies)
            {
                if (!byName.TryGetValue(dependencyName, out var targets))
                    continue;

                foreach (var target in targets)
                    AddUnique(target.RequiredBy, source.PackageName);
            }
        }

        var manifestCount = packages.Count(x => x.ManifestFound);
        log?.Invoke($"Анализ Appx завершён: manifests найдены для {manifestCount} из {packages.Count} provisioned-пакетов.");
        log?.Invoke($"Найдено связей зависимостей: {packages.Sum(x => x.RequiredBy.Count)}.");

        return packages
            .OrderBy(x => x.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<AppxManifestInfo> ReadManifests(string mountDirectory, Action<string>? log)
    {
        var manifests = new List<AppxManifestInfo>();
        var windowsApps = Path.Combine(mountDirectory, "Program Files", "WindowsApps");
        var systemApps = Path.Combine(mountDirectory, "Windows", "SystemApps");

        ScanRoot(windowsApps, isSystemRoot: false, manifests, log);
        ScanRoot(systemApps, isSystemRoot: true, manifests, log);

        return manifests;
    }

    private static void ScanRoot(
        string root,
        bool isSystemRoot,
        ICollection<AppxManifestInfo> destination,
        Action<string>? log)
    {
        if (!Directory.Exists(root))
            return;

        string[] directories;
        try
        {
            directories = Directory.GetDirectories(root, "*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            log?.Invoke($"Не удалось перечислить каталог Appx {root}: {ex.Message}");
            return;
        }

        foreach (var directory in directories)
        {
            var manifestPath = Path.Combine(directory, "AppxManifest.xml");
            if (!File.Exists(manifestPath))
                continue;

            try
            {
                using var reader = XmlReader.Create(manifestPath, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    IgnoreComments = true,
                    IgnoreWhitespace = true
                });
                var document = XDocument.Load(reader);
                var identity = document.Descendants().FirstOrDefault(x => x.Name.LocalName == "Identity");
                var identityName = identity?.Attribute("Name")?.Value?.Trim();
                if (string.IsNullOrWhiteSpace(identityName))
                    continue;

                var properties = document.Descendants().FirstOrDefault(x => x.Name.LocalName == "Properties");
                var framework = ReadBoolean(properties, "Framework");
                var manifestResourceId = identity!.Attribute("ResourceId")?.Value;
                var resourcePackage = ReadBoolean(properties, "ResourcePackage")
                    || (!string.IsNullOrWhiteSpace(manifestResourceId)
                        && !manifestResourceId.Equals("~", StringComparison.OrdinalIgnoreCase));

                var dependencies = document.Descendants()
                    .Where(x => x.Name.LocalName == "PackageDependency")
                    .Select(x => x.Attribute("Name")?.Value?.Trim())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Cast<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                destination.Add(new AppxManifestInfo(
                    identityName,
                    identity.Attribute("Version")?.Value ?? "",
                    framework,
                    resourcePackage,
                    isSystemRoot,
                    manifestPath,
                    dependencies));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                       XmlException or SecurityException or ArgumentException)
            {
                log?.Invoke($"Manifest пропущен ({Path.GetFileName(directory)}): {ex.Message}");
            }
        }
    }

    private static bool ReadBoolean(XElement? parent, string localName)
    {
        var value = parent?.Elements().FirstOrDefault(x => x.Name.LocalName == localName)?.Value;
        return bool.TryParse(value, out var result) && result;
    }

    private static string GetIdentityName(string packageFullName)
    {
        var separator = packageFullName.IndexOf('_');
        return separator > 0 ? packageFullName[..separator] : packageFullName;
    }

    private static bool MatchesVersion(string packageVersion, string manifestVersion)
    {
        if (Version.TryParse(packageVersion, out var package) &&
            Version.TryParse(manifestVersion, out var manifest))
            return package == manifest;

        return false;
    }

    private static void AddUnique(ICollection<string> target, string value)
    {
        if (!target.Contains(value, StringComparer.OrdinalIgnoreCase))
            target.Add(value);
    }

    private sealed record AppxManifestInfo(
        string IdentityName,
        string Version,
        bool IsFramework,
        bool IsResourcePackage,
        bool IsSystemPackage,
        string ManifestPath,
        IReadOnlyList<string> Dependencies);
}
