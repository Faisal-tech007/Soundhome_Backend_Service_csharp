using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Npgsql;
using SoundHome.Accounts;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

string Required(string name) => config[name] is { Length: > 0 } value ? value : throw new InvalidOperationException($"Set {name}.");

var pricing = config.GetRequiredSection("Pricing").Get<Pricing>()!;
pricing.Validate();
var serviceKey = Required("ServiceKey");
var musicUrl = Required("MusicServiceUrl");

IPaymentProvider payments = config["Payments:Provider"] switch
{
    "Sandbox" when builder.Environment.IsDevelopment() || config.GetValue<bool>("Payments:AllowSandboxInProduction") => new SandboxPayments(),
    "Sandbox" => throw new InvalidOperationException("The sandbox gives everything away for free. Connect a real payment provider, or set Payments:AllowSandboxInProduction for a test server."),
    var other => throw new InvalidOperationException($"Unknown payment provider '{other}'."),
};

builder.Services.AddSingleton(NpgsqlDataSource.Create(Required("Database")));
builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton(pricing);
builder.Services.AddSingleton(payments);
builder.Services.AddSingleton<Tokens>();
builder.Services.AddHttpClient("music", http =>
{
    http.BaseAddress = new Uri(musicUrl);
    http.DefaultRequestHeaders.Add("X-Service-Key", serviceKey);
    http.Timeout = TimeSpan.FromSeconds(10);
});

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme).Configure<Tokens>((options, tokens) =>
{
    options.MapInboundClaims = false;
    options.TokenValidationParameters = tokens.Validation;
    options.Events = new JwtBearerEvents
    {
        OnChallenge = async context =>
        {
            context.HandleResponse();
            await WriteError(context.HttpContext, 401, "unauthorized", "Sign in first.");
        },
    };
});
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(options =>
{
    options.OnRejected = (context, _) => new ValueTask(WriteError(context.HttpContext, 429, "too_many_attempts", "Too many attempts. Wait a minute and try again."));
    // High, because many phones share one address on mobile networks. Sign-in also has a limit per email.
    options.AddPolicy("auth", http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "", _ => new() { PermitLimit = 300, Window = TimeSpan.FromMinutes(1) }));
});

if (config.GetValue("Workers", true))
{
    void Repeat(string name, double seconds, Func<IServiceProvider, Task> job) => builder.Services.AddSingleton<IHostedService>(services =>
        new Repeating(name, TimeSpan.FromSeconds(seconds), () => job(services), services.GetRequiredService<ILoggerFactory>().CreateLogger("Workers")));

    Repeat("Event delivery", 0.5, s => Outbox.Deliver(s.GetRequiredService<Db>(), s.GetRequiredService<IHttpClientFactory>().CreateClient("music")));
    Repeat("Play settlement", config.GetValue<double>("PlaySettlementSeconds"), s => Ledger.SettlePlays(s.GetRequiredService<Db>(), pricing));
    Repeat("Payouts", 5, s => Earnings.SendPayouts(s.GetRequiredService<Db>(), payments));
    Repeat("Checkout expiry", 30, s => Checkouts.ExpireOld(s.GetRequiredService<Db>()));
}

var app = builder.Build();
await app.Services.GetRequiredService<Db>().Migrate();

app.UseExceptionHandler(new ExceptionHandlerOptions
{
    // A wrong password or a sold-out show is not a fault, so it stays out of the error log.
    SuppressDiagnosticsCallback = context => context.Exception is ApiException or BadHttpRequestException,
    ExceptionHandler = context => context.Features.Get<IExceptionHandlerFeature>()?.Error switch
    {
        ApiException e => WriteError(context, e.Status, e.Code, e.Message),
        BadHttpRequestException e => WriteError(context, e.StatusCode == 413 ? 413 : 422, "invalid", "The request is not in the expected format."),
        _ => WriteError(context, 500, "server_error", "Something went wrong on our side. Try again."),
    },
});
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapGet("/healthz", async (Db db) => { await db.Read(c => Dapper.SqlMapper.ExecuteAsync(c, "select 1")); return Results.Ok(new { ok = true }); });
app.MapGet("/v1/pricing", () => pricing);
app.MapGet("/v1/banks", async () => new { items = (await payments.ListBanks()).OrderBy(b => b.Name) });

var v1 = app.MapGroup("/v1").RequireAuthorization();
Auth.Map(app);
Checkouts.Map(v1, payments.IsSandbox);
Shows.Map(app, v1);
Earnings.Map(v1);
Inbox.Map(app, serviceKey);

app.Run();

static Task WriteError(HttpContext context, int status, string code, string message)
{
    context.Response.StatusCode = status;
    return context.Response.WriteAsJsonAsync(new { error = new { code, message } });
}

public partial class Program;
