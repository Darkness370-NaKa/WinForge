using WinForge.Models;
using WinForge.Services;

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException($"FAILED: {message}");
}

static void WriteManifest(
    string root,
    string relativeFolder,
    string identityName,
    string extraProperties = "",
    string dependencies = "",
    string resourceId = "~")
{
    var folder = Path.Combine(root, relativeFolder);
    Directory.CreateDirectory(folder);
    var xml = $"""
        <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
          <Identity Name="{identityName}" Publisher="CN=Contoso" Version="1.0.0.0" ProcessorArchitecture="x64" ResourceId="{resourceId}" />
          <Properties>
            <DisplayName>{identityName}</DisplayName>
            {extraProperties}
          </Properties>
          {dependencies}
        </Package>
        """;
    File.WriteAllText(Path.Combine(folder, "AppxManifest.xml"), xml);
}

var tempRoot = Path.Combine(Path.GetTempPath(), $"WinForge.Tests.{Guid.NewGuid():N}");
try
{
    var windowsApps = Path.Combine(tempRoot, "Program Files", "WindowsApps");
    var systemApps = Path.Combine(tempRoot, "Windows", "SystemApps");

    WriteManifest(
        windowsApps,
        "Contoso.Editor_1.0.0.0_x64__publisher",
        "Contoso.Editor",
        "<Framework>false</Framework>",
        """
        <Dependencies>
          <PackageDependency Name="Contoso.Runtime" Publisher="CN=Contoso" MinVersion="1.0.0.0" />
        </Dependencies>
        """);

    WriteManifest(
        windowsApps,
        "Contoso.Runtime_1.0.0.0_x64__publisher",
        "Contoso.Runtime",
        "<Framework>true</Framework>");

    WriteManifest(
        windowsApps,
        "Contoso.Resources_1.0.0.0_neutral_en-US_publisher",
        "Contoso.Resources",
        "<ResourcePackage>true</ResourcePackage>",
        resourceId: "en-US");

    WriteManifest(
        systemApps,
        "Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy",
        "Microsoft.Windows.StartMenuExperienceHost");

    var packages = new[]
    {
        new ProvisionedAppxPackage
        {
            PackageName = "Contoso.Editor_1.0.0.0_x64__publisher",
            Version = "1.0.0.0",
            ResourceId = "~"
        },
        new ProvisionedAppxPackage
        {
            PackageName = "Contoso.Runtime_1.0.0.0_x64__publisher",
            Version = "1.0.0.0"
        },
        new ProvisionedAppxPackage
        {
            PackageName = "Contoso.Resources_1.0.0.0_neutral_en-US_publisher",
            Version = "1.0.0.0",
            ResourceId = "en-US"
        },
        new ProvisionedAppxPackage
        {
            PackageName = "Microsoft.Windows.StartMenuExperienceHost_1.0.0.0_neutral__publisher",
            Version = "1.0.0.0"
        },
        new ProvisionedAppxPackage
        {
            PackageName = "Contoso.Unknown_1.0.0.0_neutral__publisher",
            Version = "1.0.0.0"
        }
    };

    var analyzer = new AppxDependencyAnalyzer();
    var analyzed = analyzer.Analyze(tempRoot, packages);
    var editor = analyzed.Single(x => x.PackageName.StartsWith("Contoso.Editor_", StringComparison.Ordinal));
    var runtime = analyzed.Single(x => x.PackageName.StartsWith("Contoso.Runtime_", StringComparison.Ordinal));
    var resources = analyzed.Single(x => x.PackageName.StartsWith("Contoso.Resources_", StringComparison.Ordinal));
    var system = analyzed.Single(x => x.PackageName.StartsWith("Microsoft.Windows.StartMenuExperienceHost_", StringComparison.Ordinal));
    var unknown = analyzed.Single(x => x.PackageName.StartsWith("Contoso.Unknown_", StringComparison.Ordinal));

    Assert(editor.ManifestFound, "ordinary Appx manifest must be discovered");
    Assert(editor.PackageKind == "Приложение", "ResourceId '~' must not be misclassified as a resource package");
    Assert(editor.Dependencies.Contains("Contoso.Runtime"), "manifest PackageDependency must be parsed");
    Assert(runtime.RequiredBy.Contains(editor.PackageName), "reverse dependency edge must be built");
    Assert(runtime.IsFramework && runtime.IsProtected, "framework packages must be protected");
    Assert(resources.IsResourcePackage && resources.IsProtected, "resource packages must be protected");
    Assert(system.IsSystemPackage && system.IsProtected, "SystemApps packages must be protected");
    Assert(!unknown.ManifestFound && unknown.PackageKind == "Неизвестен", "missing manifests must be reported as unknown");

    const string appxOutput = """
        PackageName : Contoso.Editor_1.0.0.0_x64__publisher
        DisplayName : Contoso Editor
        Version : 1.0.0.0
        Architecture : x64
        ResourceId : ~

        PackageName : Contoso.Editor_1.0.0.0_x64__publisher
        DisplayName : Duplicate row
        Version : 1.0.0.0
        Architecture : x64
        ResourceId : ~
        """;
    var parsedPackages = ProvisionedAppxPackageParser.Parse(appxOutput);
    Assert(parsedPackages.Count == 1, "duplicate DISM Appx rows must be collapsed");
    Assert(parsedPackages[0].DisplayName == "Contoso Editor", "DISM DisplayName must be parsed");

    const string featureOutput = """
        Feature Name : NetFx3
        State : Enabled

        Feature Name : SMB1Protocol
        State : Disabled with Payload Removed

        Feature Name : Printing-Foundation-Features
        State : Disabled
        """;
    var features = WindowsOptionalFeatureParser.Parse(featureOutput);
    Assert(features.Count == 3, "all optional features must be parsed");
    Assert(features.Single(x => x.Name == "NetFx3").IsEnabled, "enabled feature state must be recognized");
    Assert(features.Single(x => x.Name == "SMB1Protocol").IsPayloadRemoved, "removed payload state must be recognized");
    Assert(features.Single(x => x.Name == "Printing-Foundation-Features").StateLabel == "Отключён", "state label must be localized");

    var testIso = Path.Combine(tempRoot, "Windows-test.iso");
    File.WriteAllText(testIso, "test iso placeholder");
    var hyperVPlan = HyperVTestPlanner.Create(testIso, Path.Combine(tempRoot, "HyperVTests"), "test-1234");
    Assert(hyperVPlan.Generation == 2, "Hyper-V test plans must use Generation 2");
    Assert(hyperVPlan.MemoryStartupBytes == 4L * 1024 * 1024 * 1024, "Hyper-V test plans must request 4 GiB startup memory");
    Assert(hyperVPlan.ProcessorCount == 2, "Hyper-V test plans must request two virtual processors");
    Assert(hyperVPlan.VirtualDiskSizeBytes == 64L * 1024 * 1024 * 1024, "Hyper-V test plans must create a 64 GiB virtual disk");
    Assert(hyperVPlan.SecureBootEnabled, "Hyper-V test plans must enable Secure Boot");
    Assert(!hyperVPlan.ConnectNetwork, "Hyper-V test plans must not connect a network adapter");
    Assert(hyperVPlan.VhdxPath.StartsWith(hyperVPlan.VmDirectory, StringComparison.OrdinalIgnoreCase), "Hyper-V VHDX must stay inside its test directory");

    var nonIsoPath = Path.Combine(tempRoot, "not-an-iso.txt");
    File.WriteAllText(nonIsoPath, "not an iso");
    var invalidExtensionRejected = false;
    try
    {
        HyperVTestPlanner.Create(nonIsoPath, Path.Combine(tempRoot, "HyperVTests"), "test-5678");
    }
    catch (InvalidDataException)
    {
        invalidExtensionRejected = true;
    }
    Assert(invalidExtensionRejected, "Hyper-V planner must reject non-ISO inputs");

    var unsafeIdRejected = false;
    try
    {
        HyperVTestPlanner.Create(testIso, Path.Combine(tempRoot, "HyperVTests"), "../outside");
    }
    catch (ArgumentException)
    {
        unsafeIdRejected = true;
    }
    Assert(unsafeIdRejected, "Hyper-V planner must reject path traversal in VM identifiers");

    Console.WriteLine("PASS: Hyper-V VM plan defaults and offline network isolation");
    Console.WriteLine("PASS: Hyper-V planner rejects unsafe ISO inputs and VM identifiers");

    Console.WriteLine("PASS: Appx manifest discovery and classification");
    Console.WriteLine("PASS: Appx dependency graph and reverse dependencies");
    Console.WriteLine("PASS: Framework/resource/system package protection");
    Console.WriteLine("PASS: DISM provisioned Appx parser");
    Console.WriteLine("PASS: DISM optional feature parser");
    Console.WriteLine("All WinForge tests passed.");
}
finally
{
    if (Directory.Exists(tempRoot))
        Directory.Delete(tempRoot, recursive: true);
}
