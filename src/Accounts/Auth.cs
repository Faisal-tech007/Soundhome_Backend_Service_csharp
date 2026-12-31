using System.Net.Mail;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Dapper;
using Microsoft.AspNetCore.Identity;
using Npgsql;

namespace SoundHome.Accounts;

public sealed record SignupRequest(string? Email, string? Password, string? DisplayName);
public sealed record LoginRequest(string? Email, string? Password);
public sealed record RefreshRequest(string? RefreshToken);
public sealed record ArtistInput(string? Name, string? Handle, string? City, string? Bio);
public sealed record ArtistPatch(string? Name, string? City, string? Bio);

public sealed record ArtistAccount(Guid Id, string Name, string Handle, string City, string Bio);
public sealed record Premium(bool Active, DateTime? ExpiresAt);
public sealed record User(Guid Id, string Email, string DisplayName, Premium Premium, ArtistAccount? Artist);
public sealed record Session(string AccessToken, int ExpiresIn, string RefreshToken, User User);

public static partial class Auth
{
    private static readonly PasswordHasher<string> Hasher = new();
    // Checked when the email is unknown, so that response time does not reveal which emails have accounts.
    private static readonly string DummyHash = Hasher.HashPassword("", "no such user");

    // Per email rather than per address, because many phones share one address on Nigerian mobile networks.
    private static readonly PartitionedRateLimiter<string> LoginLimit = PartitionedRateLimiter.Create<string, string>(email =>
        RateLimitPartition.GetFixedWindowLimiter(email, _ => new() { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z0-9_]{3,30}$")]
    private static partial System.Text.RegularExpressions.Regex HandlePattern();

    public static void Map(WebApplication app)
    {
        app.MapGet("/.well-known/jwks.json", (Tokens tokens) => tokens.Jwks());

        var auth = app.MapGroup("/v1/auth").RequireRateLimiting("auth");

        auth.MapPost("/signup", async (SignupRequest body, Db db, Tokens tokens) =>
        {
            var email = Email(body.Email);
            var name = Check.Text(body.DisplayName, "Name", 60);
            Check.That(body.Password is { Length: >= 8 and <= 200 }, "Use a password of at least 8 characters.");
            var id = Guid.CreateVersion7();
            var hash = Hasher.HashPassword("", body.Password);
            var session = await db.Write(async c =>
            {
                var added = await c.ExecuteAsync(
                    "insert into users (id, email, password_hash, display_name) values (@id, @email, @hash, @name) on conflict (email) do nothing",
                    new { id, email, hash, name });
                if (added == 0) throw ApiException.Conflict("email_taken", "That email already has an account. Sign in instead.");
                await Outbox.Add(c, "user.upserted", new { userId = id, displayName = name });
                return await Start(c, tokens, id, Guid.CreateVersion7());
            });
            return Results.Json(session, statusCode: 201);
        });

        auth.MapPost("/login", async (LoginRequest body, Db db, Tokens tokens) =>
        {
            var email = (body.Email ?? "").Trim().ToLowerInvariant();
            using var lease = LoginLimit.AttemptAcquire(email);
            if (!lease.IsAcquired) throw new ApiException(429, "too_many_attempts", "Too many attempts. Wait a minute and try again.");
            return await db.Write(async c =>
            {
                var found = await c.QuerySingleOrDefaultAsync<(Guid Id, string Hash)>("select id, password_hash from users where email = @email", new { email });
                var result = Hasher.VerifyHashedPassword("", found.Hash ?? DummyHash, body.Password ?? "");
                if (found.Hash is null || result == PasswordVerificationResult.Failed)
                    throw new ApiException(401, "wrong_credentials", "That email and password do not match.");
                return await Start(c, tokens, found.Id, Guid.CreateVersion7());
            });
        });

        auth.MapPost("/refresh", async (RefreshRequest body, Db db, Tokens tokens) =>
        {
            var hash = Tokens.Hash(body.RefreshToken ?? "");
            var session = await db.Write(async c =>
            {
                var token = await c.QuerySingleOrDefaultAsync<RefreshRow>(
                    """
                    select user_id, family, expires_at > now() and revoked_at is null as live,
                           used_at is not null and used_at < now() - interval '1 minute' as reused
                    from refresh_tokens where token_hash = @hash for update
                    """, new { hash });
                if (token is null || !token.Live) return null;
                if (token.Reused)
                {
                    // An old token coming back means someone copied it. End every session that grew from it.
                    await c.ExecuteAsync("update refresh_tokens set revoked_at = now() where family = @Family and revoked_at is null", token);
                    return null;
                }
                await c.ExecuteAsync("update refresh_tokens set used_at = coalesce(used_at, now()) where token_hash = @hash", new { hash });
                return await Start(c, tokens, token.UserId, token.Family);
            });
            return session ?? throw new ApiException(401, "session_ended", "Sign in again.");
        });

        auth.MapPost("/logout", async (RefreshRequest body, Db db) =>
        {
            await db.Write(c => c.ExecuteAsync(
                "update refresh_tokens set revoked_at = now() where revoked_at is null and family = (select family from refresh_tokens where token_hash = @hash)",
                new { hash = Tokens.Hash(body.RefreshToken ?? "") }));
            return Results.NoContent();
        });

        var v1 = app.MapGroup("/v1").RequireAuthorization();

        v1.MapGet("/me", (ClaimsPrincipal caller, Db db) => db.Read(c => Load(c, caller.UserId())));

        v1.MapPost("/artists", async (ArtistInput body, ClaimsPrincipal caller, Db db, Tokens tokens) =>
        {
            var artist = new ArtistAccount(Guid.CreateVersion7(), Check.Text(body.Name, "Name", 60), (body.Handle ?? "").Trim().ToLowerInvariant(),
                Check.Text(body.City, "City", 60, 0), Check.Text(body.Bio, "Bio", 300, 0));
            Check.That(HandlePattern().IsMatch(artist.Handle), "A handle is 3 to 30 letters, numbers or underscores.");
            var userId = caller.UserId();
            var user = await db.Write(async c =>
            {
                try
                {
                    await c.ExecuteAsync("insert into artists (id, user_id, handle, name, city, bio) values (@Id, @userId, @Handle, @Name, @City, @Bio)",
                        new { artist.Id, userId, artist.Handle, artist.Name, artist.City, artist.Bio });
                }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
                {
                    throw e.ConstraintName == "artists_handle_key"
                        ? ApiException.Conflict("handle_taken", "Someone already uses that handle.")
                        : ApiException.Conflict("already_artist", "You already have an artist account.");
                }
                await c.ExecuteAsync("insert into ledger_accounts (kind, artist_id) values ('artist', @Id)", artist);
                await Publish(c, artist, userId);
                return await Load(c, userId);
            });
            return Results.Json(new { artist, accessToken = tokens.Access(userId, user.DisplayName, artist.Id), expiresIn = Tokens.AccessSeconds }, statusCode: 201);
        });

        v1.MapPatch("/artists/me", (ArtistPatch body, ClaimsPrincipal caller, Db db) =>
        {
            var id = caller.ArtistId();
            var name = body.Name is null ? null : Check.Text(body.Name, "Name", 60);
            var city = body.City is null ? null : Check.Text(body.City, "City", 60, 0);
            var bio = body.Bio is null ? null : Check.Text(body.Bio, "Bio", 300, 0);
            return db.Write(async c =>
            {
                var artist = await c.QuerySingleAsync<ArtistAccount>(
                    "update artists set name = coalesce(@name, name), city = coalesce(@city, city), bio = coalesce(@bio, bio) where id = @id returning id, name, handle, city, bio",
                    new { id, name, city, bio });
                await Publish(c, artist, caller.UserId());
                return artist;
            });
        });
    }

    private sealed record RefreshRow(Guid UserId, Guid Family, bool Live, bool Reused);

    private static Task Publish(NpgsqlConnection c, ArtistAccount a, Guid userId) =>
        Outbox.Add(c, "artist.upserted", new { artistId = a.Id, userId, a.Handle, a.Name, a.City, a.Bio });

    private static string Email(string? value)
    {
        var email = (value ?? "").Trim().ToLowerInvariant();
        Check.That(email.Length <= 254 && MailAddress.TryCreate(email, out var parsed) && parsed.Address == email && parsed.Host.Contains('.'), "That does not look like an email address.");
        return email;
    }

    private static async Task<Session> Start(NpgsqlConnection c, Tokens tokens, Guid userId, Guid family)
    {
        var refresh = Tokens.NewRefresh();
        await c.ExecuteAsync("insert into refresh_tokens (token_hash, family, user_id, expires_at) values (@hash, @family, @userId, @expires)",
            new { hash = Tokens.Hash(refresh), family, userId, expires = DateTime.UtcNow + Tokens.RefreshLifetime });
        var user = await Load(c, userId);
        return new Session(tokens.Access(user.Id, user.DisplayName, user.Artist?.Id), Tokens.AccessSeconds, refresh, user);
    }

    private static async Task<User> Load(NpgsqlConnection c, Guid id)
    {
        var u = await c.QuerySingleOrDefaultAsync<(string Email, string DisplayName, DateTime? PremiumUntil)?>("select email, display_name, premium_until from users where id = @id", new { id })
            ?? throw new ApiException(401, "unauthorized", "Sign in again.");
        var artist = await c.QuerySingleOrDefaultAsync<ArtistAccount>("select id, name, handle, city, bio from artists where user_id = @id", new { id });
        var active = u.PremiumUntil > DateTime.UtcNow;
        return new User(id, u.Email, u.DisplayName, new Premium(active, active ? u.PremiumUntil : null), artist);
    }
}
