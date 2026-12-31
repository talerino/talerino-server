using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.Api;

namespace Ctrack.Tests;

/// <summary>Purchases on a credit card paid in instalments (docs/data-model.md, Instalments).</summary>
public sealed class InstalmentTests
{
    [Theory]
    [InlineData(10_000, 3, "3333, 3333, 3334")]
    [InlineData(12_000, 12, "1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000")]
    [InlineData(5, 3, "1, 1, 3")]
    public void Instalments_are_equal_and_add_up(long total, int count, string expected) => Assert.Equal(expected, string.Join(", ", Instalments.Split(total, count)));

    [Fact]
    public void Shares_of_cost_centres_never_exceed_an_instalment_and_lose_nothing()
    {
        var random = new Random(7);
        for (var run = 0; run < 500; run++)
        {
            var count = random.Next(2, 61);
            var total = random.NextInt64(count, 100_000);
            var parts = new List<CostPart>();
            for (var left = total; left > 0 && parts.Count < 5;)
            {
                var minor = random.NextInt64(1, left + 1);
                parts.Add(new(Guid.NewGuid(), minor));
                left -= minor;
            }
            var amounts = Instalments.Split(total, count);
            var shares = Instalments.SplitParts([.. parts], amounts);
            Assert.Equal(total, amounts.Sum());
            for (var i = 0; i < count; i++) Assert.True(shares[i].Sum(p => p.AmountMinor!.Value) <= amounts[i]);
            foreach (var part in parts) Assert.Equal(part.AmountMinor, shares.SelectMany(s => s).Where(p => p.CentreId == part.CentreId).Sum(p => p.AmountMinor));
        }
        Assert.All(Instalments.SplitParts([new(Guid.NewGuid())], [50, 50]), s => Assert.Null(Assert.Single(s).AmountMinor)); // all of it stays all of it
    }

    [Fact]
    public async Task A_purchase_becomes_monthly_entries_that_are_changed_and_deleted_together()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var ana = await api.UserAsync("ana");
        var bor = await api.UserAsync("bor");
        var (a, b) = (api.As(ana), api.As(bor));
        var super = api.Db.ConnectionString("super");
        var card = (await a.PostJsonAsync("/api/accounts", new { name = "Card", type = "credit", currency = "EUR" })).Id();
        var bank = (await a.PostJsonAsync("/api/accounts", new { name = "Bank", currency = "EUR" })).Id();
        await Q.Exec(super, null, $"insert into app.account_members (account_id, user_id, role) values ('{card}', '{bor}', 'contributor')");
        var hobby = (await a.PostJsonAsync("/api/cost-centres", new { name = "Hobby", currency = "EUR" })).Id();
        var project = (await a.PostJsonAsync("/api/projects", new { name = "Garden", currency = "EUR" })).Id();
        var id = Guid.NewGuid();
        object New(int? count, Guid? account = null, string kind = "expense", long minor = 10_000) => new { id, accountId = account ?? card, kind, occurredOn = "2026-01-31", amountMinor = minor, payee = "Shop", visibility = "amount_only",
            instalments = count, costCentres = new[] { new { centreId = hobby, amountMinor = 5_000 } }, project = new { projectId = project } };
        async Task<HttpStatusCode> TryAsync(object body) => (await a.PostAsJsonAsync("/api/entries", body)).StatusCode;
        Task<long> CountAsync(string where = "true") => Q.Scalar<long>(super, null, $"select count(*) from app.entries e join app.entry_details d on d.entry_id = e.id where {where}");
        Task<string> ListAsync(string what) => Q.Scalar<string>(super, null, $"select string_agg(({what})::text, ' ' order by d.instalment_no) from app.entries e join app.entry_details d on d.entry_id = e.id where d.instalment_plan = '{id}'");

