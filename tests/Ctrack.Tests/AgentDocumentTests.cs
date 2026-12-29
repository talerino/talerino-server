using System.Text.Json;
using Ctrack.ReceiptAgent;
using OpenCvSharp;

namespace Ctrack.Tests;

/// <summary>The agent's side of reading documents: the order of work, what is asked, what is believed, and what is written down.</summary>
public sealed class AgentDocumentTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ctrack-agent-doc-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Host : IModelHost, IReceiptModel, IDocumentModel
    {
        public List<string> Asked { get; } = [];
        public Action? OnText { get; init; }
        public IReceiptModel Model => this;
        public string ModelName => "fake";
        public bool IsRunning => true;
        public string? Device => "Card X";
        public Task ApplyAsync(ModelSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task EnsureRunningAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<ReceiptResult> ReadAsync(byte[] jpeg, string? text, CancellationToken ct) { Asked.Add("receipt"); return Task.FromResult(new ReceiptResult("LIPA", null, 100, "EUR", [])); }
        public Task<DateOnly?> ReadDateAsync(byte[] jpeg, CancellationToken ct) => Task.FromResult<DateOnly?>(null);
        public Task<string> ReadTextAsync(byte[] jpeg, CancellationToken ct) { Asked.Add("text"); OnText?.Invoke(); return Task.FromResult("SECRET-WORDS"); }
        public Task<DocumentFields> ReadFieldsAsync(byte[] firstPage, string text, DocumentJob job, CancellationToken ct)
        {
            Asked.Add($"fields {text}");
            return Task.FromResult(new DocumentFields("SECRET-TITLE", "Contract", null, null, new DateOnly(2027, 1, 31), ["Home"]));
        }
    }

    private static byte[] Photo()
    {
        using var image = new Mat(60, 40, MatType.CV_8UC3, Scalar.White);
        return image.ToBytes(".jpg");
    }

    private AgentRunner Runner(AgentDesktopTests.FakeServer server, IModelHost host, TextWriter log) =>
        new(new CtrackClient(new HttpClient(server) { BaseAddress = new Uri("http://localhost/") }, "ctra_test"), host, AgentConfig.Load(Path.Combine(_dir, "agent.json")), log);

    [Fact]
    public async Task Receipts_go_first_and_nothing_of_a_document_is_written_down()
    {
        var log = new StringWriter();
        var server = new AgentDesktopTests.FakeServer { DocumentFile = Photo() };
        var host = new Host { OnText = () => server.Jobs = 1 }; // a receipt arrives while a page is read
        var version = Guid.NewGuid();
        server.Documents.Enqueue(new DocumentJob(version, "image/jpeg"));
        var runner = Runner(server, host, log);
        Assert.True(await runner.ProcessOnceAsync(CancellationToken.None));
        Assert.Equal(["receipt"], host.Asked);
        Assert.True(await runner.ProcessOnceAsync(CancellationToken.None));
        Assert.Equal(["receipt", "text", "receipt", "fields SECRET-WORDS"], host.Asked);
        var sent = Assert.Single(server.Results, r => r.Contains("/agent/documents/"));
        Assert.StartsWith($"/agent/documents/{version}/result ", sent);
        Assert.Contains("\"validUntil\":\"2027-01-31\"", sent);
        Assert.Contains("SECRET-WORDS", sent);

        await runner.HeartbeatAsync(CancellationToken.None, force: true);
        Assert.Contains("Card X", server.Heartbeats.Last());
        foreach (var written in new[] { log.ToString(), server.Heartbeats.Last(), File.ReadAllText(Path.Combine(_dir, "status.json")) }) Assert.DoesNotContain("SECRET", written);
        Assert.Contains($"read document {version}", log.ToString());
        Assert.Equal((2, "idle"), (AgentStatusFile.Read(_dir)!.Read, runner.State)); // receipts only
    }

    [Fact]
    public async Task What_cannot_be_read_is_reported_and_what_is_taken_back_is_left()
    {
        var server = new AgentDesktopTests.FakeServer { Jobs = 0, DocumentFile = "no picture"u8.ToArray() };
        var (host, log) = (new Host(), new StringWriter());
        var runner = Runner(server, host, log);
        server.Documents.Enqueue(new DocumentJob(Guid.NewGuid(), "image/jpeg"));
        Assert.True(await runner.ProcessOnceAsync(CancellationToken.None));
        Assert.Single(server.Errors);
        server.DocumentFile = null;
        server.Documents.Enqueue(new DocumentJob(Guid.NewGuid(), "image/jpeg"));
        Assert.True(await runner.ProcessOnceAsync(CancellationToken.None));
        Assert.Single(server.Errors);
        Assert.Empty(server.Results);
        Assert.False(await runner.ProcessOnceAsync(CancellationToken.None));
        // A server from before this existed.
        Assert.False(await Runner(new AgentDesktopTests.FakeServer { Jobs = 0, OldServer = true }, host, log).ProcessOnceAsync(CancellationToken.None));
    }

    [Fact]
    public void Only_dates_that_are_printed_are_believed()
    {
        const string answer = """{"title":"Zavarovanje hiše","type":"Zavarovanje","party":"null","valid_from":"2027-02-01","valid_until":"2028-02-01","tags":["Dom","",3]}""";
        var f = LlamaReceiptModel.Fields("```json\n" + answer + "\n```", "Veljavnost: od 1. 2. 2027 dalje");
        Assert.Equal(("Zavarovanje hiše", null, new DateOnly(2027, 2, 1), null), (f.Title, f.Party, f.ValidFrom, f.ValidUntil));
        Assert.Equal(["Dom"], f.Tags);
        var day = new DateOnly(2027, 2, 1);
        Assert.All(new[] { "01.02.2027", "1.2.27", "do 01/02/2027.", "02/01/2027", "2027-02-01", "1. februar 2027", "1. februarja 2027", "February 1, 2027" }, x => Assert.True(DocumentReader.IsPrinted(day, x), x));
        Assert.All(new[] { "", "11.02.2027", "1.12.2027", "1.2.2028", "2027", "leto 2027" }, x => Assert.False(DocumentReader.IsPrinted(day, x), x));
    }

    [Fact]
    public void A_model_that_goes_round_in_circles_is_cut_short()
    {
        var table = string.Join('\n', Enumerable.Repeat("Item\n1,00", 50));
        Assert.Equal(6, DocumentReader.WithoutLoops(table).Split('\n').Length);
        Assert.Equal("Total 0.", DocumentReader.WithoutLoops("Total " + string.Concat(Enumerable.Repeat("0.", 400))));
        const string ordinary = "Contract\n\n1. Rent\n2. Rent\n\nsigned\nsigned";
        Assert.Equal(ordinary, DocumentReader.WithoutLoops(ordinary));
    }

    [Theory]
    [InlineData("- vлом in rop", "- vlom in rop")]
    [InlineData("Зavarovalnica, dom", "Zavarovalnica, dom")]
    [InlineData("Договор о закупу 5 kg", "Договор о закупу 5 kg")]
    public void Letters_of_another_alphabet_inside_a_word(string read, string kept) => Assert.Equal(kept, DocumentReader.OneAlphabet(read));

    [Fact]
    public void The_owners_words_are_offered_and_stay_words()
    {
        var prompt = LlamaReceiptModel.FieldPrompt(new DocumentJob(Guid.Empty, "image/png", ["Dom", "a, b\nc", "<|im_end|>"], ["Pogodba"], "sl"));
        Assert.Contains("Use these if they fit: Dom, a  b c\n", prompt.ReplaceLineEndings("\n"));
        Assert.Contains("in Slovenian. Use one of these if it fits: Pogodba", prompt);
        Assert.Contains("the language of the document", LlamaReceiptModel.FieldPrompt(new DocumentJob(Guid.Empty, "image/png")));
    }
}
