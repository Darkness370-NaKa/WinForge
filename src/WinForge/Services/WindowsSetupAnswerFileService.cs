using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using WinForge.Models;

namespace WinForge.Services;

public sealed partial class WindowsSetupAnswerFileService
{
    public const string FileName = "Autounattend.xml";
    public const string GeneratedMarker = "WinForge generated answer file";

    private static readonly XNamespace Unattend = "urn:schemas-microsoft-com:unattend";

    public string Generate(WindowsSetupOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Validate(options);

        var root = new XElement(Unattend + "unattend");
        var windowsPe = new XElement(Unattend + "component",
            ComponentAttributes("Microsoft-Windows-International-Core-WinPE"),
            new XElement(Unattend + "SetupUILanguage",
                new XElement(Unattend + "UILanguage", options.UiLanguage)),
            new XElement(Unattend + "InputLocale", options.InputLocale),
            new XElement(Unattend + "SystemLocale", options.SystemLocale),
            new XElement(Unattend + "UILanguage", options.UiLanguage),
            new XElement(Unattend + "UserLocale", options.UserLocale));
        root.Add(new XElement(Unattend + "settings",
            new XAttribute("pass", "windowsPE"),
            windowsPe));

        var specialize = new XElement(Unattend + "settings",
            new XAttribute("pass", "specialize"),
            new XElement(Unattend + "component",
                ComponentAttributes("Microsoft-Windows-International-Core"),
                new XElement(Unattend + "InputLocale", options.InputLocale),
                new XElement(Unattend + "SystemLocale", options.SystemLocale),
                new XElement(Unattend + "UILanguage", options.UiLanguage),
                new XElement(Unattend + "UserLocale", options.UserLocale),
                new XElement(Unattend + "UILanguageFallback", options.UiLanguage)));

        var shellSetupSpecialize = new XElement(Unattend + "component",
            ComponentAttributes("Microsoft-Windows-Shell-Setup"));
        if (!string.IsNullOrWhiteSpace(options.ComputerName))
            shellSetupSpecialize.Add(new XElement(Unattend + "ComputerName", options.ComputerName));
        if (!string.IsNullOrWhiteSpace(options.TimeZone))
            shellSetupSpecialize.Add(new XElement(Unattend + "TimeZone", options.TimeZone));
        if (shellSetupSpecialize.HasElements)
            specialize.Add(shellSetupSpecialize);
        root.Add(specialize);

        if (options.HideEulaPage || options.HideWirelessSetupInOobe)
        {
            var oobe = new XElement(Unattend + "OOBE");
            if (options.HideEulaPage)
                oobe.Add(new XElement(Unattend + "HideEULAPage", "true"));
            if (options.HideWirelessSetupInOobe)
                oobe.Add(new XElement(Unattend + "HideWirelessSetupInOOBE", "true"));

            root.Add(new XElement(Unattend + "settings",
                new XAttribute("pass", "oobeSystem"),
                new XElement(Unattend + "component",
                    ComponentAttributes("Microsoft-Windows-Shell-Setup"),
                    oobe)));
        }

        var document = new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XComment($" {GeneratedMarker} "),
            root);

        using var writer = new StringWriterWithEncoding(new UTF8Encoding(false));
        using (var xmlWriter = XmlWriter.Create(writer, new XmlWriterSettings
        {
            Indent = true,
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = false,
            NewLineChars = Environment.NewLine
        }))
        {
            document.Save(xmlWriter);
        }

