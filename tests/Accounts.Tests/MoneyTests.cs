using Dapper;
using Npgsql;
using SoundHome.Accounts;

namespace Accounts.Tests;

public sealed class MoneyTests(TestApp app) : IClassFixture<TestApp>
{
    private static object Show(int capacity, DateTime? startsAt = null) => new
    {
        name = "Rooftop Sundays", venue = "The Water Tank", city = "Lagos", startsAt = startsAt ?? DateTime.UtcNow.AddDays(20),
        tiers = new[] { new { name = "Regular", priceKobo = 500_000, capacity } },
    };

    private static object Tickets(System.Text.Json.JsonElement show, int quantity) =>
        new { kind = "tickets", showId = show.Id(), tierId = show.GetProperty("tiers")[0].Id(), quantity };

    [Fact]
    public async Task Fan_subscription_pays_the_artist_once_however_often_it_is_confirmed()
    {
        var (fan, artist) = (await app.Fan(), await app.Artist());
        var paid = await app.Subscribe(fan, artist);
        await fan.Post($"/v1/checkouts/{paid.Id()}/sandbox-pay", null);

        Assert.Equal("paid", paid.Text("status"));
        Assert.Equal(90_000, paid.Kobo("artistKeepsKobo"));
        Assert.Equal(90_000, await artist.Balance());
        Assert.Equal(artist.ArtistId, (await fan.Get("/v1/subscriptions")).Items().Single().GetProperty("artistId").GetGuid());
    }

    [Fact]
    public async Task Paying_again_adds_a_month_to_what_is_left()
    {
        var fan = await app.Fan();
        async Task<DateTime> Buy()
        {
            var checkout = await fan.Post("/v1/checkouts", new { kind = "premium" });
            await fan.Post($"/v1/checkouts/{checkout.Id()}/sandbox-pay", null);
            return (await fan.Get("/v1/me")).GetProperty("premium").GetProperty("expiresAt").GetDateTime();
        }
        var first = await Buy();
        Assert.Equal(first.AddMonths(1), await Buy(), TimeSpan.FromDays(3)); // The day can shift at the end of a short month.
    }

