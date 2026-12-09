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
  `early_handoff`, `big_endian`, `hivec`, `boot_device`, `init` (регистры), а также защита —
  `checksum=`, `authentication=rsa`, `encryption=aes`, `[pskfile]`, `[sskfile]`, `[auth_params]`,
  `[keysrc_encryption]`, `[aeskeyfile]` / `aeskeyfile=` (см. ниже).
- **Защита образа** (создание, как bootgen, байт в байт с его выходом — проверено на образах bootgen):
  - контрольные суммы: MD5 (Zynq), SHA3 (ZynqMP; у FSBL — Keccak, сумма в конце раздела);
  - RSA-аутентификация: Zynq RSA-2048 + SHA-256, ZynqMP RSA-4096 + SHA3-384; сертификат заголовков,
    подпись загрузочного заголовка, битстрим блоками по 8 МБ; ключи PSK/SSK в PEM, SPK ID, выбор PPK
    и `spk_select`; хэш PPK для eFuse (как `-efuseppkbits`);
  - шифрование AES: Zynq — AES-256-CBC + HMAC (файл `.nky` с Key 0, StartCBC, HMAC), ZynqMP —
    AES-256-GCM с защищённым заголовком (по файлу `.nky` на раздел; Key 0 / IV 0 общие, IV 0 — в
    загрузочном заголовке); источник ключа BBRAM или eFuse. Недостающие `.nky` создаются со случайными
    ключами, как у bootgen;
  - в редакторе: отметки «контрольная сумма / подпись RSA / шифрование AES» у раздела и раздел «Защита»
    с ключами; «Снять подписи для правки» превращает подписанный образ в обычные данные, после правки он
    подписывается заново при сохранении (те же ключи дают тот же образ байт в байт);
  - в CLI: BIF в режиме bootgen и команда `sign` (подписать заново или снять подписи).
- **Структура**: дамп заголовков в духе `bootgen -read` с проверкой контрольных сумм и описанием
  содержимого разделов.
- **Дерево устройств**: DTB-разделы и flat_dt-образы внутри FIT (`image.ub`) — декомпиляция в DTS,
  правка и компиляция обратно (синтаксис dtc), быстрая правка `bootargs`, импорт/экспорт DTS и DTB.
  В FIT хэши пересчитываются; DTS без правок компилируется в те же байты.
  Редактор DTS из ItbEditor (AvalonEdit): подсветка синтаксиса, проверка на лету с подчёркиванием ошибок,
  автодополнение (Ctrl+Пробел), переход к определению метки (F12) и обратно (Alt+←), свёртка узлов,
  поиск и замена (Ctrl+F, F3), комментирование (Ctrl+/), масштаб Ctrl+колесо.
- **Проверка образа** (в редакторе — список под таблицей, в CLI — `check`): размер FSBL (Zynq — 192 КБ,
  ZynqMP — OCM 256 КБ и область FSBL 0xFFFC0000–0xFFFE9FFF), адрес загрузки FSBL, точки входа,
  PMU ≤ 128 КБ, CPU загрузчика и ядро в заголовке, R5 с AArch64, пересечения адресов загрузки,
  устройство битстрима по IDCODE (XC7Z…/XCZU…) против архитектуры, CRC uImage, хэши FIT, целостность DTB.
- **Сравнение двух образов** (страница «Сравнение», в CLI — `compare`): поля загрузочного заголовка,
  регистры, PMU; разделы сопоставляются по имени образа (переименованные — по месту) и помечаются как
  совпадает / смещён / изменён / добавлен / удалён. Для выбранной пары — таблица полей (адреса, атрибуты,
  размер, SHA-256) и различия: строки DTS для DTB и деревьев внутри FIT, иначе hex-дамп отличающихся строк.
  Слева можно взять образ, открытый в редакторе, вместе с несохранёнными правками; файлы можно перетаскивать.
- **Проверка подписей и контрольных сумм** (в редакторе — список проверок и страница «Структура»,
  в CLI — `verify`): контрольные суммы заголовков, MD5 разделов (Zynq), SHA3 (ZynqMP, у FSBL — Keccak),
  RSA-2048 + SHA-256 (Zynq: SPK, разделы; подпись FSBL охватывает и загрузочный заголовок),
  RSA-4096 + SHA3-384 (ZynqMP: SPK, подпись заголовков, загрузочного заголовка, разделов, битстрим блоками
  по 8 МБ). Подписи проверяются открытыми ключами из сертификатов; печатается хэш PPK для eFuse
  (как `bootgen -efuseppkbits`), `--ppk-hash` сверяет его с ожидаемым. Всё на C# (`System.Numerics`,
  свой Keccak), без OpenSSL. Сверено с образами, подписанными bootgen.
- **Командная строка `zynqboottool-cli`** (Windows и Linux, один файл без .NET) — см. ниже.

Совместимость: на тестовых наборах (Zynq и ZynqMP: FSBL из нескольких сегментов, PMU, битстрим,
ELF с несколькими PT_LOAD, бинарники с `load/startup`, `offset`, все атрибуты ZynqMP) результат
**побайтово совпадает с bootgen**; образы mkbootimage читаются без потери данных (при сохранении
раскладка становится как у bootgen). Тесты — `tests/ZynqBootTool.Core.Tests`, эталонные образы
пересоздаются скриптом `tests/ZynqBootTool.Core.Tests/Fixtures/make_fixtures.sh`.

