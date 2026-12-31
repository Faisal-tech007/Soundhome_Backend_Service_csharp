using Dapper;
using Npgsql;

namespace SoundHome.Accounts;

/// <summary>One side of a transaction. Artist lines carry what the statement shows.</summary>
public sealed record Line(string Kind, Guid? ArtistId, long AmountKobo, string? Source = null, string? Subject = null, int? Quantity = null, long? GrossKobo = null, long? CutKobo = null)
{
    public static Line System(string kind, long amountKobo) => new(kind, null, amountKobo);

    public static Line Artist(Guid artistId, string source, string subject, int? quantity, long grossKobo, long cutKobo) =>
        new("artist", artistId, grossKobo - cutKobo, source, subject, quantity, grossKobo, cutKobo);
}

/// <summary>The only place that moves money. See the notes on accounts in Migrations/001_foundation.sql.</summary>
public static class Ledger
{
    /// <summary>
    /// Posts one balanced transaction inside the caller's database transaction. The reference is unique, so the same event cannot be posted twice.
    /// Artist accounts are always touched before shared ones, in ID order, so that two postings cannot deadlock.
    /// </summary>
    public static async Task Post(NpgsqlConnection c, string reference, params IEnumerable<Line> lines)
    {
        var ordered = lines.Where(l => l.AmountKobo != 0).OrderBy(l => l.ArtistId is null).ThenBy(l => l.ArtistId).ThenBy(l => l.Kind, StringComparer.Ordinal).ToList();
        if (ordered.Sum(l => l.AmountKobo) != 0) throw new InvalidOperationException($"Ledger transaction {reference} does not add up to zero.");
        if (ordered.Count == 0) return;
        var id = Guid.CreateVersion7();
        await c.ExecuteAsync("insert into ledger_transactions (id, reference) values (@id, @reference)", new { id, reference });
        foreach (var line in ordered)
        {
            var added = await c.ExecuteAsync(
                """
                insert into ledger_entries (transaction_id, account_id, amount_kobo, source, subject, quantity, gross_kobo, cut_kobo)
                select @id, a.id, @AmountKobo, @Source, @Subject, @Quantity, @GrossKobo, @CutKobo
                from ledger_accounts a where a.kind = @Kind and a.artist_id is not distinct from @ArtistId
                """, new { id, line.Kind, line.ArtistId, line.AmountKobo, line.Source, line.Subject, line.Quantity, line.GrossKobo, line.CutKobo });
            if (added != 1) throw new InvalidOperationException($"No ledger account for {line.Kind} {line.ArtistId}.");
        }
    }

    /// <summary>Locks the artist's account until the transaction ends, so two withdrawals cannot spend the same money.</summary>
    public static async Task RequireBalance(NpgsqlConnection c, Guid artistId, long amountKobo)
    {
        var balance = await c.QuerySingleAsync<long>("select balance_kobo from ledger_accounts where artist_id = @artistId for update", new { artistId });
        if (balance < amountKobo) throw ApiException.Conflict("balance_too_low", "Your balance is lower than that.");
    }

    /// <summary>
    /// Adds up counted plays that are not paid yet and credits the artists, one transaction per song and listener type.
    /// Collaborators get their percentage and the song's owner gets the rest, so no kobo is lost to rounding.
    /// </summary>
    public static async Task<int> SettlePlays(Db db, Pricing pricing)
    {
        var groups = await db.Read(c => c.QueryAsync<(Guid SongId, bool Premium)>("select distinct song_id, premium from plays where settled_by is null"));
        var settled = 0;
        foreach (var (songId, premium) in groups)
        {
            await db.Write(async c =>
            {
                var batch = Guid.CreateVersion7();
                var (count, gross) = await c.QuerySingleAsync<(int, long)>(
                    """
                    with done as (update plays set settled_by = @batch where song_id = @songId and premium = @premium and settled_by is null returning gross_kobo)
                    select count(*)::int, coalesce(sum(gross_kobo), 0)::bigint from done
                    """, new { batch, songId, premium });
                if (count == 0) return;
                var song = await c.QuerySingleAsync<(Guid ArtistId, string Title)>("select artist_id, title from songs where id = @songId", new { songId });
                var shares = await c.QueryAsync<(Guid ArtistId, int Percent)>("select artist_id, percent from song_shares where song_id = @songId", new { songId });

                var source = premium ? "playsPremium" : "playsAds";
                var lines = shares.Select(s => Credit(s.ArtistId, gross * s.Percent / 100)).ToList();
                lines.Add(Credit(song.ArtistId, gross - lines.Sum(l => l.GrossKobo!.Value)));
                lines.Add(Line.System("platform", lines.Sum(l => l.CutKobo!.Value)));
                lines.Add(Line.System("playPool", -gross));
                await Post(c, $"plays:{batch}", lines);
                settled += count;

                Line Credit(Guid artist, long share) => Line.Artist(artist, source, song.Title, count, share, Pricing.Cut(share, pricing.StreamCutPercent));
            });
        }
        return settled;
    }
}
