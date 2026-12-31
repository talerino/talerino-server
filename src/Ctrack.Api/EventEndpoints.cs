using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="StartsAt">Null: the whole day.</param>
/// <param name="EndsOn">Null: the same day.</param>
/// <param name="IntervalUnit">day, week, month or year; null: once.</param>
/// <param name="RemindMinutes">So long before the start people are told, if they have switched that on; of a whole day, in full days before its morning.</param>
/// <param name="ExpectedMinor">What it will cost. Kept as a planned cost on the event's date. Null: nothing is planned.</param>
public sealed record EventBody(string Title, DateOnly StartsOn, TimeOnly? StartsAt = null, DateOnly? EndsOn = null, TimeOnly? EndsAt = null, string? IntervalUnit = null, int? IntervalCount = null,
    DateOnly? RepeatUntil = null, string? Place = null, string? Who = null, string? Note = null, Guid? ProjectId = null, Guid? ItemId = null, long? ExpectedMinor = null, string? Currency = null, Guid? CommunityId = null, int? RemindMinutes = null);
/// <param name="State">done, skipped (left out this once), or null for neither.</param>
public sealed record EventMarkBody(DateOnly On, string? State);
public sealed record EventEntriesBody(Guid[] EntryIds);
/// <param name="EventId">Null: of no event.</param>
public sealed record EntryEventBody(Guid? EventId);

/// <summary>Events: appointments, birthdays, services, with what they are about and what they cost. docs/events.md</summary>
public static class EventEndpoints
{
    private static readonly string[] Units = ["day", "week", "month", "year"];

    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    // nextOn: the first date that isn't over, marked as done or left out. Looks two repetitions and a year ahead, enough for "every 5 years".
    private const string EventSql = """
        select e.id, e.title, e.starts_on as "startsOn", to_char(e.starts_at, 'HH24:MI') as "startsAt", e.ends_on as "endsOn", to_char(e.ends_at, 'HH24:MI') as "endsAt",
               e.interval_unit as "intervalUnit", e.interval_count as "intervalCount", e.repeat_until as "repeatUntil", e.remind_minutes as "remindMinutes", e.place, e.who, e.note,
               e.project_id as "projectId", p.name as "projectName", e.item_id as "itemId", i.name as "itemName", r.id as "plannedId", r.expected_minor as "expectedMinor", r.currency::text as currency,
               e.community_id as "communityId", (e.owner_id is null) as "communityOwned", (e.owner_id = app.current_user_id()) is true as mine,
               app.can_edit_shared(e.owner_id, null, e.community_id) is true as "canEdit",
               (e.owner_id = app.current_user_id() or (e.owner_id is null and app.community_role(e.community_id) in ('owner', 'admin'))) is true as "canDelete",
               n.d as "nextOn", l.d as "lastOn", (select max(m.on_date) from app.event_marks m where m.event_id = e.id and m.state = 'done') as "doneOn"
        from app.events e left join app.projects p on p.id = e.project_id left join app.items i on i.id = e.item_id left join app.recurring_costs r on r.event_id = e.id and r.active
        left join lateral (
          select d.d from app.repeat_days(e.starts_on, e.interval_unit, e.interval_count, e.repeat_until, current_date - (e.ends_on - e.starts_on),
            case when e.interval_unit is null then e.starts_on else (greatest(current_date, e.starts_on) + make_interval(days => 366 + 2 * e.interval_count * case e.interval_unit when 'day' then 1 when 'week' then 7 when 'month' then 31 else 366 end))::date end) d (d)
          where not exists (select 1 from app.event_marks m where m.event_id = e.id and m.on_date = d.d) order by 1 limit 1) n on true
        left join lateral (
          select d.d from app.repeat_days(e.starts_on, e.interval_unit, e.interval_count, e.repeat_until,
            case when e.interval_unit is null then e.starts_on else (current_date - make_interval(days => 366 + 2 * e.interval_count * case e.interval_unit when 'day' then 1 when 'week' then 7 when 'month' then 31 else 366 end))::date end, current_date) d (d)
          where not exists (select 1 from app.event_marks m where m.event_id = e.id and m.on_date = d.d and m.state = 'skipped') order by 1 desc limit 1) l on true
        """;

