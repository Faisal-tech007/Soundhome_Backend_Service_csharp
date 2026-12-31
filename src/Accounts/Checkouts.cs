using System.Security.Claims;
using System.Security.Cryptography;
using Dapper;
using Npgsql;

namespace SoundHome.Accounts;

public sealed record CheckoutRequest(string? Kind, Guid? ArtistId, Guid? ShowId, Guid? TierId, int? Quantity);
public sealed record Checkout(Guid Id, string Kind, string Status, string Description, long AmountKobo, long? ArtistKeepsKobo, string? PayUrl, bool Sandbox, DateTime ExpiresAt);
public sealed record Subscription(Guid ArtistId, string ArtistName, string ArtistHandle, long PriceKobo, DateTime ExpiresAt);

public static class Checkouts
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private sealed class Row
    {
        public Guid Id { get; init; }
        public Guid UserId { get; init; }
        public string Kind { get; init; } = "";
        public Guid? ArtistId { get; init; }
        public Guid? ShowId { get; init; }
        public Guid? TierId { get; init; }
        public int? Quantity { get; init; }
        public string Description { get; init; } = "";
        public long AmountKobo { get; init; }
        public long CutKobo { get; init; }
        public string? PayUrl { get; set; }
        public string Status { get; init; } = "pending";
        public DateTime ExpiresAt { get; init; }

        public Checkout View(bool sandbox) => new(Id, Kind, Status, Description, AmountKobo, ArtistId is null ? null : AmountKobo - CutKobo, PayUrl, sandbox, ExpiresAt);
    }

    public static void Map(RouteGroupBuilder v1, bool sandbox)
    {
        v1.MapPost("/checkouts", async (CheckoutRequest body, HttpRequest request, ClaimsPrincipal caller, Db db, Pricing pricing, IPaymentProvider provider) =>
        {
            var key = Check.IdempotencyKey(request);
            var userId = caller.UserId();
            Check.That(body.Kind is "premium" or "fanSubscription" or "tickets", "kind must be premium, fanSubscription or tickets.");

            if (await Existing() is { } earlier) return Results.Json(earlier, statusCode: 201);

            var row = await db.Write(async c =>
            {
                var draft = await Draft(c, body, userId, pricing);
                var added = await c.ExecuteAsync(
                    """
                    insert into checkouts (id, user_id, idempotency_key, kind, artist_id, show_id, tier_id, quantity, description, amount_kobo, cut_kobo, expires_at)
                    values (@Id, @UserId, @key, @Kind, @ArtistId, @ShowId, @TierId, @Quantity, @Description, @AmountKobo, @CutKobo, @ExpiresAt)
                    on conflict (user_id, idempotency_key) do nothing
                    """,
                    new { draft.Id, draft.UserId, key, draft.Kind, draft.ArtistId, draft.ShowId, draft.TierId, draft.Quantity, draft.Description, draft.AmountKobo, draft.CutKobo, draft.ExpiresAt });
                if (added == 0) return null; // The same tap arrived twice at once, and the other request won.
                if (draft.TierId is not null)
                {
                    var held = await c.ExecuteAsync("update ticket_tiers set held = held + @Quantity where id = @TierId and sold + held + @Quantity <= capacity", draft);
                    if (held == 0) throw ApiException.Conflict("sold_out", "There are not enough tickets left.");
                }
                return draft;
            });
            if (row is null) return Results.Json(await Existing(), statusCode: 201);

            var email = await db.Read(c => c.QuerySingleAsync<string>("select email from users where id = @userId", new { userId }));
            row.PayUrl = await provider.CreatePaymentPage(row.Id, email, row.AmountKobo, row.Description);
            if (row.PayUrl is not null) await db.Write(c => c.ExecuteAsync("update checkouts set pay_url = @PayUrl where id = @Id", row));
            return Results.Json(row.View(provider.IsSandbox), statusCode: 201);

            async Task<Checkout?> Existing()
            {
                var found = await db.Read(c => c.QuerySingleOrDefaultAsync<Row>("select * from checkouts where user_id = @userId and idempotency_key = @key", new { userId, key }));
                if (found is null) return null;
                var same = found.Kind == body.Kind && (found.Kind != "fanSubscription" || found.ArtistId == body.ArtistId)
                    && (found.Kind != "tickets" || (found.TierId == body.TierId && found.Quantity == body.Quantity));
                Check.That(same, "That Idempotency-Key was used for a different purchase.");
                return found.View(provider.IsSandbox);
            }
        });

        v1.MapGet("/checkouts/{id:guid}", async (Guid id, ClaimsPrincipal caller, Db db) => (await Own(db, id, caller.UserId())).View(sandbox));

        if (sandbox)
            v1.MapPost("/checkouts/{id:guid}/sandbox-pay", async (Guid id, ClaimsPrincipal caller, Db db) =>
            {
                await Own(db, id, caller.UserId());
                await Fulfil(db, id);
                return (await Own(db, id, caller.UserId())).View(sandbox);
            });

        v1.MapGet("/subscriptions", (ClaimsPrincipal caller, Db db) => db.Read(async c => new
        {
            items = await c.QueryAsync<Subscription>(
                """
                select s.artist_id, a.name as artist_name, a.handle as artist_handle, s.price_kobo, s.expires_at
                from fan_subscriptions s join artists a on a.id = s.artist_id
                where s.user_id = @userId and s.expires_at > now() order by a.name
                """, new { userId = caller.UserId() }),
        }));
    }

    /// <summary>
    /// Delivers what was paid for and credits the artist, all in one database transaction. Call it when the provider confirms
    /// the money. Calling it again does nothing, because providers send the same confirmation more than once.
    /// </summary>
    public static Task Fulfil(Db db, Guid checkoutId) => db.Write(async c =>
    {
        var row = await c.QuerySingleOrDefaultAsync<Row>("select * from checkouts where id = @checkoutId for update", new { checkoutId }) ?? throw ApiException.NotFound("checkout");
        if (row.Status == "paid") return;
        // A real provider can confirm after this point. That payment then has to be refunded, because the tickets were released.
        if (row.Status == "expired") throw ApiException.Conflict("checkout_expired", "This checkout ran out of time. Start again.");
        await c.ExecuteAsync("update checkouts set status = 'paid', paid_at = now() where id = @Id", row);

        switch (row.Kind)
        {
            case "premium":
                var premiumUntil = await c.QuerySingleAsync<DateTime>(
                    "update users set premium_until = greatest(premium_until, now()) + interval '1 month' where id = @UserId returning premium_until", row);
                await Outbox.Add(c, "premium.changed", new { row.UserId, expiresAt = premiumUntil });
                await Ledger.Post(c, $"checkout:{row.Id}", Line.System("provider", -row.AmountKobo), Line.System("playPool", row.AmountKobo));
                break;

            case "fanSubscription":
                var until = await c.QuerySingleAsync<DateTime>(
                    """
                    insert into fan_subscriptions as s (user_id, artist_id, price_kobo, expires_at) values (@UserId, @ArtistId, @AmountKobo, now() + interval '1 month')
                    on conflict (user_id, artist_id) do update set price_kobo = excluded.price_kobo, expires_at = greatest(s.expires_at, now()) + interval '1 month'
                    returning expires_at
                    """, row);
                await Outbox.Add(c, "fanSubscription.changed", new { row.UserId, row.ArtistId, expiresAt = until });
                await Sale("fanSubscription", "Fan subscription", 1);
                break;

            case "tickets":
                await c.ExecuteAsync("update ticket_tiers set held = held - @Quantity, sold = sold + @Quantity where id = @TierId", row);
                for (var i = 0; i < row.Quantity; i++)
                    await c.ExecuteAsync("insert into tickets (id, code, checkout_id, tier_id, user_id, price_kobo) values (@id, @code, @checkoutId, @TierId, @UserId, @price)",
                        new { id = Guid.CreateVersion7(), code = TicketCode(), checkoutId = row.Id, row.TierId, row.UserId, price = row.AmountKobo / row.Quantity });
                var show = await c.QuerySingleAsync<string>("select name from shows where id = @ShowId", row);
                await Outbox.Add(c, "tickets.sold", new { row.ShowId, row.ArtistId, row.Quantity });
                await Sale("tickets", show, row.Quantity!.Value);
                break;
        }

        Task Sale(string source, string subject, int quantity) => Ledger.Post(c, $"checkout:{row.Id}",
            Line.System("provider", -row.AmountKobo),
            Line.Artist(row.ArtistId!.Value, source, subject, quantity, row.AmountKobo, row.CutKobo),
            Line.System("platform", row.CutKobo));
    });

    /// <summary>Gives back tickets held by checkouts nobody paid for.</summary>
    public static Task<int> ExpireOld(Db db) => db.Write(c => c.ExecuteAsync(
        """
        with gone as (
          update checkouts set status = 'expired'
          where id in (select id from checkouts where status = 'pending' and expires_at < now() for update skip locked)
          returning tier_id, quantity),
        freed as (select tier_id, sum(quantity) as quantity from gone where tier_id is not null group by tier_id)
        update ticket_tiers t set held = held - freed.quantity from freed where t.id = freed.tier_id
        """));

    private static async Task<Row> Own(Db db, Guid id, Guid userId) =>
        await db.Read(c => c.QuerySingleOrDefaultAsync<Row>("select * from checkouts where id = @id and user_id = @userId", new { id, userId })) ?? throw ApiException.NotFound("checkout");

    private static async Task<Row> Draft(NpgsqlConnection c, CheckoutRequest body, Guid userId, Pricing pricing)
    {
        var id = Guid.CreateVersion7();
        var expires = DateTime.UtcNow + Lifetime;
        switch (body.Kind)
        {
            case "premium":
                return new Row { Id = id, UserId = userId, Kind = "premium", Description = "SoundHome Premium, 1 month", AmountKobo = pricing.PremiumMonthlyKobo, ExpiresAt = expires };

            case "fanSubscription":
                var artist = await c.QuerySingleOrDefaultAsync<(Guid UserId, string Name)?>("select user_id, name from artists where id = @ArtistId", body) ?? throw ApiException.NotFound("artist");
                NotOwn(artist.UserId);
                var price = pricing.FanSubscriptionMonthlyKobo;
                return new Row { Id = id, UserId = userId, Kind = "fanSubscription", ArtistId = body.ArtistId, Description = $"{artist.Name}, 1 month", AmountKobo = price, CutKobo = Pricing.Cut(price, pricing.FanSubscriptionCutPercent), ExpiresAt = expires };

            default:
                Check.That(body.Quantity is >= 1 and <= 10, "Buy 1 to 10 tickets at a time.");
                var tier = await c.QuerySingleOrDefaultAsync<TierRow>(
                    """
                    select t.price_kobo, t.name as tier, s.name as show, s.artist_id, s.starts_at <= now() as started, a.user_id
                    from ticket_tiers t join shows s on s.id = t.show_id join artists a on a.id = s.artist_id
                    where t.id = @TierId and s.id = @ShowId
                    """, body) ?? throw ApiException.NotFound("ticket");
                NotOwn(tier.UserId);
                if (tier.Started) throw ApiException.Conflict("show_started", "This show has already started.");
                var total = tier.PriceKobo * body.Quantity.Value;
                return new Row
                {
                    Id = id, UserId = userId, Kind = "tickets", ArtistId = tier.ArtistId, ShowId = body.ShowId, TierId = body.TierId, Quantity = body.Quantity,
                    Description = $"{tier.Show}, {body.Quantity} × {tier.Tier}", AmountKobo = total, CutKobo = Pricing.Cut(total, pricing.TicketCutPercent), ExpiresAt = expires,
                };
        }

        void NotOwn(Guid owner)
        {
            if (owner == userId) throw ApiException.Conflict("own_artist", "You cannot buy from your own artist account.");
        }
    }

    private sealed record TierRow(long PriceKobo, string Tier, string Show, Guid ArtistId, bool Started, Guid UserId);

    // No 0/O or 1/I, because people read these out at the door.
    private static string TicketCode() => "SH-" + RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZ23456789", 10);
}
