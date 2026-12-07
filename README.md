# ZynqBootTool

Сборка, разборка и редактирование загрузочных образов Xilinx (BOOT.BIN) для **Zynq-7000** и
**Zynq UltraScale+ MPSoC**, созданных [bootgen](https://github.com/Xilinx/bootgen) или
[zynq-mkbootimage](https://github.com/antmicro/zynq-mkbootimage). Только C# (.NET 8 / 10, WPF + WPF-UI):
никаких внешних утилит, libelf и т. п. — разбор ELF, .bit, BIF и самого формата написан заново.

## Возможности

- **Открыть BOOT.BIN** (bootgen или mkbootimage), архитектура определяется сама: список разделов с типом
  (FSBL, битстрим, программа, uImage, DTB…), смещениями, адресами загрузки/запуска и атрибутами.
- **Редактировать**: заменить данные образа (ELF, .bit, бинарник), добавить, удалить, переставить образы,
  поменять имя, адреса, фиксированное смещение, атрибуты (устройство, CPU, EL, TrustZone, AArch32,
  владелец…), назначить загрузчик; в заголовке — слово 0x44, устройство загрузки ZynqMP,
  инициализация регистров (импорт/экспорт `.int`), прошивка PMU.
- **Извлечь** раздел как есть, как ELF (с адресами и точкой входа; многосегментный образ — одним ELF),
  битстрим — как `.bit` с заголовком или как `.bin`.
- **Распаковать в папку**: файлы + `boot.bif`, из которых и bootgen, и эта программа собирают
  тот же образ байт в байт.
- **Собрать из BIF** (синтаксис bootgen): `bootloader`, `pmufw_image`, `load`, `startup`, `offset`,
  `destination_device`, `destination_cpu`, `exception_level`, `trustzone`, `partition_owner`,
  `early_handoff`, `big_endian`, `hivec`, `boot_device`, `init` (регистры).
- **Структура**: дамп заголовков в духе `bootgen -read` с проверкой контрольных сумм.

Совместимость: на тестовых наборах (Zynq и ZynqMP: FSBL из нескольких сегментов, PMU, битстрим,
ELF с несколькими PT_LOAD, бинарники с `load/startup`, `offset`, все атрибуты ZynqMP) результат
**побайтово совпадает с bootgen**; образы mkbootimage читаются без потери данных (при сохранении
раскладка становится как у bootgen). Тесты — `tests/ZynqBootTool.Core.Tests`, эталонные образы
пересоздаются скриптом `tests/ZynqBootTool.Core.Tests/Fixtures/make_fixtures.sh`.

Ограничения: шифрование и подпись (RSA/AES, `authentication=`, `encryption=`, `checksum=`) не
создаются; такие разделы при чтении сохраняются «как есть», но после пересборки подписи могут
перестать совпадать — программа предупреждает. Versal (PDI) — другой формат, не поддерживается.

Код формата — `src/ZynqBootTool.Core`: `Boot/BootImageReader.cs`, `Boot/BootImageWriter.cs`,
`Bif/BifBuilder.cs`, `Bif/BifUnpacker.cs`, `Inputs/ElfFile.cs`, `Inputs/BitstreamFile.cs`.

## Сборка

Нужен .NET SDK (см. `global.json`); для обоих целевых фреймворков поставьте SDK всех используемых версий.

```powershell
dotnet build ZynqBootTool.sln -c Release
dotnet test tests/ZynqBootTool.Core.Tests -c Release
dotnet run --project src/ZynqBootTool.App -f net10.0-windows
```

Автономный exe (без установленного .NET):

```powershell
dotnet publish src/ZynqBootTool.App -f net10.0-windows -p:PublishProfile=win-x64-standalone
```

MSI локально (PowerShell 7, WiX 5):

```powershell
dotnet tool install --global wix --version 5.0.2
wix extension add --global WixToolset.UI.wixext/5.0.2
dotnet publish src/ZynqBootTool.App -f net10.0-windows -p:PublishProfile=win-x64-standalone -o publish/standalone
./installer/Build-Msi.ps1 -PublishDirectory publish/standalone -DotNetMajor 10 -ProductVersion 0.1.0
```

## Строки интерфейса

Таблица строк — `src/ZynqBootTool.App/Localization/generate_strings.py` (ключ, English, русский).
После правки: `python3 src/ZynqBootTool.App/Localization/generate_strings.py` и коммит всех трёх файлов.
В XAML: `Text="{loc:Tr Key}"`, в коде: `Loc.Get("Key")`, `Loc.Format("Key", args)`.

## Релиз

```bash
git tag v0.1.0 && git push origin v0.1.0
```

Workflow `release` собирает варианты, проверяет MSI и публикует релиз с файлами
`ZynqBootTool-netN-win-x64.msi`, `…-standalone.zip`, `…-win-x64.zip` и `SHA256SUMS.txt`.
Тег `v1.2.3-beta.1` публикует предварительный релиз.
Программа находит новые релизы в «Настройки → Обновления».
