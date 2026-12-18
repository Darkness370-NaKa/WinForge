namespace WinForge.Models;

public sealed class WindowsOptionalFeature
{
    public string Name { get; set; } = "";
    public string State { get; set; } = "Unknown";
    public bool IsSelected { get; set; }

    public bool IsEnabled => State.Equals("Enabled", StringComparison.OrdinalIgnoreCase);
    public bool IsPayloadRemoved => State.Contains("Payload Removed", StringComparison.OrdinalIgnoreCase);

    public string StateLabel => State switch
    {
        "Enabled" => "Включён",
        "Disabled" => "Отключён",
        "Disabled with Payload Removed" => "Отключён, payload удалён",
        _ => State
    };
}
