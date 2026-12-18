namespace WinForge.Models;

public sealed class HyperVHostStatus
{
    public bool IsAdministrator { get; init; }
    public bool HyperVModuleAvailable { get; init; }
    public bool GetVmCommandAvailable { get; init; }
    public bool VmmsServiceExists { get; init; }
    public bool VmmsServiceRunning { get; init; }
    public bool HypervisorPresent { get; init; }
    public bool FirmwareVirtualizationEnabled { get; init; }

    public bool IsReady =>
        IsAdministrator &&
        HyperVModuleAvailable &&
        GetVmCommandAvailable &&
        VmmsServiceExists &&
        VmmsServiceRunning &&
        HypervisorPresent &&
        FirmwareVirtualizationEnabled;

    public string Summary => IsReady
        ? "Hyper-V готов к созданию изолированной тестовой VM."
        : "Hyper-V пока не готов. Проверьте пункты ниже.";

    public string Details
    {
        get
        {
            var lines = new List<string>
            {
                $"Права администратора: {(IsAdministrator ? "есть" : "нет")}",
                $"Модуль Hyper-V: {(HyperVModuleAvailable ? "доступен" : "не найден")}",
                $"Команда Get-VM: {(GetVmCommandAvailable ? "доступна" : "не найдена")}",
                $"Служба VMMS: {(VmmsServiceExists ? (VmmsServiceRunning ? "работает" : "остановлена") : "не найдена")}",
                $"Гипервизор запущен: {(HypervisorPresent ? "да" : "нет")}",
                $"Виртуализация включена в UEFI/BIOS: {(FirmwareVirtualizationEnabled ? "да" : "нет")}"
            };

            if (!IsAdministrator)
                lines.Add("Перезапустите WinForge от имени администратора.");
            if (!HyperVModuleAvailable || !GetVmCommandAvailable || !VmmsServiceExists)
                lines.Add("Установите компонент Hyper-V и инструменты управления Hyper-V для вашей редакции Windows.");
            if (VmmsServiceExists && !VmmsServiceRunning)
                lines.Add("Запустите службу Hyper-V Virtual Machine Management (vmms) и повторите проверку.");
            if (!HypervisorPresent || !FirmwareVirtualizationEnabled)
                lines.Add("Включите аппаратную виртуализацию в UEFI/BIOS и перезагрузите компьютер. Для вложенной виртуализации она должна быть разрешена и внешним гипервизором.");

            return string.Join(Environment.NewLine, lines);
        }
    }
}
