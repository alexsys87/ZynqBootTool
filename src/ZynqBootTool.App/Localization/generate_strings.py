# Generates Strings.resx (English, neutral) and Strings.ru.resx from one table.
# The table is the single source of truth: edit it, run the script, commit all three files.
# Usage (from the repository root):
#   python3 src/ZynqBootTool.App/Localization/generate_strings.py
# Each row: (key, English, Russian). Keys: <Area>_<Name>; {0}, {1}... are string.Format arguments
# and must be the same in every language (LocalizationTests checks it).
import os
import sys
from xml.sax.saxutils import escape

S = [
("App_Title", "ZynqBootTool", "ZynqBootTool"),
("Cancel", "Cancel", "Отмена"),
("Error_Title", "Error", "Ошибка"),

("Nav_Image", "Boot image", "Загрузочный образ"),
("Nav_Build", "Build from BIF", "Сборка из BIF"),
("Nav_Structure", "Structure", "Структура"),
("Nav_Settings", "Settings", "Настройки"),

("Arch_Zynq", "Zynq-7000", "Zynq-7000"),
("Arch_ZynqMP", "Zynq UltraScale+ MPSoC", "Zynq UltraScale+ MPSoC"),

("Image_NoImage", "No image open", "Образ не открыт"),
("Image_Summary", "{0} partitions in {1} images · {2}", "Разделов: {0}, образов: {1} · {2}"),
("Image_FixedSuffix", " (fixed)", " (фикс.)"),
("Image_Open", "Open…", "Открыть…"),
("Image_NewZynq", "New Zynq-7000", "Новый Zynq-7000"),
("Image_NewZynqMP", "New ZynqMP", "Новый ZynqMP"),
("Image_Save", "Save", "Сохранить"),
("Image_SaveAs", "Save as…", "Сохранить как…"),
("Image_Unpack", "Unpack to folder (BIF)…", "Распаковать в папку (BIF)…"),
("Image_UnpackTitle", "Folder for the partitions and boot.bif", "Папка для разделов и boot.bif"),
("Image_EmptyHint", "Open a BOOT.BIN made by bootgen or mkbootimage, create a new image, or drop a file here.", "Откройте BOOT.BIN, созданный bootgen или mkbootimage, создайте новый образ или перетащите файл сюда."),
("Image_Add", "Add file…", "Добавить файл…"),
("Image_AddBootloader", "Add bootloader…", "Добавить загрузчик…"),
("Image_AddBitstream", "Add bitstream…", "Добавить битстрим…"),
("Image_Replace", "Replace…", "Заменить…"),
("Image_Extract", "Extract…", "Извлечь…"),
("Image_MoveUp", "Move the image up", "Переместить образ выше"),
("Image_MoveDown", "Move the image down", "Переместить образ ниже"),
("Image_Remove", "Remove", "Удалить"),

("Col_Image", "Image", "Образ"),
("Col_Kind", "Type", "Тип"),
("Col_Offset", "Offset", "Смещение"),
("Col_Size", "Size", "Размер"),
("Col_Load", "Load", "Загрузка"),
("Col_Exec", "Entry", "Запуск"),
("Col_Target", "Target", "Назначение"),

("Kind_Bootloader", "Bootloader (FSBL)", "Загрузчик (FSBL)"),
("Kind_Bitstream", "Bitstream", "Битстрим ПЛИС"),
("Kind_Executable", "Executable", "Программа"),
("Kind_UImage", "U-Boot image", "Образ U-Boot"),
("Kind_DeviceTree", "Device tree", "Дерево устройств"),
("Kind_Gzip", "Gzip data", "Данные gzip"),
("Kind_Data", "Data", "Данные"),
("Kind_Encrypted", "Encrypted / signed", "Зашифрован / подписан"),

("Device_None", "None", "Нет"),
("Device_PS", "PS (processor)", "PS (процессор)"),
("Device_PL", "PL (FPGA)", "PL (ПЛИС)"),
("Device_Internal", "Internal", "Внутреннее"),

("Cpu_None", "None", "Нет"),
("Cpu_A53Core0", "A53-0", "A53-0"),
("Cpu_A53Core1", "A53-1", "A53-1"),
("Cpu_A53Core2", "A53-2", "A53-2"),
("Cpu_A53Core3", "A53-3", "A53-3"),
("Cpu_R5Core0", "R5-0", "R5-0"),
("Cpu_R5Core1", "R5-1", "R5-1"),
("Cpu_R5Lockstep", "R5 lockstep", "R5 lockstep"),
("Cpu_Pmu", "PMU", "PMU"),

("Owner_Fsbl", "FSBL", "FSBL"),
("Owner_UBoot", "U-Boot", "U-Boot"),

("BootDevice_0", "Same as boot device", "Тот же, что и загрузочный"),
("BootDevice_1", "QSPI 32-bit", "QSPI 32 бит"),
("BootDevice_2", "QSPI 24-bit", "QSPI 24 бит"),
("BootDevice_3", "NAND", "NAND"),
("BootDevice_4", "SD0", "SD0"),
("BootDevice_5", "SD1", "SD1"),
("BootDevice_6", "SD level shifter", "SD с преобразователем уровней"),
("BootDevice_7", "eMMC", "eMMC"),
("BootDevice_8", "USB", "USB"),
("BootDevice_9", "Ethernet", "Ethernet"),
("BootDevice_10", "PCIe", "PCIe"),
("BootDevice_11", "SATA", "SATA"),

("Prop_Title", "Partition", "Раздел"),
("Prop_Name", "Image name", "Имя образа"),
("Prop_Load", "Load address", "Адрес загрузки"),
("Prop_Exec", "Entry address", "Адрес запуска"),
("Prop_Offset", "Fixed offset in the file", "Фиксированное смещение в файле"),
("Prop_OffsetAuto", "auto", "авто"),
("Prop_Bootloader", "Bootloader (FSBL started by the BootROM)", "Загрузчик (FSBL, запускается BootROM)"),
("Prop_Device", "Destination device", "Устройство назначения"),
("Prop_Cpu", "Destination CPU", "Процессор назначения"),
("Prop_ExceptionLevel", "Exception level", "Уровень исключений"),
("Prop_AArch32", "AArch32 execution state", "Режим AArch32"),
("Prop_TrustZone", "TrustZone (secure)", "TrustZone (защищённый)"),
("Prop_EarlyHandoff", "Early handoff", "Ранняя передача управления"),
("Prop_Owner", "Loaded by", "Загружает"),
("Prop_Attributes", "Attribute word", "Слово атрибутов"),
("Prop_Apply", "Apply", "Применить"),
("Prop_Hint", "Name, attributes and offset apply to the whole image (all its partitions); addresses to the selected partition.", "Имя, атрибуты и смещение относятся ко всему образу (ко всем его разделам), адреса — к выбранному разделу."),

("Header_Title", "Boot header", "Загрузочный заголовок"),
("Header_KeySource", "Key source", "Источник ключа"),
("Header_NotEncrypted", "not encrypted", "без шифрования"),
("Header_QspiConfig", "QSPI configuration word (0x44)", "Слово конфигурации QSPI (0x44)"),
("Header_FsblAttributes", "FSBL attributes (0x44)", "Атрибуты FSBL (0x44)"),
("Header_BootDevice", "Load other partitions from", "Остальные разделы загружать с"),
("Header_Apply", "Apply", "Применить"),
("Header_RegInit", "Register initialization", "Инициализация регистров"),
("Header_RegInitCount", "{0} register writes before the FSBL", "Записей в регистры перед FSBL: {0}"),
("Header_Import", "Import…", "Импорт…"),
("Header_Export", "Export…", "Экспорт…"),
("Header_Clear", "Clear", "Очистить"),
("Header_Pmu", "PMU firmware", "Прошивка PMU"),
("Header_PmuPresent", "Loaded with the FSBL, {0}", "Загружается вместе с FSBL, {0}"),
("Header_PmuAbsent", "None", "Нет"),
("Header_PmuLoad", "Load…", "Загрузить…"),

("Format_Raw", "Data as stored", "Данные как есть"),
("Format_Elf", "ELF", "ELF"),
("Format_Bit", "Bitstream with header", "Битстрим с заголовком"),
("Format_BitstreamBin", "Bitstream binary", "Двоичный битстрим"),

("Status_Opened", "Opened {0}: {1}, {2} partitions.", "Открыт {0}: {1}, разделов: {2}."),
("Status_New", "New empty image. Add the bootloader and the other files.", "Новый пустой образ. Добавьте загрузчик и остальные файлы."),
("Status_Saved", "Saved {0} ({1}).", "Сохранено: {0} ({1})."),
("Status_Unpacked", "Unpacked. BIF: {0}", "Распаковано. BIF: {0}"),
("Status_Added", "Added.", "Добавлено."),
("Status_Replaced", "{0}: data replaced with {1}.", "{0}: данные заменены на {1}."),
("Status_Extracted", "Saved {0} ({1}).", "Сохранено: {0} ({1})."),
("Status_Applied", "Changes applied. Save the image to write them.", "Изменения применены. Сохраните образ, чтобы записать их."),
("Status_OpenFirst", "Open or create an image first.", "Сначала откройте или создайте образ."),

("Error_ValueTooLarge", "The value is too large.", "Слишком большое значение."),
("Error_EmptyName", "The image name is empty.", "Имя образа не задано."),
("Error_BadHex", "{0}: \"{1}\" is not a hexadecimal number.", "{0}: «{1}» — не шестнадцатеричное число."),

("Confirm_DiscardTitle", "Discard changes?", "Отменить изменения?"),
("Confirm_DiscardMessage", "The open image has unsaved changes.", "В открытом образе есть несохранённые изменения."),
("Confirm_Discard", "Discard", "Не сохранять"),
("Confirm_CloseMessage", "The boot image has unsaved changes. Close anyway?", "В загрузочном образе есть несохранённые изменения. Всё равно закрыть?"),
("Confirm_RemoveTitle", "Remove the image?", "Удалить образ?"),
("Confirm_RemoveMessage", "\"{0}\" and all its partitions will be removed.", "«{0}» и все его разделы будут удалены."),
("Confirm_SecureTitle", "Encrypted or signed image", "Зашифрованный или подписанный образ"),
("Confirm_SecureMessage", "The image uses encryption or authentication. Its partitions are kept as they are, but headers are rewritten, so signatures may no longer match and the image may not boot.", "Образ использует шифрование или аутентификацию. Разделы сохраняются как есть, но заголовки переписываются, поэтому подписи могут перестать совпадать и образ может не загрузиться."),
("Confirm_SaveAnyway", "Save anyway", "Всё равно сохранить"),

("Build_Header", "Build from BIF", "Сборка из BIF"),
("Build_Description", "The same BIF syntax as Xilinx bootgen (non-secure images). Paths are relative to the BIF file.", "Тот же синтаксис BIF, что у Xilinx bootgen (образы без шифрования и подписи). Пути — относительно файла BIF."),
("Build_OpenBif", "Open BIF…", "Открыть BIF…"),
("Build_SaveBif", "Save BIF", "Сохранить BIF"),
("Build_Arch", "Architecture:", "Архитектура:"),
("Build_Unsaved", "BIF not saved: paths are relative to the output folder.", "BIF не сохранён: пути — относительно папки результата."),
("Build_BifSaved", "Saved {0}", "Сохранено: {0}"),
("Build_Output", "Output:", "Результат:"),
("Build_Browse", "Choose the output file", "Выбрать файл результата"),
("Build_Build", "Build", "Собрать"),
("Build_OpenResult", "Open in editor", "Открыть в редакторе"),
("Build_NoOutput", "Choose the output file.", "Выберите файл результата."),
("Build_Done", "Built {0} ({1}).", "Собран {0} ({1})."),

("Structure_Header", "Structure", "Структура"),
("Structure_Empty", "Open a boot image to see its headers.", "Откройте загрузочный образ, чтобы увидеть его заголовки."),
("Structure_Note", "Headers of {0} as stored on disk.", "Заголовки {0} в том виде, как они записаны на диске."),
("Structure_Unsaved", "Unsaved edits are not shown.", "Несохранённые правки не показаны."),

("Unit_B", "B", "Б"),
("Unit_KB", "KB", "КБ"),
("Unit_MB", "MB", "МБ"),
("Unit_GB", "GB", "ГБ"),
("Unit_TB", "TB", "ТБ"),

("Settings_Header", "Settings", "Настройки"),
("Settings_Appearance", "Appearance", "Оформление"),
("Settings_Theme", "Theme", "Тема"),
("Settings_ThemeDescription", "\"System\" follows the Windows setting", "«Системная» следует настройке Windows"),
("Theme_System", "System", "Системная"),
("Theme_Light", "Light", "Светлая"),
("Theme_Dark", "Dark", "Тёмная"),
("Settings_Language", "Language", "Язык"),
("Settings_LanguageDescription", "\"System\" uses the Windows display language", "«Системный» использует язык интерфейса Windows"),
("Language_System", "System", "Системный"),
("Language_English", "English", "English"),
("Language_Russian", "Русский", "Русский"),
("Settings_About", "About", "О программе"),
("Settings_Version", "Version {0} · .NET {1}", "Версия {0} · .NET {1}"),
("Update_Section", "Updates", "Обновления"),
("Update_Title", "ZynqBootTool updates", "Обновления ZynqBootTool"),
("Update_Check", "Check for updates", "Проверить обновления"),
("Update_Checking", "Checking GitHub for a new version…", "Поиск новой версии на GitHub…"),
("Update_UpToDate", "You have the latest version ({0}).", "Установлена последняя версия ({0})."),
("Update_Available", "Version {0} is available ({1}).", "Доступна версия {0} ({1})."),
("Update_AvailableNoAsset", "Version {0} is available, but it has no \"{1}\" file for this build. Open the release page to choose a file.", "Доступна версия {0}, но в ней нет файла «{1}» для этой сборки. Откройте страницу релиза, чтобы выбрать файл."),
("Update_Prerelease", "pre-release", "предварительная"),
("Update_CheckFailed", "Could not check for updates: {0}", "Не удалось проверить обновления: {0}"),
("Update_Download", "Download", "Скачать"),
("Update_Downloading", "Downloading {0}…", "Загрузка {0}…"),
("Update_DownloadingProgress", "Downloading {0}: {1} of {2}", "Загрузка {0}: {1} из {2}"),
("Update_DownloadFailed", "Could not download the update: {0}", "Не удалось скачать обновление: {0}"),
("Update_Cancelled", "Cancelled.", "Отменено."),
("Update_DownloadedInstaller", "The installer is downloaded and its SHA-256 checked: {0}", "Установщик скачан, SHA-256 проверена: {0}"),
("Update_DownloadedArchive", "The archive is downloaded and its SHA-256 checked: {0}\nClose ZynqBootTool and unpack the archive over the current copy.", "Архив скачан, SHA-256 проверена: {0}\nЗакройте ZynqBootTool и распакуйте архив поверх текущей копии."),
("Update_Install", "Install", "Установить"),
("Update_InstallConfirmTitle", "Install the update?", "Установить обновление?"),
("Update_InstallConfirmMessage", "ZynqBootTool will close and the installer of the new version will start.", "ZynqBootTool закроется, и запустится установщик новой версии."),
("Update_ShowInFolder", "Show in folder", "Показать в папке"),
("Update_ReleaseNotes", "What's new", "Что нового"),
("Update_CheckAutomatically", "Check for updates at startup", "Проверять обновления при запуске"),
("Update_CheckAutomaticallyDescription", "At most once a day ZynqBootTool asks GitHub whether a new release is out. Nothing is downloaded without your consent.", "Не чаще раза в сутки ZynqBootTool спрашивает у GitHub, вышел ли новый релиз. Без вашего согласия ничего не скачивается."),
("Update_IncludePrereleases", "Offer pre-release versions", "Предлагать предварительные версии"),
("Update_IncludePrereleasesDescription", "Also offer releases marked on GitHub as pre-release. They may be less stable.", "Предлагать и релизы, отмеченные на GitHub как предварительные. Они могут быть менее стабильны."),
("Settings_AboutText", "Opens, edits, unpacks and builds Xilinx Zynq-7000 and Zynq UltraScale+ boot images (BOOT.BIN) made by bootgen or zynq-mkbootimage. Pure C#, no external tools.", "Открывает, редактирует, распаковывает и собирает загрузочные образы Xilinx Zynq-7000 и Zynq UltraScale+ (BOOT.BIN), созданные bootgen или zynq-mkbootimage. Чистый C#, без внешних утилит."),
]

def resx(lang_index):
    out = ['<?xml version="1.0" encoding="utf-8"?>', '<root>',
           '  <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>',
           '  <resheader name="version"><value>2.0</value></resheader>',
           '  <resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>',
           '  <resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>']
    keys = set()
    for row in S:
        key = row[0]
        assert key not in keys, "duplicate key " + key
        assert len(row) == 3, "row needs (key, en, ru): " + key
        keys.add(key)
        out.append(f'  <data name="{key}" xml:space="preserve"><value>{escape(row[lang_index])}</value></data>')
    out.append('</root>')
    return "\n".join(out) + "\n"

d = sys.argv[1] if len(sys.argv) > 1 else os.path.dirname(os.path.abspath(__file__))
for name, index in (("Strings.resx", 1), ("Strings.ru.resx", 2)):
    with open(os.path.join(d, name), "w", encoding="utf-8", newline="\n") as f:
        f.write(resx(index))
print(len(S), "strings")