Ограничения защиты: не поддерживаются PUF, «серые»/«чёрные» ключи, операционный ключ (`Key Opt`),
смена ключей по блокам (`blocks=`), ECDSA, заранее подписанные данные (`ppkfile`/`spkfile` без секретных
ключей, `spksignature`), шифрование битстримов Zynq-7000. Зашифрованные разделы прочитанного образа
хранятся «как есть» (ключа к ним нет), подписанные — тоже, пока их не «снять» для правки; программа
предупреждает, если такой образ пересобирается. Versal (PDI) — другой формат, не поддерживается.

Работа с FDT/DTS, FIT и uImage и редактор DTS взяты без изменений из [ItbEditor](https://github.com/alexsys87/ItbEditor)
(`src/ZynqBootTool.Core/ItbEditor`, там же — откуда и как обновлять); сжатие FIT — управляемые
библиотеки SharpCompress и K4os.LZ4.

## Командная строка (zynqboottool-cli)

Совместима с bootgen для образов без шифрования и подписи — можно подставить вместо bootgen в скрипты:

```
zynqboottool-cli -arch zynqmp -image boot.bif -o BOOT.BIN -w on     # побайтово как bootgen
zynqboottool-cli -arch zynqmp -read BOOT.BIN                        # заголовки
zynqboottool-cli -arch zynq -image bit.bif -process_bitstream bin   # system.bit.bin для FPGA manager
zynqboottool-cli -arch zynqmp -image secure.bif -o BOOT.BIN -efuseppkbits ppk.txt   # подписанный образ + хэш PPK
zynqboottool-cli -arch zynq -image enc.bif -o BOOT.BIN -encrypt efuse               # Zynq: источник ключа AES
```

| Команда | Что делает |
|---|---|
| `build` | собрать образ из BIF (`--arch`, `-o`, `-v`) |
| `info` | заголовки, содержимое разделов (DTB, FIT, uImage, битстрим) и проверки |
| `list` | таблица разделов: номер, образ, тип, смещение, размер, адреса, атрибуты |
| `check` | проверка образа или BIF (`--bif`); код возврата 1 при ошибках, `--strict` — и при предупреждениях |
| `unpack` | разделы + `boot.bif`, из которых собирается тот же образ |
| `extract` | раздел как есть, ELF, `.bit` или `.bin`; `--pmu` — прошивка PMU |
| `replace` | заменить данные образа (ELF, битстрим, бинарник) или PMU |
| `add`, `remove` | добавить файл с атрибутами как в BIF (`--bootloader`, `--load`, `--cpu`, `--el`…) / удалить образ |
| `dts`, `dtb` | дерево устройств в DTS (`-p system.dtb`, `-p image.ub:fdt-1`) и обратно в образ |
| `bootargs` | показать или заменить `/chosen/bootargs` во всех деревьях образа |
| `sign` | подписать образ (снова) ключами `--psk`/`--ssk` (`-p` — какие разделы, `--spk-id`, `--ppk-select`, `--spk-select`) или снять подписи и суммы (`--remove`) |
| `verify` | контрольные суммы и RSA-подписи; `--ppk-hash HEX` — сверить хэш PPK, `--require` — ошибка, если образ не подписан; код 1 при сбое |
| `compare` | сравнить два образа; `-p` — подробно одну пару (diff DTS или hex, `--hex`), `--all` — все поля, `--exit-code` — код 1 при различиях |

Команды, меняющие образ, пишут в `-o ФАЙЛ` или поверх исходного с `--in-place`.
Коды возврата: 0 — успех, 1 — ошибка, 2 — неверные параметры. `zynqboottool-cli <команда> --help` — справка.
Установщик MSI ставит `zynqboottool-cli.exe` рядом с программой и добавляет папку в системный `PATH`;
для Linux в релизе есть `zynqboottool-cli-netN-linux-x64.tar.gz` и `-linux-arm64.tar.gz`.

Код формата — `src/ZynqBootTool.Core`: `Boot/BootImageReader.cs`, `Boot/BootImageWriter.cs`,
`Bif/BifBuilder.cs`, `Bif/BifUnpacker.cs`, `Inputs/ElfFile.cs`, `Inputs/BitstreamFile.cs`.

## Сборка

Нужен .NET SDK (см. `global.json`); для обоих целевых фреймворков поставьте SDK всех используемых версий.

```powershell
dotnet build ZynqBootTool.sln -c Release
dotnet test tests/ZynqBootTool.Core.Tests -c Release
dotnet run --project src/ZynqBootTool.App -f net10.0-windows
```

Командная строка (Windows или Linux, один файл без установленного .NET):

```bash
dotnet publish src/ZynqBootTool.Cli -f net10.0 -r linux-x64 -p:PublishProfile=standalone -o out
tests/cli-smoke.sh out/zynqboottool-cli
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
`ZynqBootTool-netN-win-x64.msi` (с `zynqboottool-cli.exe` в `PATH`), `…-standalone.zip`, `…-win-x64.zip`,
`zynqboottool-cli-netN-win-x64.zip`, `zynqboottool-cli-netN-linux-x64.tar.gz`, `…-linux-arm64.tar.gz`
и `SHA256SUMS.txt`.
Тег `v1.2.3-beta.1` публикует предварительный релиз.
Программа находит новые релизы в «Настройки → Обновления».