    [Fact]
    public async Task The_same_idempotency_key_gives_the_same_checkout()
    {
        var (fan, artist) = (await app.Fan(), await app.Artist());
        var show = await artist.Post("/v1/shows", Show(10));
        var attempts = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => fan.Post("/v1/checkouts", Tickets(show, 2), 201, "same-tap-key")));

        Assert.Single(attempts.Select(a => a.Id()).Distinct());
        Assert.Equal(8, (await fan.Get($"/v1/shows/{show.Id()}")).Kobo("remaining"));
        await fan.Post("/v1/checkouts", Tickets(show, 3), 422, "same-tap-key");
    }

    [Fact]
    public async Task A_rush_cannot_oversell_a_show()
    {
        var artist = await app.Artist();
        var show = await artist.Post("/v1/shows", Show(5));
        var fans = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => app.Fan()));
        var statuses = await Task.WhenAll(fans.Select(f => f.Status("/v1/checkouts", Tickets(show, 1))));

        Assert.Equal(5, statuses.Count(s => s == 201));
        Assert.Equal(7, statuses.Count(s => s == 409));
    }

    [Fact]
    public async Task Tickets_are_delivered_and_the_artist_keeps_95_percent()
    {
        var (fan, artist) = (await app.Fan(), await app.Artist());
        var show = await artist.Post("/v1/shows", Show(10));
        var checkout = await fan.Post("/v1/checkouts", Tickets(show, 2));
        await fan.Post($"/v1/checkouts/{checkout.Id()}/sandbox-pay", null);

        var tickets = (await fan.Get("/v1/tickets")).Items();
        Assert.Equal(2, tickets.Select(t => t.Text("code")).Distinct().Count());
        Assert.Equal(950_000, await artist.Balance());
        Assert.Equal(2, (await artist.Get("/v1/me/shows")).Items().Single().Kobo("sold"));
        Assert.False((await fan.Get($"/v1/shows/{show.Id()}")).TryGetProperty("sold", out _));
    }

    [Fact]
    public async Task Unpaid_tickets_go_back_on_sale()
    {
        var (fan, artist) = (await app.Fan(), await app.Artist());
        var show = await artist.Post("/v1/shows", Show(4));
        var checkouts = new[] { await fan.Post("/v1/checkouts", Tickets(show, 3)), await fan.Post("/v1/checkouts", Tickets(show, 1)) };
        await app.Db.Write(c => c.ExecuteAsync("update checkouts set expires_at = now() - interval '1 second' where id = any(@ids)", new { ids = checkouts.Select(c => c.Id()).ToArray() }));
        await Checkouts.ExpireOld(app.Db);

        Assert.Equal(4, (await fan.Get($"/v1/shows/{show.Id()}")).Kobo("remaining"));
        Assert.Equal("checkout_expired", (await fan.Post($"/v1/checkouts/{checkouts[0].Id()}/sandbox-pay", null, 409)).Code());
        Assert.Equal(0, await artist.Balance());
    }

    [Fact]
    public async Task Someone_else_cannot_see_or_pay_a_checkout()
    {
        var (fan, other) = (await app.Fan(), await app.Fan());
        var checkout = await fan.Post("/v1/checkouts", new { kind = "premium" });
        await other.Get($"/v1/checkouts/{checkout.Id()}", 404);
        await other.Post($"/v1/checkouts/{checkout.Id()}/sandbox-pay", null, 404);
    }

    [Fact]
    public async Task Withdrawals_at_the_same_moment_cannot_spend_the_same_money()
    {
        var artist = await app.Artist();
        for (var i = 0; i < 2; i++) await app.Subscribe(await app.Fan(), artist); // ₦1,800
        Assert.Equal("no_payout_account", (await artist.Post("/v1/withdrawals", new { amountKobo = 100_000 }, 409)).Code());
        await artist.Put("/v1/payout-account", new { bankCode = "999", accountNumber = "0123454021", accountName = "Kemi Sundays" }, 422); // not a bank we can pay
        await artist.Put("/v1/payout-account", new { bankCode = "058", accountNumber = "0123454021", accountName = "Kemi Sundays" });

        var statuses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => artist.Status("/v1/withdrawals", new { amountKobo = 100_000 })));
        Assert.Equal(1, statuses.Count(s => s == 201));
        Assert.Equal(80_000, await artist.Balance());

        await Earnings.SendPayouts(app.Db, app.Payments);
        var withdrawal = (await artist.Get("/v1/withdrawals")).Items().Single();
        Assert.Equal(("paid", "4021"), (withdrawal.Text("status"), withdrawal.Text("accountEnding")));
    }

    [Fact]
    public async Task A_payout_the_bank_refuses_returns_to_the_balance()
    {
        var artist = await app.Artist();
        for (var i = 0; i < 2; i++) await app.Subscribe(await app.Fan(), artist);
        await artist.Put("/v1/payout-account", new { bankCode = "058", accountNumber = "0000000000", accountName = "Kemi Sundays" });
        await artist.Post("/v1/withdrawals", new { amountKobo = 150_000 });
        Assert.Equal(30_000, await artist.Balance());
        await Earnings.SendPayouts(app.Db, app.Payments);
        Assert.Equal(180_000, await artist.Balance());
    }

    [Fact]
    public async Task Promotion_is_paid_from_the_balance()
    {
        var (fan, artist) = (await app.Fan(), await app.Artist());
        var show = await artist.Post("/v1/shows", Show(10));
        Assert.Equal("balance_too_low", (await artist.Post($"/v1/shows/{show.Id()}/promotions", new { budgetKobo = 500_000 }, 409)).Code());
        var checkout = await fan.Post("/v1/checkouts", Tickets(show, 2));
        await fan.Post($"/v1/checkouts/{checkout.Id()}/sandbox-pay", null);

        var promotion = await artist.Post($"/v1/shows/{show.Id()}/promotions", new { budgetKobo = 500_000 }, 201, "promo-key-1");
        var again = await artist.Post($"/v1/shows/{show.Id()}/promotions", new { budgetKobo = 500_000 }, 201, "promo-key-1");
        Assert.Equal(promotion.Id(), again.Id());
        Assert.Equal(3125, promotion.Kobo("views"));
        Assert.Equal(450_000, await artist.Balance());
    }

    [Fact]
    public async Task Plays_pay_the_owner_and_collaborators_and_lose_no_kobo()
    {
        var (owner, guest) = (await app.Artist(), await app.Artist());
        var songId = Guid.NewGuid();
        await app.Event("song.published", new { songId, artistId = owner.ArtistId, title = "Sunday Rice", shares = new[] { new { artistId = guest.ArtistId, percent = 33 } } });
        var repeated = Guid.NewGuid();
        for (var i = 0; i < 3; i++) await app.Event("play.counted", new { playId = Guid.NewGuid(), songId, premium = false });
        for (var i = 0; i < 2; i++) await app.Event("play.counted", new { playId = Guid.NewGuid(), songId, premium = true }, repeated); // delivered twice
        await Ledger.SettlePlays(app.Db, app.Pricing);
        await Ledger.SettlePlays(app.Db, app.Pricing);

        // With ads: 240 gross, guest 79 less 23, owner 161 less 48. Premium: 300 gross, guest 99 less 29, owner 201 less 60.
        Assert.Equal(56 + 70, await guest.Balance());
        Assert.Equal(113 + 141, await owner.Balance());

        await app.Event("play.counted", new { playId = Guid.NewGuid(), songId, premium = false });
        await Ledger.SettlePlays(app.Db, app.Pricing);
        var line = (await owner.Get("/v1/earnings/entries?source=playsAds")).Items().Single();
        Assert.Equal("Sunday Rice, 4 plays", line.Text("label"));
        Assert.Equal(line.Kobo("grossKobo") - line.Kobo("cutKobo"), line.Kobo("netKobo"));
    }

    [Fact]
    public async Task Statement_pages_hold_every_line_once_and_add_up_to_the_balance()
    {
        var artist = await app.Artist();
        for (var i = 0; i < 35; i++) await app.Subscribe(await app.Fan(), artist);
        var first = await artist.Get("/v1/earnings/entries");
        var second = await artist.Get($"/v1/earnings/entries?cursor={first.Text("nextCursor")}");
        var all = first.Items().Concat(second.Items()).ToList();
        Assert.Equal(35, all.Select(e => e.Id()).Distinct().Count());
        Assert.Equal(await artist.Balance(), all.Sum(e => e.Kobo("netKobo")));
    }

    [Fact]
    public async Task The_ledger_always_balances_and_cannot_be_edited()
    {
        await app.Subscribe(await app.Fan(), await app.Artist());
        Assert.Equal(0, await app.Sql("select sum(balance_kobo) from ledger_accounts"));
        Assert.Equal(0, await app.Sql("select count(*) from ledger_accounts a where balance_kobo <> (select coalesce(sum(amount_kobo), 0) from ledger_entries where account_id = a.id)"));
        await Assert.ThrowsAsync<PostgresException>(() => app.Db.Write(c => c.ExecuteAsync("update ledger_entries set amount_kobo = 1")));
        await Assert.ThrowsAsync<PostgresException>(() => app.Db.Write(async c =>
        {
            var id = Guid.NewGuid();
            await c.ExecuteAsync("insert into ledger_transactions (id, reference) values (@id, @id::text)", new { id });
            await c.ExecuteAsync("insert into ledger_entries (transaction_id, account_id, amount_kobo) select @id, id, 5 from ledger_accounts where kind = 'platform'", new { id });
        }));
    }

    [Fact]
    public Task Events_need_the_service_key() => app.Event("play.counted", new { }, key: "wrong", expect: System.Net.HttpStatusCode.Unauthorized);
}
