# NEXUS

NEXUS — настільний Git-клієнт для Windows. Він об’єднує роботу з локальними репозиторіями, GitHub, файлами та комітами в одному вікні.

![NEXUS](Assets/NexusBrandMark.png)

## Можливості

- Перегляд кількох репозиторіїв у вкладках і відновлення робочого простору після перезапуску.
- Перегляд змін, історії та гілок; створення комітів, синхронізація й розв’язання конфліктів.
- Файловий браузер, редактор коду та запуск команд у вибраному репозиторії.
- Робота з GitHub через GitHub CLI: акаунти, клонування, створення репозиторіїв, Pull Requests та Issues.
- Теми, налаштування Git-профілю, плагіни й необов’язковий Discord Rich Presence.

## Встановлення

Завантажте останній інсталятор зі сторінки [Releases](https://github.com/Svyatoslav323/Nexus/releases/latest) і запустіть його. Інсталятор запропонує встановити Git і GitHub CLI, якщо їх не знайдено.

Для локальних Git-операцій потрібен [Git for Windows](https://git-scm.com/download/win). Функції GitHub використовують [GitHub CLI](https://cli.github.com/) та його авторизацію.

## Збірка з вихідного коду

Потрібні Windows і .NET 10 SDK.

```powershell
dotnet build Nexus.csproj
dotnet run --project Nexus.csproj
```

Щоб зібрати Windows-версію для розповсюдження:

```powershell
dotnet publish Nexus.csproj -c Release -r win-x64 --self-contained `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o out
```

Інсталятор збирається через Inno Setup із `installer/nexus.iss`. GitHub Actions виконує збірку, запускає тести та публікує реліз після змін у гілці `production`.

## Тести

```powershell
dotnet run --project Tests/Nexus.Tests.csproj -c Release
```

## Дані й приватність

Налаштування та база NEXUS зберігаються в `%LOCALAPPDATA%\NEXUS`. Репозиторії лишаються у вибраних вами папках. Discord Rich Presence вимкнений, доки його не ввімкнути в налаштуваннях; деталі є в [документації Discord](docs/DISCORD.md).

Плагіни можуть запускати код із вашими правами. Увімкніть лише ті плагіни, яким довіряєте.

## Документація

- [Архітектура проєкту](docs/ARCHITECTURE.md)
- [Як долучитися](CONTRIBUTING.md)
- [Повідомлення про вразливість](SECURITY.md)
- [Discord Rich Presence](docs/DISCORD.md)
- [Збірка та публікація релізів](docs/RELEASING.md)
- [Як працюють оновлення](docs/UPDATES.md)
