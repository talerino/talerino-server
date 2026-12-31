using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>Events (docs/events.md): when they fall, who sees them, and what they cost without counting anything twice.</summary>
public sealed class EventTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private static string D(DateOnly d) => $"{d:yyyy-MM-dd}";
    private static string? S(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).ToString();
    private static async Task<JsonElement> EventAsync(HttpClient c, Guid id) => (await c.GetJsonAsync($"/api/events/{id}")).GetProperty("event");
    private static async Task<List<JsonElement>> CalendarAsync(HttpClient c, DateOnly from, DateOnly to) => [.. (await c.GetJsonAsync($"/api/calendar?from={D(from)}&to={D(to)}")).EnumerateArray()];

    [Fact]
    public async Task Repetitions_fall_on_their_own_day_and_can_be_done_or_left_out()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var a = api.As(await api.UserAsync("ana"));
        async Task<string> DaysAsync(string start, string unit, int count, string? until, string from, string to) => await Q.Scalar<string>(api.Db.ConnectionString("super"), null,
            $"select coalesce(string_agg(d::text, ' ' order by d), '') from app.repeat_days('{start}', {(unit == "" ? "null" : $"'{unit}'")}, {count}, {(until is null ? "null" : $"'{until}'")}, '{from}', '{to}') d") ?? "";
        Assert.Equal("2027-01-31 2027-02-28 2027-03-31 2027-04-30", await DaysAsync("2026-12-31", "month", 1, null, "2027-01-01", "2027-04-30"));
        Assert.Equal("2027-02-28 2028-02-29", await DaysAsync("1952-02-29", "year", 1, null, "2027-01-01", "2028-12-31"));
        Assert.Equal("2026-12-21 2027-01-04 2027-01-18", await DaysAsync("2006-01-02", "week", 2, "2027-01-20", "2026-12-20", "2027-03-01"));
        Assert.Equal("2027-01-02 2027-01-05", await DaysAsync("1999-12-31", "day", 3, null, "2027-01-01", "2027-01-05"));
        Assert.Equal("", await DaysAsync("2027-01-05", "", 1, null, "2027-01-06", "2027-02-01"));
        Assert.Equal("2027-01-05", await DaysAsync("2027-01-05", "", 1, null, "2027-01-05", "2027-01-05"));

        // Every week since long ago: the next one, until it is done; one left out is in no calendar.
        var id = (await a.PostJsonAsync("/api/events", new { title = "Yoga", startsOn = D(Today.AddDays(-700)), startsAt = "18:00", endsAt = "19:00", intervalUnit = "week" })).Id();
        Assert.Equal((D(Today), "18:00", "19:00"), (S(await EventAsync(a, id), "nextOn"), S(await EventAsync(a, id), "startsAt"), S(await EventAsync(a, id), "endsAt")));
        async Task<HttpStatusCode> MarkAsync(DateOnly on, string? state) => (await a.PostAsJsonAsync($"/api/events/{id}/marks", new { on = D(on), state })).StatusCode;
        Assert.Equal(HttpStatusCode.NoContent, await MarkAsync(Today, "done"));
        Assert.Equal(HttpStatusCode.NoContent, await MarkAsync(Today.AddDays(7), "skipped"));
        Assert.Equal(HttpStatusCode.NotFound, await MarkAsync(Today.AddDays(1), "done")); // no such date
        var e = await EventAsync(a, id);
        Assert.Equal((D(Today.AddDays(14)), D(Today)), (S(e, "nextOn"), S(e, "doneOn")));
        var days = await CalendarAsync(a, Today, Today.AddDays(14));
        Assert.Equal([(D(Today), "True"), (D(Today.AddDays(14)), "False")], days.Select(x => (S(x, "on")!, S(x, "done")!)));
        await MarkAsync(Today, null);
        Assert.Equal(D(Today), S(await EventAsync(a, id), "nextOn"));

        // Several days: in the calendar as long as it goes on. Over: no next date, but a last one.
        var trip = (await a.PostJsonAsync("/api/events", new { title = "Trip", startsOn = D(Today.AddDays(-2)), endsOn = D(Today.AddDays(1)) })).Id();
        Assert.Equal(D(Today.AddDays(-2)), S(await EventAsync(a, trip), "nextOn"));
        Assert.Contains(await CalendarAsync(a, Today, Today), x => S(x, "title") == "Trip" && S(x, "until") == D(Today.AddDays(1)));
        var past = (await a.PostJsonAsync("/api/events", new { title = "Past", startsOn = "2020-01-01" })).Id();
        Assert.Equal((null, "2020-01-01"), (S(await EventAsync(a, past), "nextOn"), S(await EventAsync(a, past), "lastOn")));

        foreach (var bad in new object[] { new { title = " ", startsOn = "2027-01-01" }, new { title = "x", startsOn = "2027-01-02", endsOn = "2027-01-01" }, new { title = "x", startsOn = "2027-01-01", endsAt = "10:00" },
            new { title = "x", startsOn = "2027-01-01", startsAt = "11:00", endsAt = "10:00" }, new { title = "x", startsOn = "2027-01-01", intervalUnit = "hour" }, new { title = "x", startsOn = "2027-01-01", intervalUnit = "week", intervalCount = 0 },
            new { title = "x", startsOn = "2027-01-01", expectedMinor = 0 }, new { title = new string('x', 151), startsOn = "2027-01-01" }, new { title = "x", startsOn = "2027-01-01", intervalUnit = "week", repeatUntil = "2026-01-01" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/api/events", bad)).StatusCode);
    }

    [Fact]
    public async Task What_an_event_costs_is_planned_paid_and_counted_once()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var a = api.As(await api.UserAsync("ana"));
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Main", currency = "EUR", openingMinor = 100_000 })).Id();
        var car = (await a.PostJsonAsync("/api/items", new { name = "Car" })).Id();
        var (on, next) = (Today.AddDays(10), Today.AddDays(10).AddMonths(12));
        object Service(long? minor, DateOnly at, string title = "Service") => new { title, startsOn = D(at), intervalUnit = "month", intervalCount = 12, itemId = car, expectedMinor = minor, currency = "EUR" };
        var id = (await a.PostJsonAsync("/api/events", Service(20_000, on))).Id();
        async Task<List<JsonElement>> PlansAsync() => [.. (await a.GetJsonAsync("/api/planned")).EnumerateArray()];
        var plan = Assert.Single(await PlansAsync());
        Assert.Equal(("Service", D(on), "20000"), (S(plan, "name"), S(plan, "nextDue"), S(plan, "expectedMinor")));

        // Both kinds are there, and say that they are the same.
        var days = await CalendarAsync(a, on, on);
        Assert.Equal(["event", "planned"], days.Select(x => S(x, "kind")).Order());
        Assert.All(days, x => Assert.Equal((id.ToString(), "20000"), (S(x, "eventId"), S(x, "minor"))));

        // Paying it counts for the event and for the car; the next one is planned. A new name follows, the paid date doesn't come back.
        await a.PostJsonAsync($"/api/planned/{plan.Id()}/pay", new { dueOn = D(on), accountId = account, paidOn = D(Today), amountMinor = 21_500 });
        var detail = await a.GetJsonAsync($"/api/events/{id}");
        Assert.Equal((21_500L, "Service"), (detail.GetProperty("totals")[0].GetProperty("minor").GetInt64(), S(detail.GetProperty("spending")[0], "contact")));
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/events/{id}", Service(25_000, on, "Big service"))).StatusCode);
        plan = Assert.Single(await PlansAsync());
        Assert.Equal(("Big service", D(next), "25000"), (S(plan, "name"), S(plan, "nextDue"), S(plan, "expectedMinor")));
        // Left out this once: nothing to pay for it either.
        await a.PostAsJsonAsync($"/api/events/{id}/marks", new { on = D(next), state = "skipped" });
        Assert.NotEqual(D(next), S(Assert.Single(await PlansAsync()), "nextDue"));
        await a.PutAsJsonAsync($"/api/events/{id}", Service(null, on));
        Assert.Empty(await PlansAsync());

        // From the ledger: with a new entry, changed, and taken out. An old form that doesn't know of events leaves it alone.
        var entry = Guid.NewGuid();
        await a.PostJsonAsync("/api/entries", new { id = entry, accountId = account, kind = "expense", occurredOn = D(Today), amountMinor = 1000, payee = "Shop", visibility = "account", @event = new { eventId = id } });
        async Task<string?> OfAsync() => S(await a.GetJsonAsync($"/api/entries/{entry}/event"), "eventId");
        Assert.Equal(id.ToString(), await OfAsync());
        await a.PutAsJsonAsync($"/api/entries/{entry}", new { occurredOn = D(Today), amountMinor = 1500, payee = "Shop" });
        Assert.Equal((id.ToString(), 23_000L), (await OfAsync(), (await a.GetJsonAsync($"/api/events/{id}")).GetProperty("totals")[0].GetProperty("minor").GetInt64()));
        await a.PutAsJsonAsync($"/api/entries/{entry}", new { occurredOn = D(Today), amountMinor = 1500, payee = "Shop", @event = new { eventId = (Guid?)null } });
        Assert.Null(await OfAsync());
        Assert.Equal(entry, Assert.Single((await a.GetJsonAsync($"/api/events/{id}/candidates")).EnumerateArray()).Id());
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/events/{id}/entries", new { entryIds = new[] { entry } })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/events/{id}/entries/{entry}")).StatusCode);

        // A single one: paid once, never planned again. Deleting the event leaves the payments.
        var party = (await a.PostJsonAsync("/api/events", new { title = "Party", startsOn = D(on), expectedMinor = 5000 })).Id();
        plan = Assert.Single(await PlansAsync());
        await a.PostJsonAsync($"/api/planned/{plan.Id()}/pay", new { dueOn = D(on), accountId = account, paidOn = D(Today), amountMinor = 5000 });
        await a.PutAsJsonAsync($"/api/events/{party}", new { title = "Party", startsOn = D(on.AddDays(1)), expectedMinor = 5000 });
        Assert.Empty(await PlansAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/events/{party}")).StatusCode);
        Assert.Equal(3, (await a.GetJsonAsync($"/api/accounts/{account}/entries")).GetArrayLength());
    }

    [Fact]
    public async Task Only_who_may_sees_an_event_and_of_a_payment_only_what_it_shows()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, bor, eva, tom) = (await api.UserAsync("ana"), await api.UserAsync("bor"), await api.UserAsync("eva"), await api.UserAsync("tom"));
        var (a, b, e, x) = (api.As(ana), api.As(bor), api.As(eva), api.As(tom));
        var super = api.Db.ConnectionString("super");
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(super, null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{bor}', 'member'), ('{home}', '{eva}', 'viewer')");
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Ana's", currency = "EUR", openingMinor = 100_000 })).Id();
        var project = (await a.PostJsonAsync("/api/projects", new { name = "SECRET-PROJECT", currency = "EUR" })).Id();
        var secret = (await a.PostJsonAsync("/api/events", new { title = "SECRET-DOCTOR", startsOn = D(Today) })).Id();
        var shared = (await a.PostJsonAsync("/api/events", new { title = "Party", startsOn = D(Today), communityId = home, projectId = project, expectedMinor = 3000 })).Id();

        foreach (var other in new[] { b, e, x })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/events/{secret}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"/api/events/{secret}/marks", new { on = D(Today), state = "done" })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/events/{shared}")).StatusCode);
            Assert.Empty((await other.GetJsonAsync($"/api/events/{secret}/candidates")).EnumerateArray());
            Assert.DoesNotContain("SECRET", await other.GetStringAsync("/api/events") + await other.GetStringAsync($"/api/calendar?from={D(Today)}&to={D(Today)}"));
        }
        Assert.Equal(HttpStatusCode.NotFound, (await x.GetAsync($"/api/events/{shared}")).StatusCode);

        // Shared: a member edits, a viewer looks. Neither learns of the private project, and editing doesn't lose it.
        var seen = await EventAsync(b, shared);
        Assert.Equal((project.ToString(), null, true, false), (S(seen, "projectId"), S(seen, "projectName"), seen.GetProperty("canEdit").GetBoolean(), seen.GetProperty("canDelete").GetBoolean()));
        object Edited(string title) => new { title, startsOn = D(Today), communityId = home, projectId = project, expectedMinor = 3000 };
        Assert.Equal(HttpStatusCode.NoContent, (await b.PutAsJsonAsync($"/api/events/{shared}", Edited("Birthday party"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await e.PutAsJsonAsync($"/api/events/{shared}", Edited("x"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsJsonAsync("/api/events", new { title = "x", startsOn = D(Today), projectId = project })).StatusCode); // a link to what he doesn't see
        Assert.Equal(HttpStatusCode.Forbidden, (await x.PostAsJsonAsync("/api/events", new { title = "x", startsOn = D(Today), communityId = home })).StatusCode);

        // A payment for it: the amount for everyone, where it was only for Ana. Nobody puts another's payment there.
        var entry = Guid.NewGuid();
        await a.PostJsonAsync("/api/entries", new { id = entry, accountId = account, kind = "expense", occurredOn = D(Today), amountMinor = 4200, payee = "SECRET-SHOP", visibility = "account" });
        Assert.Equal(HttpStatusCode.Forbidden, (await b.PostAsJsonAsync($"/api/events/{shared}/entries", new { entryIds = new[] { entry } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsJsonAsync($"/api/events/{Guid.NewGuid()}/entries", new { entryIds = new[] { entry } })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/events/{shared}/entries", new { entryIds = new[] { entry } })).StatusCode);
        var text = await e.GetStringAsync($"/api/events/{shared}");
        Assert.Contains("4200", text);
        Assert.DoesNotContain("SECRET", text);

        // The tables themselves, and the admin.
        var (app, admin) = (api.Db.ConnectionString("ctrack_app"), api.Db.ConnectionString("ctrack_admin"));
        foreach (var table in new[] { "events", "event_marks", "event_entries" })
        {
            Assert.Equal(0, await Q.Scalar<long>(app, tom, $"select count(*) from app.{table}"));
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(admin, null, $"select * from app.{table}"))).SqlState);
        }
        Assert.Equal(0, await Q.Scalar<long>(app, tom, $"select count(*) from app.event_spending('{shared}')"));
        await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(app, bor, $"insert into app.event_marks (event_id, on_date, state) values ('{secret}', current_date, 'done')"));

        // Handed to the community, with what is planned for it; who leaves takes only their own.
        await a.PostJsonAsync($"/api/communities/{home}/hand-over", new { kind = "event", recordId = shared });
        Assert.Equal("(,t)", await Q.Scalar<string>(super, null, $"select (e.owner_id, r.owner_id is null)::text from app.events e join app.recurring_costs r on r.event_id = e.id where e.id = '{shared}'"));
        Assert.Equal(1, (await a.GetJsonAsync($"/api/communities/{home}/owned")).GetProperty("events").GetInt32());
    }

    [Fact]
    public async Task Phones_get_the_time_and_place_and_a_payment_only_once()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var a = api.As(await api.UserAsync("ana"));
        await a.PostJsonAsync("/api/events", new { title = "Dentist, for Ana", startsOn = "2027-01-05", startsAt = "10:30", endsAt = "11:00", place = "Main; street", expectedMinor = 5000, currency = "EUR" });
        await a.PostJsonAsync("/api/events", new { title = "Trip", startsOn = "2027-01-10", endsOn = "2027-01-12" });
        async Task<string> FeedAsync(params string[] kinds) => await api.As(null).GetStringAsync((await a.PostJsonAsync("/api/calendar/feed", new { kinds, amounts = false })).GetProperty("path").GetString());
        var both = await FeedAsync("payments", "events");
        Assert.Contains("DTSTART:20270105T103000\r\nDTEND:20270105T110000\r\nLOCATION:Main\\; street\r\nSUMMARY:Dentist\\, for Ana\r\n", both);
        Assert.Contains("DTSTART;VALUE=DATE:20270110\r\nDTEND;VALUE=DATE:20270113\r\n", both);
        Assert.DoesNotContain("Due", both);
        Assert.Contains("SUMMARY:Due: Dentist", await FeedAsync("payments"));
    }

    [Fact]
    public async Task What_an_event_costs_is_due_only_on_days_on_which_it_takes_place()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var a = api.As(await api.UserAsync("ana"));
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Main", currency = "EUR", openingMinor = 100_000 })).Id();
        var year = Today.Year + 1;
        DateOnly Day(int month, int day) => new(year, month, day);
        var end = DateTime.DaysInMonth(year, 2);
        object Course(DateOnly? until) => new { title = "Course", startsOn = D(Day(1, 31)), intervalUnit = "month", repeatUntil = until is { } u ? D(u) : null, expectedMinor = 1000, currency = "EUR" };
        async Task<string?> DueAsync() => (await a.GetJsonAsync("/api/planned")).EnumerateArray().Select(p => S(p, "nextDue")).SingleOrDefault();
        async Task<string?> PayAsync()
        {
            var plan = Assert.Single((await a.GetJsonAsync("/api/planned")).EnumerateArray());
            return S(await a.PostJsonAsync($"/api/planned/{plan.Id()}/pay", new { dueOn = S(plan, "nextDue"), accountId = account, paidOn = D(Today), amountMinor = 1000 }), "nextDue");
        }
        var id = (await a.PostJsonAsync("/api/events", Course(Day(4, 30)))).Id();
        Task MarkAsync(DateOnly on, string? state) => a.PostAsJsonAsync($"/api/events/{id}/marks", new { on = D(on), state });

        // February is left out before January is paid; March is on the 31st again, not on the 28th.
        Assert.Equal(D(Day(1, 31)), await DueAsync());
        await MarkAsync(Day(2, end), "skipped");
        Assert.Equal(D(Day(3, 31)), await PayAsync());
        // It takes place after all, so it has to be paid; and left out again.
        await MarkAsync(Day(2, end), null);
        Assert.Equal(D(Day(2, end)), await DueAsync());
        await MarkAsync(Day(2, end), "skipped");
        Assert.Equal(D(Day(3, 31)), await DueAsync());
        // It ends earlier than what is due next: nothing more. Longer again: it goes on where it was.
        await a.PutAsJsonAsync($"/api/events/{id}", Course(Day(3, 1)));
        Assert.Null(await DueAsync());
        await a.PutAsJsonAsync($"/api/events/{id}", Course(Day(4, 30)));
        Assert.Equal(D(Day(3, 31)), await DueAsync());
        Assert.Equal(D(Day(4, 30)), await PayAsync());
        // After the last one nothing is due, and a longer series doesn't ask for a paid one again.
        Assert.Null(await PayAsync());
        Assert.Null(await DueAsync());
        await a.PutAsJsonAsync($"/api/events/{id}", Course(null));
        Assert.Equal(D(Day(5, 31)), await DueAsync());
    }

    /// <summary>Something that ended already may be written down with what it cost. Nothing of it is due, and it is not overdue either.</summary>
    [Fact]
    public async Task A_series_that_is_over_plans_no_cost()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var a = api.As(await api.UserAsync("ana"));
        var start = Today.AddMonths(-6);
        object Course(DateOnly from, DateOnly? until, int? minor = 1000) => new { title = "Course", startsOn = D(from), intervalUnit = "month", repeatUntil = until is { } u ? D(u) : null, expectedMinor = minor, currency = "EUR" };
        async Task<List<JsonElement>> PlansAsync() => [.. (await a.GetJsonAsync("/api/planned")).EnumerateArray()];
        var id = (await a.PostJsonAsync("/api/events", Course(start, start.AddMonths(3)))).Id();
        Assert.Empty(await PlansAsync());
        // Also after a change of its dates or its cost.
        await a.PutAsJsonAsync($"/api/events/{id}", Course(start.AddDays(-1), start.AddMonths(3), 2000));
        Assert.Empty(await PlansAsync());
        // It goes on after all: the next one is due, not one that is over.
        await a.PutAsJsonAsync($"/api/events/{id}", Course(start.AddDays(-1), null, 2000));
        Assert.True(string.CompareOrdinal(S(Assert.Single(await PlansAsync()), "nextDue"), D(Today)) >= 0);
        // Moved into the past as a whole.
        await a.PutAsJsonAsync($"/api/events/{id}", Course(start, start.AddMonths(2), 2000));
        Assert.Empty(await PlansAsync());
        // One date in the past stays as it was: it can still be paid.
        await a.PostJsonAsync("/api/events", new { title = "Party", startsOn = D(start), expectedMinor = 500, currency = "EUR" });
        Assert.Equal(D(start), S(Assert.Single(await PlansAsync()), "nextDue"));
    }
}
