using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SoundHome.Accounts;

namespace Accounts.Tests;

/// <summary>The real service on a fresh PostgreSQL database. Background jobs are off, so tests run them when they choose.</summary>
public sealed class TestApp : WebApplicationFactory<Program>, IAsyncLifetime
{
    private const string ServiceKey = "test-service-key";
    private static readonly string DatabaseServer = Environment.GetEnvironmentVariable("TEST_DATABASE") ?? "Host=localhost;Port=5433;Username=soundhome;Password=soundhome";
    private readonly string name = $"accounts_test_{Guid.NewGuid():N}";

    public Db Db => Services.GetRequiredService<Db>();
    public Pricing Pricing => Services.GetRequiredService<Pricing>();
    public IPaymentProvider Payments => Services.GetRequiredService<IPaymentProvider>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Database", $"{DatabaseServer};Database={name}");
        builder.UseSetting("ServiceKey", ServiceKey);
        builder.UseSetting("Workers", "false");
    }

    public Task InitializeAsync() => Admin($"create database {name}");

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        await Admin($"drop database {name} with (force)");
    }

    private static async Task Admin(string sql)
    {
        await using var c = new NpgsqlConnection($"{DatabaseServer};Database=postgres;Pooling=false");
        await c.ExecuteAsync(sql);
    }

    public async Task<Person> Fan()
    {
        var person = new Person(CreateClient());
        var session = await person.Post("/v1/auth/signup", new { email = $"{Guid.NewGuid():N}@example.com", password = "long enough", displayName = "Test Fan" });
        person.Use(session.GetProperty("accessToken").GetString()!);
        return person;
    }

    public async Task<Person> Artist(string? artistName = null)
    {
        var person = await Fan();
        var made = await person.Post("/v1/artists", new { name = artistName ?? "Test Artist", handle = Guid.NewGuid().ToString("N")[..20] });
        person.ArtistId = made.GetProperty("artist").GetProperty("id").GetGuid();
        person.Use(made.GetProperty("accessToken").GetString()!);
        return person;
    }

    public async Task<JsonElement> Subscribe(Person fan, Person artist)
    {
        var checkout = await fan.Post("/v1/checkouts", new { kind = "fanSubscription", artistId = artist.ArtistId });
        return await fan.Post($"/v1/checkouts/{checkout.Id()}/sandbox-pay", null);
    }

    public async Task Event(string type, object data, Guid? id = null, string key = ServiceKey, HttpStatusCode expect = HttpStatusCode.NoContent)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/events") { Content = JsonContent.Create(new { id = id ?? Guid.NewGuid(), type, occurredAt = DateTime.UtcNow, data }) };
        request.Headers.Add("X-Service-Key", key);
        using var response = await CreateClient().SendAsync(request);
        Assert.Equal(expect, response.StatusCode);
    }

    public Task<long> Sql(string sql, object? args = null) => Db.Read(c => c.ExecuteScalarAsync<long>(sql, args));
}

public sealed class Person(HttpClient http)
{
    public Guid ArtistId { get; set; }

    public void Use(string token) => http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    public Task<JsonElement> Get(string path, int expect = 200) => Send(HttpMethod.Get, path, null, expect, null);
    public Task<JsonElement> Put(string path, object body, int expect = 200) => Send(HttpMethod.Put, path, body, expect, null);

    /// <summary>With no expected status, any success will do.</summary>
    public Task<JsonElement> Post(string path, object? body, int? expect = null, string? key = null) => Send(HttpMethod.Post, path, body, expect, key ?? Guid.NewGuid().ToString());

    public async Task<int> Status(string path, object? body, string? key = null)
    {
        using var response = await http.SendAsync(Request(HttpMethod.Post, path, body, key ?? Guid.NewGuid().ToString()));
        return (int)response.StatusCode;
    }

    public async Task<long> Balance() => (await Get("/v1/earnings/summary")).GetProperty("availableKobo").GetInt64();

    private async Task<JsonElement> Send(HttpMethod method, string path, object? body, int? expect, string? key)
    {
        using var response = await http.SendAsync(Request(method, path, body, key));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expect is null ? response.IsSuccessStatusCode : (int)response.StatusCode == expect, $"{method} {path} gave {(int)response.StatusCode}: {text}");
        return text == "" ? default : JsonElement.Parse(text);
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, object? body, string? key)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return request;
    }
}

public static class Json
{
    public static Guid Id(this JsonElement e) => e.GetProperty("id").GetGuid();
    public static string Text(this JsonElement e, string name) => e.GetProperty(name).GetString()!;
    public static long Kobo(this JsonElement e, string name) => e.GetProperty(name).GetInt64();
    public static List<JsonElement> Items(this JsonElement e) => [.. e.GetProperty("items").EnumerateArray()];
    public static string Code(this JsonElement e) => e.GetProperty("error").GetProperty("code").GetString()!;
}
