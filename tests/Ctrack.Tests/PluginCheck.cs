using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.Core;
using Ctrack.Plugins;
using Record = Ctrack.Plugins.Record;

namespace Ctrack.Tests;

/// <summary>What every plugin has to pass (docs/plugins.md). Plugins have repositories of their own; their tests call this.</summary>
public static class PluginCheck
{
    /// <summary>As over the wire: what can't be written and read again doesn't count.</summary>
    public static async Task<Answer> AskAsync(IPlugin plugin, Ask ask)
    {
        var asked = JsonSerializer.Deserialize<Ask>(JsonSerializer.Serialize(ask, Wire.Json), Wire.Json)!;
        return JsonSerializer.Deserialize<Answer>(JsonSerializer.Serialize(await plugin.AnswerAsync(asked, default), Wire.Json), Wire.Json)!;
    }

    /// <summary>Asks for every page the description names and presses everything on it.</summary>
    /// <param name="records">None: as on the first day.</param>
    /// <param name="box">Only for a plugin with storage of its own.</param>
    public static async Task PagesAsync(IPlugin plugin, string language, DateOnly today, bool edit, IReadOnlyList<Record> records, Storage? box = null)
    {
        var about = Plugin.Find(plugin.Id)!;
        foreach (var page in about.Pages)
        {
            var ask = new Ask(page.Id, language, today, edit, [.. records.Where(r => page.Kinds.Contains(r.Kind))], Address: $"https://budget.example.com/p/{plugin.Id}/{page.Id}", Storage: box);
            var answer = await AskAsync(plugin, ask);
            Assert.Null(Check.Problem(about, ask, answer));
            var forms = answer.Page!.Forms ?? [];
            // Somebody who only looks on gets nothing to change something with.
            var deeds = Deeds(answer.Page).ToList();
            if (!edit) { Assert.Empty(deeds); Assert.Empty(forms); }
            // Whatever is pressed, with the values that come with it, with nothing, and with nonsense: an answer that is allowed, never a failure.
            foreach (var (what, values) in deeds.Concat(forms.Select(f => (f.Do, (Dictionary<string, string>?)f.Fields.ToDictionary(x => x.Name, x => x.Value ?? "")))))
                foreach (var given in new[] { values ?? [], [], (values ?? []).ToDictionary(v => v.Key, _ => "-1; drop <b>") })
                {
                    var pressed = ask with { Do = what, Values = given };
                    Assert.Null(Check.Problem(about, pressed, await AskAsync(plugin, pressed)));
                }
            var unknown = ask with { Do = "noSuchThing", Values = [] };
            Assert.NotNull((await AskAsync(plugin, unknown)).Problem);
        }
        // Its texts are in the language that was asked for.
        if (records.Count > 0 && edit && about.Pages.Length > 0)
        {
            async Task<string> TextAsync(string l) => JsonSerializer.Serialize((await AskAsync(plugin, new Ask(about.Pages[0].Id, l, today, true, [.. records], Storage: box))).Page, Wire.Json);
            Assert.NotEqual(await TextAsync("en"), await TextAsync("sl"));
        }
    }

    private static IEnumerable<(string, Dictionary<string, string>?)> Deeds(PageView v) =>
        v.Blocks.SelectMany(Acts).Append(v.Main).Where(a => a?.Do is not null).Select(a => (a!.Do!, a.Values));
    private static IEnumerable<Act> Acts(Block b) => [.. b.Actions ?? [], .. (b.Cards ?? []).SelectMany(c => c.Actions ?? []), .. (b.Rows ?? []).SelectMany(r => r.Actions ?? []), .. (b.Steps ?? []).SelectMany(s => s.SelectMany(Acts))];
}

/// <summary>The way to a plugin without a network.</summary>
public sealed class PluginWay(IPlugin plugin) : HttpMessageHandler
{
    public List<string> Heard { get; } = [];
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var text = await request.Content!.ReadAsStringAsync(ct);
        lock (Heard) Heard.Add(request.RequestUri + "\n" + request.Headers + text);
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(await plugin.AnswerAsync(JsonSerializer.Deserialize<Ask>(text, Wire.Json)!, ct), options: Wire.Json) };
    }
}
