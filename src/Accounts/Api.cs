using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Text;

namespace SoundHome.Accounts;

/// <summary>An error the caller should see. <c>Code</c> is part of the API; the message can be shown to a person.</summary>
public sealed class ApiException(int status, string code, string message) : Exception(message)
{
    public int Status => status;
    public string Code => code;

    public static ApiException NotFound(string what) => new(404, "not_found", $"That {what} does not exist.");
    public static ApiException Invalid(string message) => new(422, "invalid", message);
    public static ApiException Conflict(string code, string message) => new(409, code, message);
}

public static class Check
{
    public static string Text(string? value, string name, int max, int min = 1)
    {
        var text = value?.Trim() ?? "";
        if (text.Length < min || text.Length > max) throw ApiException.Invalid($"{name} must be {min} to {max} characters.");
        return text;
    }

    public static void That([DoesNotReturnIf(false)] bool ok, string message)
    {
        if (!ok) throw ApiException.Invalid(message);
    }

    public static string IdempotencyKey(HttpRequest request)
    {
        var key = request.Headers["Idempotency-Key"].ToString();
        That(key.Length is >= 8 and <= 100, "Send an Idempotency-Key header of 8 to 100 characters.");
        return key;
    }
}

public static class Caller
{
    public static Guid UserId(this ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue("sub")!);

    public static Guid ArtistId(this ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue("artist"), out var id) ? id : throw new ApiException(403, "artist_only", "Open an artist account first.");
}

/// <summary>Opaque list position, so the app never depends on what is inside.</summary>
public static class Cursor
{
    public static string Encode(string position) => Convert.ToBase64String(Encoding.UTF8.GetBytes(position)).Replace('+', '-').Replace('/', '_');

    public static string? Decode(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor)) return null;
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(cursor.Replace('-', '+').Replace('_', '/'))); }
        catch (FormatException) { throw ApiException.Invalid("That cursor is not valid."); }
    }
}
