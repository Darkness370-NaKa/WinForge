using System.IO;
using System.Text.RegularExpressions;
using WinForge.Models;

namespace WinForge.Services;

public static partial class HyperVTestPlanner
{
    private const long GiB = 1024L * 1024 * 1024;

    public static HyperVTestPlan Create(string isoPath, string testsRoot, string instanceId)
    {
        if (string.IsNullOrWhiteSpace(isoPath))
            throw new ArgumentException("Укажите ISO для тестирования.", nameof(isoPath));

        var fullIsoPath = Path.GetFullPath(isoPath);
        if (!File.Exists(fullIsoPath))
            throw new FileNotFoundException("ISO для тестирования не найден.", fullIsoPath);
        if (!Path.GetExtension(fullIsoPath).Equals(".iso", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Для Hyper-V тестирования требуется файл .iso.");

        if (string.IsNullOrWhiteSpace(testsRoot))
            throw new ArgumentException("Не задана папка тестовых виртуальных машин.", nameof(testsRoot));
        if (!SafeInstanceIdRegex().IsMatch(instanceId ?? ""))
            throw new ArgumentException("Идентификатор тестовой VM имеет недопустимый формат.", nameof(instanceId));

        var root = Path.GetFullPath(testsRoot);
        var vmName = $"WinForge-Test-{instanceId}";
        var vmDirectory = Path.Combine(root, vmName);
        var vhdxPath = Path.Combine(vmDirectory, $"{vmName}.vhdx");

        return new HyperVTestPlan(
            VmName: vmName,
            IsoPath: fullIsoPath,
            VmDirectory: vmDirectory,
            VhdxPath: vhdxPath,
            Generation: 2,
            MemoryStartupBytes: 4 * GiB,
            ProcessorCount: 2,
            VirtualDiskSizeBytes: 64 * GiB,
            SecureBootEnabled: true,
            ConnectNetwork: false);
    }

    [GeneratedRegex("^[A-Za-z0-9-]{4,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeInstanceIdRegex();
}
