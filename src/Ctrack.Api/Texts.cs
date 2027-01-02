using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ctrack.Api;

/// <summary>
/// What the server itself says to a person: notifications, the calendar other apps read, the household of the demo. Written as in the web app
/// (docs/frontend.md, Languages): the English text is the key, and every other language is one file, Languages/&lt;code&gt;.json.
/// </summary>
public static partial class Texts
{
    private static readonly Dictionary<string, Dictionary<string, string>> Files = Load();

    /// <summary>All but English.</summary>
    public static IReadOnlyCollection<string> Languages => Files.Keys;

    [GeneratedRegex(@"\{(\d)\}")] private static partial Regex Holes { get; }
    [GeneratedRegex(@"(?<=\w)#[\w ]+$")] private static partial Regex Meaning { get; }
    [GeneratedRegex(@"\{\{(.+?)\}\}")] private static partial Regex Marked { get; }

    /// <summary>The language itself if there is a file of it, otherwise English.</summary>
    public static string Known(string? language) => language is not null && Files.ContainsKey(language) ? language : "en";

    /// <summary>The English text in that language, with the values in place of {0} and {1}. What a file lacks stays English.</summary>
    public static string Say(string? language, string english, params object[] values)
    {
        var text = language is not null && Files.GetValueOrDefault(language)?.GetValueOrDefault(english) is { } said ? said : Meaning.Replace(english, "");
        return values.Length == 0 ? text : Holes.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) is var i && i < values.Length ? $"{values[i]}" : m.Value);
    }

    /// <summary>A longer text in which every {{English text}} is to be said in that language.</summary>
    public static string Fill(string? language, string text) => Marked.Replace(text, m => Say(language, m.Groups[1].Value));

    /// <summary>The same for a script: an apostrophe in a text must not end it.</summary>
    public static string FillSql(string? language, string sql) => Marked.Replace(sql, m => Say(language, m.Groups[1].Value.Replace("''", "'")).Replace("'", "''"));

    /// <summary>1.234,50 or 1,234.50, without the system's own list of languages, which the container hasn't got.</summary>
    public static NumberFormatInfo Numbers(string? language)
    {
        var sample = Say(language, "1,234.50");
        return new() { NumberGroupSeparator = sample[1..2], NumberDecimalSeparator = sample[^3..^2] };
    }

    /// <summary>A day without its year, such as 31 Dec or 31. 12.</summary>
    public static string Day(string? language, DateTime day) => day.ToString(Say(language, "d MMM"), CultureInfo.InvariantCulture);

    private static Dictionary<string, Dictionary<string, string>> Load()
    {
        var here = typeof(Texts).Assembly;
        return here.GetManifestResourceNames().Where(n => n.StartsWith("language:", StringComparison.Ordinal)).ToDictionary(n => n["language:".Length..], n =>
        {
            using var stream = here.GetManifestResourceStream(n)!;
            return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        });
    }
}
