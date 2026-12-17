// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Modstoke.Diagnostics;

// The startup screen's words in the player's language. Startup reports in English, long before the Loader's own
// localization runs, so the few things it says are kept here. The language is the Loader's "language" setting, else
// the one picked in the game's options, else Windows' own.
internal static class StartupText
{
    private const string GameKey = @"Software\Endnight\SonsOfTheForest", LocaleValue = "selected-locale_h3890535593";
    private const string ModsPrefix = "Loading mods";

    private static readonly string[] Codes = { "cs", "de", "es", "fi", "fr", "it", "ja", "ko", "pl", "pt", "ru", "sv", "tr", "zh-Hans", "zh-Hant" };

    private static readonly Dictionary<string, string[]> Phrases = new(StringComparer.Ordinal)
    {
        ["Starting up"] = new[] { "Spouštění", "Wird gestartet", "Iniciando", "Käynnistetään", "Démarrage", "Avvio", "起動中", "시작하는 중", "Uruchamianie", "Iniciando", "Запуск", "Startar", "Başlatılıyor", "正在启动", "正在啟動" },
        ["Starting"] = new[] { "Spouštění", "Start", "Iniciando", "Käynnistys", "Démarrage", "Avvio", "起動中", "시작 중", "Uruchamianie", "Iniciando", "Запуск", "Startar", "Başlatılıyor", "正在启动", "正在啟動" },
        ["Preparing the game's code"] = new[] { "Příprava kódu hry", "Spielcode wird vorbereitet", "Preparando el código del juego", "Valmistellaan pelin koodia", "Préparation du code du jeu", "Preparazione del codice del gioco", "ゲームのコードを準備中", "게임 코드 준비 중", "Przygotowywanie kodu gry", "Preparando o código do jogo", "Подготовка кода игры", "Förbereder spelets kod", "Oyun kodu hazırlanıyor", "正在准备游戏代码", "正在準備遊戲程式碼" },
        ["Applying patches"] = new[] { "Použití záplat", "Patches werden angewendet", "Aplicando parches", "Otetaan paikkauksia käyttöön", "Application des correctifs", "Applicazione delle patch", "パッチを適用中", "패치 적용 중", "Stosowanie poprawek", "Aplicando patches", "Применение патчей", "Tillämpar patchar", "Yamalar uygulanıyor", "正在应用补丁", "正在套用修補程式" },
        ["Starting the game"] = new[] { "Spouštění hry", "Spiel wird gestartet", "Iniciando el juego", "Käynnistetään peliä", "Lancement du jeu", "Avvio del gioco", "ゲームを起動中", "게임 시작 중", "Uruchamianie gry", "Iniciando o jogo", "Запуск игры", "Startar spelet", "Oyun başlatılıyor", "正在启动游戏", "正在啟動遊戲" },
        ["Loading Modstoke"] = new[] { "Načítání Modstoke", "Modstoke wird geladen", "Cargando Modstoke", "Ladataan Modstokea", "Chargement de Modstoke", "Caricamento di Modstoke", "Modstoke を読み込み中", "Modstoke 불러오는 중", "Wczytywanie Modstoke", "Carregando o Modstoke", "Загрузка Modstoke", "Läser in Modstoke", "Modstoke yükleniyor", "正在加载 Modstoke", "正在載入 Modstoke" },
        ["Finding mods"] = new[] { "Hledání modů", "Mods werden gesucht", "Buscando mods", "Etsitään modeja", "Recherche des mods", "Ricerca delle mod", "MOD を検索中", "모드 찾는 중", "Wyszukiwanie modów", "Procurando mods", "Поиск модов", "Söker efter moddar", "Modlar aranıyor", "正在查找模组", "正在尋找模組" },
        ["Preparing the game's systems"] = new[] { "Příprava systémů hry", "Spielsysteme werden vorbereitet", "Preparando los sistemas del juego", "Valmistellaan pelin järjestelmiä", "Préparation des systèmes du jeu", "Preparazione dei sistemi di gioco", "ゲームのシステムを準備中", "게임 시스템 준비 중", "Przygotowywanie systemów gry", "Preparando os sistemas do jogo", "Подготовка систем игры", "Förbereder spelets system", "Oyun sistemleri hazırlanıyor", "正在准备游戏系统", "正在準備遊戲系統" },
        [ModsPrefix] = new[] { "Načítání modů", "Mods werden geladen", "Cargando mods", "Ladataan modeja", "Chargement des mods", "Caricamento delle mod", "MOD を読み込み中", "모드 불러오는 중", "Wczytywanie modów", "Carregando mods", "Загрузка модов", "Läser in moddar", "Modlar yükleniyor", "正在加载模组", "正在載入模組" },
        ["Modstoke couldn't start"] = new[] { "Modstoke se nepodařilo spustit", "Modstoke konnte nicht gestartet werden", "No se pudo iniciar Modstoke", "Modstokea ei voitu käynnistää", "Impossible de démarrer Modstoke", "Impossibile avviare Modstoke", "Modstoke を起動できませんでした", "Modstoke를 시작할 수 없습니다", "Nie udało się uruchomić Modstoke", "Não foi possível iniciar o Modstoke", "Не удалось запустить Modstoke", "Modstoke kunde inte startas", "Modstoke başlatılamadı", "无法启动 Modstoke", "無法啟動 Modstoke" },
        [@"The game is starting without mods. Details are in BepInEx\LogOutput.log"] = new[] { @"Hra se spouští bez modů. Podrobnosti najdete v BepInEx\LogOutput.log", @"Das Spiel startet ohne Mods. Details stehen in BepInEx\LogOutput.log", @"El juego se inicia sin mods. Los detalles están en BepInEx\LogOutput.log", @"Peli käynnistyy ilman modeja. Lisätiedot ovat tiedostossa BepInEx\LogOutput.log", @"Le jeu démarre sans mods. Les détails se trouvent dans BepInEx\LogOutput.log", @"Il gioco si avvia senza mod. I dettagli sono in BepInEx\LogOutput.log", @"ゲームは MOD なしで起動します。詳細は BepInEx\LogOutput.log にあります", @"게임이 모드 없이 시작됩니다. 자세한 내용은 BepInEx\LogOutput.log에 있습니다", @"Gra uruchamia się bez modów. Szczegóły znajdziesz w BepInEx\LogOutput.log", @"O jogo está iniciando sem mods. Os detalhes estão em BepInEx\LogOutput.log", @"Игра запускается без модов. Подробности — в BepInEx\LogOutput.log", @"Spelet startar utan moddar. Detaljer finns i BepInEx\LogOutput.log", @"Oyun modlar olmadan başlatılıyor. Ayrıntılar BepInEx\LogOutput.log dosyasında", @"游戏将在不加载模组的情况下启动。详情见 BepInEx\LogOutput.log", @"遊戲將在不載入模組的情況下啟動。詳情請見 BepInEx\LogOutput.log" },
        ["Still working. This start is taking longer than usual."] = new[] { "Stále probíhá. Toto spuštění trvá déle než obvykle.", "Läuft noch. Dieser Start dauert länger als sonst.", "Sigue en marcha. Este inicio está tardando más de lo habitual.", "Työ jatkuu. Tämä käynnistys kestää tavallista kauemmin.", "Toujours en cours. Ce démarrage prend plus de temps que d'habitude.", "Ancora in corso. Questo avvio sta richiedendo più tempo del solito.", "処理中です。今回の起動はいつもより時間がかかっています。", "아직 진행 중입니다. 이번 시작은 평소보다 오래 걸리고 있습니다.", "Nadal trwa. To uruchamianie trwa dłużej niż zwykle.", "Ainda em andamento. Esta inicialização está demorando mais que o normal.", "Всё ещё идёт. Этот запуск занимает больше времени, чем обычно.", "Arbetar fortfarande. Den här starten tar längre tid än vanligt.", "Hâlâ çalışıyor. Bu başlatma her zamankinden uzun sürüyor.", "仍在进行。这次启动比平时更久。", "仍在進行。這次啟動比平時更久。" },
        ["First start after an update. This one takes longer."] = new[] { "První spuštění po aktualizaci. Tentokrát to potrvá déle.", "Erster Start nach einem Update. Dieser dauert länger.", "Primer inicio tras una actualización. Este tarda más.", "Ensimmäinen käynnistys päivityksen jälkeen. Tämä kestää pidempään.", "Premier démarrage après une mise à jour. Celui-ci prend plus de temps.", "Primo avvio dopo un aggiornamento. Questo richiede più tempo.", "アップデート後の初回起動です。少し時間がかかります。", "업데이트 후 첫 실행입니다. 이번에는 시간이 더 걸립니다.", "Pierwsze uruchomienie po aktualizacji. Potrwa dłużej.", "Primeira inicialização após uma atualização. Esta demora mais.", "Первый запуск после обновления. Он займёт больше времени.", "Första starten efter en uppdatering. Den här tar längre tid.", "Güncellemeden sonraki ilk başlatma. Bu biraz daha uzun sürer.", "更新后首次启动，这次需要更长时间。", "更新後首次啟動，這次需要較長時間。" },
    };

