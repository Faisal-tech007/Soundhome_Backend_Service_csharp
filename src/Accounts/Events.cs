using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;

namespace SoundHome.Accounts;

public sealed record EventEnvelope(Guid Id, string Type, DateTime OccurredAt, JsonElement Data);

public static class Outbox
{
    /// <summary>Queues an event in the same transaction as the change it describes, so neither can happen without the other.</summary>
    public static Task Add(NpgsqlConnection c, string type, object data) =>
        c.ExecuteAsync("insert into outbox (type, data) values (@type, @json::jsonb)", new { type, json = JsonSerializer.Serialize(data, JsonSerializerOptions.Web) });

    private sealed record Row(long Seq, Guid Id, string Type, string Data, DateTime OccurredAt);

    /// <summary>Delivers waiting events in order and stops at the first failure, so the receiver never sees them out of order.</summary>
    public static Task Deliver(Db db, HttpClient music) => db.Read(async c =>
    {
        // One instance delivers at a time. The lock ends with the connection's use here.
        if (!await c.QuerySingleAsync<bool>("select pg_try_advisory_lock(7002)")) return false;
        try
        {
            while (true)
            {
                var rows = (await c.QueryAsync<Row>("select seq, id, type, data::text as data, occurred_at from outbox where delivered_at is null order by seq limit 100")).ToList();
                foreach (var row in rows)
                {
                    using var response = await music.PostAsJsonAsync("/internal/events", new EventEnvelope(row.Id, row.Type, row.OccurredAt, JsonElement.Parse(row.Data)));
                    response.EnsureSuccessStatusCode();
                    await c.ExecuteAsync("update outbox set delivered_at = now() where seq = @Seq", row);
                }
                if (rows.Count < 100) return true;
            }
        }
        finally { await c.ExecuteAsync("select pg_advisory_unlock(7002)"); }
    });
}

public static class Inbox
{
    private sealed record SharePart(Guid ArtistId, int Percent);
    private sealed record SongPublished(Guid SongId, Guid ArtistId, string Title, List<SharePart> Shares);
    private sealed record PosterChanged(Guid ShowId, string Url);
    private sealed record PlayCounted(Guid PlayId, Guid SongId, bool Premium);

    public static void Map(WebApplication app, string serviceKey)
    {
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(serviceKey));
        app.MapPost("/internal/events", async (EventEnvelope e, HttpRequest request, Db db, Pricing pricing) =>
        {
            var given = SHA256.HashData(Encoding.UTF8.GetBytes(request.Headers["X-Service-Key"].ToString()));
            if (!CryptographicOperations.FixedTimeEquals(given, expected)) throw new ApiException(401, "unauthorized", "Wrong service key.");
            await db.Write(async c =>
            {
                if (await c.ExecuteAsync("insert into inbox (event_id) values (@Id) on conflict do nothing", new { e.Id }) == 0) return;
                switch (e.Type)
                {
                    case "song.published":
                        var song = e.Data.Deserialize<SongPublished>(JsonSerializerOptions.Web)!;
                        if (song.Shares.Sum(s => s.Percent) > 99) throw ApiException.Invalid("Shares leave nothing for the owner.");
                        await c.ExecuteAsync("insert into songs (id, artist_id, title) values (@SongId, @ArtistId, @Title)", song);
                        foreach (var share in song.Shares)
                            await c.ExecuteAsync("insert into song_shares (song_id, artist_id, percent) values (@SongId, @ArtistId, @Percent)", new { song.SongId, share.ArtistId, share.Percent });
                        break;
                    case "play.counted":
                        var play = e.Data.Deserialize<PlayCounted>(JsonSerializerOptions.Web)!;
                        await c.ExecuteAsync("insert into plays (id, song_id, premium, gross_kobo, counted_at) values (@PlayId, @SongId, @Premium, @gross, @OccurredAt) on conflict (id) do nothing",
                            new { play.PlayId, play.SongId, play.Premium, gross = play.Premium ? pricing.PremiumPlayKobo : pricing.AdPlayKobo, e.OccurredAt });
                        break;
                    case "show.posterChanged":
                        await c.ExecuteAsync("update shows set poster_url = @Url where id = @ShowId", e.Data.Deserialize<PosterChanged>(JsonSerializerOptions.Web)!);
                        break;
                }
            });
            return Results.NoContent();
        });
    }
}
