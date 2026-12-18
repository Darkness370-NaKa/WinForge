# WinForge

**WinForge** — графическая оболочка для подготовки собственных образов Windows.

Проект создаётся как desktop-приложение для Windows 10/11 x64 с интерфейсом в стиле Fluent Design.

## Состав проекта

- `src/WinForge/` — приложение WPF на C# / .NET 10.
- `website/` — сайт проекта для GitHub Pages.
- `.github/workflows/` — автоматическая сборка portable EXE и публикация сайта.

## Текущий статус

Первая версия — интерфейс и профиль проекта: выбор исходного ISO, добавление файлов оформления, шрифтов, установщиков и драйверов в профиль, сохранение проекта в JSON.

**Важно:** выбор параметров пока формирует профиль и не изменяет Windows или исходный ISO. Движок офлайн-обслуживания образов через DISM будет добавляться отдельным этапом. WinForge не отключает защиту текущего компьютера.

## Сборка

Требуется .NET 10 SDK и Windows:

```powershell
dotnet publish src/WinForge/WinForge.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

Результат: `publish/WinForge.exe`.

## Автоматические сборки

GitHub Actions собирает Windows x64 portable-версию при каждом push в `main`. Для создания GitHub Release опубликуйте тег вида `v0.1.0`.

## Безопасность

Перед будущим применением системных твиков WinForge будет показывать точный список изменений. Оригинальный ISO не должен изменяться напрямую: работа ведётся с копией в рабочем каталоге.
