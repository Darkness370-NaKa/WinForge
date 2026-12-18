namespace WinForge.Models;
public sealed class WindowsServicedPackage
{
    public string Identity { get; set; } = "";
    public string State { get; set; } = "";
    public string ReleaseType { get; set; } = "";
    public string InstallTime { get; set; } = "";
    public bool IsInstalled => State.Equals("Installed", StringComparison.OrdinalIgnoreCase);
    public string StateLabel => State.ToLowerInvariant() switch
    {
        "installed" => "Установлен",
        "install pending" => "Ожидает установки",
        "uninstall pending" => "Ожидает удаления",
        "superseded" => "Заменён",
        "staged" => "Подготовлен",
        _ => string.IsNullOrWhiteSpace(State) ? "Неизвестно" : State
    };
}
