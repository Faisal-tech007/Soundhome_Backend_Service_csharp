using Dapper;
using SoundHome.Accounts;

namespace Accounts.Tests;

public sealed class AuthTests(TestApp app) : IClassFixture<TestApp>
{
    [Fact]
    public async Task Sign_up_then_sign_in()
    {
        var person = new Person(app.CreateClient());
        await person.Post("/v1/auth/signup", new { email = "Dami@Example.com", password = "long enough", displayName = "Dami" }, 201);
        Assert.Equal("email_taken", (await person.Post("/v1/auth/signup", new { email = "dami@example.com", password = "long enough", displayName = "Dami" }, 409)).Code());
        Assert.Equal("wrong_credentials", (await person.Post("/v1/auth/login", new { email = "dami@example.com", password = "not this one" }, 401)).Code());
        var session = await person.Post("/v1/auth/login", new { email = "DAMI@example.com", password = "long enough" }, 200);
        person.Use(session.Text("accessToken"));
        Assert.Equal("dami@example.com", (await person.Get("/v1/me")).Text("email"));
    }

    [Theory]
    [InlineData("not-an-email", "long enough")]
    [InlineData("short@example.com", "short")]
    public async Task Bad_sign_ups_are_refused(string email, string password) =>
        Assert.Equal("invalid", (await new Person(app.CreateClient()).Post("/v1/auth/signup", new { email, password, displayName = "X" }, 422)).Code());

    [Fact]
    public async Task A_refresh_token_can_be_retried_briefly_but_an_old_one_ends_the_session()
    {
        var person = new Person(app.CreateClient());
        var first = (await person.Post("/v1/auth/signup", new { email = "ife@example.com", password = "long enough", displayName = "Ife" })).Text("refreshToken");
        await person.Post("/v1/auth/refresh", new { refreshToken = first }, 200);
        var latest = (await person.Post("/v1/auth/refresh", new { refreshToken = first }, 200)).Text("refreshToken"); // the first reply was lost on the way

        await app.Db.Write(c => c.ExecuteAsync("update refresh_tokens set used_at = now() - interval '2 minutes' where used_at is not null"));
        Assert.Equal("session_ended", (await person.Post("/v1/auth/refresh", new { refreshToken = first }, 401)).Code());
        await person.Post("/v1/auth/refresh", new { refreshToken = latest }, 401);
    }

    [Fact]
    public async Task Signing_out_ends_the_session()
    {
        var person = new Person(app.CreateClient());
        var refreshToken = (await person.Post("/v1/auth/signup", new { email = "seyi@example.com", password = "long enough", displayName = "Seyi" })).Text("refreshToken");
        await person.Post("/v1/auth/logout", new { refreshToken }, 204);
        await person.Post("/v1/auth/refresh", new { refreshToken }, 401);
    }

    [Fact]
    public async Task Artist_pages_need_an_artist_account_and_everything_private_needs_sign_in()
    {
        Assert.Equal("artist_only", (await (await app.Fan()).Get("/v1/earnings/summary", 403)).Code());
        Assert.Equal("unauthorized", (await new Person(app.CreateClient()).Get("/v1/me", 401)).Code());
    }
}
