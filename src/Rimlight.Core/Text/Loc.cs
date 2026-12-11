using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Rimlight.Capture;

namespace Rimlight.Text;

/// <summary>
/// Strings by key. Two languages are built in and written out as JSON next to the config
/// on first run; from then on the folder is what gets read. Any other file in that folder
/// joins the language list, so a translation needs no rebuild.
/// </summary>
public static class Loc
{
    /// <summary>
    /// Bumped whenever the built-in strings change. Files on disk deliberately win over
    /// the built-ins so translations can be corrected - but that also meant an old file
    /// silently shadowed newly reworded labels, so a mismatched version rewrites it. Only
    /// the two built-in files are rewritten; added languages are left alone.
    /// </summary>
    const string Version = "48";

    /// <summary>
    /// Bookkeeping entries rather than translated text: the version a file was written
    /// from, and the name to show in the language list.
    /// </summary>
    const string VersionKey = "_version";
    const string NameKey = "_name";

    /// <summary>The languages the program carries inside itself.</summary>
    static readonly string[] BuiltinCodes = { "ru", "en" };

    public static string Language { get; private set; } = "ru";

    static Dictionary<string, string> _current = new();

    /// <summary>Built-ins plus whatever usable files the folder holds; rebuilt on load.</summary>
    static string[] _available = BuiltinCodes;
    static readonly Dictionary<string, string> _names = new();

    /// <summary>
    /// Set by the application on startup. The library has no config file of its own, and
    /// two programs share these strings, so neither may assume the other's folder.
    /// </summary>
    public static string Directory { get; private set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Rimlight", "lang");

    public static void Configure(string directory)
    {
        if (!string.IsNullOrWhiteSpace(directory)) Directory = directory;
    }

    public static string[] Available => _available;

    public static string DisplayName(string code) =>
        _names.TryGetValue(code, out var name) ? name : BuiltinName(code);

    static string BuiltinName(string code) => code switch
    {
        "ru" => "Русский",
        "en" => "English",
        _ => code
    };

    public static void Load(string language)
    {
        WriteDefaults();
        Scan();

        Language = Array.IndexOf(_available, language) >= 0 ? language : "ru";

        // английский подложкой: строка, пропущенная в переводе, показывается
        // по-английски, а не ключом
        var strings = English();
        if (Array.IndexOf(BuiltinCodes, Language) >= 0) Overlay(strings, Builtin(Language));
        Overlay(strings, ReadLocale(Language));

        _current = strings;
    }

    static void Overlay(Dictionary<string, string> onto, Dictionary<string, string>? from)
    {
        if (from == null) return;
        foreach (var kv in from) onto[kv.Key] = kv.Value;
    }

    /// <summary>Missing keys fall back to the key itself, so nothing ever renders blank.</summary>
    public static string T(string key) => _current.TryGetValue(key, out var v) ? v : key;

    /// <summary>
    /// A translated pair written inline, for one-off runtime text: log lines, device
    /// statuses, the words inside a statistics line.
    ///
    /// These are not worth dictionary keys. A key pays off when a string is reused or
    /// handed to a translator; a hundred and some log messages that each appear once would
    /// only turn into a hundred names nobody ever looks up, and the English would sit far
    /// away from the code that emits it.
    ///
    /// Anything other than Russian gets the English half: a language added as a file has
    /// no translation for these, so they follow the same English fallback as the keys.
    /// </summary>
    public static string P(string ru, string en) => Language == "ru" ? ru : en;

    /// <summary>
    /// Builds the language list out of the folder: the file name is the code, "_name" is
    /// what the list shows. Everything that reads as a translation is offered, even a
    /// half-finished one - the keys it lacks come from English.
    /// </summary>
    static void Scan()
    {
        _names.Clear();
        foreach (var code in BuiltinCodes) _names[code] = BuiltinName(code);

        var extra = new List<string>();
        try
        {
            foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "*.json"))
            {
                string code = Path.GetFileNameWithoutExtension(path);
                if (code.Length == 0) continue;

                var loaded = ReadLocale(code);
                if (loaded == null) continue;

                if (Array.IndexOf(BuiltinCodes, code) < 0) extra.Add(code);

                if (loaded.TryGetValue(NameKey, out var name) && name.Trim().Length > 0) _names[code] = name.Trim();
                else if (!_names.ContainsKey(code)) _names[code] = code;
            }
        }
        catch (Exception ex)
        {
            ProbeLog.Log("lang", P("не удалось прочитать папку переводов: ",
                                  "could not read the translation folder: ") + ex.Message);
        }