    private static int _index = -1;

    internal static string Language { get; private set; } = "en";

    internal static CultureInfo Culture { get; private set; } = CultureInfo.InvariantCulture;

    // Chinese, Japanese and Korean are not set in spaced capitals.
    internal static bool Spaced => Language is not ("ja" or "ko" or "zh-Hans" or "zh-Hant");

    // The face for the language, with whether it takes GDI+'s bold rather than having a bold face of its own. Latin and
    // Cyrillic text is set in Bahnschrift, the system's DIN, the nearest to the front end's Roboto Condensed.
    internal static (string Face, bool Bold) Face(bool heavy) => Language switch
    {
        "ja" => (heavy ? "Yu Gothic UI Semibold" : "Yu Gothic UI", false),
        "ko" => ("Malgun Gothic", heavy),
        "zh-Hans" => ("Microsoft YaHei UI", heavy),
        "zh-Hant" => ("Microsoft JhengHei UI", heavy),
        _ => (heavy ? "Bahnschrift SemiBold SemiConden" : "Bahnschrift", false),
    };

    internal static void Choose(string? userData) => Use(Read(userData));

    internal static void Use(string language)
    {
        Language = Normalize(language);
        _index = Array.IndexOf(Codes, Language);
        try { Culture = CultureInfo.GetCultureInfo(Language); }
        catch (CultureNotFoundException) { Culture = CultureInfo.InvariantCulture; }
    }

