using System.Globalization;
using System.Security.Claims;
using Dapper;
using Npgsql;

namespace SoundHome.Accounts;

public sealed record TierInput(string? Name, long PriceKobo, int Capacity);
public sealed record ShowInput(string? Name, string? Venue, string? City, DateTimeOffset StartsAt, List<TierInput>? Tiers);
public sealed record PromotionInput(long BudgetKobo);

public sealed record ArtistRef(Guid Id, string Name, string Handle);
public sealed record Tier(Guid Id, string Name, long PriceKobo, int Remaining);
public record Show(Guid Id, ArtistRef Artist, string Name, string Venue, string City, DateTime StartsAt, string? PosterUrl, long FromPriceKobo, int Remaining, List<Tier> Tiers);
public sealed record ArtistShow(Guid Id, ArtistRef Artist, string Name, string Venue, string City, DateTime StartsAt, string? PosterUrl, long FromPriceKobo, int Remaining, List<Tier> Tiers, int Sold, int Capacity, long PromotedKobo)
    : Show(Id, Artist, Name, Venue, City, StartsAt, PosterUrl, FromPriceKobo, Remaining, Tiers);
public sealed record Promotion(Guid Id, Guid ShowId, long BudgetKobo, int Views);

public static class Shows
{
    private const int PageSize = 20;

    private sealed record ShowRow(Guid Id, string Name, string Venue, string City, DateTime StartsAt, string? PosterUrl, Guid ArtistId, string ArtistName, string ArtistHandle, long PromotedKobo);
    private sealed record TierRow(Guid Id, Guid ShowId, string Name, long PriceKobo, int Capacity, int Sold, int Held);

    public static void Map(WebApplication app, RouteGroupBuilder v1)
    {
        app.MapGet("/v1/shows", async (Guid? artistId, string? city, string? cursor, Db db) =>
        {
            var after = Position(cursor);
            var found = await db.Read(c => Load(c,
                """
                s.starts_at > now() and (@artistId::uuid is null or s.artist_id = @artistId) and (@city::text is null or lower(s.city) = lower(@city))
                and (@at::timestamptz is null or (s.starts_at, s.id) > (@at, @id)) order by s.starts_at, s.id limit @limit
                """, new { artistId, city, at = after?.At, id = after?.Id, limit = PageSize + 1 }));
            var items = found.Take(PageSize).Select(Public).ToList();
            var next = found.Count > PageSize ? Cursor.Encode($"{items[^1].StartsAt:O}|{items[^1].Id}") : null;
            return new { items, nextCursor = next };
        });

        app.MapGet("/v1/shows/{id:guid}", (Guid id, Db db) => db.Read(c => One(c, id)));

        v1.MapGet("/me/shows", (ClaimsPrincipal caller, Db db) =>
        {
            var artistId = caller.ArtistId();
            return db.Read(async c => new { items = await Load(c, "s.artist_id = @artistId order by s.starts_at desc, s.id", new { artistId }) });
        });

        v1.MapPost("/shows", async (ShowInput body, ClaimsPrincipal caller, Db db) =>
        {
            var artistId = caller.ArtistId();
            var name = Check.Text(body.Name, "Name", 80);
            var venue = Check.Text(body.Venue, "Venue", 80);
            var city = Check.Text(body.City, "City", 60);
            var startsAt = body.StartsAt.UtcDateTime;
            Check.That(startsAt > DateTime.UtcNow, "Choose a date in the future.");
            Check.That(body.Tiers is { Count: >= 1 and <= 6 }, "Add 1 to 6 ticket types.");
            var tiers = body.Tiers.Select(t => (Id: Guid.CreateVersion7(), Name: Check.Text(t.Name, "Ticket name", 40), t.PriceKobo, t.Capacity)).ToList();
            Check.That(tiers.All(t => t.PriceKobo is >= 10_000 and <= 1_000_000_000), "A ticket costs from ₦100 to ₦10 million.");
            Check.That(tiers.All(t => t.Capacity is >= 1 and <= 100_000), "Sell 1 to 100,000 tickets of each type.");

            var id = Guid.CreateVersion7();
            var show = await db.Write(async c =>
            {
                await c.ExecuteAsync("insert into shows (id, artist_id, name, venue, city, starts_at) values (@id, @artistId, @name, @venue, @city, @startsAt)",
                    new { id, artistId, name, venue, city, startsAt });
                foreach (var (tier, position) in tiers.Select((t, i) => (t, i)))
                    await c.ExecuteAsync("insert into ticket_tiers (id, show_id, position, name, price_kobo, capacity) values (@Id, @id2, @position, @Name, @PriceKobo, @Capacity)",
                        new { tier.Id, id2 = id, position, tier.Name, tier.PriceKobo, tier.Capacity });
                await Outbox.Add(c, "show.created", new { showId = id, artistId, name, venue, city, startsAt, fromPriceKobo = tiers.Min(t => t.PriceKobo) });
                return await One(c, id);
            });
            return Results.Json(show, statusCode: 201);
        });

        v1.MapPost("/shows/{id:guid}/promotions", async (Guid id, PromotionInput body, HttpRequest request, ClaimsPrincipal caller, Db db, Pricing pricing) =>
        {
            var artistId = caller.ArtistId();
            var key = Check.IdempotencyKey(request);
            if (body.BudgetKobo < pricing.MinPromotionKobo)
                throw new ApiException(422, "budget_too_low", $"The smallest promotion is ₦{pricing.MinPromotionKobo / 100:N0}.");
            Check.That(body.BudgetKobo / pricing.AdViewKobo <= int.MaxValue, "That budget is too large.");
            var promotion = await db.Write(async c =>
            {
                await Ledger.RequireBalance(c, artistId, 0); // Taken first, so that a retry waits for the first attempt.
                var earlier = await c.QuerySingleOrDefaultAsync<Promotion>("select id, show_id, budget_kobo, views from promotions where artist_id = @artistId and idempotency_key = @key", new { artistId, key });
                if (earlier is not null)
                {
                    Check.That(earlier.ShowId == id && earlier.BudgetKobo == body.BudgetKobo, "That Idempotency-Key was used for a different promotion.");
                    return earlier;
                }
                var show = await c.QuerySingleOrDefaultAsync<(string Name, DateTime StartsAt)?>("select name, starts_at from shows where id = @id and artist_id = @artistId", new { id, artistId }) ?? throw ApiException.NotFound("show");
                if (show.StartsAt <= DateTime.UtcNow) throw ApiException.Conflict("show_started", "This show has already started.");
                await Ledger.RequireBalance(c, artistId, body.BudgetKobo);

                var made = new Promotion(Guid.CreateVersion7(), id, body.BudgetKobo, (int)(body.BudgetKobo / pricing.AdViewKobo));
                await c.ExecuteAsync("insert into promotions (id, artist_id, show_id, idempotency_key, budget_kobo, views) values (@Id, @artistId, @ShowId, @key, @BudgetKobo, @Views)",
                    new { made.Id, artistId, made.ShowId, key, made.BudgetKobo, made.Views });
                await Ledger.Post(c, $"promotion:{made.Id}",
                    Line.Artist(artistId, "promotion", show.Name, null, -body.BudgetKobo, 0), Line.System("playPool", body.BudgetKobo));
                await Outbox.Add(c, "promotion.started", new { promotionId = made.Id, made.ShowId, made.Views });
                return made;
            });
            return Results.Json(promotion, statusCode: 201);
        });

        v1.MapGet("/tickets", (ClaimsPrincipal caller, Db db) => db.Read(async c =>
        {
            var rows = await c.QueryAsync<TicketRow>(
                """
                select k.id, k.code, t.name as tier_name, k.price_kobo, k.purchased_at, s.id as show_id, s.name as show_name, s.venue, s.city, s.starts_at, s.poster_url, a.name as artist_name
                from tickets k join ticket_tiers t on t.id = k.tier_id join shows s on s.id = t.show_id join artists a on a.id = s.artist_id
                where k.user_id = @userId order by k.purchased_at desc, k.id
                """, new { userId = caller.UserId() });
            return new
            {
                items = rows.Select(r => new
                {
                    r.Id, r.Code, r.TierName, r.PriceKobo, r.PurchasedAt,
                    show = new { id = r.ShowId, name = r.ShowName, r.Venue, r.City, r.StartsAt, r.PosterUrl, r.ArtistName },
                }),
            };
        }));
    }

