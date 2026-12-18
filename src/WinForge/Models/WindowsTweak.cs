namespace WinForge.Models;

public enum OfflineHive
{
    DefaultUser,
    Software
}

public sealed record WindowsTweak(
    string Id,
    string Name,
    string Description,
    OfflineHive Hive,
    string SubKey,
    string ValueName,
    string ValueType,
    string ValueData);