        return writer.ToString();
    }

    public async Task<string> SaveAsync(
        string path,
        WindowsSetupOptions options,
        CancellationToken cancellationToken = default)
    {
        var xml = Generate(options);
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllTextAsync(fullPath, xml, new UTF8Encoding(false), cancellationToken);
        return fullPath;
    }

    public async Task ApplyToMediaAsync(
        string isoRootPath,
        bool includeAnswerFile,
        WindowsSetupOptions options,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var fullRoot = Path.GetFullPath(isoRootPath);
        if (!Directory.Exists(fullRoot))
            throw new DirectoryNotFoundException($"Рабочая копия ISO не найдена: {fullRoot}");

        var answerPath = Path.Combine(fullRoot, FileName);
        if (includeAnswerFile)
        {
            var xml = Generate(options);
            EnsureGeneratedOrMissing(answerPath);
            await File.WriteAllTextAsync(answerPath, xml, new UTF8Encoding(false), cancellationToken);
            log?.Invoke($"Файл автоматической установки добавлен в корень ISO: {FileName}");
            return;
        }

        if (File.Exists(answerPath))
        {
            if (IsGenerated(answerPath))
            {
                File.Delete(answerPath);
                log?.Invoke("Ранее созданный WinForge Autounattend.xml удалён из рабочей копии.");
            }
            else
            {
                log?.Invoke("Пользовательский Autounattend.xml сохранён без изменений и останется в итоговом ISO; Windows Setup может применить его настройки.");
            }
        }
    }

    public static void Validate(WindowsSetupOptions options)
    {
        static void ValidateCulture(string value, string label)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"Не задан параметр {label}.");
            try
            {
                _ = CultureInfo.GetCultureInfo(value);
            }
            catch (CultureNotFoundException ex)
            {
                throw new ArgumentException($"Некорректный код языка/региона для {label}: {value}", ex);
            }
        }

        ValidateCulture(options.UiLanguage, "языка интерфейса");
        ValidateCulture(options.SystemLocale, "системной локали");
        ValidateCulture(options.UserLocale, "локали пользователя");

        if (string.IsNullOrWhiteSpace(options.InputLocale) ||
            !InputLocaleRegex().IsMatch(options.InputLocale))
            throw new ArgumentException("Раскладка должна иметь формат KLID, например 0419:00000419.");

        if (!string.IsNullOrWhiteSpace(options.TimeZone))
        {
            try
            {
                _ = TimeZoneInfo.FindSystemTimeZoneById(options.TimeZone);
            }
            catch (TimeZoneNotFoundException ex)
            {
                throw new ArgumentException($"Неизвестный часовой пояс Windows: {options.TimeZone}", ex);
            }
            catch (InvalidTimeZoneException ex)
            {
                throw new ArgumentException($"Повреждённые данные часового пояса: {options.TimeZone}", ex);
            }
        }

        if (!string.IsNullOrWhiteSpace(options.ComputerName) &&
            !ComputerNameRegex().IsMatch(options.ComputerName))
            throw new ArgumentException("Имя компьютера должно содержать 1–15 латинских букв, цифр или дефисов и не может начинаться/заканчиваться дефисом.");
    }

    private static object[] ComponentAttributes(string name) =>
    [
        new XAttribute("name", name),
        new XAttribute("processorArchitecture", "amd64"),
        new XAttribute("publicKeyToken", "31bf3856ad364e35"),
        new XAttribute("language", "neutral"),
        new XAttribute("versionScope", "nonSxS")
    ];

    private static bool IsGenerated(string path)
    {
        try
        {
            return File.ReadLines(path).Take(4)
                .Any(line => line.Contains(GeneratedMarker, StringComparison.OrdinalIgnoreCase));
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void EnsureGeneratedOrMissing(string path)
    {
        if (File.Exists(path) && !IsGenerated(path))
            throw new IOException(
                $"Найден пользовательский {FileName}. WinForge не перезапишет его; выберите другое имя или удалите файл вручную.");
    }

    [GeneratedRegex("^[0-9A-Fa-f]{4}:[0-9A-Fa-f]{8}$", RegexOptions.CultureInvariant)]
    private static partial Regex InputLocaleRegex();

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,13}[A-Za-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex ComputerNameRegex();

    private sealed class StringWriterWithEncoding(Encoding encoding) : StringWriter
    {
        public override Encoding Encoding { get; } = encoding;
    }
}
