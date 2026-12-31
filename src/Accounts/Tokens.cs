using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace SoundHome.Accounts;

/// <summary>Signs access tokens. Other services verify them with the public key from /.well-known/jwks.json.</summary>
public sealed class Tokens
{
    public const string Issuer = "soundhome";
    public const int AccessSeconds = 15 * 60;
    public static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(60);

    private readonly ECDsaSecurityKey key;

    public Tokens(IConfiguration config, IHostEnvironment environment)
    {
        var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = config["Jwt:PrivateKeyPem"];
        if (string.IsNullOrEmpty(pem))
        {
            if (!environment.IsDevelopment()) throw new InvalidOperationException("Set Jwt:PrivateKeyPem.");
            // Kept on disk so that a restart does not sign every developer out.
            var path = Path.Combine(environment.ContentRootPath, ".dev", "jwt.pem");
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, ecdsa.ExportPkcs8PrivateKeyPem());
            }
            pem = File.ReadAllText(path);
        }
        ecdsa.ImportFromPem(pem);
        key = new ECDsaSecurityKey(ecdsa);
        key.KeyId = Base64UrlEncoder.Encode(key.ComputeJwkThumbprint());
    }

    public TokenValidationParameters Validation => new()
    {
        ValidIssuer = Issuer,
        ValidAudience = Issuer,
        IssuerSigningKey = key,
        ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
        ClockSkew = TimeSpan.FromSeconds(30),
    };

    public string Access(Guid userId, string displayName, Guid? artistId)
    {
        var claims = new Dictionary<string, object> { ["sub"] = userId.ToString(), ["name"] = displayName };
        if (artistId is { } artist) claims["artist"] = artist.ToString();
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Issuer,
            Claims = claims,
            Expires = DateTime.UtcNow.AddSeconds(AccessSeconds),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.EcdsaSha256),
        });
    }

    public object Jwks()
    {
        var q = key.ECDsa.ExportParameters(false).Q;
        return new { keys = new[] { new { kty = "EC", crv = "P-256", use = "sig", alg = "ES256", kid = key.KeyId, x = Base64UrlEncoder.Encode(q.X), y = Base64UrlEncoder.Encode(q.Y) } } };
    }

    public static string NewRefresh() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
    public static byte[] Hash(string token) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
}