    private static string? Wrong(EventBody b) =>
        string.IsNullOrWhiteSpace(b.Title) || b.Title.Trim().Length > 150 ? "Enter a title, up to 150 characters"
        : b.StartsOn is { Year: < 1900 or > 2200 } ? "Date is required"
        : b.EndsOn < b.StartsOn || b.EndsOn > b.StartsOn.AddDays(365) ? "The end must be after the start, at most one year later"
        : b.EndsAt is not null && b.StartsAt is null ? "Enter the time when it starts"
        : b.EndsAt < b.StartsAt && (b.EndsOn ?? b.StartsOn) == b.StartsOn ? "The end must be after the start, at most one year later"
        : b.IntervalUnit is not null && !Units.Contains(b.IntervalUnit) ? "Repeats must be day, week, month or year"
        : b.IntervalCount is < 1 or > 1000 ? "Repeat count must be between 1 and 1000"
        : b.IntervalUnit is not null && b.RepeatUntil < b.StartsOn ? "The last repetition must be after the start"
        : b.Place?.Length > 200 || b.Who?.Length > 100 || b.Note?.Length > 2000 ? "The text is too long"
        : b.RemindMinutes is < 0 or > 43_200 ? "The reminder can be at most 30 days before"
        : b.ExpectedMinor <= 0 ? "Amount must be greater than zero" : null;

    private static string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static NpgsqlCommand Values(NpgsqlCommand cmd, EventBody b) => cmd
        .P("title", b.Title.Trim(), NpgsqlDbType.Text).P("on", b.StartsOn, NpgsqlDbType.Date).P("at", b.StartsAt, NpgsqlDbType.Time).P("until", b.EndsOn ?? b.StartsOn, NpgsqlDbType.Date).P("ends", b.EndsAt, NpgsqlDbType.Time)
        .P("unit", b.IntervalUnit, NpgsqlDbType.Text).P("count", b.IntervalUnit is null ? 1 : b.IntervalCount ?? 1, NpgsqlDbType.Integer).P("last", b.IntervalUnit is null ? null : b.RepeatUntil, NpgsqlDbType.Date)
        .P("remind", b.RemindMinutes, NpgsqlDbType.Integer).P("place", Text(b.Place), NpgsqlDbType.Text).P("who", Text(b.Who), NpgsqlDbType.Text).P("note", Text(b.Note), NpgsqlDbType.Text)
        .P("project", b.ProjectId, NpgsqlDbType.Uuid).P("item", b.ItemId, NpgsqlDbType.Uuid).P("community", b.CommunityId, NpgsqlDbType.Uuid);

    /// <summary>What a new link leads to has to be visible to who makes it. One that is there already may be of somebody else's.</summary>
    private static async Task<bool> SeesAsync(NpgsqlConnection c, NpgsqlTransaction t, EventBody b, Guid? project, Guid? item) =>
        await Cmd(c, t, """
            select (@project is null or @project is not distinct from @project0 or exists (select 1 from app.projects where id = @project))
               and (@item is null or @item is not distinct from @item0 or exists (select 1 from app.items where id = @item))
            """).P("project", b.ProjectId, NpgsqlDbType.Uuid).P("project0", project, NpgsqlDbType.Uuid).P("item", b.ItemId, NpgsqlDbType.Uuid).P("item0", item, NpgsqlDbType.Uuid).ExecuteScalarAsync() is true;

