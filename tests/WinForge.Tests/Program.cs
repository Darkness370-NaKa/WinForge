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

    WriteManifest(
        windowsApps,
        "Contoso.Versioned_1.0.0.0_x64__publisher",
        "Contoso.Versioned");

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
        },
        new ProvisionedAppxPackage
        {
            PackageName = "Contoso.Versioned_2.0.0.0_x64__publisher",
            Version = "2.0.0.0"
        }
    };

    var analyzer = new AppxDependencyAnalyzer();
    var analyzed = analyzer.Analyze(tempRoot, packages);
    var editor = analyzed.Single(x => x.PackageName.StartsWith("Contoso.Editor_", StringComparison.Ordinal));
    var runtime = analyzed.Single(x => x.PackageName.StartsWith("Contoso.Runtime_", StringComparison.Ordinal));
    var resources = analyzed.Single(x => x.PackageName.StartsWith("Contoso.Resources_", StringComparison.Ordinal));
    var system = analyzed.Single(x => x.PackageName.StartsWith("Microsoft.Windows.StartMenuExperienceHost_", StringComparison.Ordinal));
    var unknown = analyzed.Single(x => x.PackageName.StartsWith("Contoso.Unknown_", StringComparison.Ordinal));
    var mismatchedVersion = analyzed.Single(x => x.PackageName.StartsWith("Contoso.Versioned_", StringComparison.Ordinal));

    Assert(editor.ManifestFound, "ordinary Appx manifest must be discovered");
    Assert(editor.PackageKind == "Приложение", "ResourceId '~' must not be misclassified as a resource package");
    Assert(editor.Dependencies.Contains("Contoso.Runtime"), "manifest PackageDependency must be parsed");
    Assert(runtime.RequiredBy.Contains(editor.PackageName), "reverse dependency edge must be built");
    Assert(runtime.IsFramework && runtime.IsProtected, "framework packages must be protected");
    Assert(resources.IsResourcePackage && resources.IsProtected, "resource packages must be protected");
    Assert(system.IsSystemPackage && system.IsProtected, "SystemApps packages must be protected");
    Assert(!unknown.ManifestFound && unknown.PackageKind == "Неизвестен", "missing manifests must be reported as unknown");
    Assert(!mismatchedVersion.ManifestFound && mismatchedVersion.PackageKind == "Неизвестен", "manifests from a different package version must not be used");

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

    var swmDirectory = Path.Combine(tempRoot, "SplitWim");
    Directory.CreateDirectory(swmDirectory);
    var swm1 = Path.Combine(swmDirectory, "install.swm");
    var swm2 = Path.Combine(swmDirectory, "install2.swm");
    var swm3 = Path.Combine(swmDirectory, "install3.swm");
    File.WriteAllText(swm1, "part1");
    File.WriteAllText(swm2, "part2");
    File.WriteAllText(swm3, "part3");
    var splitParts = SplitImageSetInspector.GetParts(swmDirectory);
    Assert(splitParts.Count == 3, "a complete split WIM set must be discovered");
    Assert(Path.GetFileName(splitParts[0]) == "install.swm" &&
           Path.GetFileName(splitParts[1]) == "install2.swm" &&
           Path.GetFileName(splitParts[2]) == "install3.swm",
        "split WIM segments must be returned in numeric order");
    File.Delete(swm2);
    var gapRejected = false;
    try
    {
        SplitImageSetInspector.GetParts(swmDirectory);
    }
    catch (InvalidDataException)
    {
        gapRejected = true;
    }
    Assert(gapRejected, "a missing SWM segment must be rejected");

    var answerService = new WindowsSetupAnswerFileService();
    var setupOptions = new WindowsSetupOptions
    {
        UiLanguage = "ru-RU",
        InputLocale = "0419:00000419",
        SystemLocale = "ru-RU",
        UserLocale = "ru-RU",
        TimeZone = "UTC",
        ComputerName = "WF-TEST",
        HideEulaPage = true,
        HideWirelessSetupInOobe = true
    };
    var answerXml = answerService.Generate(setupOptions);
    var parsedAnswer = System.Xml.Linq.XDocument.Parse(answerXml);
    Assert(parsedAnswer.Root is not null && parsedAnswer.Root.Name.LocalName == "unattend", "generated answer file must be well-formed XML");
    Assert(answerXml.Contains(WindowsSetupAnswerFileService.GeneratedMarker, StringComparison.Ordinal),
        "generated answer files must carry a managed marker");
    Assert(answerXml.Contains("Microsoft-Windows-International-Core-WinPE", StringComparison.Ordinal),
        "answer files must configure Windows PE international settings");
    Assert(answerXml.Contains("Microsoft-Windows-Shell-Setup", StringComparison.Ordinal),
        "answer files must configure Windows Shell Setup");
    Assert(answerXml.Contains("WF-TEST", StringComparison.Ordinal),
        "answer files must include the requested computer name");
    Assert(answerXml.Contains("HideEULAPage", StringComparison.Ordinal) &&
           answerXml.Contains("HideWirelessSetupInOOBE", StringComparison.Ordinal),
        "answer files must include selected OOBE options");
    Assert(!answerXml.Contains("<Password", StringComparison.OrdinalIgnoreCase) &&
           !answerXml.Contains("AutoLogon", StringComparison.OrdinalIgnoreCase),
        "answer files must not create passwords or automatic logon settings");

    var invalidComputerNameRejected = false;
    try
    {
        answerService.Generate(new WindowsSetupOptions { ComputerName = "../BAD" });
    }
    catch (ArgumentException)
    {
        invalidComputerNameRejected = true;
    }
    Assert(invalidComputerNameRejected, "unsafe computer names must be rejected");

    var invalidKeyboardRejected = false;
    try
    {
        answerService.Generate(new WindowsSetupOptions { InputLocale = "invalid-layout" });
    }
    catch (ArgumentException)
    {
        invalidKeyboardRejected = true;
    }
    Assert(invalidKeyboardRejected, "invalid keyboard layout identifiers must be rejected");

    var mediaRoot = Path.Combine(tempRoot, "SetupMedia");
    Directory.CreateDirectory(mediaRoot);
    await answerService.ApplyToMediaAsync(mediaRoot, includeAnswerFile: true, options: setupOptions);
    var managedAnswerPath = Path.Combine(mediaRoot, WindowsSetupAnswerFileService.FileName);
    Assert(File.Exists(managedAnswerPath), "Autounattend.xml must be added to media when enabled");
    await answerService.ApplyToMediaAsync(mediaRoot, includeAnswerFile: false, options: setupOptions);
    Assert(!File.Exists(managedAnswerPath), "WinForge-generated Autounattend.xml must be removable when disabled");

    var userAnswerPath = Path.Combine(mediaRoot, WindowsSetupAnswerFileService.FileName);
    File.WriteAllText(userAnswerPath, "<unattend />");
    var userAnswerProtected = false;
    try
    {
        await answerService.ApplyToMediaAsync(mediaRoot, includeAnswerFile: true, options: setupOptions);
    }
    catch (IOException)
    {
        userAnswerProtected = true;
    }
    Assert(userAnswerProtected, "user-created Autounattend.xml must never be overwritten");
    await answerService.ApplyToMediaAsync(mediaRoot, includeAnswerFile: false, options: setupOptions);
    Assert(File.Exists(userAnswerPath) && File.ReadAllText(userAnswerPath) == "<unattend />",
        "user-created Autounattend.xml must remain unchanged when the feature is disabled");

    var updatesRoot = Path.Combine(tempRoot, "WindowsUpdates");
    var updateFolder = Path.Combine(updatesRoot, "CheckpointSet");
    Directory.CreateDirectory(updateFolder);
    var checkpointCab = Path.Combine(updateFolder, "checkpoint.cab");
    var targetMsu = Path.Combine(updateFolder, "windows11-kb.msu");
    File.WriteAllText(checkpointCab, "cab");
    File.WriteAllText(targetMsu, "msu");
    File.WriteAllText(Path.Combine(updateFolder, "readme.txt"), "not a package");
    var groupedPlan = WindowsUpdatePackagePlanner.CreatePlan([new WindowsUpdatePackage { FilePath = updateFolder }]);
    Assert(groupedPlan.Count == 1 && groupedPlan[0].IsDirectory && groupedPlan[0].PackageCount == 2,
        "an update folder must stay grouped as one DISM operation and count nested CAB/MSU files");
    var singlePackagePlan = WindowsUpdatePackagePlanner.CreatePlan([new WindowsUpdatePackage { FilePath = targetMsu }]);
    Assert(singlePackagePlan.Count == 1 && !singlePackagePlan[0].IsDirectory &&
           singlePackagePlan[0].Path == Path.GetFullPath(targetMsu), "a standalone MSU must produce one servicing operation");
    var disabledPlan = WindowsUpdatePackagePlanner.CreatePlan([
        new WindowsUpdatePackage { FilePath = Path.Combine(updatesRoot, "disabled.msu"), IsEnabled = false }]);
    Assert(disabledPlan.Count == 0, "disabled update entries must not be validated or installed");
    var overlapRejected = false;
    try
    {
        WindowsUpdatePackagePlanner.CreatePlan([
            new WindowsUpdatePackage { FilePath = updateFolder },
            new WindowsUpdatePackage { FilePath = targetMsu }]);
    }
    catch (InvalidDataException) { overlapRejected = true; }
    Assert(overlapRejected, "a package cannot be scheduled both through its folder and as a separate entry");
    var extensionRejected = false;
    try
    {
        WindowsUpdatePackagePlanner.CreatePlan([new WindowsUpdatePackage { FilePath = Path.Combine(updateFolder, "readme.txt") }]);
    }
    catch (InvalidDataException) { extensionRejected = true; }
    Assert(extensionRejected, "only CAB and MSU package files may be serviced");
    var emptyFolderRejected = false;
    try
    {
        var emptyFolder = Path.Combine(updatesRoot, "Empty");
        Directory.CreateDirectory(emptyFolder);
        WindowsUpdatePackagePlanner.CreatePlan([new WindowsUpdatePackage { FilePath = emptyFolder }]);
    }
    catch (InvalidDataException) { emptyFolderRejected = true; }
    Assert(emptyFolderRejected, "empty package folders must be rejected");
    const string servicedPackagesOutput = """
        Package Identity : Package_for_KB1234567~31bf3856ad364e35~amd64~~10.0.1.2
        State : Installed
        Release Type : Security Update
        Install Time : 12/01/2026 03:00 PM

        Package Identity : Package_for_KB7654321~31bf3856ad364e35~amd64~~10.0.1.0
        State : Superseded
        Release Type : Update
        Install Time : Unknown
        """;
    var servicedPackages = WindowsServicedPackageParser.Parse(servicedPackagesOutput);
    Assert(servicedPackages.Count == 2, "DISM package inventory must parse multiple package blocks");
    Assert(servicedPackages[0].IsInstalled && servicedPackages[0].StateLabel == "Установлен",
        "installed package state must be recognized");
    Assert(servicedPackages[0].ReleaseType == "Security Update" && servicedPackages[1].StateLabel == "Заменён",
        "release type and superseded package state must be retained");

    var currentBuild = BuildIdentity.Parse("0.9.0+0123456789abcdef0123456789abcdef01234567");
    var sameVersionNewBuild = BuildIdentity.Parse("0.9.0+abcdef0123456789abcdef0123456789abcdef01");
    var previousVersion = BuildIdentity.Parse("0.8.9+0123456789abcdef0123456789abcdef01234567");
    var sameBuild = BuildIdentity.Parse("0.9.0+0123456789abcdef0123456789abcdef01234567");
    Assert(currentBuild.Version == new Version(0, 9, 0), "informational version must produce the semantic app version");
    Assert(currentBuild.IsNewerThan(previousVersion), "a higher semantic version must count as an update");
    Assert(sameVersionNewBuild.IsNewerThan(currentBuild), "a different commit at the same version must count as a newer nightly build");
    Assert(!sameBuild.IsNewerThan(currentBuild), "identical version and commit must not prompt for an update");
    Assert(currentBuild.DisplayBuild == "0.9.0 (0123456)", "build identity must display the short commit in the UI");
    Assert(BuildIdentity.Parse("0.9.0").DisplayBuild == "0.9.0", "build identity without commit must display the semantic version only");
    Assert(BuildIdentity.Parse("0.9.0+0123456789abcdef0123456789abcdef01234567").Commit ==
           "0123456789abcdef0123456789abcdef01234567",
        "build identity must retain the explicitly embedded GitHub commit SHA");
    Assert(!previousVersion.IsNewerThan(currentBuild), "an older semantic version must not replace a newer build");
    Assert(BuildIdentity.Parse("invalid-version", new Version(0, 9, 0)).Version == new Version(0, 9, 0),
        "invalid informational versions must safely fall back to assembly version");

    Console.WriteLine("PASS: Split WIM segment ordering and gap detection");
    Console.WriteLine("PASS: Autounattend generation and validation");
    Console.WriteLine("PASS: user Autounattend protection and generated file cleanup");

    Console.WriteLine("PASS: Hyper-V VM plan defaults and offline network isolation");
    Console.WriteLine("PASS: Hyper-V planner rejects unsafe ISO inputs and VM identifiers");

    Console.WriteLine("PASS: Appx manifest discovery and classification");
    Console.WriteLine("PASS: Appx dependency graph and reverse dependencies");
    Console.WriteLine("PASS: Framework/resource/system package protection");
    Console.WriteLine("PASS: DISM provisioned Appx parser");
    Console.WriteLine("PASS: DISM optional feature parser");
    Console.WriteLine("PASS: CAB/MSU update queue validation and checkpoint grouping");
    Console.WriteLine("PASS: DISM serviced package inventory parser");
    Console.WriteLine("PASS: auto-updater version and commit comparison");
    Console.WriteLine("All WinForge tests passed.");
}
finally
{
    if (Directory.Exists(tempRoot))
        Directory.Delete(tempRoot, recursive: true);
}