        // Off until it is switched on, and only for a card, by who manages it.
        Assert.Equal(HttpStatusCode.BadRequest, await TryAsync(New(3)));
        Assert.Equal(HttpStatusCode.NotFound, (await a.PutAsJsonAsync($"/api/accounts/{bank}/instalments", new { instalments = true })).StatusCode);
        Assert.NotEqual(HttpStatusCode.NoContent, (await b.PutAsJsonAsync($"/api/accounts/{card}/instalments", new { instalments = true })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync($"/api/accounts/{card}/instalments", new { instalments = true, feeMinor = -1 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/accounts/{card}/instalments", new { instalments = true, feeMinor = 50 })).StatusCode);
        var shown = (await a.GetJsonAsync("/api/accounts")).EnumerateArray().Single(x => x.Id() == card);
        Assert.True(shown.GetProperty("instalments").GetBoolean());
        Assert.Equal(50, shown.GetProperty("instalmentFeeMinor").GetInt64());
        foreach (var wrong in new[] { New(1), New(61), New(3, bank), New(3, kind: "income"), New(3, minor: 2) }) Assert.Equal(HttpStatusCode.BadRequest, await TryAsync(wrong));
        Assert.Equal(0, await CountAsync());

        // Sent twice after a lost answer: once is enough. The short months take their last day, and the fee is in each.
        Assert.Equal(HttpStatusCode.Created, await TryAsync(New(3)));
        Assert.Equal(HttpStatusCode.OK, await TryAsync(New(3)));
        Assert.Equal(HttpStatusCode.Conflict, await TryAsync(New(4)));
        Assert.Equal("2026-01-31 2026-02-28 2026-03-31", await ListAsync("e.occurred_on"));
        Assert.Equal("3383 3383 3384", await ListAsync("e.amount_minor"));
        Assert.Equal("1666 1666 1668", await ListAsync("(select sum(k.amount_minor) from app.cost_centre_entries k where k.entry_id = e.id)"));
        Assert.Equal(3, await Q.Scalar<long>(super, null, $"select count(*) from app.project_entries where project_id = '{project}'"));

        // The other person on the card sees an amount, not that it is a part of something.
        async Task<JsonElement> SeenAsync(HttpClient c) => (await c.GetJsonAsync($"/api/accounts/{card}/entries?month=2026-02")).EnumerateArray().Single();
        var mine = await SeenAsync(a);
        Assert.Equal((2, 3), (mine.GetProperty("details").GetProperty("instalmentNo").GetInt32(), mine.GetProperty("details").GetProperty("instalmentOf").GetInt32()));
        Assert.Equal(JsonValueKind.Null, (await SeenAsync(b)).GetProperty("details").ValueKind);

        // What was bought is changed on all of them; the amount and the day only on this one.
        var second = mine.Id();
        (await a.PutAsJsonAsync($"/api/entries/{second}", new { occurredOn = "2026-02-15", amountMinor = 4_000, payee = "Other shop", note = "Lamp", visibility = "account", costCentres = new[] { new { centreId = hobby, amountMinor = 2_000 } }, project = new { projectId = (Guid?)null } })).EnsureSuccessStatusCode();
        Assert.Equal("2026-01-31 2026-02-15 2026-03-31", await ListAsync("e.occurred_on"));
        Assert.Equal("3383 4000 3384", await ListAsync("e.amount_minor"));
        Assert.Equal(3, await CountAsync("d.payee_text = 'Other shop' and d.note = 'Lamp' and e.visibility = 'account'"));
        Assert.Equal("1691 2000 1692", await ListAsync("(select sum(k.amount_minor) from app.cost_centre_entries k where k.entry_id = e.id)"));
        Assert.Equal(0, await Q.Scalar<long>(super, null, "select count(*) from app.project_entries"));

        // The first request arrives once more, late: the answer is there again, and nothing of what was changed since comes back.
        Assert.Equal(HttpStatusCode.Conflict, await TryAsync(New(3)));
        Assert.Equal(0, await Q.Scalar<long>(super, null, "select count(*) from app.project_entries"));
        var plain = Guid.NewGuid();
        object Bought() => new { id = plain, accountId = card, kind = "expense", occurredOn = "2026-01-31", amountMinor = 10_000, payee = "Shop", visibility = "amount_only", instalments = 2, project = new { projectId = project } };
        Assert.Equal(HttpStatusCode.Created, await TryAsync(Bought()));
        Assert.Equal(2, await Q.Scalar<long>(super, null, "select count(*) from app.project_entries"));
        await Q.Exec(super, null, "delete from app.project_entries");
        Assert.Equal(HttpStatusCode.OK, await TryAsync(Bought()));
        Assert.Equal(0, await Q.Scalar<long>(super, null, "select count(*) from app.project_entries"));
        (await a.DeleteAsync($"/api/entries/{plain}")).EnsureSuccessStatusCode();

        // Nobody else can delete it. Who made it deletes all of it, and nothing else.
        var other = Guid.NewGuid();
        await a.PostJsonAsync("/api/entries", new { id = other, accountId = card, kind = "expense", occurredOn = "2026-02-01", amountMinor = 100, payee = "Shop" });
        Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync($"/api/entries/{second}")).StatusCode);
        Assert.Equal(4, await CountAsync());
        (await a.DeleteAsync($"/api/entries/{second}")).EnsureSuccessStatusCode();
        Assert.Equal(1, await CountAsync());

        // Switched off again, the fee goes and nothing new is divided.
        (await a.PutAsJsonAsync($"/api/accounts/{card}/instalments", new { instalments = false, feeMinor = 50 })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, await TryAsync(New(3)));
        Assert.Equal(HttpStatusCode.Created, await TryAsync(New(null)));
    }
}