    private sealed record TicketRow(Guid Id, string Code, string TierName, long PriceKobo, DateTime PurchasedAt, Guid ShowId, string ShowName, string Venue, string City, DateTime StartsAt, string? PosterUrl, string ArtistName);

    private static async Task<Show> One(NpgsqlConnection c, Guid id) =>
        (await Load(c, "s.id = @id", new { id })).Select(Public).SingleOrDefault() ?? throw ApiException.NotFound("show");

    /// <summary>Drops the sales figures, which only the artist may see.</summary>
    private static Show Public(ArtistShow s) => new(s.Id, s.Artist, s.Name, s.Venue, s.City, s.StartsAt, s.PosterUrl, s.FromPriceKobo, s.Remaining, s.Tiers);

    private static async Task<List<ArtistShow>> Load(NpgsqlConnection c, string where, object args)
    {
        var shows = (await c.QueryAsync<ShowRow>(
            $"""
            select s.id, s.name, s.venue, s.city, s.starts_at, s.poster_url, a.id as artist_id, a.name as artist_name, a.handle as artist_handle,
                   (select coalesce(sum(p.budget_kobo), 0)::bigint from promotions p where p.show_id = s.id) as promoted_kobo
            from shows s join artists a on a.id = s.artist_id where {where}
            """, args)).ToList();
        var tiers = (await c.QueryAsync<TierRow>(
            "select id, show_id, name, price_kobo, capacity, sold, held from ticket_tiers where show_id = any(@ids) order by position", new { ids = shows.Select(s => s.Id).ToArray() })).ToLookup(t => t.ShowId);
        return shows.Select(s =>
        {
            var own = tiers[s.Id].ToList();
            var list = own.Select(t => new Tier(t.Id, t.Name, t.PriceKobo, t.Capacity - t.Sold - t.Held)).ToList();
            return new ArtistShow(s.Id, new ArtistRef(s.ArtistId, s.ArtistName, s.ArtistHandle), s.Name, s.Venue, s.City, s.StartsAt, s.PosterUrl,
                own.Min(t => t.PriceKobo), list.Sum(t => t.Remaining), list, own.Sum(t => t.Sold), own.Sum(t => t.Capacity), s.PromotedKobo);
        }).ToList();
    }

    private static (DateTime At, Guid Id)? Position(string? cursor)
    {
        if (Cursor.Decode(cursor) is not { } text) return null;
        var parts = text.Split('|');
        Check.That(parts.Length == 2 & DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            & Guid.TryParse(parts[^1], out var id) && at.Kind == DateTimeKind.Utc, "That cursor is not valid.");
        return (at, id);
    }
}
