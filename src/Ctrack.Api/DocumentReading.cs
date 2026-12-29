using System.Text.Json;
using System.Text.Json.Serialization;
using Ctrack.Core;
using Ctrack.Versions;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="AgentId">One of the caller's own agents; null switches it off.</param>
/// <param name="All">Also the documents that are there already, not only new ones.</param>
public sealed record DocumentReaderBody(Guid? AgentId, bool All = false);

/// <summary>What an agent read in a document. Everything but the text is a proposal.</summary>
public sealed record DocumentReadBody(string? Text, string? Title, string? Type, string? Party, DateOnly? ValidFrom, DateOnly? ValidUntil, string[]? Tags);

/// <summary>What is proposed for a document. Null, or no tags: nothing for that field.</summary>
public sealed record Suggestions(string? Title, string? Type, string? Party, DateOnly? ValidFrom, DateOnly? ValidUntil, string[] Tags)
{
    [JsonIgnore] public bool IsEmpty => this is { Title: null, Type: null, Party: null, ValidFrom: null, ValidUntil: null, Tags.Length: 0 };
}

/// <summary>
/// A person's own agent reads their own documents: the text of scans, for the search, and proposals for the fields. Nothing is changed
/// before the person says so. The agent gets a file only while it holds it, through here; it never learns the document's name or fields.
/// </summary>
public static class DocumentReading
{
    private static readonly JsonSerializerOptions Camel = new(JsonSerializerDefaults.Web);
    private const int MaxTags = 5;
    // As the app itself offers them (web/src/pages/Documents.tsx).
    private static readonly string[] UsualTypes = ["Contract", "Invoice", "Warranty", "Insurance", "Instructions", "Certificate", "Minutes"];
    private static readonly string[] UsualTypesSl = ["Pogodba", "Račun", "Garancija", "Zavarovanje", "Navodila", "Potrdilo", "Zapisnik"];

