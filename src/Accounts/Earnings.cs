using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Dapper;

namespace SoundHome.Accounts;

public sealed record PayoutAccountInput(string? BankCode, string? BankName, string? AccountNumber, string? AccountName);
public sealed record WithdrawalInput(long AmountKobo);
public sealed record PayoutAccount(string BankName, string AccountEnding, string AccountName);
public sealed record Withdrawal(Guid Id, long AmountKobo, string Status, string BankName, string AccountEnding, DateTime CreatedAt);
public sealed record SourceTotal(string Source, long GrossKobo, long CutKobo, long NetKobo);

public static partial class Earnings
{
    private const int PageSize = 30;
    private const string WithdrawalColumns = "id, amount_kobo, status, bank_name, right(account_number, 4) as account_ending, created_at";
    private static readonly string[] Sources = ["playsPremium", "playsAds", "fanSubscription", "tickets", "promotion", "withdrawal"];

    [GeneratedRegex(@"^\d{3,6}$")] private static partial Regex BankCode();
    [GeneratedRegex(@"^\d{10}$")] private static partial Regex AccountNumber();

    private sealed record EntryRow(Guid Id, string Source, string Subject, long? Quantity, DateTime OccurredAt, long GrossKobo, long CutKobo, long NetKobo, long LastSeq);

    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/earnings/summary", (string? month, ClaimsPrincipal caller, Db db) =>
        {
            var artistId = caller.ArtistId();
            // Lagos is UTC+1 all year.
            month ??= DateTime.UtcNow.AddHours(1).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            Check.That(DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first) && first.Year is > 2000 and < 9000, "month looks like 2027-01.");
            return db.Read(async c =>
            {
                var available = await c.QuerySingleAsync<long>("select balance_kobo from ledger_accounts where artist_id = @artistId", new { artistId });
                var bySource = (await c.QueryAsync<SourceTotal>(
                    """
                    select e.source, sum(e.gross_kobo)::bigint as gross_kobo, sum(e.cut_kobo)::bigint as cut_kobo, sum(e.amount_kobo)::bigint as net_kobo
                    from ledger_entries e join ledger_accounts a on a.id = e.account_id
                    where a.artist_id = @artistId and e.occurred_at >= @first::timestamp at time zone 'Africa/Lagos' and e.occurred_at < (@first::timestamp + interval '1 month') at time zone 'Africa/Lagos'
                    group by e.source order by e.source
                    """, new { artistId, first = first.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) })).ToList();
                return new { availableKobo = available, month, earnedKobo = bySource.Where(s => s.Source is not ("promotion" or "withdrawal")).Sum(s => s.NetKobo), bySource };
            });
        });

        // Plays settle every few minutes, so the statement shows them as one line per song and day.
        v1.MapGet("/earnings/entries", (string? source, string? cursor, ClaimsPrincipal caller, Db db) =>
        {
            var artistId = caller.ArtistId();
            Check.That(source is null || Sources.Contains(source), "Unknown source.");
            long before = long.MaxValue;
            Check.That(Cursor.Decode(cursor) is not { } position || long.TryParse(position, out before), "That cursor is not valid.");
            return db.Read(async c =>
            {
                var rows = (await c.QueryAsync<EntryRow>(
                    """
                    select (array_agg(e.id order by e.seq))[1] as id, e.source, e.subject, sum(e.quantity) as quantity, max(e.occurred_at) as occurred_at,
                           sum(e.gross_kobo)::bigint as gross_kobo, sum(e.cut_kobo)::bigint as cut_kobo, sum(e.amount_kobo)::bigint as net_kobo, max(e.seq) as last_seq
                    from ledger_entries e join ledger_accounts a on a.id = e.account_id
                    where a.artist_id = @artistId and (@source::text is null or e.source = @source)
                    group by e.source, e.subject,
                      case when e.source in ('playsPremium', 'playsAds') then (e.occurred_at at time zone 'Africa/Lagos')::date::text else e.id::text end
                    having max(e.seq) < @before order by last_seq desc limit @limit
                    """, new { artistId, source, before, limit = PageSize + 1 })).ToList();
                var page = rows.Take(PageSize).ToList();
                return new
                {
                    items = page.Select(r => new { r.Id, r.Source, label = Label(r), r.OccurredAt, r.GrossKobo, r.CutKobo, r.NetKobo }),
                    nextCursor = rows.Count > PageSize ? Cursor.Encode(page[^1].LastSeq.ToString(CultureInfo.InvariantCulture)) : null,
                };
            });
        });

        v1.MapGet("/payout-account", async (ClaimsPrincipal caller, Db db) =>
        {
            var artistId = caller.ArtistId();
            return await db.Read(c => c.QuerySingleOrDefaultAsync<PayoutAccount>(
                "select bank_name, right(account_number, 4) as account_ending, account_name from payout_accounts where artist_id = @artistId", new { artistId })) ?? throw ApiException.NotFound("bank account");
        });

        v1.MapPut("/payout-account", (PayoutAccountInput body, ClaimsPrincipal caller, Db db) =>
        {
            var artistId = caller.ArtistId();
            Check.That(BankCode().IsMatch(body.BankCode ?? ""), "Choose a bank.");
            Check.That(AccountNumber().IsMatch(body.AccountNumber ?? ""), "An account number has 10 digits.");
            var bankName = Check.Text(body.BankName, "Bank", 80);
            var accountName = Check.Text(body.AccountName, "Account name", 100);
            return db.Write(c => c.QuerySingleAsync<PayoutAccount>(
                """
                insert into payout_accounts (artist_id, bank_code, bank_name, account_number, account_name) values (@artistId, @BankCode, @bankName, @AccountNumber, @accountName)
                on conflict (artist_id) do update set bank_code = excluded.bank_code, bank_name = excluded.bank_name, account_number = excluded.account_number, account_name = excluded.account_name, updated_at = now()
                returning bank_name, right(account_number, 4) as account_ending, account_name
                """, new { artistId, body.BankCode, bankName, body.AccountNumber, accountName }));
        });

        v1.MapGet("/withdrawals", (ClaimsPrincipal caller, Db db) =>
        {
            var artistId = caller.ArtistId();
            return db.Read(async c => new { items = await c.QueryAsync<Withdrawal>($"select {WithdrawalColumns} from withdrawals where artist_id = @artistId order by created_at desc limit 100", new { artistId }) });
        });

        v1.MapPost("/withdrawals", async (WithdrawalInput body, HttpRequest request, ClaimsPrincipal caller, Db db, Pricing pricing) =>
        {
            var artistId = caller.ArtistId();
            var key = Check.IdempotencyKey(request);
            Check.That(body.AmountKobo >= pricing.MinWithdrawalKobo, $"The smallest withdrawal is ₦{pricing.MinWithdrawalKobo / 100:N0}.");
            var withdrawal = await db.Write(async c =>
            {
                await Ledger.RequireBalance(c, artistId, 0); // Taken first, so that a retry waits for the first attempt.
                var earlier = await c.QuerySingleOrDefaultAsync<Withdrawal>($"select {WithdrawalColumns} from withdrawals where artist_id = @artistId and idempotency_key = @key", new { artistId, key });
                if (earlier is not null)
                {
                    Check.That(earlier.AmountKobo == body.AmountKobo, "That Idempotency-Key was used for a different withdrawal.");
                    return earlier;
                }
                await Ledger.RequireBalance(c, artistId, body.AmountKobo);
                // The bank details are copied, so changing them later cannot redirect a payout on its way.
                var made = await c.QuerySingleOrDefaultAsync<Withdrawal>(
                    $"""
                    insert into withdrawals (id, artist_id, idempotency_key, amount_kobo, bank_code, bank_name, account_number, account_name)
                    select @id, artist_id, @key, @AmountKobo, bank_code, bank_name, account_number, account_name from payout_accounts where artist_id = @artistId
                    returning {WithdrawalColumns}
                    """, new { id = Guid.CreateVersion7(), artistId, key, body.AmountKobo }) ?? throw ApiException.Conflict("no_payout_account", "Add your bank account first.");
                await Ledger.Post(c, $"withdrawal:{made.Id}",
                    Line.Artist(artistId, "withdrawal", $"To {made.BankName} ending {made.AccountEnding}", null, -made.AmountKobo, 0), Line.System("payoutsPending", made.AmountKobo));
                return made;
            });
            return Results.Json(withdrawal, statusCode: 201);
        });
    }

    private sealed record PayoutRow(Guid Id, Guid ArtistId, long AmountKobo, string BankCode, string BankName, string AccountNumber, string AccountName);

    /// <summary>Sends waiting withdrawals to the provider and records how each ended. A failed one returns to the artist's balance.</summary>
    public static async Task SendPayouts(Db db, IPaymentProvider provider)
    {
        var waiting = await db.Read(c => c.QueryAsync<PayoutRow>(
            "select id, artist_id, amount_kobo, bank_code, bank_name, account_number, account_name from withdrawals where status = 'processing' order by created_at limit 50"));
        foreach (var w in waiting)
        {
            var result = await provider.SendPayout(w.Id, w.AmountKobo, w.BankCode, w.AccountNumber, w.AccountName);
            if (result == PayoutResult.StillProcessing) continue;
            await db.Write(async c =>
            {
                var changed = await c.ExecuteAsync("update withdrawals set status = @status, finished_at = now() where id = @Id and status = 'processing'",
                    new { status = result == PayoutResult.Paid ? "paid" : "failed", w.Id });
                if (changed == 0) return;
                await Ledger.Post(c, $"withdrawal:{w.Id}:finished", Line.System("payoutsPending", -w.AmountKobo),
                    result == PayoutResult.Paid
                        ? Line.System("provider", w.AmountKobo)
                        : Line.Artist(w.ArtistId, "withdrawal", $"Returned, {w.BankName} did not accept it", null, w.AmountKobo, 0));
            });
        }
    }

    private static string Label(EntryRow r) => r.Source switch
    {
        "playsPremium" or "playsAds" => $"{r.Subject}, {r.Quantity:N0} {(r.Quantity == 1 ? "play" : "plays")}",
        "tickets" => $"{r.Subject}, {r.Quantity} {(r.Quantity == 1 ? "ticket" : "tickets")}",
        "promotion" => $"Promoted {r.Subject}",
        _ => r.Subject,
    };
}
