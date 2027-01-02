using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ctrack.Api;
using Ctrack.Plugins;

namespace Ctrack.Tests;

/// <summary>The language files of the server: src/Ctrack.Api/Languages.</summary>
public partial class TextsTests
{
    [GeneratedRegex("""Texts\.Say\([^")]*"((?:[^"\\]|\\.)+)""")] private static partial Regex Said { get; }
    [GeneratedRegex(@"\{\{(.+?)\}\}")] private static partial Regex Marked { get; }
    [GeneratedRegex(@"\{\d\}")] private static partial Regex Holes { get; }

    private static string Root([CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../.."));
    private static Dictionary<string, string> File(string language) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(System.IO.File.ReadAllText(Path.Combine(Root(), $"src/Ctrack.Api/Languages/{language}.json")))!;

    [Fact]
    public void Slovenian_has_every_text_and_no_file_has_one_that_nothing_uses()
    {
        var api = Path.Combine(Root(), "src/Ctrack.Api");
        var code = Directory.GetFiles(api, "*.cs").Where(f => Path.GetFileName(f) != "Texts.cs").Select(System.IO.File.ReadAllText).ToList();
        var scripts = Directory.GetFiles(Path.Combine(api, "Data"), "*.sql").Select(System.IO.File.ReadAllText).Select(s => s.Replace("{{English}}", ""));
        HashSet<string> used = [.. code.SelectMany(s => Said.Matches(s)).Select(m => m.Groups[1].Value), .. code.SelectMany(s => Marked.Matches(s)).Select(m => m.Groups[1].Value),
            .. scripts.SelectMany(s => Marked.Matches(s)).Select(m => m.Groups[1].Value.Replace("''", "'")), .. DocumentReading.UsualTypes, "1,234.50", "d MMM"];
        Assert.Empty(used.Except(File("sl").Keys));
        foreach (var language in Texts.Languages)
        {
            var texts = File(language);
            Assert.Empty(texts.Keys.Except(used).Select(k => $"{language}: {k}"));
            foreach (var (english, said) in texts)
                Assert.True(Holes.Matches(english).Select(m => m.Value).Order().SequenceEqual(Holes.Matches(said).Select(m => m.Value).Order()) && !string.IsNullOrWhiteSpace(said), $"{language}: {english}");
        }
    }

    [Fact]
    public void A_language_that_is_not_there_and_a_text_that_is_missing_are_English()
    {
        Assert.Equal("de", Texts.Known("de"));
        foreach (var other in new[] { null, "", "xx", "browser", "de-DE" }) Assert.Equal("en", Texts.Known(other));
        Assert.Equal("Heute", Texts.Say("de", "Today"));
        Assert.Equal("Today", Texts.Say("xx", "Today"));
        Assert.Equal("Not there", Texts.Say("de", "Not there#at all"));
        Assert.Equal("Milch, Brot und 2 weitere", Texts.Say("de", "{0} and {1} more", "Milch, Brot", 2));
        Assert.Equal("{1} und 2 weitere", Texts.Say("de", "{0} and {1} more", "{1}", 2)); // a name is not read for more values
        Assert.Equal(["1,234.50", "1.234,50", "1\u00a0234,50"], new[] { "en", "de", "fr" }.Select(l => 1234.5m.ToString("N2", Texts.Numbers(l))));
        Assert.Equal(["31 Dec", "31. 12.", "31/12"], new[] { "en", "sl", "it" }.Select(l => Texts.Day(l, new(2026, 12, 31))));
        Assert.Equal("values ('Anniversaire de grand-mère', 'Une surprise pour Marco', 'Thon ''frais''')", Texts.FillSql("fr", "values ('{{Grandmother''s birthday}}', '{{A surprise for Marco}}', '{{Thon ''frais''}}')"));
    }

    /// <summary>The app, the server and the plugins' descriptions know the same languages.</summary>
    [Fact]
    public void A_language_is_everywhere()
    {
        var app = Ctrack.Admin.Pages.SettingsModel.Languages.Select(l => l.Id).Except(["browser"]).Order().ToList();
        Assert.Equal(app, Texts.Languages.Append("en").Order());
        foreach (var l in app)
        {
            if (l != "en") Assert.True(System.IO.File.Exists(Path.Combine(Root(), $"web/src/lang/{l}.json")), l);
            Assert.True(System.IO.File.Exists(Path.Combine(Root(), $"web/src/suggestions/{l}.json")), l);
        }
        foreach (var p in Plugin.All) Assert.Equal(app, p.Name.Keys.Order());
    }
}