    public static void MapDocumentReadingEndpoints(this WebApplication app)
    {
        // ---------- for users ----------
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/documents/reading", (HttpContext ctx, Db db) => DocumentEndpoints.Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select a.id as "agentId", (a.id is not null and p.documents_read_from is null) as "all", g.r_waiting as waiting, g.r_failed as failed
                from app.document_reading_progress() g left join app.user_preferences p on p.user_id = app.current_user_id()
                left join app.ocr_agents a on a.id = p.document_agent_id and a.revoked_at is null
                """).RowAsync())));

        api.MapPut("/documents/reading", (DocumentReaderBody b, HttpContext ctx, Db db) => DocumentEndpoints.Run(ctx, db, async (c, t) =>
        {
            if (await Cmd(c, t, "select app.set_document_agent(@agent, @all)").P("agent", b.AgentId, NpgsqlDbType.Uuid).P("all", b.All, NpgsqlDbType.Boolean).ExecuteScalarAsync() is not true)
                return Results.BadRequest("Select one of your own agents");
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "documents.reader", b.AgentId?.ToString(), new { b.All });
            return Results.NoContent();
        }));

        // What became of the newest version. Null: it was never given to an agent.
        api.MapGet("/documents/{id:guid}/reading", (Guid id, HttpContext ctx, Db db, FileVault vault) => DocumentEndpoints.Run(ctx, db, async (c, t) =>
        {
            var r = await Cmd(c, t, """
                select r.status, r.error, r.read_at, r.settled_at, r.suggested, v.storage_key, v.wrapped_key, v.file_name, v.content_type, d.title, d.type, d.party, d.valid_from, d.valid_until, d.tags,
                       (d.owner_id = app.current_user_id() and d.source <> 'receipt' and app.agent_reads_type(v.content_type)
                        and exists (select 1 from app.user_preferences p join app.ocr_agents a on a.id = p.document_agent_id and a.revoked_at is null where p.user_id = app.current_user_id())) is true as can
                from app.documents d join lateral (select * from app.document_versions where document_id = d.id order by no desc limit 1) v on true
                left join app.document_readings r on r.version_id = v.id where d.id = @id
                """).P("id", id, NpgsqlDbType.Uuid).RowAsync();
            if (r is null) return Results.NotFound();
            Suggestions? open = null;
            if (r["suggested"] is byte[] box && r["settled_at"] is null)
            {
                try { open = JsonSerializer.Deserialize<Suggestions>(vault.OpenText((Guid)r["storage_key"]!, (byte[])r["wrapped_key"]!, box), Camel); }
                catch (FileUnreadableException) { } // another server key: nothing to propose
                // The document may have been changed since, by somebody it is shared with.
                if (open is not null && (open = New(open, Current.Of(r), [], [])).IsEmpty) open = null;
            }
            return Results.Ok(new { status = r["status"], error = r["error"], readAt = r["read_at"], canRead = r["can"], suggestions = open });
        }));

        api.MapPost("/documents/{id:guid}/reading", (Guid id, HttpContext ctx, Db db) => DocumentEndpoints.Run(ctx, db, async (c, t) =>
            await Cmd(c, t, "select app.read_document_again(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is true ? Results.NoContent()
                : Results.Conflict("This document cannot be read by your agent now.")));

        api.MapPost("/documents/{id:guid}/reading/dismiss", (Guid id, HttpContext ctx, Db db) => DocumentEndpoints.Run(ctx, db, async (c, t) =>
            await SettleAsync(c, t, id) > 0 ? Results.NoContent() : Results.NotFound()));

        // ---------- for the agent ----------
        var agent = app.MapGroup("/agent/documents");

        agent.MapGet("/next", async (HttpContext ctx, NpgsqlDataSource data, FileVault vault, Compatibility rules) =>
        {
            if (await AgentEndpoints.AuthenticateAgentAsync(ctx, data) is not { } id) return Results.Unauthorized();
            if (VersionEndpoints.TooOld(ctx, rules, Compatibility.OcrAgent) is { } tooOld) return tooOld;
            if (!vault.Ready) return Results.NoContent();
            (Guid Version, string Type) next;
            await using (var claim = data.CreateCommand("select r_version, r_content_type from app.agent_next_document(@a)"))
            {
                claim.Parameters.AddWithValue("a", id);
                await using var r = await claim.ExecuteReaderAsync();
                if (!await r.ReadAsync()) return Results.NoContent();
                next = (r.GetGuid(0), r.GetString(1));
            }
            var (tags, types, language) = await WordsAsync(data, id);
            string[] usual = language switch { "sl" => UsualTypesSl, "en" => UsualTypes, _ => [] };
            return Results.Ok(new { versionId = next.Version, contentType = next.Type, tags, types = types.Union(usual, StringComparer.OrdinalIgnoreCase), language });
        });

        agent.MapGet("/{version:guid}/file", async (Guid version, HttpContext ctx, NpgsqlDataSource data, FileVault vault) =>
        {
            if (await AgentEndpoints.AuthenticateAgentAsync(ctx, data) is not { } id) return Results.Unauthorized();
            if (await HeldAsync(data, id, version) is not { } held) return Results.NotFound();
            FileVault.OpenFile file;
            try { file = await vault.OpenAsync(held.Key, held.WrappedKey, ctx.RequestAborted); }
            catch (FileUnreadableException) { return Results.Problem("The stored file cannot be opened.", statusCode: StatusCodes.Status410Gone); }
            await using (file)
            {
                ctx.Response.Headers.CacheControl = "private, no-store";
                ctx.Response.ContentType = held.ContentType;
                ctx.Response.ContentLength = held.Bytes;
                try { await file.CopyToAsync(ctx.Response.Body, ctx.RequestAborted); }
                catch (FileUnreadableException) { ctx.Abort(); }
            }
            return Results.Empty;
        });

        agent.MapPost("/{version:guid}/result", async (Guid version, DocumentReadBody b, HttpContext ctx, NpgsqlDataSource data, FileVault vault) =>
        {
            if (await AgentEndpoints.AuthenticateAgentAsync(ctx, data) is not { } id) return Results.Unauthorized();
            if (b.Text is { Length: > DocumentEndpoints.MaxText * 2 } || b.Tags is { Length: > 100 }) return Results.BadRequest("The result is too long");
            if (await HeldAsync(data, id, version) is not { } held) return Results.Conflict("This document is not held by this agent");
            var (tags, types, _) = await WordsAsync(data, id);
            var proposed = New(Clean(b), held.Now, tags, types);
            byte[]? text = null, suggested = null;
            try
            {
                var words = DocumentEndpoints.ForSearch(b.Text?.Trim() ?? "");
                // The browser may have found words in the PDF already, and of all its pages. The agent's count when there are far more: the rest was a scan.
                var there = held.Text is null ? 0 : vault.OpenText(held.Key, held.WrappedKey, held.Text).Length;
                if (words.Length > 0 && words.Length > there * 2) text = vault.SealText(held.Key, held.WrappedKey, words);
                if (!proposed.IsEmpty) suggested = vault.SealText(held.Key, held.WrappedKey, JsonSerializer.Serialize(proposed, Camel));
            }
            catch (FileUnreadableException) { return Results.Conflict("The stored file cannot be opened"); }
            return await SubmitAsync(data, id, version, text, suggested, null);
        }).WithMetadata(new BodyLimit(DocumentEndpoints.MaxText * 2 * 4));

        agent.MapPost("/{version:guid}/error", async (Guid version, AgentErrorBody b, HttpContext ctx, NpgsqlDataSource data) =>
            await AgentEndpoints.AuthenticateAgentAsync(ctx, data) is not { } id ? Results.Unauthorized()
                : await SubmitAsync(data, id, version, null, null, AgentEndpoints.Trim(b.Message, 200) ?? "Reading failed"));
    }

    internal static Task<int> SettleAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid document) =>
        Cmd(c, t, "update app.document_readings set settled_at = now() where document_id = @id and settled_at is null and status in ('read', 'failed')").P("id", document, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();

    private sealed record Current(string FileName, string Title, string? Type, string? Party, DateOnly? From, DateOnly? Until, string[] Tags)
    {
        public static Current Of(Dictionary<string, object?> r) => new((string)r["file_name"]!, (string)r["title"]!, r["type"] as string, r["party"] as string,
            r["valid_from"] as DateOnly?, r["valid_until"] as DateOnly?, (string[])r["tags"]!);

        /// <summary>Still what the upload made of the file's name, so nobody has thought of a title yet.</summary>
        public bool TitleIsFileName => Title == FileName || Title == Path.GetFileNameWithoutExtension(FileName);
    }

    private sealed record Held(Guid Key, byte[] WrappedKey, string ContentType, long Bytes, byte[]? Text, Current Now);

    /// <summary>The file, if this agent holds it now and its owner still wants that.</summary>
    private static async Task<Held?> HeldAsync(NpgsqlDataSource data, Guid agent, Guid version)
    {
        await using var cmd = data.CreateCommand("select * from app.agent_document(@a, @v)");
        cmd.Parameters.AddWithValue("a", agent);
        cmd.Parameters.AddWithValue("v", version);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        T? At<T>(string name) => r[name] is DBNull ? default : r.GetFieldValue<T>(r.GetOrdinal(name));
        return new(At<Guid>("r_storage_key"), At<byte[]>("r_wrapped_key")!, At<string>("r_content_type")!, At<long>("r_bytes"), At<byte[]>("r_text"),
            new(At<string>("r_file_name")!, At<string>("r_title")!, At<string>("r_type"), At<string>("r_party"), At<DateOnly?>("r_from"), At<DateOnly?>("r_until"), At<string[]>("r_tags")!));
    }

    private static async Task<(string[] Tags, string[] Types, string? Language)> WordsAsync(NpgsqlDataSource data, Guid agent)
    {
        await using var cmd = data.CreateCommand("select r_tags, r_types, r_language from app.agent_document_words(@a)");
        cmd.Parameters.AddWithValue("a", agent);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.GetFieldValue<string[]>(0), r.GetFieldValue<string[]>(1), r.IsDBNull(2) ? null : r.GetString(2));
    }

    private static async Task<IResult> SubmitAsync(NpgsqlDataSource data, Guid agent, Guid version, byte[]? text, byte[]? suggested, string? error)
    {
        await using var cmd = data.CreateCommand("select app.agent_submit_document(@a, @v, @t, @s, @e)");
        cmd.Parameters.AddWithValue("a", agent);
        cmd.Parameters.AddWithValue("v", version);
        cmd.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Bytea) { Value = (object?)text ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Bytea) { Value = (object?)suggested ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("e", NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
        return (bool)(await cmd.ExecuteScalarAsync())! ? Results.NoContent() : Results.Conflict("This document is not held by this agent");
    }

    /// <summary>Only what the document's own form would take: a model's answer can be anything.</summary>
    private static Suggestions Clean(DocumentReadBody b)
    {
        static string? One(string? s, int max) => s is null ? null
            : string.Join(' ', new string([.. s.Select(ch => char.IsControl(ch) ? ' ' : ch)]).Split(' ', StringSplitOptions.RemoveEmptyEntries)) is { Length: > 0 } x && x.Length <= max ? x : null;
        static DateOnly? Likely(DateOnly? d) => d is { Year: >= 1950 and <= 2150 } ? d : null;
        var (from, until) = (Likely(b.ValidFrom), Likely(b.ValidUntil));
        if (until < from) (from, until) = (null, null); // one of them is misread, and nobody can say which
        return new(One(b.Title, 200), One(b.Type, 60), One(b.Party, 200), from, until, [.. (b.Tags ?? []).Select(x => One(x, 40)).OfType<string>()]);
    }

    /// <summary>What is worth asking about: only fields that are still empty (or a title that is just the file's name) and tags it hasn't got, spelled as its owner spells them.</summary>
    private static Suggestions New(Suggestions s, Current now, string[] knownTags, string[] knownTypes)
    {
        static string Known(string x, string[] known) => known.FirstOrDefault(k => string.Equals(k, x, StringComparison.OrdinalIgnoreCase)) ?? x;
        var from = now.From is null && !(s.ValidFrom > (now.Until ?? s.ValidUntil)) ? s.ValidFrom : null;
        var until = now.Until is null && !(s.ValidUntil < (now.From ?? s.ValidFrom)) ? s.ValidUntil : null;
        return new(now.TitleIsFileName && s.Title != now.Title ? s.Title : null, now.Type is null && s.Type is not null ? Known(s.Type, knownTypes) : null, now.Party is null ? s.Party : null, from, until,
            [.. s.Tags.Select(x => Known(x, knownTags)).Where(x => !now.Tags.Contains(x, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).Take(Math.Clamp(20 - now.Tags.Length, 0, MaxTags))]);
    }
}