        extra.Sort(StringComparer.OrdinalIgnoreCase);
        _available = BuiltinCodes.Concat(extra).ToArray();
    }

    /// <summary>
    /// How many known keys a file must carry to be taken for a translation. Verifying the
    /// whole set would reject a partial translation that works perfectly well, while this
    /// much keeps an unrelated JSON file, an exported config for one, out of the list.
    /// </summary>
    const int MinKnownKeys = 8;

    /// <summary>Reads one file of the folder; null if it is missing or is not a translation.</summary>
    static Dictionary<string, string>? ReadLocale(string code)
    {
        string path = Path.Combine(Directory, code + ".json");
        if (!File.Exists(path)) return null;

        Dictionary<string, string>? loaded;
        try
        {
            // нестроковое значение бросает исключение здесь - это и есть проверка формата
            loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            ProbeLog.Log("lang", P("не удалось прочитать перевод ",
                                  "could not read translation ") + Path.GetFileName(path) + ": " + ex.Message);
            return null;
        }

        if (loaded == null || !IsLocale(loaded))
        {
            ProbeLog.Log("lang", P("не похоже на перевод, файл пропущен: ",
                                  "not a translation, file skipped: ") + Path.GetFileName(path));
            return null;
        }

        return loaded;
    }

    static bool IsLocale(Dictionary<string, string> loaded)
    {
        var known = English();
        int hits = 0;
        foreach (var key in loaded.Keys)
            if (known.ContainsKey(key) && ++hits >= MinKnownKeys) return true;

        return false;
    }

    static void WriteDefaults()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            // without the relaxed encoder every Cyrillic character lands as a numeric
            // escape, which makes a file meant for hand editing unreadable
            var opts = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            foreach (var code in BuiltinCodes)
            {
                string path = Path.Combine(Directory, code + ".json");
                if (File.Exists(path) && CurrentVersionOf(path) == Version) continue;

                File.WriteAllText(path, JsonSerializer.Serialize(Builtin(code), opts));
            }
        }
        catch (Exception ex)
        {
            ProbeLog.Log("lang", P("не удалось записать переводы: ",
                                  "could not write the translations: ") + ex.Message);
        }
    }

    static string CurrentVersionOf(string path)
    {
        try
        {
            var d = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            return d != null && d.TryGetValue(VersionKey, out var v) ? v : "";
        }
        catch
        {
            return "";
        }
    }

    static Dictionary<string, string> Builtin(string code)
    {
        var d = code == "en" ? English() : Russian();
        d[NameKey] = BuiltinName(code);
        d[VersionKey] = Version;
        return d;
    }

    static Dictionary<string, string> Russian() => new()
    {
        ["off"] = "выключено",

        ["tab.main"] = "Основное",
        ["tab.device"] = "Устройство",
        ["tab.layout"] = "Раскладка",
        ["tab.crop"] = "Кадрирование",
        ["tab.brightness"] = "Яркость",
        ["tab.color"] = "Цвет",
        ["tab.calibration"] = "Калибровка",
        ["tab.capture"] = "Захват",
        ["tab.power"] = "Питание",
        ["tab.about"] = "О программе",

        ["main.boost"] = "Усилить превью",
        ["main.boost.note"] = "Повышает яркость только в превью. Малые значения на светодиодах заметно ярче, чем на мониторе.",
        ["main.startmin"] = "Запускать свёрнутым в трей",
        ["about.head"] = "Rimlight",
        ["about.version"] = "Версия {0}",
        ["about.text"] = "Программа фоновой подсветки монитора: цвета по краям экрана усредняются по зонам и отправляются на адресную светодиодную ленту через контроллер на COM-порту. Поддерживаются два протокола контроллера: Adalight для Arduino и AWA для плат на RP2040 и ESP32 с прошивками HyperSerial.",
        ["about.text2"] = "Захват экрана выполняется методами Desktop Duplication, Windows Graphics Capture и GDI с автоматическим переключением, если текущий метод перестаёт выдавать кадры. Кадры могут передаваться модулю подсветки корпуса.",
        ["about.updates"] = "Проверять обновления при запуске",
        ["update.available"] = "Вышла версия {0}.",
        ["update.details"] = "Обновить…",
        ["update.title"] = "Rimlight {0}",
        ["update.install"] = "Установить и перезапустить",
        ["update.open"] = "Открыть на GitHub",
        ["update.close"] = "Закрыть",
        ["update.hide"] = "Скрыть до следующего запуска",
        ["update.nonotes"] = "К релизу нет описания.",
        ["update.downloading"] = "Скачивание: {0:0.0} из {1:0.0} МБ",
        ["update.restarting"] = "Запуск версии {0}…",
        ["update.manual.asset"] = "В релизе нет файла программы с контрольной суммой, установить его можно только вручную со страницы релиза.",
        ["update.manual.folder"] = "В папку программы нельзя писать, поэтому установить можно только вручную со страницы релиза.",
        ["update.failed.download"] = "Скачать не удалось: {0}",
        ["update.failed.hash"] = "Скачанный файл не совпал с контрольной суммой релиза и удалён.",
        ["update.failed.swap"] = "Не удалось заменить файл программы: {0}",
        ["update.failed.start"] = "Версия {0} не запустилась, работает прежняя: {1}.",
        ["about.repo"] = "Репозиторий проекта:",
        ["about.firmware"] = "Прошивка для Arduino и исходная задумка:",
        ["about.firmware.awa"] = "Прошивка для плат на RP2040:",
        ["main.stats"] = "Отображать статистику",
        ["capture.stats"] = "Статистика",
        ["main.stats.detailed"] = "Подробная статистика",
        ["main.stats.detailed.note"] = "Данные о задержках с разделением по этапам. Пишутся и в лог, если он включён.",
        ["main.stats.note"] = "Блок статистики: метод захвата, частота кадров, состояние порта.",
        ["main.stats.place"] = "Отображать статистику под схемой",
        ["main.stats.place.note"] = "Под схемой зон статистика скрывается вместе с превью. Без галки она выводится внизу этого раздела и видна при узком окне.",
        ["nav.preview"] = "Показывать превью",
        ["bar.aspect"] = "Восстановить соотношение сторон: подобрать ширину окна так, чтобы превью повторяло пропорции экрана. Высота не меняется.",
        ["bar.screen"] = "Отображать данные с экрана",
        ["bar.screen.note"] = "Кадр рисуется внутри кольца зон — тот самый, с которого берутся цвета, уже с расфокусом или резкостью. Требует запущенного вывода.",
        ["main.window"] = "Окно",
        ["main.backdrop"] = "Фон окна",
        ["main.backdrop.note"] = "Материал, которым Windows заполняет фон окна. Mica и Mica Alt окрашены в цвет обоев рабочего стола, Mica Alt сильнее. Сквозь акрил размыто видны окна позади.",
        ["main.backdrop.mica"] = "Mica",
        ["main.backdrop.micaalt"] = "Mica Alt",
        ["main.backdrop.acrylic"] = "Акрил",
        ["main.tray"] = "Сворачивать в трей",
        ["main.startup"] = "Запуск",
        ["main.autostart"] = "Запускать вместе с Windows",
        ["main.autostart.other"] = "Запускается другая копия по адресу: {0}",
        ["main.settings"] = "Настройки",
        ["main.settings.note"] = "Один файл со всем: экран и порт, раскладка, цвета, захват, питание.",
        ["main.logs"] = "Журнал",
        ["main.logs.note"] = "Рядом с журналом лежат файл настроек config.json и папка lang с переводами. Ссылка открывает эту папку.",
        ["main.log"] = "Вести журнал",
        ["main.language"] = "Язык",
        ["main.language.note"] = "Переводы лежат в JSON-файлах в папке lang рядом с настройками. Добавленный туда файл появляется в списке при следующем запуске, непереведённые строки берутся из английского. Как сделать перевод, описано в README.",
        ["main.export"] = "Экспорт…",
        ["main.import"] = "Импорт…",
        ["main.reset"] = "По умолчанию",
        ["main.reset.note"] = "Возвращает настройки к стандартным значениям. Монитор, протокол и порт, раскладка ленты, язык и положение окна не затрагиваются, как и настройки другого протокола. Как и любая другая правка, применяется сразу, а на диск попадает по кнопке «Применить».",
        ["main.exit"] = "Выход",

        ["device.monitor"] = "Монитор",
        ["device.protocol"] = "Протокол",
        ["device.protocol.adalight"] = "Adalight — Arduino и совместимые",
        ["device.protocol.awa"] = "AWA — HyperSerialPico, HyperSerialESP32",
        ["device.protocol.note"] = "Adalight — стоковый протокол прошивок для Arduino. AWA — его расширение с контрольной суммой, на нём работают прошивки HyperSerialPico и HyperSerialESP32. Раскладка, яркость, цвет и порт запоминаются для каждого протокола отдельно и подставляются при переключении, лента при этом сразу переподключается. В списке портов остаются только платы, подходящие выбранному протоколу.",
        ["device.port"] = "COM-порт",
        ["device.port.none"] = "нет подходящих устройств",
        ["device.baud"] = "Скорость, бод",
        ["device.baud.note"] = "Та же скорость должна быть выставлена в параметрах прошивки контроллера, иначе связи не будет.",
        ["device.order"] = "Порядок цветов",
        ["device.order.note"] = "В каком порядке каналы каждого диода уходят на контроллер. Если на ленте вместо красного светится зелёный или синий, прошивка собрана под другой порядок, и его можно поправить здесь без перепрошивки. Прошивкам Adalight и HyperSerial, собранным под свой тип ленты, нужен RGB. Меняется сразу, без переподключения.",
        ["device.apply"] = "Применить и переподключиться",

        ["layout.top"] = "Сверху",
        ["layout.bottom"] = "Снизу",
        ["layout.left"] = "Слева",
        ["layout.right"] = "Справа",
        ["layout.corner"] = "Стартовый угол",
        ["layout.corner.br"] = "правый нижний",
        ["layout.corner.bl"] = "левый нижний",
        ["layout.corner.tl"] = "левый верхний",
        ["layout.corner.tr"] = "правый верхний",
        ["layout.ccw"] = "Против часовой стрелки",
        ["layout.offset"] = "Смещение, диодов",
        ["layout.margin"] = "Отступ от углов по горизонтали, % ширины",
        ["layout.marginV"] = "Отступ от углов по вертикали, % ширины",
        ["layout.depth"] = "Глубина зоны, % ширины",
        ["layout.gap"] = "Вырез снизу по центру, % ширины",
        ["layout.gap.note"] = "Участок в середине нижней стороны без ленты, например под ножкой монитора. Диоды снизу делятся поровну между частями слева и справа от выреза.",
        ["layout.note"] = "Отступ зон от края экрана: сопоставляет превью с реальным положением диодов. Проценты считаются от ширины экрана.",
        ["layout.total"] = "Всего диодов: {0}",

        ["crop.head"] = "Фильм шире экрана идёт с чёрными полосами сверху и снизу, и диоды вдоль них не светят. Программа находит границы картинки и переносит зоны выборки внутрь неё.",
        ["crop.enable"] = "Адаптивное кадрирование",
        ["crop.enable.note"] = "Пока полосы есть, зоны выборки стоят внутри картинки; когда пропадают — возвращаются к краям экрана.",
        ["crop.vertical"] = "Полосы сверху и снизу",
        ["crop.vertical.note"] = "Фильм 2.35:1 или 21:9 на экране 16:9.",
        ["crop.horizontal"] = "Полосы слева и справа",
        ["crop.horizontal.note"] = "Видео 4:3 на широком экране и вертикальные ролики.",
        ["crop.stretch"] = "Растягивать картинку на всю ленту",
        ["crop.stretch.note"] = "Картинка раскладывается по всему кольцу, тёмных участков на ленте не остаётся. Если выключить, зоны только сходят с полос, оставаясь напротив своих мест на экране.",
        ["crop.min"] = "Минимальная полоса, % стороны",
        ["crop.min.note"] = "Полосы тоньше этой доли принимаются за тёмный край кадра.",
        ["crop.max"] = "Максимальная полоса, % стороны",
        ["crop.max.note"] = "Ограничивает глубину переноса, чтобы тёмная сцена не срезала картинку. У фильма 2.39:1 на экране 16:9 полоса — около 17% высоты.",
        ["crop.level"] = "Порог черноты",
        ["crop.level.note"] = "Значение канала, ниже которого пиксель считается чёрным. При нуле мешает шум сжатия, при высоком за полосу принимается тёмный край картинки.",
        ["crop.overlook"] = "Пропускать помехи, % стороны",
        ["crop.overlook.note"] = "Запас на субтитры и панель плеера, которые рисуются поверх полосы. Больше — держится увереннее, слишком много — захватывает край картинки.",
        ["crop.hold"] = "Задержка подтверждения, с",
        ["crop.hold.note"] = "Новые границы применяются, только если продержались столько времени. Больше — устойчивее к тёмным сценам, меньше — быстрее отклик.",
        ["crop.inset"] = "Запас от полосы, %",
        ["crop.inset.note"] = "Насколько глубже в картинку уводится найденная граница. Поиск идёт по уменьшенному кадру, где один пиксель отвечает за десятки, и первая строка, прочитанная как картинка, наполовину состоит из полосы — выборка с неё занижает яркость всей стороны.",
        ["crop.status.off"] = "Поиск полос выключен.",
        ["crop.status.none"] = "Полосы не найдены.",
        ["crop.status.v"] = "Найдено: сверху и снизу {0:0.0}%.",
        ["crop.status.h"] = "Найдено: слева и справа {0:0.0}%.",
        ["crop.status.both"] = "Найдено: сверху и снизу {0:0.0}%, слева и справа {1:0.0}%.",

        ["color.brightness"] = "Максимальная яркость",
        ["color.brightness.note"] = "Верхний предел яркости, одинаковый для всех кадров. Уменьшают, когда подсветка слепит в тёмной комнате: тусклые кадры теряют яркость наравне с яркими.",
        ["color.minluma"] = "Порог темноты",
        ["color.minluma.note"] = "Ниже этого уровня зона гаснет полностью. Убирает свечение от почти чёрных участков кадра — тёмной сцены, чёрной полосы плеера. Слишком высокий порог гасит и слабые, но настоящие цвета. При включённой минимальной подсветке погашенные зоны светятся ею.",
        ["color.boost"] = "Сверхъяркость",
        ["color.boost.note"] = "Поднимает каждый диод к полной яркости без смены оттенка: цвет умножается на это число, пока самый яркий канал не дойдёт до максимума. Тёмные сцены становятся светлее, почти яркие цвета уходят в полную яркость, и разница между ними на ленте уменьшается. Шум тёмных кадров усиливается вместе с ними. Множитель считается в линейном свете: сверхподсветке 10 в Prismatik соответствует примерно ×2,4.",
        ["color.backlight"] = "Минимальная подсветка",
        ["color.backlight.note"] = "Уровень, ниже которого лента не гаснет: на чёрном кадре она светит ровно и тускло вместо темноты. Диод, у которого хоть один канал ярче этого уровня, остаётся как есть, поэтому тёмные цветные сцены не выцветают. Разница между чёрным и почти чёрным пропадает.",
        ["color.shadow"] = "Обесцвечивание тёмного",
        ["color.shadow.note"] = "Баланс белого применяется одинаково ко всем уровням, поэтому на почти чёрном участке экрана от кадра остаётся только оттенок: чёрная полоса плеера с белыми цифрами при тёплом балансе светит тёмно-красным. Чем ниже яркость, тем сильнее цвет сводится к серому. Ноль отключает.",
        ["color.saturation"] = "Насыщенность",
        ["color.gamma"] = "Гамма",
        ["color.gamma.note"] = "Ноль оставляет яркость как на экране. Минус затемняет тени и средние тона, плюс осветляет их.",
        ["color.temperature"] = "Цветовая температура, K",
        ["color.gainR"] = "Усиление красного",
        ["color.gainG"] = "Усиление зелёного",
        ["color.gainB"] = "Усиление синего",
        ["color.calibrated"] = "Баланс белого задан в разделе «Калибровка».",
        ["color.dither"] = "Дизеринг",
        ["color.dither.note"] = "Сглаживает ступени на тёмных сценах, перенося ошибку округления на соседний диод.",
        ["color.rise"] = "Сглаживание: подъём",
        ["color.rise.note"] = "Доля пути до нового, более яркого цвета, проходимая за кадр. Меньшие значения дают более плавные переходы, но увеличивают запаздывание.",
        ["color.fall"] = "Сглаживание: спад",
        ["color.fall.note"] = "То же при уменьшении яркости. Спад обычно делается медленнее подъёма, чтобы яркость снижалась плавно и не было мерцания на тёмных сценах.",
        ["color.power"] = "Предел тока",
        ["color.power.value"] = "{0:0.0} А из {1:0.0}",
        ["color.power.note"] = "Потолок тока для всей ленты. Срабатывает только на светлых кадрах, поэтому на цветных сценах разницы обычно не видно. Ставится по блоку питания: {0} диодов берут до {1:0.0} А.",

        ["capture.method"] = "Метод захвата",
        ["capture.auto"] = "Авто",
        ["capture.dda"] = "Только DDA",
        ["capture.wgc"] = "Только WGC",
        ["capture.gdi"] = "Только GDI (медленный)",
        ["capture.method.note"] = "Авто использует быстрые методы и переключается на медленный, когда они перестают выдавать кадры; применяется сразу. DDA (Desktop Duplication) — самый быстрый. WGC (Windows Graphics Capture) — немного медленнее, стабильнее в играх и полноэкранных приложениях. GDI — самый медленный, но работает почти везде.",
        ["capture.fps"] = "Максимум кадров в секунду",
        ["capture.fps.free"] = "без ограничения",
        ["capture.fps.note"] = "Ограничивает частоту, с которой кадры экрана сводятся к цветам зон, и вместе с ней нагрузку на видеокарту. Без ограничения кадры идут с той частотой, которую успевает принять лента. Ограничение кадров может повысить задержку вывода подсветки на ленту.",
        ["capture.sharpness"] = "Размытие и резкость",
        ["capture.sharpness.note"] = "Влево кадр расфокусируется до выборки: диод берёт цвет с окрестности своей зоны, не расширяя её, и соседние участки ленты переливаются друг в друга. Вправо соседние зоны расходятся по яркости, и светлое рядом с тёмным светит заметнее. На краю шкалы обработка кадра добавляет к задержке около 2 мс.",
        ["capture.blur"] = "размытие {0} %",
        ["capture.sharp"] = "резкость {0} %",
        ["capture.onchange"] = "Отправлять только при смене цветов",
        ["capture.onchange.note"] = "Прошивка выключает ленту, если данные не приходят 10 секунд, поэтому одинаковый кадр всё равно отправляется раз в 2 секунды.",
        ["capture.publish"] = "Передавать кадры модулю подсветки корпуса",
        ["capture.publish.note"] = "Кадры помещаются в разделяемую память для модуля подсветки корпуса (CaseLight), которому тогда не нужен собственный захват экрана. Если модуль не запущен, копирование бесполезно, поэтому по умолчанию выключено.",

        ["power.head"] = "Выключать подсветку при:",
        ["power.supply"] = "Питание ленты",
        ["power.exit"] = "выходе из программы",
        ["power.display"] = "выключении экрана",
        ["power.lock"] = "блокировке компьютера",
        ["power.suspend"] = "уходе в сон",

        ["stats.monitor"] = "монитор",
        ["stats.method"] = "метод",
        ["stats.capture"] = "захват",
        ["stats.output"] = "вывод",
        ["stats.port"] = "порт",
        ["stats.latency"] = "задержка",
        ["stats.ms"] = "мс",
        ["stats.worst"] = "худшая за 10 с",
        ["stats.stages"] = "по этапам",
        ["stats.stage.grab"] = "экран→захват",
        ["stats.stage.reduce"] = "свод",
        ["stats.stage.relay"] = "реле",
        ["stats.stage.out"] = "провод",
        ["stats.dropped"] = "отброшено",
        ["stats.drop.queue"] = "очередь",
        ["stats.drop.rate"] = "темп",
        ["stats.switches"] = "переключений",
        ["stats.sources"] = "источники",
        ["stats.current"] = "ток",
        ["stats.current.free"] = "{0:0.0} А из {1:0.0}",
        ["stats.current.limited"] = "{0:0.0} А из {1:0.0}; предел {2:0.0}",
        ["stats.sent"] = "отправлено",
        ["stats.skipped"] = "повторов",
        ["stats.reconnects"] = "переподключений",
        ["stats.notrunning"] = "захват не запущен",

        ["warn.port"] = "Не удалось открыть порт. Проверьте имя порта и что он не занят другой программой.",
        ["warn.screen"] = "Экран для захвата не найден. Вывод остановлен до его появления.",
        ["warn.count"] = "Сумма диодов {0} должна совпадать со значением NUM_LEDS в прошивке, иначе изображение смещается вдоль ленты.",

        ["dialog.filter"] = "Настройки Rimlight (*.json)|*.json",
        ["dialog.saveFail"] = "Не удалось сохранить: ",
        ["dialog.loadFail"] = "Не удалось прочитать: ",
        ["dialog.reset"] = "Вернуть настройки текущего протокола к стандартным значениям? Устройство, раскладка и язык не изменятся.",
        ["dialog.loaded"] = "Настройки загружены и применены.",
        ["tray.show"] = "Показать",
        ["apply"] = "Применить",
        ["cancel"] = "Отмена",
        ["unsaved"] = "Есть несохранённые изменения",

        ["bar.start"] = "Старт",
        ["bar.stop"] = "Стоп",
        ["bar.started"] = "Вывод запущен.",
        ["bar.stopped"] = "Вывод остановлен, лента погашена.",
        ["bar.running"] = "Идёт вывод, {0}.",
        ["bar.paused"] = "Вывод остановлен: {0}.",
        ["bar.byhand"] = "вручную",
        ["bar.applied"] = "Настройки применены и сохранены.",
        ["bar.cancelled"] = "Изменения отменены.",
        ["capture.autoSuffix"] = "авто",
        ["layout.overlay.show"] = "Показать схему на экране",
        ["layout.overlay.hide"] = "Скрыть схему",
        ["layout.overlay.note"] = "Схема отображается поверх всех окон на выбранном мониторе и обновляется при изменении настроек. Щелчок по ячейке подсвечивает её и соответствующий светодиод зелёным: так проверяется соответствие номеров. Esc закрывает схему.",
        ["calib.head"] = "Тестовый цвет выводится по краям экрана, и свет на стене сравнивается с ним.",
        ["calib.patches.show"] = "Показать тестовые цвета",
        ["calib.patches.hide"] = "Скрыть тестовые цвета",
        ["calib.patches.note"] = "Заливка ложится по краям экрана поверх всех окон. Esc убирает её.",
        ["calib.patches.brightness"] = "Яркость ленты в тесте",
        ["calib.patches.brightness.note"] = "Действует только во время теста. Оттенок от неё не зависит.",
        ["calib.patch.value"] = "{0} ({1}, {2}, {3})",
        ["calib.patch.white"] = "Белый",
        ["calib.patch.grey"] = "Серый",
        ["calib.patch.red"] = "Красный",
        ["calib.patch.green"] = "Зелёный",
        ["calib.patch.blue"] = "Синий",
        ["calib.patch.yellow"] = "Жёлтый",
        ["calib.patch.orange"] = "Оранжевый",
        ["calib.patch.cyan"] = "Бирюзовый",
        ["calib.patch.sky"] = "Голубой",
        ["calib.patch.magenta"] = "Пурпурный",
        ["calib.enable"] = "Тонкая настройка цветов",
        ["calib.enable.note"] = "Заменяет температуру и усиление каналов из раздела «Цвет». Белая точка при первом включении берётся оттуда же.",
        ["calib.white"] = "Белая точка",
        ["calib.white.note"] = "Подбирается по белому и серому тестовым цветам.",
        ["calib.white.r"] = "Красный канал",
        ["calib.white.g"] = "Зелёный канал",
        ["calib.white.b"] = "Синий канал",
        ["calib.hue"] = "Оттенок",
        ["calib.hue.note"] = "Сдвигает цвет к соседнему. Подбирается по тестовому цвету с тем же названием.",
        ["calib.sat"] = "Насыщенность",
        ["calib.sat.note"] = "Ниже единицы цвет бледнеет.",
        ["calib.toYellow"] = "к жёлтому {0}",
        ["calib.toMagenta"] = "к пурпурному {0}",
        ["calib.toCyan"] = "к бирюзовому {0}"
    };

    static Dictionary<string, string> English() => new()
    {
        ["off"] = "off",

        ["tab.main"] = "General",
        ["tab.device"] = "Device",
        ["tab.layout"] = "Layout",
        ["tab.crop"] = "Cropping",
        ["tab.brightness"] = "Brightness",
        ["tab.color"] = "Colour",
        ["tab.calibration"] = "Calibration",
        ["tab.capture"] = "Capture",
        ["tab.power"] = "Power",
        ["tab.about"] = "About",

        ["main.boost"] = "Brighten preview",
        ["main.boost.note"] = "Raises brightness in the preview only. Low values are noticeably brighter on LEDs than on a monitor.",
        ["main.startmin"] = "Start minimised to tray",
        ["about.head"] = "Rimlight",
        ["about.version"] = "Version {0}",
        ["about.text"] = "Monitor bias lighting software: colours along the screen edges are averaged per zone and sent to an addressable LED strip through a controller on a serial port. Two controller protocols are supported: Adalight for Arduino and AWA for RP2040 and ESP32 boards running the HyperSerial firmwares.",
        ["about.text2"] = "Screen capture uses Desktop Duplication, Windows Graphics Capture and GDI, switching automatically when the current method stops delivering frames. Frames can be shared with the case lighting module.",
        ["about.updates"] = "Check for updates at startup",
        ["update.available"] = "Version {0} has been released.",
        ["update.details"] = "Update…",
        ["update.title"] = "Rimlight {0}",
        ["update.install"] = "Install and restart",
        ["update.open"] = "Open on GitHub",
        ["update.close"] = "Close",
        ["update.hide"] = "Hide until the next start",
        ["update.nonotes"] = "The release has no description.",
        ["update.downloading"] = "Downloading: {0:0.0} of {1:0.0} MB",
        ["update.restarting"] = "Starting version {0}…",
        ["update.manual.asset"] = "The release has no program file with a checksum, so it can only be installed by hand from the release page.",
        ["update.manual.folder"] = "The program folder cannot be written to, so the update can only be installed by hand from the release page.",
        ["update.failed.download"] = "Download failed: {0}",
        ["update.failed.hash"] = "The downloaded file did not match the release checksum and was deleted.",
        ["update.failed.swap"] = "Could not replace the program file: {0}",
        ["update.failed.start"] = "Version {0} did not start, the previous one is running: {1}.",
        ["about.repo"] = "Project repository:",
        ["about.firmware"] = "Arduino firmware and the original idea:",
        ["about.firmware.awa"] = "Firmware for RP2040 boards:",
        ["main.stats"] = "Show statistics",
        ["capture.stats"] = "Statistics",
        ["main.stats.detailed"] = "Detailed statistics",
        ["main.stats.detailed.note"] = "Latency figures broken down by stage. Written to the log too, when it is on.",
        ["main.stats.note"] = "The statistics block: capture method, frame rates, port state.",
        ["main.stats.place"] = "Show statistics under the zone map",
        ["main.stats.place.note"] = "Under the map the statistics are hidden along with the preview. Unticked, they go to the foot of this section and stay visible in the narrow window.",
        ["nav.preview"] = "Show preview",
        ["bar.aspect"] = "Restore the aspect ratio: set the window width so the preview keeps the proportions of the screen. The height is left alone.",
        ["bar.screen"] = "Show screen contents",
        ["bar.screen.note"] = "The frame is drawn inside the zone ring - the one the colours are taken from, blur or sharpening already applied. Requires the output to be running.",
        ["main.window"] = "Window",
        ["main.backdrop"] = "Window background",
        ["main.backdrop.note"] = "The material Windows fills the window background with. Mica and Mica Alt are tinted with the colour of the desktop wallpaper, Mica Alt more strongly. Acrylic shows the windows behind, blurred.",
        ["main.backdrop.mica"] = "Mica",
        ["main.backdrop.micaalt"] = "Mica Alt",
        ["main.backdrop.acrylic"] = "Acrylic",
        ["main.tray"] = "Minimise to tray",
        ["main.startup"] = "Startup",
        ["main.autostart"] = "Start with Windows",
        ["main.autostart.other"] = "Another copy starts from: {0}",
        ["main.settings"] = "Settings",
        ["main.settings.note"] = "One file with everything: the screen and port, the layout, colour, capture, power.",
        ["main.logs"] = "Log",
        ["main.logs.note"] = "The log sits next to config.json and the lang folder with the translations. The link opens that folder.",
        ["main.log"] = "Write log",
        ["main.language"] = "Language",
        ["main.language.note"] = "Translations are JSON files in the lang folder next to the settings. A file added there appears in the list on the next start, with untranslated lines taken from English. The README describes how to make one.",
        ["main.export"] = "Export…",
        ["main.import"] = "Import…",
        ["main.reset"] = "Defaults",
        ["main.reset.note"] = "Puts the settings back to their standard values. The screen, the protocol and port, the strip layout, the language and the window position are left alone, and so are the other protocol's settings. Like any other edit it applies at once and reaches the disk on Apply.",
        ["main.exit"] = "Exit",

        ["device.monitor"] = "Monitor",
        ["device.protocol"] = "Protocol",
        ["device.protocol.adalight"] = "Adalight — Arduino and compatibles",
        ["device.protocol.awa"] = "AWA — HyperSerialPico, HyperSerialESP32",
        ["device.protocol.note"] = "Adalight is the stock protocol of the Arduino firmwares. AWA is its extension with a checksum, spoken by the HyperSerialPico and HyperSerialESP32 firmwares. Layout, brightness, colour and port are kept separately for each protocol and brought back on switching, and the strip reconnects at once. The port list only offers boards that fit the chosen protocol.",
        ["device.port"] = "COM port",
        ["device.port.none"] = "no matching devices",
        ["device.baud"] = "Baud rate",
        ["device.baud.note"] = "The controller firmware must be configured for the same baud rate, or there will be no connection.",
        ["device.order"] = "Colour order",
        ["device.order.note"] = "The order in which the channels of each LED are sent to the controller. If the strip shows green or blue where red should be, the firmware was built for a different order, and it can be corrected here without reflashing. Adalight and HyperSerial firmwares built for their strip type need RGB. Takes effect at once, without reconnecting.",
        ["device.apply"] = "Apply and reconnect",

        ["layout.top"] = "Top",
        ["layout.bottom"] = "Bottom",
        ["layout.left"] = "Left",
        ["layout.right"] = "Right",
        ["layout.corner"] = "Start corner",
        ["layout.corner.br"] = "bottom right",
        ["layout.corner.bl"] = "bottom left",
        ["layout.corner.tl"] = "top left",
        ["layout.corner.tr"] = "top right",
        ["layout.ccw"] = "Counter-clockwise",
        ["layout.offset"] = "Offset, LEDs",
        ["layout.margin"] = "Corner margin, horizontal, % of width",
        ["layout.marginV"] = "Corner margin, vertical, % of width",
        ["layout.depth"] = "Zone depth, % of width",
        ["layout.gap"] = "Bottom gap at the centre, % of width",
        ["layout.gap.note"] = "Stretch in the middle of the bottom edge with no strip, for example at the monitor stand. The bottom LEDs are split evenly between the parts to the left and right of the gap.",
        ["layout.note"] = "Margin between the zones and the screen edge, used to align the preview with the physical LED positions. Percentages are of screen width.",
        ["layout.total"] = "Total LEDs: {0}",

        ["crop.head"] = "Material wider than the screen comes with black bars above and below it, and the LEDs along them do not light. The program finds the edges of the picture and moves the sampling zones inside them.",
        ["crop.enable"] = "Adaptive cropping",
        ["crop.enable.note"] = "While bars are present the sampling zones sit inside the picture; when the bars go, the zones return to the edges of the screen.",
        ["crop.vertical"] = "Bars above and below",
        ["crop.vertical.note"] = "2.35:1 or 21:9 material on a 16:9 screen.",
        ["crop.horizontal"] = "Bars left and right",
        ["crop.horizontal.note"] = "4:3 material on a wide screen, and vertical video.",
        ["crop.stretch"] = "Spread the picture over the whole strip",
        ["crop.stretch.note"] = "The picture is laid out across the entire ring, leaving no part of the strip dark. With this off the zones only step clear of the bars, staying opposite their own places on the screen.",
        ["crop.min"] = "Smallest bar, % of the side",
        ["crop.min.note"] = "Bars thinner than this are taken for a dark edge of the frame.",
        ["crop.max"] = "Largest bar, % of the side",
        ["crop.max.note"] = "Caps how far the sampling may move in, so a dark scene cannot cut the picture off. A 2.39:1 film on a 16:9 screen puts about 17% of the height in each bar.",
        ["crop.level"] = "Black threshold",
        ["crop.level.note"] = "The channel value below which a pixel counts as black. At zero the speckle of compression gets in the way; set too high, a dark edge of the picture is taken for bar.",
        ["crop.overlook"] = "Step over interference, % of the side",
        ["crop.overlook.note"] = "Margin for subtitles and player controls, which are drawn over the bar. Higher holds more reliably, too high takes in the edge of the picture.",
        ["crop.hold"] = "Confirmation delay, s",
        ["crop.hold.note"] = "New edges are acted on only once they have held for this long. Higher stands up to dark scenes better, lower responds sooner.",
        ["crop.inset"] = "Margin past the bar, %",
        ["crop.inset.note"] = "How much further into the picture the detected edge is moved. The scan runs on the reduced frame, where one pixel stands for dozens, so the first row read as picture is half bar - sampling from it drags the whole side down.",
        ["crop.status.off"] = "Bar detection off.",
        ["crop.status.none"] = "No bars found.",
        ["crop.status.v"] = "Found: {0:0.0}% top and bottom.",
        ["crop.status.h"] = "Found: {0:0.0}% left and right.",
        ["crop.status.both"] = "Found: {0:0.0}% top and bottom, {1:0.0}% left and right.",

        ["color.brightness"] = "Maximum brightness",
        ["color.brightness.note"] = "Upper limit on brightness, the same for every frame. Lowered when the light is too much for a dark room: dim frames lose as much as bright ones.",
        ["color.minluma"] = "Darkness threshold",
        ["color.minluma.note"] = "Below this level a zone goes out completely. Removes the glow from nearly black parts of the picture - a dark scene, the black bar of a player. Set too high it also puts out faint but genuine colours. With a minimum backlight set, the zones it puts out glow at that level.",
        ["color.boost"] = "Over-brightening",
        ["color.boost.note"] = "Raises each LED towards full brightness without changing its hue: the colour is multiplied by this number until its brightest channel reaches the top. Dark scenes get lighter, nearly bright colours go to full brightness, and the strip shows less difference between them. Noise in dark frames is amplified along with them. The factor applies in linear light: Prismatik's over-brightening of 10 corresponds to about ×2.4.",
        ["color.backlight"] = "Minimum backlight",
        ["color.backlight.note"] = "The level the strip never drops below: on a black frame it glows evenly and dimly instead of going dark. An LED with any channel brighter than this level is left alone, so dark coloured scenes do not wash out. The difference between black and nearly black is lost.",
        ["color.shadow"] = "Shadow desaturation",
        ["color.shadow.note"] = "White balance applies the same tint at every level, so in a nearly black part of the frame that tint is all that reaches the strip: a black player bar with white digits lights it dark red under a warm balance. The lower the brightness, the further the colour is pulled towards grey. Zero switches it off.",
        ["color.saturation"] = "Saturation",
        ["color.gamma"] = "Gamma",
        ["color.gamma.note"] = "Zero keeps brightness as on screen. Minus darkens shadows and midtones, plus lightens them.",
        ["color.temperature"] = "Colour temperature, K",
        ["color.gainR"] = "Red gain",
        ["color.gainG"] = "Green gain",
        ["color.gainB"] = "Blue gain",
        ["color.calibrated"] = "White balance is set in the Calibration section.",
        ["color.dither"] = "Dithering",
        ["color.dither.note"] = "Smooths banding in dark scenes by passing the rounding error to the next LED.",
        ["color.rise"] = "Smoothing: rise",
        ["color.rise.note"] = "The share of the way towards a new, brighter colour covered per frame. Lower values give smoother transitions but increase the lag.",
        ["color.fall"] = "Smoothing: fall",
        ["color.fall.note"] = "The same for decreasing brightness. Fall is usually slower than rise so brightness drops gradually without flicker in dark scenes.",
        ["color.power"] = "Current ceiling",
        ["color.power.value"] = "{0:0.0} A of {1:0.0}",
        ["color.power.note"] = "Ceiling on the current the whole strip draws. It only engages on bright frames, so coloured scenes usually show no difference. Set it by the supply: {0} LEDs draw up to {1:0.0} A.",

        ["capture.method"] = "Capture method",
        ["capture.auto"] = "Auto",
        ["capture.dda"] = "DDA only",
        ["capture.wgc"] = "WGC only",
        ["capture.gdi"] = "GDI only (slow)",
        ["capture.method.note"] = "Auto uses the fast methods and switches to the slow one when they stop delivering frames; applies immediately. DDA (Desktop Duplication) is the fastest. WGC (Windows Graphics Capture) is slightly slower and steadier in games and fullscreen applications. GDI is the slowest but works almost everywhere.",
        ["capture.fps"] = "Maximum frames per second",
        ["capture.fps.free"] = "no limit",
        ["capture.fps.note"] = "Limits how often screen frames are reduced to zone colours, and with that the load on the graphics card. With no limit frames go through as fast as the strip can accept them. Limiting the frame rate can increase the delay before a change reaches the strip.",
        ["capture.sharpness"] = "Blur and sharpness",
        ["capture.sharpness.note"] = "To the left the frame is defocused before sampling: an LED takes its colour from around its zone without that zone growing, and neighbouring stretches of the strip run into each other. To the right neighbouring zones are pushed apart in brightness, so a light patch beside a dark one reads stronger. At the end of the scale the work on the frame adds about 2 ms of delay.",
        ["capture.blur"] = "blur {0}%",
        ["capture.sharp"] = "sharpness {0}%",
        ["capture.onchange"] = "Send only when colours change",
        ["capture.onchange.note"] = "The firmware turns the strip off after 10 seconds without data, so an identical frame is still sent every 2 seconds.",
        ["capture.publish"] = "Share frames with the case lighting module",
        ["capture.publish.note"] = "Frames are placed in shared memory for the case lighting module (CaseLight), which then needs no screen capture of its own. With the module not running the copy is useless, so this is off by default.",

        ["power.head"] = "Turn the strip off on:",
        ["power.supply"] = "Strip supply",
        ["power.exit"] = "application exit",
        ["power.display"] = "display off",
        ["power.lock"] = "workstation lock",
        ["power.suspend"] = "sleep",

        ["stats.monitor"] = "monitor",
        ["stats.method"] = "method",
        ["stats.capture"] = "capture",
        ["stats.output"] = "output",
        ["stats.port"] = "port",
        ["stats.latency"] = "latency",
        ["stats.ms"] = "ms",
        ["stats.worst"] = "worst in 10 s",
        ["stats.stages"] = "stages",
        ["stats.stage.grab"] = "screen→capture",
        ["stats.stage.reduce"] = "reduce",
        ["stats.stage.relay"] = "relay",
        ["stats.stage.out"] = "wire",
        ["stats.dropped"] = "dropped",
        ["stats.drop.queue"] = "queue",
        ["stats.drop.rate"] = "rate",
        ["stats.switches"] = "switches",
        ["stats.sources"] = "sources",
        ["stats.current"] = "current",
        ["stats.current.free"] = "{0:0.0} A of {1:0.0}",
        ["stats.current.limited"] = "{0:0.0} A of {1:0.0}; ceiling {2:0.0}",
        ["stats.sent"] = "sent",
        ["stats.skipped"] = "repeats",
        ["stats.reconnects"] = "reconnects",
        ["stats.notrunning"] = "capture not running",

        ["warn.port"] = "Could not open the port. Check the port name and that no other program is using it.",
        ["warn.screen"] = "The screen to capture was not found. Output is stopped until it is back.",
        ["warn.count"] = "The LED total {0} must match NUM_LEDS in the firmware, otherwise the image is shifted along the strip.",

        ["dialog.filter"] = "Rimlight settings (*.json)|*.json",
        ["dialog.saveFail"] = "Could not save: ",
        ["dialog.loadFail"] = "Could not read: ",
        ["dialog.reset"] = "Put the current protocol's settings back to their standard values? The device, the layout and the language are not affected.",
        ["dialog.loaded"] = "Settings loaded and applied.",
        ["tray.show"] = "Show",
        ["apply"] = "Apply",
        ["cancel"] = "Cancel",
        ["unsaved"] = "Unsaved changes",

        ["bar.start"] = "Start",
        ["bar.stop"] = "Stop",
        ["bar.started"] = "Output started.",
        ["bar.stopped"] = "Output stopped, the strip is dark.",
        ["bar.running"] = "Output is running, {0}.",
        ["bar.paused"] = "Output stopped: {0}.",
        ["bar.byhand"] = "by hand",
        ["bar.applied"] = "Settings applied and saved.",
        ["bar.cancelled"] = "Changes discarded.",
        ["capture.autoSuffix"] = "auto",
        ["layout.overlay.show"] = "Show map on screen",
        ["layout.overlay.hide"] = "Hide map",
        ["layout.overlay.note"] = "The map is shown on top of all windows on the selected monitor and follows setting changes. Clicking a cell highlights it and the matching LED in green to verify the numbering. Esc closes the map.",
        ["calib.head"] = "The test colour is shown along the screen edges for comparison with the light on the wall.",
        ["calib.patches.show"] = "Show test colours",
        ["calib.patches.hide"] = "Hide test colours",
        ["calib.patches.note"] = "The colour fills the screen edges on top of all windows. Esc removes it.",
        ["calib.patches.brightness"] = "Strip brightness in test",
        ["calib.patches.brightness.note"] = "Applies only during the test. The hue does not depend on it.",
        ["calib.patch.value"] = "{0} ({1}, {2}, {3})",
        ["calib.patch.white"] = "White",
        ["calib.patch.grey"] = "Grey",
        ["calib.patch.red"] = "Red",
        ["calib.patch.green"] = "Green",
        ["calib.patch.blue"] = "Blue",
        ["calib.patch.yellow"] = "Yellow",
        ["calib.patch.orange"] = "Orange",
        ["calib.patch.cyan"] = "Cyan",
        ["calib.patch.sky"] = "Sky blue",
        ["calib.patch.magenta"] = "Magenta",
        ["calib.enable"] = "Fine colour tuning",
        ["calib.enable.note"] = "Replaces the temperature and channel gains of the Colour section. On first use the white point is taken from there.",
        ["calib.white"] = "White point",
        ["calib.white.note"] = "Matched with the white and grey test colours.",
        ["calib.white.r"] = "Red channel",
        ["calib.white.g"] = "Green channel",
        ["calib.white.b"] = "Blue channel",
        ["calib.hue"] = "Hue",
        ["calib.hue.note"] = "Moves the colour towards its neighbour. Matched with the test colour of the same name.",
        ["calib.sat"] = "Saturation",
        ["calib.sat.note"] = "Below one the colour gets paler.",
        ["calib.toYellow"] = "to yellow {0}",
        ["calib.toMagenta"] = "to magenta {0}",
        ["calib.toCyan"] = "to cyan {0}"
    };
}
