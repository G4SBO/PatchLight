using System.Globalization;

namespace PatchLight.Core;

// The app's words in the Windows display language. The English sentence is the key: L("All clear") returns the
// translation, or the English text when a language or a sentence isn't translated. Microsoft's own issue titles stay
// in English because they come from the English release health pages.
public static class Text
{
    public const string English = "en";

    // Language code -> English sentence -> translation.
    private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> Translations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["es"] = Spanish.Strings,
        ["de"] = German.Strings,
        ["fr"] = French.Strings,
        ["pt"] = Portuguese.Strings,
        ["zh-Hans"] = ChineseSimplified.Strings,
        ["zh-Hant"] = ChineseTraditional.Strings,
    };

    public static IReadOnlyCollection<string> Languages => Translations.Keys;

    public static IReadOnlyDictionary<string, string> TranslationsFor(string language) => Translations[language];

    // Chosen once, so every thread (WinUI, thread pool, timers) uses the same language.
    private static string language = Resolve(CultureInfo.CurrentUICulture, Environment.GetEnvironmentVariable("PATCHLIGHT_LANG"));
    private static CultureInfo culture = CultureFor(language);

    public static string Language => language;

    public static CultureInfo Culture => culture;

    // PATCHLIGHT_LANG (a code such as "es" or "en") wins over the Windows display language. Walks the culture's
    // parents, so es-MX finds "es", zh-TW finds "zh-Hant" and pt-BR finds "pt".
    public static string Resolve(CultureInfo uiCulture, string? overrideCode)
    {
        if (!string.IsNullOrWhiteSpace(overrideCode))
        {
            var code = overrideCode.Trim();
            if (code.Equals(English, StringComparison.OrdinalIgnoreCase)) return English;
            try
            {
                var chosen = Resolve(CultureInfo.GetCultureInfo(code), null);
                if (chosen != English) return chosen;
            }
            catch (CultureNotFoundException)
            {
            }
            // A code PatchLight has no words for: use the Windows language.
        }
        for (var c = uiCulture; !Equals(c, CultureInfo.InvariantCulture); c = c.Parent)
            if (Translations.ContainsKey(c.Name)) return Translations.Keys.First(k => k.Equals(c.Name, StringComparison.OrdinalIgnoreCase));
        return English;
    }

    // For a language passed on the command line (the elevated copy) or English for output nobody reads in the app.
    public static void Use(string? code)
    {
        language = code is not null && Translations.ContainsKey(code)
            ? Translations.Keys.First(k => k.Equals(code, StringComparison.OrdinalIgnoreCase))
            : English;
        culture = CultureFor(language);
    }

    // The command-line tool and the background check: English no matter what, so scripts and logs stay readable.
    public static void UseEnglish() => Use(English);

    public static string L(string english) => In(language, english);

    public static string L(string english, params object?[] args) => In(language, english, args);

    // The same, for a given language: what L does without touching the app-wide choice (used by tests).
    public static string In(string code, string english) =>
        Translations.TryGetValue(code, out var words) && words.TryGetValue(english, out var translated) ? translated : english;

    // A translation with a broken placeholder must never crash: fall back to the English sentence.
    public static string In(string code, string english, params object?[] args)
    {
        var formatCulture = code == language ? culture : CultureFor(code);
        try
        {
            return string.Format(formatCulture, In(code, english), args);
        }
        catch (FormatException)
        {
            return string.Format(formatCulture, english, args);
        }
    }

    private static CultureInfo CultureFor(string code) => code == English
        ? CultureInfo.GetCultureInfo("en-US")
        : code switch
        {
            "zh-Hans" => CultureInfo.GetCultureInfo("zh-CN"),
            "zh-Hant" => CultureInfo.GetCultureInfo("zh-TW"),
            "pt" => CultureInfo.GetCultureInfo("pt-BR"),
            _ => CultureInfo.GetCultureInfo(code),
        };
}
