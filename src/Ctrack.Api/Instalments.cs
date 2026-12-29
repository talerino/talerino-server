using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="Plan">The purchase: the id of its first instalment.</param>
public sealed record Instalment(Guid Plan, int No, int Of);

/// <summary>
/// A purchase on a credit card that is paid in instalments. Each instalment is an entry of its own on its own day, so the balance, the
/// reports and matching with the bank work as for any other. docs/data-model.md, Instalments
/// </summary>
public static class Instalments
{
    public const int Most = 60;

    public static string? Wrong(NewEntry body, int count) =>
        body.Kind != EntryKinds.Expense ? "Only an expense can be paid in instalments"
        : count is < 2 or > Most ? "Choose between 2 and 60 instalments"
        : body.AmountMinor < count ? "The amount is too small for this number of instalments"
        : body.CostCentres?.Sum(p => (decimal)(p.AmountMinor ?? 0)) > body.AmountMinor ? "The parts are more than the payment" : null;

    /// <summary>Equal amounts; the last one takes the cents that are left.</summary>
    public static long[] Split(long total, int count) =>
        [.. Enumerable.Range(1, count).Select(no => no < count ? total / count : total - total / count * (count - 1))];

    /// <summary>
    /// Divides what goes to each cost centre among the instalments. Never more than an instalment has: cents left over from dividing go to
    /// the last instalments that still have room.
    /// </summary>
    public static CostPart[][] SplitParts(CostPart[] parts, long[] amounts)
    {
        var shares = parts.Select(p => amounts.Select(_ => p.AmountMinor / amounts.Length).ToArray()).ToArray();
        var room = amounts.Select((amount, i) => amount - shares.Sum(s => s[i] ?? 0)).ToArray();
        for (var p = 0; p < parts.Length; p++)
        {
            var left = (parts[p].AmountMinor ?? 0) % amounts.Length;
            for (var i = amounts.Length - 1; left > 0 && i >= 0; i--)
            {
                var more = Math.Min(left, room[i]);
                shares[p][i] += more;
                room[i] -= more;
                left -= more;
            }
        }
        return [.. amounts.Select((_, i) => parts.Select((p, n) => p with { AmountMinor = shares[n][i] }).Where(p => p.AmountMinor is not 0).ToArray())];
    }

    public static async Task<IResult> SaveAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid me, NewEntry body, int count, long fee)
    {
        var amounts = Split(body.AmountMinor, count);
        var parts = body.CostCentres is null ? null : SplitParts(body.CostCentres, amounts);
        var plan = body.Id ?? Guid.NewGuid();
        IResult first = Results.Empty;
        for (var i = 0; i < count; i++)
        {
            var one = body with { Id = i == 0 ? plan : Guid.NewGuid(), AmountMinor = amounts[i] + fee, OccurredOn = body.OccurredOn.AddMonths(i), CostCentres = parts?[i], Instalments = null };
            var saved = await Endpoints.SaveAsync(c, t, me, one, new Instalment(plan, i + 1, count));
            if (i == 0) first = saved;
            if (saved is not IStatusCodeHttpResult { StatusCode: StatusCodes.Status201Created }) return saved; // saved already, or refused: then so are the others
        }
        return first;
    }

    /// <summary>What was bought is the same for all instalments: contact, category, note, visibility, project and cost centres follow. Amounts and dates don't.</summary>
    public static async Task FollowAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid entry, EntryEditBody b)
    {
        const string others = """
            select e.id, e.amount_minor as minor from app.entry_details d join app.entries e on e.id = d.entry_id
            where d.instalment_plan = (select instalment_plan from app.entry_details where entry_id = @id) and e.id <> @id and e.created_by = app.current_user_id()
            """;
        var rows = await Cmd(c, t, others).P("id", entry, NpgsqlDbType.Uuid).RowsAsync();
        if (rows.Count == 0) return;
        var ids = rows.Select(r => (Guid)r["id"]!).ToArray();
        await Cmd(c, t, "update app.entries e set visibility = f.visibility from app.entries f where f.id = @id and e.id = any (@ids)")
            .P("id", entry, NpgsqlDbType.Uuid).P("ids", ids, NpgsqlDbType.Array | NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
        await Cmd(c, t, """
            update app.entry_details d set note = f.note, payee_id = f.payee_id, payee_text = f.payee_text, category_id = f.category_id, classified_by = f.classified_by
            from app.entry_details f where f.entry_id = @id and d.entry_id = any (@ids)
            """).P("id", entry, NpgsqlDbType.Uuid).P("ids", ids, NpgsqlDbType.Array | NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
        foreach (var row in rows)
            await Endpoints.BelongsAsync(c, t, (Guid)row["id"]!, b.CostCentres is null ? null : Share(b.CostCentres, b.AmountMinor, (long)row["minor"]!), b.Project, b.Event);
    }

    /// <summary>The same shares of another amount.</summary>
    private static CostPart[] Share(CostPart[] parts, long of, long amount) =>
        [.. parts.Select(p => p with { AmountMinor = p.AmountMinor is { } minor ? (long)((decimal)minor * amount / of) : null }).Where(p => p.AmountMinor is not 0)];

    /// <summary>The entries that go together with this one when it is deleted: all instalments of the purchase, or only itself.</summary>
    public const string Together = """
        select d.entry_id from app.entry_details d join app.entries e on e.id = d.entry_id
        where e.created_by = app.current_user_id() and d.instalment_plan = (select instalment_plan from app.entry_details where entry_id = @id)
        """;
}