    // A reported phrase in the language. "Loading mods  3 / 12" keeps its count; a mod's own name is shown as it is.
    internal static string Of(string english)
    {
        if (_index < 0 || english.Length == 0) return english;
        if (Phrases.TryGetValue(english, out var words)) return words[_index];
        if (english.StartsWith(ModsPrefix, StringComparison.Ordinal) && english.Length > ModsPrefix.Length && english[ModsPrefix.Length] == ' ')
            return Phrases[ModsPrefix][_index] + english.Substring(ModsPrefix.Length);
        return english;
    }

    private static string Read(string? userData)
    {
        try
        {
            var settings = userData == null ? null : Path.Combine(userData, "openacai-loader.settings.cfg");
            if (settings != null && File.Exists(settings))
                foreach (var line in File.ReadLines(settings))
                {
                    var equals = line.IndexOf('=');
                    if (equals < 0 || !line.AsSpan(0, equals).Trim().Equals("language", StringComparison.OrdinalIgnoreCase)) continue;
                    var chosen = line.Substring(equals + 1).Trim();
                    if (chosen.Length > 0 && !chosen.Equals("auto", StringComparison.OrdinalIgnoreCase)) return chosen;
                }
            if (OperatingSystem.IsWindows())
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(GameKey);
                // Unity keeps a string preference as its bytes, with a nul at the end.
                if (key?.GetValue(LocaleValue) is byte[] bytes)
                {
                    var locale = System.Text.Encoding.UTF8.GetString(bytes).TrimEnd('\0', ' ');
                    if (locale.Length > 0) return locale;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Then Windows' language.
        }
        return CultureInfo.CurrentUICulture.Name;
    }

    private static string Normalize(string language)
    {
        var code = language.Replace('_', '-');
        if (code.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            return code.Contains("Hant", StringComparison.OrdinalIgnoreCase) || code.EndsWith("TW", StringComparison.OrdinalIgnoreCase)
                || code.EndsWith("HK", StringComparison.OrdinalIgnoreCase) || code.EndsWith("MO", StringComparison.OrdinalIgnoreCase)
                ? "zh-Hant" : "zh-Hans";
        var dash = code.IndexOf('-');
        return (dash > 0 ? code.Substring(0, dash) : code).ToLowerInvariant();
    }
}
