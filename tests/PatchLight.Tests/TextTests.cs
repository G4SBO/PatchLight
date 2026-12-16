using System.Globalization;
using System.Text.RegularExpressions;
using PatchLight.Core;

namespace PatchLight.Tests;

public partial class TextTests
{
    [GeneratedRegex(@"\bL\(\s*""((?:[^""\\]|\\.)*)""")]
    private static partial Regex Call();

    // L( followed by anything but one plain string literal: $"...", @"...", a variable, or a literal glued to more text.
    [GeneratedRegex(@"\bL\(\s*(?!"")|\bL\(\s*""(?:[^""\\]|\\.)*""\s*\+")]
    private static partial Regex BadCall();

    [GeneratedRegex(@"(?<!\{)\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex Placeholder();

    private static string SourceRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "PatchLight.Core"))) return Path.Combine(dir.FullName, "src");
        throw new DirectoryNotFoundException("Couldn't find the src folder.");
    }

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(SourceRoot(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                && !f.Contains($"{Path.DirectorySeparatorChar}Translations{Path.DirectorySeparatorChar}")
                && Path.GetFileName(f) != "Text.cs");

    public static IReadOnlySet<string> EnglishSentences() =>
        SourceFiles().SelectMany(f => Call().Matches(File.ReadAllText(f)).Select(m => Regex.Unescape(m.Groups[1].Value)))
            .ToHashSet();

    private static SortedSet<int> Indexes(string text) =>
        new(Placeholder().Matches(text).Select(m => int.Parse(m.Groups[1].Value)));

    public static TheoryData<string> Languages() => new(Text.Languages);

    [Fact]
    public void Every_L_call_takes_one_plain_string()
    {
        var bad = SourceFiles().SelectMany(f => File.ReadAllLines(f).Select((line, i) => (f, i, line)))
            .Where(x => BadCall().IsMatch(x.line))
            .Select(x => $"{Path.GetFileName(x.f)}:{x.i + 1}: {x.line.Trim()}")
            .ToList();
        Assert.Empty(bad);
    }

    [Fact]
    public void Finds_the_sentences_in_the_code() => Assert.Contains("All clear", EnglishSentences());

    [Theory]
    [MemberData(nameof(Languages))]
    public void Every_sentence_is_translated(string language)
    {
        var missing = EnglishSentences().Except(Text.TranslationsFor(language).Keys).Order().ToList();
        Assert.Empty(missing);
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void No_translation_is_left_over_from_a_removed_sentence(string language)
    {
        var stale = Text.TranslationsFor(language).Keys.Except(EnglishSentences()).Order().ToList();
        Assert.Empty(stale);
    }

    // A broken placeholder in a translation would throw at the moment the sentence is shown.
    [Theory]
    [MemberData(nameof(Languages))]
    public void Translations_keep_the_same_placeholders_and_format_cleanly(string language)
    {
        var culture = CultureInfo.GetCultureInfo(language == "pt" ? "pt-BR" : language == "zh-Hans" ? "zh-CN" : language == "zh-Hant" ? "zh-TW" : language);
        var sample = Enumerable.Repeat<object?>(new DateTime(2026, 12, 15, 17, 30, 0), 5).ToArray();
        var problems = new List<string>();
        foreach (var (english, translated) in Text.TranslationsFor(language))
        {
            if (string.IsNullOrWhiteSpace(translated)) problems.Add($"empty: {english}");
            if (!Indexes(english).SetEquals(Indexes(translated))) problems.Add($"placeholders differ: {english} => {translated}");
            try
            {
                _ = string.Format(culture, translated, sample);
            }
            catch (FormatException)
            {
                problems.Add($"doesn't format: {translated}");
            }
        }
        Assert.Empty(problems);
    }

    [Fact]
    public void Shows_a_sentence_and_its_date_in_the_chosen_language()
    {
        var date = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("En pausa hasta el 15 de diciembre", Text.In("es", "Paused until {0:MMM d}", date));
        Assert.Equal("Pausiert bis 15. Dezember", Text.In("de", "Paused until {0:MMM d}", date));
        Assert.Equal("暫停至 12月15日", Text.In("zh-Hant", "Paused until {0:MMM d}", date));
        Assert.Equal("Paused until Dec 15", Text.In("en", "Paused until {0:MMM d}", date));
    }

    [Fact]
    public void A_sentence_nobody_translated_stays_in_english() =>
        Assert.Equal("Not a real sentence 7", Text.In("es", "Not a real sentence {0}", 7));

    [Theory]
    [InlineData("es-MX", null, "es")]
    [InlineData("es-ES", null, "es")]
    [InlineData("de-AT", null, "de")]
    [InlineData("fr-CA", null, "fr")]
    [InlineData("pt-BR", null, "pt")]
    [InlineData("pt-PT", null, "pt")]
    [InlineData("zh-TW", null, "zh-Hant")]
    [InlineData("zh-HK", null, "zh-Hant")]
    [InlineData("zh-CN", null, "zh-Hans")]
    [InlineData("ja-JP", null, "en")]
    [InlineData("en-GB", null, "en")]
    [InlineData("es-ES", "en", "en")]
    [InlineData("en-US", "de", "de")]
    [InlineData("en-US", "zh-TW", "zh-Hant")]
    [InlineData("de-DE", "not-a-language-xyz", "de")]
    public void Picks_the_language(string windows, string? overrideCode, string expected) =>
        Assert.Equal(expected, Text.Resolve(CultureInfo.GetCultureInfo(windows), overrideCode));
}