    /// <summary>
    /// Keeps the planned cost in step with the event. Its due date is set anew only when the event's own dates change: some of its payments may be made already.
    /// </summary>
    private static async Task PlanAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid id, EventBody b, bool moved)
    {
        if (b.ExpectedMinor is null)
        {
            await Cmd(c, t, "delete from app.recurring_costs where event_id = @id and active").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return;
        }
        // The next date that isn't over; null when the series is. Of a single event, its own.
        const string due = "case when @unit is null then @on else app.event_day(@id, greatest(@on, current_date)) end";
        if (b.IntervalUnit is not null && !moved) await FollowAsync(c, t, id);
        var n = await Values(Cmd(c, t, $"""
            update app.recurring_costs set name = @title, expected_minor = @minor, currency = coalesce(@currency, currency), community_id = case when owner_id is null then community_id else @community end,
              interval_unit = @unit, interval_count = @count, item_id = @item, next_due = case when @moved then coalesce({due}, next_due) else next_due end,
              active = not @moved or ({due}) is not null
            where event_id = @id and (active or (@moved and @unit is not null and ({due}) is not null))
            """), b).P("minor", b.ExpectedMinor, NpgsqlDbType.Bigint).P("currency", b.Currency?.Trim().ToUpperInvariant(), NpgsqlDbType.Text).P("moved", moved, NpgsqlDbType.Boolean).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
        // Paid already, or none yet. A single one that is paid isn't planned again.
        if (n == 0 && await Cmd(c, t, "select 1 from app.recurring_costs where event_id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is null)
            await Values(Cmd(c, t, $"""
                insert into app.recurring_costs (owner_id, community_id, name, kind, interval_unit, interval_count, next_due, expected_minor, currency, item_id, event_id)
                select app.current_user_id(), @community, @title, 'cost', @unit, @count, n.due, @minor, coalesce(@currency, app.my_currency()), @item, @id
                from (select {due} as due) n where n.due is not null
                """), b).P("minor", b.ExpectedMinor, NpgsqlDbType.Bigint).P("currency", b.Currency?.Trim().ToUpperInvariant(), NpgsqlDbType.Text).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
    }

    /// <summary>What a repeating event costs is due on a day on which it takes place, and never after its last one. One that had ended goes on when the event does.</summary>
    private static Task<int> FollowAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid id) => Cmd(c, t, """
        update app.recurring_costs r set active = n.d is not null, next_due = coalesce(n.d, r.next_due)
        from (select x.id, app.event_day(x.event_id, x.next_due) as d from app.recurring_costs x where x.event_id = @id and x.interval_unit is not null) n
        where r.id = n.id and (r.active or n.d is not null)
        """).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();

    public static void MapEventEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/events", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, EventSql + " order by n.d nulls last, e.starts_at nulls first, lower(e.title), e.id").RowsAsync())));

        api.MapGet("/events/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            NpgsqlCommand Of(string sql) => Cmd(c, t, sql).P("id", id, NpgsqlDbType.Uuid);
            var row = await Of(EventSql + " where e.id = @id").RowAsync();
            if (row is null) return Results.NotFound();
            var marks = await Of("""select on_date as "on", state from app.event_marks where event_id = @id order by on_date desc limit 200""").RowsAsync();
            var spending = await Of("""
                select entry_id as "entryId", occurred_on as "occurredOn", minor, currency, paid_by as "paidBy", mine, contact, category, details_hidden as "detailsHidden"
                from app.event_spending(@id) order by occurred_on desc, entry_id limit 1000
                """).RowsAsync();
            var totals = await Of("select currency, sum(minor)::bigint as minor from app.event_spending(@id) group by currency order by currency").RowsAsync();
            return Results.Ok(new { @event = row, marks, spending, totals });
        }));

        api.MapPost("/events", (EventBody b, HttpContext ctx, Db db) => Wrong(b) is { } wrong ? Task.FromResult(Results.BadRequest(wrong)) : Run(ctx, db, async (c, t) =>
        {
            if (b.Currency is not null && !await ProjectEndpoints.KnownCurrencyAsync(c, t, b.Currency)) return Results.BadRequest("Select a currency from the list");
            if (!await SeesAsync(c, t, b, null, null)) return Results.NotFound();
            var id = (Guid)(await Values(Cmd(c, t, """
                insert into app.events (owner_id, community_id, title, starts_on, starts_at, ends_on, ends_at, interval_unit, interval_count, repeat_until, remind_minutes, place, who, note, project_id, item_id)
                values (app.current_user_id(), @community, @title, @on, @at, @until, @ends, @unit, @count, @last, @remind, @place, @who, @note, @project, @item) returning id
                """), b).ExecuteScalarAsync())!;
            await PlanAsync(c, t, id, b, moved: true);
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "event.create", id.ToString());
            return Results.Created($"/api/events/{id}", new { id });
        }));

        api.MapPut("/events/{id:guid}", (Guid id, EventBody b, HttpContext ctx, Db db) => Wrong(b) is { } wrong ? Task.FromResult(Results.BadRequest(wrong)) : Run(ctx, db, async (c, t) =>
        {
            if (b.Currency is not null && !await ProjectEndpoints.KnownCurrencyAsync(c, t, b.Currency)) return Results.BadRequest("Select a currency from the list");
            var before = await Cmd(c, t, "select starts_on, interval_unit, interval_count, project_id, item_id from app.events where id = @id and app.can_edit_event(id) for update").P("id", id, NpgsqlDbType.Uuid).RowAsync();
            if (before is null || !await SeesAsync(c, t, b, before["project_id"] as Guid?, before["item_id"] as Guid?)) return Results.NotFound();
            if (!await CanShareWithAsync(c, t, b.CommunityId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            await Values(Cmd(c, t, """
                update app.events set title = @title, starts_on = @on, starts_at = @at, ends_on = @until, ends_at = @ends, interval_unit = @unit, interval_count = @count, repeat_until = @last, remind_minutes = @remind,
                  place = @place, who = @who, note = @note, project_id = @project, item_id = @item, community_id = case when owner_id is null then community_id else @community end where id = @id
                """), b).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            var moved = (DateOnly)before["starts_on"]! != b.StartsOn || before["interval_unit"] as string != b.IntervalUnit || (b.IntervalUnit is not null && (int)before["interval_count"]! != (b.IntervalCount ?? 1));
            await PlanAsync(c, t, id, b, moved);
            return Results.NoContent();
        }));

        // The payments stay in their accounts; what is still planned for it goes.
        api.MapDelete("/events/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (await Cmd(c, t, EventSql + " where e.id = @id").P("id", id, NpgsqlDbType.Uuid).RowAsync() is not { } row || row["canDelete"] is not true) return Results.NotFound();
            await Cmd(c, t, "delete from app.recurring_costs where event_id = @id and active").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            await Cmd(c, t, "delete from app.events where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "event.delete", id.ToString());
            return Results.NoContent();
        }));

        // One date of it: done, left out, or as it was.
        api.MapPost("/events/{id:guid}/marks", (Guid id, EventMarkBody b, HttpContext ctx, Db db) => b.State is not (null or "done" or "skipped") ? Task.FromResult(Results.BadRequest("Unknown state")) : Run(ctx, db, async (c, t) =>
        {
            NpgsqlCommand On(string sql) => Cmd(c, t, sql).P("id", id, NpgsqlDbType.Uuid).P("on", b.On, NpgsqlDbType.Date);
            if (await On("select 1 from app.events e where id = @id and app.can_edit_event(id) and exists (select 1 from app.repeat_days(e.starts_on, e.interval_unit, e.interval_count, e.repeat_until, @on, @on)) for update").ExecuteScalarAsync() is null)
                return Results.NotFound();
            var was = await On("delete from app.event_marks where event_id = @id and on_date = @on returning state").ExecuteScalarAsync() as string;
            if (b.State is not null) await On("insert into app.event_marks (event_id, on_date, state) values (@id, @on, @state)").P("state", b.State, NpgsqlDbType.Text).ExecuteNonQueryAsync();
            // What doesn't take place doesn't have to be paid.
            if (b.State == "skipped")
            {
                await On("delete from app.recurring_costs where event_id = @id and active and interval_unit is null and next_due = @on").ExecuteNonQueryAsync();
                await On("select app.advance_recurring(id) from app.recurring_costs where event_id = @id and active and next_due = @on").ExecuteNonQueryAsync();
            }
            // It takes place after all, so it has to be paid after all: if everything before it is settled and nothing after it.
            else if (was == "skipped")
            {
                await On("""
                    update app.recurring_costs set next_due = @on, active = true
                    where event_id = @id and interval_unit is not null and next_due > @on and coalesce(app.event_day(@id, @on + 1) >= next_due, true)
                    """).ExecuteNonQueryAsync();
                await FollowAsync(c, t, id);
            }
            return Results.NoContent();
        }));

        // One's own payments that are for no event yet, newest first.
        api.MapGet("/events/{id:guid}/candidates", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select e.id, e.occurred_on as "occurredOn", e.kind, e.amount_minor as "amountMinor", e.currency::text as currency, d.payee_text as contact, k.name as category, a.name as account
                from app.entries e join app.accounts a on a.id = e.account_id left join app.entry_details d on d.entry_id = e.id left join app.categories k on k.id = d.category_id
                where app.can_edit_event(@id) and e.created_by = app.current_user_id() and (e.kind = 'expense' or e.refund) and e.occurred_on > current_date - 400
                  and not exists (select 1 from app.event_entries x where x.entry_id = e.id)
                order by e.occurred_on desc, e.created_at desc limit 1000
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync())));

        api.MapPost("/events/{id:guid}/entries", (Guid id, EventEntriesBody b, HttpContext ctx, Db db) => b.EntryIds is not { Length: > 0 and <= 1000 } ? Task.FromResult(Results.BadRequest("Select at least one payment")) : Run(ctx, db, async (c, t) =>
        {
            await Cmd(c, t, "insert into app.event_entries (event_id, entry_id) select @id, x from unnest(@entries) x").P("id", id, NpgsqlDbType.Uuid).P("entries", b.EntryIds.Distinct().ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return Results.NoContent();
        }));

        api.MapDelete("/events/{id:guid}/entries/{entry:guid}", (Guid id, Guid entry, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            await Cmd(c, t, "delete from app.event_entries where event_id = @id and entry_id = @entry").P("id", id, NpgsqlDbType.Uuid).P("entry", entry, NpgsqlDbType.Uuid).ExecuteNonQueryAsync() == 0 ? Results.NotFound() : Results.NoContent()));

        api.MapGet("/entries/{id:guid}/event", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(new { eventId = await Cmd(c, t, "select event_id from app.event_entries where entry_id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() as Guid? })));
    }

    /// <summary>Which event an entry is for, in the transaction that saves the entry.</summary>
    internal static async Task AssignAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid entry, EntryEventBody b)
    {
        await Cmd(c, t, "delete from app.event_entries where entry_id = @entry and event_id is distinct from @event").P("entry", entry, NpgsqlDbType.Uuid).P("event", b.EventId, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
        if (b.EventId is not null)
            await Cmd(c, t, "insert into app.event_entries (entry_id, event_id) select @entry, @event where not exists (select 1 from app.event_entries where entry_id = @entry)")
                .P("entry", entry, NpgsqlDbType.Uuid).P("event", b.EventId, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
    }
}
