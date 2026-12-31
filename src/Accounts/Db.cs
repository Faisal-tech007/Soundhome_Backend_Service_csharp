using System.Data;
using System.Reflection;
using Dapper;
using Npgsql;

namespace SoundHome.Accounts;

public sealed class Db(NpgsqlDataSource source)
{
    static Db() => DefaultTypeMap.MatchNamesWithUnderscores = true;

    public async Task<T> Read<T>(Func<NpgsqlConnection, Task<T>> work)
    {
        await using var connection = await source.OpenConnectionAsync();
        return await work(connection);
    }

    /// <summary>Runs the work in one transaction. Any exception rolls all of it back.</summary>
    public async Task<T> Write<T>(Func<NpgsqlConnection, Task<T>> work)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var result = await work(connection);
        await transaction.CommitAsync();
        return result;
    }

    public Task Write(Func<NpgsqlConnection, Task> work) => Write(async c => { await work(c); return true; });

    public Task Migrate() => Write(async c =>
    {
        // The lock keeps two instances that start together from migrating twice.
        await c.ExecuteAsync("select pg_advisory_xact_lock(7001)");
        await c.ExecuteAsync("create table if not exists schema_migrations (name text primary key, applied_at timestamptz not null default now())");
        var done = (await c.QueryAsync<string>("select name from schema_migrations")).ToHashSet();
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql")).Order())
        {
            if (done.Contains(name)) continue;
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            await c.ExecuteAsync(await reader.ReadToEndAsync());
            await c.ExecuteAsync("insert into schema_migrations (name) values (@name)", new { name });
        }
    });
}
